// Loop types H2 (CHG-304, CHG-305, CHG-307) without a database: the HEALTH_EFFECT record parse, the mirror skipping a SEED
// record before any database call, the reseed record in the PRM adapter's exact shape, the retired old binding write (410) and
// the Admin / SuperAdmin rule on the new writes (403).
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Controllers;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class InstrumentHealthH2Tests : IAsyncLifetime
{
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
    private static readonly DateTime Now = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _db.DisposeAsync();

    // ── HEALTH_EFFECT ────────────────────────────────────────────────────────
    [Fact]
    public void A_health_effect_record_is_read_with_its_lists_and_both_diagnoses()
    {
        var json = $$"""
            {"record_kind":"HEALTH_EFFECT","loop_id":"FIC101","window_kind":"12h","window_start_ms":{{Ms(Now.AddHours(-12))}},
             "window_end_ms":{{Ms(Now)}},"health_mode":"WATCH","applied":false,"changed":["DIAGNOSIS","CONFIDENCE"],
             "effects":["SUPPRESSED_BY_PV_FAULT"],"with":{"diagnosis":"INSTRUMENT_SUSPECT"},"without":{"diagnosis":"OSCILLATION"},
             "emitted_at_ms":{{Ms(Now.AddMinutes(1))}}}
            """;
        var e = HealthEffectRecord.Parse(JsonDocument.Parse(json).RootElement, Now);
        e.Should().BeEquivalentTo(new HealthEffect("FIC101", "12h", Now.AddHours(-12), Now, "WATCH", false,
            new[] { "DIAGNOSIS", "CONFIDENCE" }, new[] { "SUPPRESSED_BY_PV_FAULT" }, "INSTRUMENT_SUSPECT", "OSCILLATION", Now.AddMinutes(1)));
    }

    [Fact]
    public void Optional_effect_fields_default_and_missing_keys_are_refused()
    {
        var e = HealthEffectRecord.Parse(JsonDocument.Parse($"{{\"loop_id\":\"L1\",\"window_kind\":\"24h\",\"window_end_ms\":{Ms(Now)},\"applied\":true}}").RootElement, Now);
        e.WindowStart.Should().Be(Now);
        e.Applied.Should().BeTrue();
        e.Changed.Should().BeEmpty();
        e.WithDiagnosis.Should().BeNull();
        e.EmittedAt.Should().Be(Now);
        foreach (var bad in new[] { "{\"window_kind\":\"12h\",\"window_end_ms\":1}", "{\"loop_id\":\"L\",\"window_end_ms\":1}",
                     "{\"loop_id\":\"L\",\"window_kind\":\"12h\"}", "{\"loop_id\":\"L\",\"window_kind\":\"12h\",\"window_end_ms\":1.5}" })
            FluentActions.Invoking(() => HealthEffectRecord.Parse(JsonDocument.Parse(bad).RootElement, Now)).Should().Throw<Exception>(bad);
    }

    [Fact]
    public void The_90_day_delete_runs_at_most_once_an_hour()
    {
        HealthEffectRecord.PruneDue(null, Now).Should().BeTrue();
        HealthEffectRecord.PruneDue(Now.AddMinutes(-59), Now).Should().BeFalse();
        HealthEffectRecord.PruneDue(Now.AddHours(-1), Now).Should().BeTrue();
        HealthEffectRecord.Retention.Should().Be(TimeSpan.FromDays(90));
    }

    // ── SEED skip (the database is unreachable: any database call would throw) ──
    [Fact]
    public async Task The_mirror_stores_nothing_for_a_seed_record()
    {
        var state = new DeviceState("F", Now.AddDays(-2), "PRM", Now.AddDays(-2), false, null, "50", "Sensor break", null, null, "e-9",
            "relay-1", "FT 101", "Flow", Now.AddDays(-10), Now.AddDays(-1), 4);
        var json = EngineReseed.Records("FT101", state, ReseedOrigin.Default, new DateTimeOffset(Now)).Single().Value;
        InstrumentHealthMirrorWriter.IsSeed(JsonDocument.Parse(json).RootElement).Should().BeTrue();
        (await new InstrumentHealthMirrorWriter(_db).ApplyObservationAsync(json, CancellationToken.None)).Should().BeTrue();
        InstrumentHealthMirrorWriter.IsSeed(JsonDocument.Parse("{\"gateway\":{\"flags\":[\"TS_START_MISSING\"]}}").RootElement).Should().BeFalse();
    }

    // ── reseed record shape ──────────────────────────────────────────────────
    [Fact]
    public void A_seed_record_has_the_prm_adapter_shape_with_the_seed_marks()
    {
        var since = Now.AddDays(-2);
        var state = new DeviceState("F", since, "PRM", since.AddHours(3), false, null, "50", "Sensor break", "Open circuit", "Replace",
            "e-9", "relay-1", "FT 101", "Flow Transmitter", Now.AddDays(-10), Now.AddDays(-1), 4);
        var origin = new ReseedOrigin("t1", "marun", "prm", 3600);
        var (key, json) = EngineReseed.Records("FT101", state, origin, new DateTimeOffset(Now)).Single();
        key.Should().Be("FT101");
        var root = JsonDocument.Parse(json).RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("gateway", "observation");
        var gw = root.GetProperty("gateway");
        gw.EnumerateObject().Select(p => p.Name).Should().Equal("received_at", "topic", "kind", "mqtt_retained", "authenticated_producer",
            "config_id", "flags", "prm");
        gw.GetProperty("kind").GetString().Should().Be("STATE");
        gw.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).Should().Equal("SEED");
        var prm = gw.GetProperty("prm");
        prm.EnumerateObject().Select(p => p.Name).Should().Equal("relay", "tag_name", "tag_key", "event_id", "prm_device_id", "fault_code",
            "fault_description", "fault_cause", "fault_remedy", "fault_category", "ne107_category", "severity", "event_type",
            "device_type_code", "model", "manufacturer_name", "ts_start_raw", "ts_start_utc", "export_timestamp", "comm_loss", "state", "seed");
        prm.GetProperty("seed").GetBoolean().Should().BeTrue();
        prm.GetProperty("comm_loss").GetBoolean().Should().BeFalse();
        prm.GetProperty("state").GetString().Should().Be("F");
        prm.GetProperty("tag_key").GetString().Should().Be("FT101");
        prm.GetProperty("ts_start_utc").GetString().Should().Be(EngineReseed.Iso(since));

        var o = root.GetProperty("observation");
        o.EnumerateObject().Select(p => p.Name).Should().Equal("schema_version", "message_kind", "observation_id", "tenant_id", "site_id",
            "producer_id", "producer_epoch", "sequence", "source_id", "device_id", "observed_at", "verified_at", "published_at",
            "state_revision", "state_complete", "verification_kind", "scan_interval_s", "mapping_version", "state");
        o.GetProperty("message_kind").GetString().Should().Be("STATE_SNAPSHOT");
        o.GetProperty("observation_id").GetString().Should().Be("seed-FT101-e-9");
        o.GetProperty("producer_id").GetString().Should().Be("cpa-prm-adapter");
        o.GetProperty("producer_epoch").GetInt32().Should().Be(1);
        o.GetProperty("sequence").GetInt64().Should().Be(Ms(Now) * 10 + 1);
        o.GetProperty("tenant_id").GetString().Should().Be("t1");
        o.GetProperty("site_id").GetString().Should().Be("marun");
        o.GetProperty("source_id").GetString().Should().Be("prm");
        o.GetProperty("device_id").GetString().Should().Be("FT101");
        o.GetProperty("observed_at").GetString().Should().Be(EngineReseed.Iso(since), "the state's own start, not now");
        o.GetProperty("state_complete").GetBoolean().Should().BeTrue();
        o.GetProperty("verification_kind").GetString().Should().Be("UPSTREAM_DATABASE_POLL");
        o.GetProperty("scan_interval_s").GetInt32().Should().Be(3600);
        o.GetProperty("mapping_version").GetString().Should().Be("prm-1");
        var st = o.GetProperty("state");
        st.GetProperty("active_flags").EnumerateArray().Select(f => f.GetString()).Should().Equal("F");
        st.GetProperty("collection_state").GetString().Should().Be("VERIFIED");
        st.GetProperty("measurement_impact").GetString().Should().Be("INVALID");
        var d = st.GetProperty("diagnostics").EnumerateArray().Single();
        d.GetProperty("native_code").GetString().Should().Be("50");
        d.GetProperty("message").GetString().Should().Be("Sensor break");
        d.GetProperty("remedy").GetString().Should().Be("Replace");
    }

    [Theory]
    [InlineData("OK", "VALID", 0)]
    [InlineData("M", "VALID", 1)]
    [InlineData("C", "DEGRADED", 1)]
    [InlineData("S", "DEGRADED", 1)]
    public void The_impact_and_flags_follow_the_adapter(string state, string impact, int flags)
    {
        var s = new DeviceState(state, Now, "PRM", Now, false, null, null, null, null, null, null, null, null, null, Now, Now, 1);
        var o = JsonDocument.Parse(EngineReseed.Records("PT1", s, ReseedOrigin.Default, new DateTimeOffset(Now)).Single().Value)
            .RootElement.GetProperty("observation");
        o.GetProperty("state").GetProperty("measurement_impact").GetString().Should().Be(impact);
        o.GetProperty("state").GetProperty("active_flags").GetArrayLength().Should().Be(flags);
        o.GetProperty("state").GetProperty("diagnostics").GetArrayLength().Should().Be(state == "OK" ? 0 : 1);
        o.GetProperty("observation_id").GetString().Should().StartWith("seed-PT1-", "no event id: the state time's ticks");
        o.GetProperty("tenant_id").GetString().Should().Be("default");
    }

    [Fact]
    public void No_comm_adds_the_comm_loss_record_after_the_real_state_and_nothing_is_sent_without_a_live_state()
    {
        var noComm = Now.AddHours(-5);
        var s = new DeviceState("OK", Now.AddDays(-3), "PRM", Now.AddDays(-3), true, noComm, null, null, null, null, "e-1", "r", null, null,
            Now.AddDays(-9), Now.AddHours(-5), 7);
        var recs = EngineReseed.Records("TT7", s, ReseedOrigin.Default, new DateTimeOffset(Now));
        recs.Should().HaveCount(2);
        var real = JsonDocument.Parse(recs[0].Value).RootElement.GetProperty("observation");
        var loss = JsonDocument.Parse(recs[1].Value).RootElement;
        var lo = loss.GetProperty("observation");
        lo.GetProperty("state_complete").GetBoolean().Should().BeFalse();
        lo.GetProperty("observed_at").GetString().Should().Be(EngineReseed.Iso(noComm));
        lo.GetProperty("sequence").GetInt64().Should().BeGreaterThan(real.GetProperty("sequence").GetInt64(), "applied after the real state");
        lo.GetProperty("state").GetProperty("collection_state").GetString().Should().Be("OFFLINE");
        lo.GetProperty("state").GetProperty("measurement_impact").GetString().Should().Be("UNKNOWN");
        lo.GetProperty("state").GetProperty("active_flags").GetArrayLength().Should().Be(0);
        loss.GetProperty("gateway").GetProperty("prm").GetProperty("comm_loss").GetBoolean().Should().BeTrue();
        loss.GetProperty("gateway").GetProperty("prm").GetProperty("state").ValueKind.Should().Be(JsonValueKind.Null);
        loss.GetProperty("gateway").GetProperty("flags").EnumerateArray().Select(f => f.GetString()).Should().Equal("SEED");

        EngineReseed.Records("TT7", s with { StateSource = "IMPORT" }, ReseedOrigin.Default, new DateTimeOffset(Now)).Should().BeEmpty();
        EngineReseed.Records("TT7", s with { LastRealAt = null }, ReseedOrigin.Default, new DateTimeOffset(Now)).Should().BeEmpty();
    }

    // ── controllers ──────────────────────────────────────────────────────────
    private sealed class NoAudit : ICplmAuditEmitter
    {
        public List<string> Types { get; } = new();
        public void Emit(string eventType, string userId, string entityType, string entityId, object? after = null) => Types.Add(eventType);
    }

    private static ControllerContext As(params string[] roles) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("preferred_username", "eng.a") }
                .Concat(roles.Select(r => new Claim(ClaimTypes.Role, r))), "test")),
        },
    };

    [Fact]
    public void The_old_binding_write_answers_410_with_the_new_address()
    {
        var c = new CpmContextController(new InstrumentBindingService(_db)) { ControllerContext = As("Admin") };
        var r = c.Create("FIC101").Should().BeOfType<ObjectResult>().Subject;
        r.StatusCode.Should().Be(StatusCodes.Status410Gone);
        JsonSerializer.Serialize(r.Value).Should().Contain("/api/v1/cpm/instruments/loops/FIC101/links");
    }

    [Fact]
    public async Task Health_mode_republish_and_reseed_are_refused_for_an_engineer_before_any_database_call()
    {
        var audit = new NoAudit();
        var c = new CpmInstrumentHealthModeController(new HealthModeStore(_db), null!, null!, _db, audit,
            NullLogger<CpmInstrumentHealthModeController>.Instance) { ControllerContext = As("Engineer") };
        foreach (var r in new[]
                 {
                     await c.SetMode(new HealthModeRequest("SITE", null, "ENFORCE", null, true), CancellationToken.None),
                     await c.Republish(CancellationToken.None), await c.Reseed(CancellationToken.None),
                 })
            r.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        audit.Types.Should().BeEmpty();
    }
}
