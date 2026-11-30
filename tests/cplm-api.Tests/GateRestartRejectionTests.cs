// F2 (v2.10.1, task F2.2): the screen follows the engines' answers. A NACK on the scope's CURRENT version (after a Flink start)
// takes it off the screen with a plain reason; a NACK on a superseded version changes nothing; a NACK while probing fails the
// deployment; once every engine applies a stopped or partial version again it comes back, unless a later deployment of the scope
// exists. Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes.
// Site e2e-f2-site, removed in Dispose; the capability table is snapshotted and restored as in GateDeploymentGapsTests.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Config;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Config;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Db")]
[Collection("instrument-bindings-lab")]
public sealed class GateRestartRejectionTests : IAsyncLifetime
{
    private const string Site = "e2e-f2-site";
    private const string Loop = "F2_FIC1";
    private const string Unsigned = "UNSIGNED: the signature does not verify with this worker's key";
    private const string SameSettings = "Start a new change with the same settings and submit it for approval.";
    private const string ReplacedFirst = "A newer version of these settings was confirmed first. No action needed.";   // fix round 2: no second "not active"
    private static readonly string[] Jobs = { "AMS - CPLM Short Feature Engine", "AMS - CPLM Response Engine" };
    private NpgsqlDataSource _db = null!;
    private ConfigStore _store = null!;
    private ConfigDeploymentService _deployments = null!;
    private ConfigDeploymentService _slowProbe = null!;   // a 60 min probe window: a deployment no result carries stays PROBING
    private readonly Audit _audit = new();
    private readonly Publisher _publisher = new();
    private List<dynamic> _capabilities = new();

    /// <summary>Keeps every message instead of sending it (no Kafka).</summary>
    private sealed class Publisher : IGateConfigPublisher
    {
        public List<JsonElement> Sent { get; } = new();
        public Task PublishAsync(string bundleId, string message, CancellationToken ct) { Sent.Add(JsonDocument.Parse(message).RootElement.Clone()); return Task.CompletedTask; }
    }

    private sealed class Audit : ICplmAuditEmitter
    {
        public List<(string Type, string Entity, string After)> Events { get; } = new();
        public void Emit(string eventType, string userId, string entityType, string entityId, object? after = null) =>
            Events.Add((eventType, entityId, JsonSerializer.Serialize(after)));
    }

    private ConfigDeploymentService Service(string probeMinutes) => new(_db, _store, _publisher, _audit,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Auth:ServiceKey"] = "test-key", ["Cpm:ConfigAckWindowMinutes"] = "5", ["Cpm:ConfigProbeWindowMinutes"] = probeMinutes }).Build(),
        NullLogger<ConfigDeploymentService>.Instance);

    public async Task InitializeAsync()
    {
        // fix round 1: never TestDb's fallback (127.0.0.1:5433) - this class deletes the capability table it restores afterwards
        _db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("CPLM_TEST_DB") is { Length: > 0 } cs ? cs
            : throw new InvalidOperationException("Set CPLM_TEST_DB to the lab test database (traverse_cplm_dbtest, port 5436): this class never falls back to another database."));
        _store = new ConfigStore(_db);
        _deployments = Service("0");
        _slowProbe = Service("60");
        await using var conn = await _db.OpenConnectionAsync();
        await Cleanup(conn);
        _capabilities = (await conn.QueryAsync("SELECT job_name, jar_sha256, source_commit, catalogue_hash, readable_property_ids::text AS r, unsupported::text AS u, execution_plan_capacity::text AS e, payload::text AS p, announced_at_ms FROM cpm.config_worker_capability")).ToList();
        await conn.ExecuteAsync("DELETE FROM cpm.config_worker_capability");
        foreach (var job in Jobs)
            await conn.ExecuteAsync("""
                INSERT INTO cpm.config_worker_capability (job_name, jar_sha256, source_commit, catalogue_hash, readable_property_ids, unsupported, execution_plan_capacity, payload, announced_at_ms)
                VALUES (@job, 'jar-A', 'abc', @catalogue, '["G4.activity_warn_ratio"]'::jsonb, '{}'::jsonb, '{}'::jsonb, '{}'::jsonb, 1)
                """, new { job, catalogue = PropertyCatalogue.Current.CatalogueHash });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await Cleanup(conn);
        await conn.ExecuteAsync("DELETE FROM cpm.config_worker_capability");
        foreach (var r in _capabilities)
            await conn.ExecuteAsync("""
                INSERT INTO cpm.config_worker_capability (job_name, jar_sha256, source_commit, catalogue_hash, readable_property_ids, unsupported, execution_plan_capacity, payload, announced_at_ms)
                VALUES (@job_name, @jar_sha256, @source_commit, @catalogue_hash, @r::jsonb, @u::jsonb, @e::jsonb, @p::jsonb, @announced_at_ms) ON CONFLICT (job_name) DO NOTHING
                """, new { job_name = (string)r.job_name, jar_sha256 = (string)r.jar_sha256, source_commit = (string?)r.source_commit, catalogue_hash = (string)r.catalogue_hash,
                    r = (string)r.r, u = (string)r.u, e = (string)r.e, p = (string)r.p, announced_at_ms = (long)r.announced_at_ms });
        await _db.DisposeAsync();
    }

    private static Task<int> Cleanup(NpgsqlConnection conn) => conn.ExecuteAsync("""
        DELETE FROM cpm.config_active WHERE site = @site;
        DELETE FROM cpm.config_worker_ack WHERE deployment_id IN (SELECT deployment_id FROM cpm.config_deployment WHERE bundle_id IN (SELECT bundle_id FROM cpm.gate_config_bundle WHERE site = @site));
        DELETE FROM cpm.config_deployment WHERE bundle_id IN (SELECT bundle_id FROM cpm.gate_config_bundle WHERE site = @site);
        DELETE FROM cpm.config_approval WHERE bundle_id IN (SELECT bundle_id FROM cpm.gate_config_bundle WHERE site = @site);
        DELETE FROM cpm.gate_config_bundle WHERE site = @site
        """, new { site = Site });

    private async Task<BundleView> ApprovedAsync(double warnRatio)
    {
        var d = await _store.CreateDraftAsync(Site, "LOOP", Loop, null, "FLOW_FAST_SELF_REG", "alice", null, default);
        d = await _store.PatchAsync(d.BundleId, d.Etag, new[] { new ConfigStore.PatchOp("set", "G4.activity_warn_ratio", JsonDocument.Parse(warnRatio.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement) }, "alice", default);
        d = await _store.ValidateAsync(d.BundleId, default);
        return await _store.ApproveAsync(d.BundleId, "bob", "Supervisor", null, TimeSpan.FromHours(1), false, new[] { "Supervisor" }, default);
    }

    /// <summary>One engine's answer, as the ACK consumer records it (a fresh start: topology generation ends in /cp-1).</summary>
    private Task Answer(Guid deploymentId, string job, string phase, string status, string hash, string? reason = null, ConfigDeploymentService? via = null) =>
        (via ?? _deployments).RecordAckAsync(deploymentId, job, 0, phase, status, hash, "jar-A", "abc", "job-2/p1/cp-1", reason, default);

    private async Task<DeploymentView> DeployAsync(BundleView b, ConfigDeploymentService? via = null)
    {
        var svc = via ?? _deployments;
        var d = await svc.CreateAsync(b.BundleId, "ACTIVATE", null, null, "carol", default);
        foreach (var job in Jobs) await Answer(d.DeploymentId, job, "PREPARE", "ACK", b.ContentHash, via: svc);
        foreach (var job in Jobs) await Answer(d.DeploymentId, job, "APPLY", "ACK", b.ContentHash, via: svc);
        return (await svc.GetAsync(d.DeploymentId, default))!;
    }

    private async Task<Guid?> ActiveRowAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return await conn.QueryFirstOrDefaultAsync<Guid?>("SELECT deployment_id FROM cpm.config_active WHERE site = @Site AND scope_kind = 'LOOP' AND scope_ref = @Loop", new { Site, Loop });
    }

    private async Task<Guid?> ActiveRowBundleAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return await conn.QueryFirstOrDefaultAsync<Guid?>("SELECT bundle_id FROM cpm.config_active WHERE site = @Site AND scope_kind = 'LOOP' AND scope_ref = @Loop", new { Site, Loop });
    }

    private int Rejections(Guid deploymentId) => _audit.Events.Count(e => e.Type == "CONFIG_REJECTED" && e.Entity == deploymentId.ToString());

    private async Task<DeploymentView> GetAsync(Guid id) => (await _deployments.GetAsync(id, default))!;

    [Fact]
    public async Task A_nack_after_verification_takes_the_current_version_off_the_screen()
    {
        var b = await ApprovedAsync(2.5);
        var d = await DeployAsync(b);
        d.State.Should().Be("ACTIVE_VERIFIED");
        (await ActiveRowAsync()).Should().Be(d.DeploymentId);

        const string raw = "OUT_OF_BOUNDS: 'G4.activity_warn_ratio' = 2.5 above 2.0";
        await Answer(d.DeploymentId, Jobs[0], "APPLY", "NACK", b.ContentHash, raw);

        var after = await GetAsync(d.DeploymentId);
        after.State.Should().Be("ACTIVATION_FAILED");
        after.Error.Should().StartWith("Stopped after the engines restarted on ").And.EndWith(": a value is outside what this software version allows. Deploy a corrected version.");
        after.Error.Should().NotContain("OUT_OF_BOUNDS");
        (await _store.GetAsync(b.BundleId, default))!.State.Should().Be("ACTIVATION_FAILED");
        (await ActiveRowAsync()).Should().BeNull("the scope shows the settings above it, as the engine now runs");
        after.Acks.Single(a => a.JobName == Jobs[0] && a.Phase == "APPLY").Reason.Should().Be(raw, "the raw reason stays on the answer");
        _audit.Events.Should().ContainSingle(e => e.Type == "CONFIG_REJECTED" && e.Entity == d.DeploymentId.ToString())
            .Which.After.Should().Contain("OUT_OF_BOUNDS").And.Contain(Jobs[0]).And.Contain("Stopped after the engines restarted");
    }

    [Fact]
    public async Task A_nack_on_a_superseded_deployment_changes_nothing()
    {
        var v1 = await ApprovedAsync(2.5);
        var d1 = await DeployAsync(v1);
        var v2 = await ApprovedAsync(2.0);
        var d2 = await DeployAsync(v2);
        (await ActiveRowAsync()).Should().Be(d2.DeploymentId);

        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "NACK", v1.ContentHash, "CATALOGUE_CHANGED: approved under catalogue 8bbcbbbb7da0, this build carries aee93593abcd");

        (await GetAsync(d1.DeploymentId)).State.Should().Be("ACTIVE_VERIFIED", "a superseded deployment keeps its state");
        (await _store.GetAsync(v1.BundleId, default))!.State.Should().Be("SUPERSEDED");
        (await ActiveRowAsync()).Should().Be(d2.DeploymentId);
        _audit.Events.Should().NotContain(e => e.Type == "CONFIG_REJECTED");
    }

    [Fact]
    public async Task A_marker_version_stopped_after_restart_shows_failed()
    {
        var own = await ApprovedAsync(2.5);
        await DeployAsync(own);
        var plantWide = JsonSerializer.SerializeToElement(own.Layers.EnumerateArray().Where(l => l.GetProperty("kind").GetString() != "LOOP").ToList());
        var marker = await _store.CreateInheritDraftAsync(Site, Loop, own.BundleId, plantWide, "alice", null, default);
        marker = await _store.ValidateAsync(marker.BundleId, default);
        marker = await _store.ApproveAsync(marker.BundleId, "bob", "Supervisor", null, TimeSpan.FromHours(1), false, new[] { "Supervisor" }, default);
        var m = await DeployAsync(marker);
        m.State.Should().Be("ACTIVE_VERIFIED");
        (await ActiveRowAsync()).Should().BeNull("a verified marker leaves the loop with no row of its own");

        await Answer(m.DeploymentId, Jobs[1], "APPLY", "NACK", marker.ContentHash, "UNSIGNED: the signature does not verify with this worker's key");

        var after = await GetAsync(m.DeploymentId);
        after.State.Should().Be("ACTIVATION_FAILED");
        after.Error.Should().Contain("the engines could not confirm who sent it (security key)").And.EndWith(SameSettings);
    }

    [Fact]
    public async Task A_nack_while_probing_fails_the_deployment()
    {
        var b = await ApprovedAsync(2.5);
        var d = await DeployAsync(b, _slowProbe);
        d.State.Should().Be("PROBING", "no result carries the hash and the probe window is an hour");

        await Answer(d.DeploymentId, Jobs[1], "APPLY", "NACK", b.ContentHash, "ENUM: 'G1.mode' = 'X' is not one of [A, B]", _slowProbe);

        var after = await GetAsync(d.DeploymentId);
        after.State.Should().Be("ACTIVATION_FAILED", "before the fix the NACK was ignored and the probe verified it at the end of the window");
        after.Error.Should().StartWith("Stopped on ").And.Contain("before it was confirmed: a value is outside what this software version allows");
        (await ActiveRowAsync()).Should().BeNull();
    }

    [Fact]
    public async Task When_every_engine_applies_it_again_it_is_active_again()
    {
        var b = await ApprovedAsync(2.5);
        var d = await DeployAsync(b);
        await Answer(d.DeploymentId, Jobs[0], "APPLY", "NACK", b.ContentHash, "UNSIGNED: the signature does not verify with this worker's key");
        (await GetAsync(d.DeploymentId)).State.Should().Be("ACTIVATION_FAILED");

        await Answer(d.DeploymentId, Jobs[0], "APPLY", "ACK", b.ContentHash);   // the key restored, the engine started again

        var probing = await GetAsync(d.DeploymentId);
        probing.State.Should().Be("PROBING");
        probing.Error.Should().BeNull();
        var back = (await _deployments.AdvanceAsync(d.DeploymentId, default))!;
        back.State.Should().Be("ACTIVE_VERIFIED");
        (await ActiveRowAsync()).Should().Be(d.DeploymentId);
        (await _store.GetAsync(b.BundleId, default))!.State.Should().Be("ACTIVE_VERIFIED");
        _audit.Events.Count(e => e.Type == "CONFIG_ACTIVE_VERIFIED" && e.Entity == d.DeploymentId.ToString()).Should().Be(2, "the comeback is audited");
    }

    [Fact]
    public async Task A_partial_deployment_every_engine_applies_later_is_active()
    {
        var b = await ApprovedAsync(2.5);
        var d = await _deployments.CreateAsync(b.BundleId, "ACTIVATE", null, null, "carol", default);
        foreach (var job in Jobs) await Answer(d.DeploymentId, job, "PREPARE", "ACK", b.ContentHash);
        await Answer(d.DeploymentId, Jobs[0], "APPLY", "ACK", b.ContentHash);
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE cpm.config_deployment SET updated_at = now() - interval '10 minutes' WHERE deployment_id = @id", new { id = d.DeploymentId });
        (await _deployments.AdvanceAsync(d.DeploymentId, default))!.State.Should().Be("PARTIALLY_ACKNOWLEDGED");

        await Answer(d.DeploymentId, Jobs[1], "APPLY", "ACK", b.ContentHash);   // the missing engine started and applied it

        (await GetAsync(d.DeploymentId)).State.Should().Be("PROBING");
        (await _deployments.AdvanceAsync(d.DeploymentId, default))!.State.Should().Be("ACTIVE_VERIFIED");
        (await ActiveRowAsync()).Should().Be(d.DeploymentId);
    }

    [Fact]
    public async Task A_later_deployment_of_the_scope_keeps_a_stopped_version_stopped()
    {
        var v1 = await ApprovedAsync(2.5);
        var d1 = await DeployAsync(v1);
        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "NACK", v1.ContentHash, "UNSIGNED: the signature does not verify with this worker's key");
        var v2 = await ApprovedAsync(2.0);
        await _deployments.CreateAsync(v2.BundleId, "ACTIVATE", null, null, "carol", default);   // newer, still in flight

        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "ACK", v1.ContentHash);

        (await GetAsync(d1.DeploymentId)).State.Should().Be("ACTIVATION_FAILED");
        (await ActiveRowAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_restart_with_nothing_deployed_changes_nothing()
    {
        await using var conn = await _db.OpenConnectionAsync();
        const string Snapshot = "SELECT count(*)::text || '/' || COALESCE(max(updated_at)::text, '-') FROM cpm.config_deployment";
        var before = await conn.ExecuteScalarAsync<string>(Snapshot);
        var services = new ServiceCollection().AddSingleton(_deployments).BuildServiceProvider();
        var consumer = new CplmConfigAckConsumerService(NullLogger<CplmConfigAckConsumerService>.Instance, ConsumerRig.Kafka, Options.Create(new CplmOptions()),
            new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), services.GetRequiredService<IServiceScopeFactory>(), _db);
        var capability = JsonSerializer.Serialize(new
        {
            record_kind = "CAPABILITY", job_name = Jobs[0], jar_sha256 = "jar-A", source_commit = "abc", catalogue_hash = PropertyCatalogue.Current.CatalogueHash,
            readable_property_ids = new[] { "G4.activity_warn_ratio" }, emitted_at_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

        (await consumer.ApplyAsync(capability, default)).Should().BeTrue();

        (await conn.ExecuteScalarAsync<string>(Snapshot)).Should().Be(before, "a CAPABILITY touches no deployment");
        (await conn.ExecuteScalarAsync<long>("SELECT announced_at_ms FROM cpm.config_worker_capability WHERE job_name = @job", new { job = Jobs[0] })).Should().BeGreaterThan(1);
    }

    // fix round 1 (I1): the instruction shown leads somewhere even after the 72 h approval expired
    [Fact]
    public async Task The_instruction_still_works_after_the_approval_expired()
    {
        var b = await ApprovedAsync(2.5);
        var d = await DeployAsync(b);
        await Answer(d.DeploymentId, Jobs[0], "APPLY", "NACK", b.ContentHash, Unsigned);
        (await GetAsync(d.DeploymentId)).Error.Should().EndWith(SameSettings);
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE cpm.config_approval SET expires_at = now() - interval '1 hour' WHERE bundle_id = @id", new { id = b.BundleId });
        await FluentActions.Invoking(() => _deployments.CreateAsync(b.BundleId, "ACTIVATE", null, null, "carol", default)).Should().ThrowAsync<ConfigConflictException>("the same version cannot be deployed again");
        await FluentActions.Invoking(() => _store.ApproveAsync(b.BundleId, "bob", "Supervisor", null, TimeSpan.FromHours(1), false, new[] { "Supervisor" }, default))
            .Should().ThrowAsync<ConfigStateException>("nor approved again");

        var change = await _store.CreateDraftAsync(Site, "LOOP", Loop, b.BundleId, null, "alice", null, default);   // a new change, the same settings
        change = await _store.ValidateAsync(change.BundleId, default);
        change = await _store.ApproveAsync(change.BundleId, "bob", "Supervisor", null, TimeSpan.FromHours(1), false, new[] { "Supervisor" }, default);
        change.ContentHash.Should().Be(b.ContentHash, "the new change carries the same settings");
        change.Resolved.GetProperty("properties").GetProperty("G4.activity_warn_ratio").GetDouble().Should().Be(2.5);
        var redeployed = await DeployAsync(change);
        redeployed.State.Should().Be("ACTIVE_VERIFIED");
        (await ActiveRowAsync()).Should().Be(redeployed.DeploymentId);
    }

    // fix round 1 (review concern 1): ProbeAsync supersedes the old BUNDLE, never the old deployment, so v1 keeps deployment state
    // ACTIVE_VERIFIED; once C1 removed v2's row, v1 must still not count as the scope's current version
    [Fact]
    public async Task After_a_stop_an_older_superseded_version_does_not_count_as_current()
    {
        var v1 = await ApprovedAsync(2.5);
        var d1 = await DeployAsync(v1);
        var v2 = await ApprovedAsync(2.0);
        var d2 = await DeployAsync(v2);
        await Answer(d2.DeploymentId, Jobs[0], "APPLY", "NACK", v2.ContentHash, "OUT_OF_BOUNDS: 'G4.activity_warn_ratio' = 2.0 above 1.5");
        (await GetAsync(d2.DeploymentId)).State.Should().Be("ACTIVATION_FAILED");
        (await ActiveRowAsync()).Should().BeNull();

        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "NACK", v1.ContentHash, "CATALOGUE_CHANGED: approved under catalogue 8bbcbbbb7da0, this build carries aee93593abcd");

        (await GetAsync(d1.DeploymentId)).State.Should().Be("ACTIVE_VERIFIED", "a superseded version is never current");
        (await _store.GetAsync(v1.BundleId, default))!.State.Should().Be("SUPERSEDED");
        _audit.Events.Should().ContainSingle(e => e.Type == "CONFIG_REJECTED").Which.Entity.Should().Be(d2.DeploymentId.ToString());
    }

    // fix round 1 (review concern 3): a comeback still probing must not take the row back from a newer version confirmed first
    [Fact]
    public async Task A_comeback_still_probing_stands_down_when_a_newer_version_was_confirmed_first()
    {
        var v1 = await ApprovedAsync(2.5);
        var d1 = await DeployAsync(v1);
        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "NACK", v1.ContentHash, Unsigned);
        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "ACK", v1.ContentHash, via: _slowProbe);   // every engine applies it again
        (await GetAsync(d1.DeploymentId)).State.Should().Be("PROBING");
        var v2 = await ApprovedAsync(2.0);
        var d2 = await DeployAsync(v2);   // created after the comeback started, confirmed first
        d2.State.Should().Be("ACTIVE_VERIFIED");

        var after = (await _deployments.AdvanceAsync(d1.DeploymentId, default))!;   // the comeback's next probe pass

        after.State.Should().Be("ACTIVATION_FAILED", "before the fix it verified and took the row back from the newer version");
        after.Error.Should().Be(ReplacedFirst);
        (await ActiveRowAsync()).Should().Be(d2.DeploymentId);
        (await _store.GetAsync(v2.BundleId, default))!.State.Should().Be("ACTIVE_VERIFIED");
        await Answer(d1.DeploymentId, Jobs[1], "APPLY", "ACK", v1.ContentHash);
        (await GetAsync(d1.DeploymentId)).State.Should().Be("ACTIVATION_FAILED", "the newer deployment keeps it down (C2 condition 4)");
    }

    // fix round 2 (N1): an older-created deployment scheduled later that verified makes the stand-down; C2's condition 4 orders the
    // same way (effective time, then creation), so the stood-down version does not come back on the next answer or sweep
    [Fact]
    public async Task A_version_stood_down_by_a_later_scheduled_one_stays_down_across_sweeps()
    {
        var v2 = await ApprovedAsync(2.0);
        var d2 = await _deployments.CreateAsync(v2.BundleId, "ACTIVATE", DateTimeOffset.UtcNow.AddHours(1), null, "carol", default);   // created first, scheduled later
        foreach (var job in Jobs) await Answer(d2.DeploymentId, job, "PREPARE", "ACK", v2.ContentHash);
        foreach (var job in Jobs) await Answer(d2.DeploymentId, job, "APPLY", "ACK", v2.ContentHash);
        var v1 = await ApprovedAsync(2.5);
        var d = await DeployAsync(v1, _slowProbe);   // created after d2, effective at once, held in PROBING
        d.State.Should().Be("PROBING");
        await using (var conn = await _db.OpenConnectionAsync())   // time passes: d took effect 10 min ago, d2's time has come
            await conn.ExecuteAsync("""
                UPDATE cpm.config_deployment SET created_at = now() - interval '2 hours', scheduled_for = now() - interval '1 minute' WHERE deployment_id = @d2;
                UPDATE cpm.config_deployment SET created_at = now() - interval '10 minutes', scheduled_for = now() - interval '10 minutes' WHERE deployment_id = @d
                """, new { d2 = d2.DeploymentId, d = d.DeploymentId });
        (await _deployments.AdvanceAsync(d2.DeploymentId, default))!.State.Should().Be("ACTIVE_VERIFIED");
        (await _deployments.AdvanceAsync(d.DeploymentId, default))!.Error.Should().Be(ReplacedFirst);

        await Answer(d.DeploymentId, Jobs[0], "APPLY", "ACK", v1.ContentHash);   // an engine answers again
        (await GetAsync(d.DeploymentId)).State.Should().Be("ACTIVATION_FAILED", "before the fix C2 brought it back (nothing was created after it)");
        (await _deployments.AdvanceAsync(d.DeploymentId, default))!.State.Should().Be("ACTIVATION_FAILED");   // sweep 1
        (await _deployments.AdvanceAsync(d.DeploymentId, default))!.State.Should().Be("ACTIVATION_FAILED");   // sweep 2
        Rejections(d.DeploymentId).Should().Be(1, "one stand-down, no flip");
        (await ActiveRowAsync()).Should().Be(d2.DeploymentId);
    }

    // fix round 2 (N2): a redeploy of the SAME bundle verified first is no reason to stand down - failing it would mark the bundle of
    // the scope's active row ACTIVATION_FAILED
    [Fact]
    public async Task A_redeploy_of_the_same_bundle_confirmed_first_does_not_fail_the_active_bundle()
    {
        var b = await ApprovedAsync(2.5);
        var d1 = await DeployAsync(b);
        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "NACK", b.ContentHash, Unsigned);
        await Answer(d1.DeploymentId, Jobs[0], "APPLY", "ACK", b.ContentHash, via: _slowProbe);   // C2 comeback, PROBING
        (await GetAsync(d1.DeploymentId)).State.Should().Be("PROBING");
        var d2 = await DeployAsync(b);   // the operator redeploys the same bundle (failed, approval still valid); it verifies first
        d2.State.Should().Be("ACTIVE_VERIFIED");

        await _deployments.AdvanceAsync(d1.DeploymentId, default);   // the comeback's next probe pass

        (await _store.GetAsync(b.BundleId, default))!.State.Should().Be("ACTIVE_VERIFIED", "before the fix the stand-down wrote ACTIVATION_FAILED on the active bundle");
        (await ActiveRowBundleAsync()).Should().Be(b.BundleId);
        Rejections(d1.DeploymentId).Should().Be(1, "only the original stop");
    }

    // fix round 3 (Flink review I1): the engines break a tie on the effective time by deployment id, the screen by creation order.
    // Two versions of one scope scheduled for the same minute (the Deploy input has minute precision) get distinct effective times,
    // the later-created one the later; an immediate deploy keeps its own time
    [Fact]
    public async Task Versions_scheduled_for_the_same_minute_get_distinct_ordered_effective_times()
    {
        var at = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1).AddHours(6), TimeSpan.Zero);   // tomorrow 06:00, as the UI sends it
        var d13 = await _deployments.CreateAsync((await ApprovedAsync(2.5)).BundleId, "ACTIVATE", at, null, "carol", default);
        var d14 = await _deployments.CreateAsync((await ApprovedAsync(2.0)).BundleId, "ACTIVATE", at, null, "carol", default);
        var d15 = await _deployments.CreateAsync((await ApprovedAsync(1.5)).BundleId, "ACTIVATE", at, null, "carol", default);

        d13.ScheduledFor.Should().Be(at, "the first keeps the time asked for");
        d14.ScheduledFor.Should().Be(at.AddMilliseconds(1), "the later-created is the later-effective");
        d15.ScheduledFor.Should().Be(at.AddMilliseconds(2));
        long SentMs(Guid id) => _publisher.Sent.Single(m => m.GetProperty("deployment_id").GetGuid() == id).GetProperty("effective_from_ms").GetInt64();
        SentMs(d14.DeploymentId).Should().Be(at.AddMilliseconds(1).ToUnixTimeMilliseconds(), "the engines get the same time as the screen");

        var before = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        var now = await _deployments.CreateAsync((await ApprovedAsync(3.0)).BundleId, "ACTIVATE", null, null, "carol", default);
        now.ScheduledFor.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow, "an immediate deploy is unaffected");
    }
}
