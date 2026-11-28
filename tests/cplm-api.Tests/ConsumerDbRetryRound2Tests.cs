// CHG-238 round 2 (controller ruling): the four other cplm-api consumers that write to Postgres had the same defect - a
// failed record's offset was left unstored but the loop read on, so the next stored offset passed it. Each now runs its
// records through ConsumerDbRetry. Every test drives the real hosted service's record step with Postgres unreachable
// (port 1) or a store that fails once, and Kafka never contacted.
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Config;
using Traverse.CplmApi.Services.OnDemand;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ConsumerDbRetryRound2Tests : IAsyncLifetime
{
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
    private readonly ConsumerRetryStats _retries = new();
    private readonly CplmOptions _options = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _db.DisposeAsync();

    private void ShowsWaiting(string consumer, RecordOutcome outcome)
    {
        outcome.Should().Be(RecordOutcome.Retrying, "a database outage seeks back to the record; its offset is not stored");
        var s = _retries.Snapshot(consumer)!;
        s.State.Should().Be(ConsumerRetryState.WaitingForDatabase);
        s.Attempt.Should().Be(1);
        s.RetriedRecords.Should().Be(1);
        s.SkippedRecords.Should().Be(0, "an outage never skips a record");
    }

    private static string Sha(string s) => EvidenceAssembly.Sha256Hex(Encoding.UTF8.GetBytes(s));

    private static string Manifest(Guid id) =>
        $$"""{"record_kind":"EVIDENCE_MANIFEST","evidence_id":"{{id}}","method_run_id":"{{Guid.NewGuid()}}","gate_id":"G5","artifact_kind":"acf_series","chunk_count":1,"total_bytes":2,"sha256":"{{Sha("p0")}}","chunk_sha256":["{{Sha("p0")}}"]}""";

    private static string Chunk(Guid id) =>
        $$"""{"record_kind":"EVIDENCE_CHUNK","evidence_id":"{{id}}","chunk_no":0,"sha256":"{{Sha("p0")}}","payload_b64":"{{Convert.ToBase64String(Encoding.UTF8.GetBytes("p0"))}}"}""";

    private CplmEvidenceConsumerService Evidence(IEvidenceBlobStore store) => new(NullLogger<CplmEvidenceConsumerService>.Instance,
        ConsumerRig.Kafka, Options.Create(_options), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), store, _retries);

    [Fact]
    public async Task evidence_consumer_retries_a_manifest_while_the_database_is_away()
    {
        var outcome = await Evidence(new PostgresEvidenceBlobStore(_db))
            .HandleAsync(ConsumerRig.Record(_options.EvidenceTopic, 0, 11, Manifest(Guid.NewGuid())), CancellationToken.None);
        ShowsWaiting(CplmEvidenceConsumerService.ConsumerName, outcome);
    }

    [Fact]
    public async Task evidence_chunk_read_again_after_an_outage_still_completes_its_manifest()
    {
        // the chunk was stored, then the database went away before the manifest was judged: the retry finds the chunk
        // stored already and must still judge the manifest, or it stays PENDING for ever
        var id = Guid.NewGuid();
        var store = new FlakyEvidenceStore();
        var evidence = Evidence(store);
        (await evidence.HandleAsync(ConsumerRig.Record(_options.EvidenceTopic, 0, 1, Manifest(id)), CancellationToken.None))
            .Should().Be(RecordOutcome.Stored);
        store.FailManifestReads = 1;

        var chunk = ConsumerRig.Record(_options.EvidenceTopic, 0, 2, Chunk(id));
        (await evidence.HandleAsync(chunk, CancellationToken.None)).Should().Be(RecordOutcome.Retrying);
        store.Chunks.Should().ContainKey((id, 0), "the chunk itself was stored before the outage");
        (await evidence.HandleAsync(chunk, CancellationToken.None)).Should().Be(RecordOutcome.Stored);

        store.Readiness[id].Should().Be("COMPLETE");
    }

    [Fact]
    public async Task health_mirror_retries_an_observation_while_the_database_is_away()
    {
        var mirror = new CplmInstrumentHealthMirrorService(NullLogger<CplmInstrumentHealthMirrorService>.Instance, ConsumerRig.Kafka,
            Options.Create(_options), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), new InstrumentHealthMirrorWriter(_db),
            _retries);
        const string observation = """{"observation":{"message_kind":"DEVICE_HEALTH","observation_id":"obs-1","tenant_id":"t","site_id":"s","source_id":"src","device_id":"FT-101"}}""";

        var outcome = await mirror.HandleAsync(ConsumerRig.Record(_options.InstrumentHealthTopic, 0, 5, observation), CancellationToken.None);

        ShowsWaiting(CplmInstrumentHealthMirrorService.ConsumerName, outcome);
    }

    private CplmConfigAckConsumerService ConfigAcks()
    {
        var services = new ServiceCollection();
        // reaches the database first, so the publisher and audit emitter are never used
        services.AddSingleton(new ConfigDeploymentService(_db, new ConfigStore(_db), null!, null!, new ConfigurationBuilder().Build(),
            NullLogger<ConfigDeploymentService>.Instance));
        return new CplmConfigAckConsumerService(NullLogger<CplmConfigAckConsumerService>.Instance, ConsumerRig.Kafka, Options.Create(_options),
            new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _db, _retries);
    }

    [Fact]
    public async Task config_ack_consumer_retries_a_deployment_ack_while_the_database_is_away()
    {
        var ack = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["record_kind"] = "ACK", ["deployment_id"] = Guid.NewGuid().ToString(), ["job_name"] = "cplm-fusion", ["subtask_index"] = 0,
            ["phase"] = "PREPARE", ["bundle_hash"] = "profile:abc", ["jar_sha256"] = "def",
        });

        var outcome = await ConfigAcks().HandleAsync(ConsumerRig.Record(_options.GateConfigAcksTopic, 0, 8, ack), CancellationToken.None);

        ShowsWaiting("config-acks", outcome);
    }

    [Fact]
    public async Task config_ack_without_a_deployment_is_skipped_and_counted()
    {
        (await ConfigAcks().HandleAsync(ConsumerRig.Record(_options.GateConfigAcksTopic, 0, 9, """{"record_kind":"NACK"}"""), CancellationToken.None))
            .Should().Be(RecordOutcome.Skipped);
        _retries.Snapshot("config-acks")!.SkippedRecords.Should().Be(1);
    }

    [Fact]
    public async Task evaluation_status_consumer_retries_a_status_while_the_database_is_away()
    {
        var options = new EvaluationOptions();
        var consumer = new EvaluationStatusConsumerService(NullLogger<EvaluationStatusConsumerService>.Instance, ConsumerRig.Kafka,
            Options.Create(options), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), _db, _retries);
        var status = $$"""{"analysis_run_id":"{{Guid.NewGuid()}}","state":"SUCCEEDED","at_ms":1789600000000}""";
        var topic = new FakeTopic(options.StatusTopic, status);
        consumer.Retry(topic);   // the cursor ExecuteAsync builds from its Kafka consumer

        ShowsWaiting("evaluation-status", await consumer.HandleAsync(topic.Next()!, CancellationToken.None));
        topic.Seeks.Should().Equal(0L);
        topic.Stored.Should().BeEmpty();
    }

    [Fact]
    public void Each_other_postgres_consumer_holds_the_shared_retry()
    {
        foreach (var type in new[] { typeof(CplmEvidenceConsumerService), typeof(CplmInstrumentHealthMirrorService),
                                     typeof(CplmConfigAckConsumerService), typeof(EvaluationStatusConsumerService) })
        {
            type.GetField("_retry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.FieldType
                .Should().Be(typeof(ConsumerDbRetry), type.Name);
            type.GetConstructors().Single().GetParameters().Should()
                .Contain(p => p.ParameterType == typeof(ConsumerRetryStats) && p.HasDefaultValue, type.Name);
        }
    }

    /// <summary>In memory, as the Postgres store behaves; GetManifestAsync fails (transient) the next n times.</summary>
    private sealed class FlakyEvidenceStore : IEvidenceBlobStore
    {
        private readonly Dictionary<Guid, StoredManifest> _manifests = new();
        public Dictionary<(Guid, int), EvidenceChunkSpec> Chunks { get; } = new();
        public Dictionary<Guid, string> Readiness { get; } = new();
        public int FailManifestReads;

        public Task<Guid?> UpsertManifestAsync(JsonElement m, CancellationToken ct)
        {
            var id = Guid.Parse(m.GetProperty("evidence_id").GetString()!);
            var shas = m.GetProperty("chunk_sha256").EnumerateArray().Select(e => e.GetString()!).ToArray();
            _manifests[id] = new StoredManifest(id, Guid.Parse(m.GetProperty("method_run_id").GetString()!), "G5", "acf_series",
                m.GetProperty("chunk_count").GetInt32(), m.GetProperty("total_bytes").GetInt64(), m.GetProperty("sha256").GetString()!, shas,
                "PENDING", null, null);
            Readiness.TryAdd(id, "PENDING");
            return Task.FromResult<Guid?>(id);
        }

        public Task<bool> PutChunkAsync(Guid id, int no, string sha, byte[] payload, CancellationToken ct)
        {
            if (_manifests.ContainsKey(id)) Chunks.TryAdd((id, no), new EvidenceChunkSpec(no, sha, payload));
            return Task.FromResult(_manifests.ContainsKey(id));
        }

        public Task<Guid?> ResolveChunkTargetAsync(Guid id, int no, string sha, CancellationToken ct) =>
            Task.FromResult<Guid?>(_manifests.ContainsKey(id) && !Chunks.ContainsKey((id, no)) ? id : null);

        public Task<StoredManifest?> GetManifestAsync(Guid id, CancellationToken ct)
        {
            if (FailManifestReads-- > 0) throw ConsumerDbRetryTests.Outage();
            return Task.FromResult(_manifests.TryGetValue(id, out var m) ? m with { Readiness = Readiness[id] } : null);
        }

        public Task<int> CountChunksAsync(Guid id, CancellationToken ct) => Task.FromResult(Chunks.Keys.Count(k => k.Item1 == id));

        public Task<IReadOnlyList<EvidenceChunkSpec>> GetChunksAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EvidenceChunkSpec>>(Chunks.Where(c => c.Key.Item1 == id).Select(c => c.Value).ToList());

        public Task<EvidenceChunkSpec?> GetChunkAsync(Guid id, int no, CancellationToken ct) =>
            Task.FromResult(Chunks.TryGetValue((id, no), out var c) ? c : null);

        public Task SetReadinessAsync(Guid id, string readiness, string? reason, CancellationToken ct)
        {
            Readiness[id] = readiness;
            return Task.CompletedTask;
        }

        public Task<int> ReconcileGateResultIdsAsync(CancellationToken ct) => Task.FromResult(0);
    }
}
