// CHG-238 N-1 (Task 6.1f fix round 1): the exception TYPE no longer decides, only WHEN a failure is raised - a record counts as
// bad only when its own parse step, before any database call, rejects it. So every consumer must read its record's payload
// first. Each test below feeds one consumer a MALFORMED record (valid JSON of the wrong shape) while Postgres is unreachable:
// it must be SKIPPED and counted - not retried (a retry would stall the partition behind it for ever). No database.
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Config;
using Traverse.CplmApi.Services.OnDemand;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ConsumerMalformedRecordTests : IAsyncLifetime
{
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
    private readonly ConsumerRetryStats _retries = new();
    private readonly CplmOptions _options = new();
    private const string NotAnObject = "[1,2]";

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _db.DisposeAsync();

    private void Skipped(string consumer, RecordOutcome outcome)
    {
        outcome.Should().Be(RecordOutcome.Skipped, "a malformed record is skipped, never retried behind a database that is fine");
        var s = _retries.Snapshot(consumer)!;
        s.SkippedRecords.Should().Be(1);
        s.RetriedRecords.Should().Be(0);
    }

    private static ConsumerHeartbeat Beats() => new();

    // ── result consumer: gate results and features ───────────────────────────
    private CplmResultConsumerService Results() => new(NullLogger<CplmResultConsumerService>.Instance, ConsumerRig.Kafka,
        Options.Create(_options), Options.Create(new FeaturePartitionOptions()), Beats(), ConsumerRig.Guard(Beats()),
        new BackfillGateStats(), new GateResultsPositions(), _db, retryStats: _retries);

    private static string WithOutOfRangeStart(string loop) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = loop, ["window_kind"] = "12h", ["windowStartMs"] = 99_999_999_999_999_999L, ["windowEndMs"] = 1_763_640_000_000L,
        ["sample_count"] = 5, ["purpose"] = "LIVE", ["calculation_source"] = "flink",
    });

    [Theory]
    [InlineData("traverse.cpa.clpm.gate.results.v1", NotAnObject)]
    [InlineData("traverse.cpa.clpm.gate.results.v1", "{\"loop_id\":\"FIC-101\",\"windowStartMs\":99999999999999999,\"windowEndMs\":1763640000000}")]
    [InlineData("traverse.cpa.clpm.feature.short.v1", NotAnObject)]
    [InlineData("traverse.cpa.clpm.feature.short.v1", "{\"loop_id\":\"FIC-101\",\"windowStartMs\":99999999999999999,\"windowEndMs\":1763640000000}")]
    [InlineData("traverse.cpa.clpm.feature.long.v1", NotAnObject)]
    public async Task result_consumer_skips_a_malformed_gate_or_feature_record(string topic, string json) =>
        Skipped("results", await Results().HandleAsync(ConsumerRig.Record(topic, 0, 3, json), CancellationToken.None));

    // ── frames, conditions, response ─────────────────────────────────────────
    [Fact]
    public async Task frame_consumer_skips_a_malformed_verdict()
    {
        var frames = new CplmEventFrameService(NullLogger<CplmEventFrameService>.Instance, ConsumerRig.Kafka, Options.Create(_options),
            Beats(), ConsumerRig.Guard(Beats()), new ConfigurationBuilder().Build(), new EpisodeWriteGate(), _db, _retries);
        Skipped("frames", await frames.HandleAsync(ConsumerRig.Record(_options.GateResultsTopic, 0, 1, NotAnObject), CancellationToken.None));
    }

    [Fact]
    public async Task condition_consumer_skips_a_malformed_condition()
    {
        var conditions = new CplmConditionConsumerService(NullLogger<CplmConditionConsumerService>.Instance, ConsumerRig.Kafka,
            Options.Create(_options), Beats(), ConsumerRig.Guard(Beats()), _db, retryStats: _retries);
        Skipped("conditions", await conditions.HandleAsync(ConsumerRig.Record(_options.ConditionTopic, 0, 1, NotAnObject), CancellationToken.None));
    }

    [Fact]
    public async Task response_consumer_skips_a_malformed_event()
    {
        var response = new CplmResponseConsumerService(NullLogger<CplmResponseConsumerService>.Instance, ConsumerRig.Kafka,
            Options.Create(_options), Beats(), ConsumerRig.Guard(Beats()), new ResponseResultStore(_db), retryStats: _retries);
        Skipped("response", await response.HandleAsync(ConsumerRig.Record(_options.ResponseTopic, 0, 1, NotAnObject), CancellationToken.None));
    }

    // ── evidence ─────────────────────────────────────────────────────────────
    private CplmEvidenceConsumerService Evidence() => new(NullLogger<CplmEvidenceConsumerService>.Instance, ConsumerRig.Kafka,
        Options.Create(_options), Beats(), ConsumerRig.Guard(Beats()), new PostgresEvidenceBlobStore(_db), _retries);

    [Theory]
    [InlineData(NotAnObject)]
    [InlineData("{\"record_kind\":\"EVIDENCE_CHUNK\",\"evidence_id\":12}")]                       // evidence_id of the wrong kind
    [InlineData("{\"record_kind\":\"EVIDENCE_CHUNK\",\"evidence_id\":\"00000000-0000-4000-8000-000000000001\",\"payload_b64\":\"@@@\"}")]
    [InlineData("{\"record_kind\":\"EVIDENCE_MANIFEST\",\"evidence_id\":\"00000000-0000-4000-8000-000000000001\"}")]   // no method_run_id
    public async Task evidence_consumer_skips_a_malformed_record(string json) =>
        Skipped(CplmEvidenceConsumerService.ConsumerName,
            await Evidence().HandleAsync(ConsumerRig.Record(_options.EvidenceTopic, 0, 1, json), CancellationToken.None));

    // ── instrument health mirror ─────────────────────────────────────────────
    private CplmInstrumentHealthMirrorService Mirror() => new(NullLogger<CplmInstrumentHealthMirrorService>.Instance, ConsumerRig.Kafka,
        Options.Create(_options), Beats(), ConsumerRig.Guard(Beats()), new InstrumentHealthMirrorWriter(_db), _retries);

    [Fact]
    public async Task health_mirror_skips_a_malformed_observation() =>
        Skipped(CplmInstrumentHealthMirrorService.ConsumerName,
            await Mirror().HandleAsync(ConsumerRig.Record(_options.InstrumentHealthTopic, 0, 1, NotAnObject), CancellationToken.None));

    [Theory]
    [InlineData(NotAnObject)]
    // a number that is not an integer where a millisecond time is read, after the record kind is known
    [InlineData("{\"record_kind\":\"DEVICE_INTERVAL\",\"interval\":{\"from_ms\":1789600000000,\"to_ms\":1.5}}")]
    [InlineData("{\"record_kind\":\"LOOP_CONTEXT\",\"interval\":{\"from_ms\":1789600000000,\"to_ms\":1.5}}")]
    // CHG-304 (H2): a HEALTH_EFFECT without its window, or with a time that is not an integer
    [InlineData("{\"record_kind\":\"HEALTH_EFFECT\",\"loop_id\":\"FIC-101\"}")]
    [InlineData("{\"record_kind\":\"HEALTH_EFFECT\",\"loop_id\":\"FIC-101\",\"window_kind\":\"12h\",\"window_end_ms\":1.5}")]
    public async Task health_mirror_skips_a_malformed_context_record(string json) =>
        Skipped(CplmInstrumentHealthMirrorService.ConsumerName,
            await Mirror().HandleAsync(ConsumerRig.Record(_options.InstrumentHealthContextTopic, 0, 1, json), CancellationToken.None));

    // ── gate-config ACKs ─────────────────────────────────────────────────────
    private CplmConfigAckConsumerService ConfigAcks()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigDeploymentService(_db, new ConfigStore(_db), null!, null!, new ConfigurationBuilder().Build(),
            NullLogger<ConfigDeploymentService>.Instance));
        return new CplmConfigAckConsumerService(NullLogger<CplmConfigAckConsumerService>.Instance, ConsumerRig.Kafka, Options.Create(_options),
            Beats(), ConsumerRig.Guard(Beats()), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _db, _retries);
    }

    [Theory]
    [InlineData(NotAnObject)]
    [InlineData("{\"record_kind\":\"CAPABILITY\"}")]                                              // no job_name
    [InlineData("{\"record_kind\":\"CAPABILITY\",\"job_name\":\"j\",\"emitted_at_ms\":1.5}")]     // not an integer time
    [InlineData("{\"record_kind\":\"ACK\",\"deployment_id\":\"00000000-0000-4000-8000-000000000001\",\"subtask_index\":99999999999}")]
    public async Task config_ack_consumer_skips_a_malformed_record(string json) =>
        Skipped("config-acks", await ConfigAcks().HandleAsync(ConsumerRig.Record(_options.GateConfigAcksTopic, 0, 1, json), CancellationToken.None));

    // ── evaluation status ────────────────────────────────────────────────────
    [Fact]
    public async Task evaluation_status_consumer_skips_a_malformed_status()
    {
        var options = new EvaluationOptions();
        var consumer = new EvaluationStatusConsumerService(NullLogger<EvaluationStatusConsumerService>.Instance, ConsumerRig.Kafka,
            Options.Create(options), Beats(), ConsumerRig.Guard(Beats()), _db, _retries);
        var topic = new FakeTopic(options.StatusTopic, NotAnObject);
        consumer.Retry(topic);

        Skipped("evaluation-status", await consumer.HandleAsync(topic.Next()!, CancellationToken.None));
    }
}
