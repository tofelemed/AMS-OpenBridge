// Loop types H2 (CHG-304, CHG-305) against the REAL traverse_cplm database (lab Postgres, TestDb), like InstrumentStoreDbTests.
// PENDING THE LAB: run only when the lab database is free. Probe rows use the prefix ZZH2<random> (loops, devices, a unit of
// their own: the SITE row is never touched) and are deleted at the end. Kafka is replaced by a recording sink.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class InstrumentHealthH2DbTests : IAsyncLifetime
{
    private sealed class RecordingSink : IInstrumentRecordSink
    {
        public List<KeyValuePair<string, string>> Sent { get; } = new();
        public Task<int> SendAsync(string topic, IReadOnlyList<KeyValuePair<string, string>> records, CancellationToken ct)
        {
            Sent.AddRange(records);
            return Task.FromResult(records.Count);
        }
    }

    private NpgsqlDataSource _db = null!;
    private readonly string _p = "ZZH2" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private string Unit => "U" + _p;
    private string Master => "TIC" + _p;
    private string Slave => "FIC" + _p;
    private readonly Guid _structure = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        await InstrumentHealthSchema.EnsureAsync(_db, default);
        await using var conn = await _db.OpenConnectionAsync();
        foreach (var loop in new[] { Master, Slave })
            await conn.ExecuteAsync("""
                INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, unit, monitoring, is_active)
                VALUES (@loop, 'H2 probe', 'FIC', 'h2_site', @unit, '{"enabled":true}'::jsonb, TRUE)
                """, new { loop, unit = Unit });
        foreach (var tag in new[] { "TT" + _p, "FT" + _p, "FV" + _p })
            await conn.ExecuteAsync("INSERT INTO cpm.instrument (tag_key, tag_name, created_by, updated_by) VALUES (@tag, @tag, 'tester', 'tester')", new { tag });
        await conn.ExecuteAsync("""
            INSERT INTO cpm.control_structure (structure_id, kind, name, status, valid_from, created_by, confirmed_by, confirmed_at)
            VALUES (@id, 'CASCADE', 'H2 probe', 'CONFIRMED', NOW() - interval '1 day', 'tester', 'admin', NOW());
            INSERT INTO cpm.control_structure_member (structure_id, loop_id, role) VALUES (@id, @master, 'MASTER'), (@id, @slave, 'SLAVE');
            """, new { id = _structure, master = Master, slave = Slave });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM cpm.control_structure WHERE structure_id = @id", new { id = _structure });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_effect WHERE loop_id LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id LIKE '%' || @p", new { p = _p });   // links cascade
        await conn.ExecuteAsync("DELETE FROM cpm.instrument WHERE tag_key LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_mode WHERE scope_key = @u", new { u = Unit });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_mode_history WHERE scope_key = @u", new { u = Unit });
        await _db.DisposeAsync();
    }

    private Task Link(string loop, string role, string tag, string? kind = null) =>
        new InstrumentLinkStore(_db).CreateAsync(loop, new CreateLinkRequest(role, tag, kind, DateTime.UtcNow.AddMinutes(-1), "TEST", false), "tester", default);

    [Fact]
    public async Task A_unit_switch_needs_14_days_or_a_confirmation_and_every_change_is_history()
    {
        await Link(Slave, "PV", "FT" + _p);
        var store = new HealthModeStore(_db);
        var now = DateTime.UtcNow;
        await FluentActions.Awaiting(() => store.SetAsync(new HealthModeRequest("UNIT", Unit.ToLowerInvariant(), "ENFORCE", null, null), "admin", now, default))
            .Should().ThrowAsync<InstrumentConflictException>().WithMessage("*watched for 0 days*");
        await FluentActions.Awaiting(() => store.SetAsync(new HealthModeRequest("UNIT", "NO_SUCH_" + _p, "WATCH", null, null), "admin", now, default))
            .Should().ThrowAsync<InstrumentValidationException>();

        var on = await store.SetAsync(new HealthModeRequest("UNIT", Unit.ToLowerInvariant(), "ENFORCE", "short trial", true), "admin", now, default);
        on.Should().Match<HealthModeChangeResult>(r => r.Changed && r.Unit == Unit && r.Effective == "ENFORCE");
        (await store.SetAsync(new HealthModeRequest("UNIT", Unit, "ENFORCE", null, true), "admin", now, default)).Changed.Should().BeFalse();
        var overview = await store.OverviewAsync(now, default);
        overview.Units.Single(u => u.Unit == Unit).Should().Match<UnitModeView>(u => u.Override == "ENFORCE" && u.LinkedLoops == 1 && u.WatchDays == 0);

        var off = await store.SetAsync(new HealthModeRequest("UNIT", Unit, null, null, null), "admin", now, default);
        off.Effective.Should().Be(overview.Site.Mode, "a cleared override follows the site");
        var history = (await store.HistoryAsync(50, default)).Where(h => h.ScopeKey == Unit).ToList();
        history.Should().HaveCount(2);
        history[0].ModeTo.Should().BeNull("newest first: the override cleared");
        history[1].Should().Match<HealthModeChange>(h => h.ModeFrom == null && h.ModeTo == "ENFORCE" && h.AcknowledgedShortWatch);
    }

    [Fact]
    public async Task The_projection_sends_the_partner_devices_and_the_unit_mode()
    {
        await Link(Master, "PV", "TT" + _p);
        await Link(Slave, "PV", "FT" + _p);
        await Link(Slave, "VP", "FV" + _p);
        await new HealthModeStore(_db).SetAsync(new HealthModeRequest("UNIT", Unit, "ENFORCE", null, true), "admin", DateTime.UtcNow, default);
        var sink = new RecordingSink();
        var publisher = new InstrumentBindingPublisher(_db, sink, Options.Create(new CpmRegistryOptions()), NullLogger<InstrumentBindingPublisher>.Instance);

        (await publisher.PublishAsync(new[] { Master }, withPartners: true, default)).Should().Be(2, "the master and its cascade partner");
        sink.Sent.Select(s => s.Key).Should().BeEquivalentTo($"{Master}|binding", $"{Slave}|binding");
        var env = JsonDocument.Parse(sink.Sent.Single(s => s.Key == $"{Master}|binding").Value).RootElement;
        var value = JsonDocument.Parse(env.GetProperty("parameters")[0].GetProperty("value").GetString()!).RootElement;
        value.GetProperty("health_mode").GetString().Should().Be("ENFORCE");
        value.GetProperty("unit").GetString().Should().Be(Unit);
        var roles = value.GetProperty("bindings").EnumerateArray()
            .Select(b => (b.GetProperty("signal_role").GetString(), b.GetProperty("device_id").GetString())).ToList();
        roles.Should().BeEquivalentTo(new[] { ("PARTNER_PV", "FT" + _p), ("PARTNER_VP", "FV" + _p), ("PV", "TT" + _p) });
    }

    [Fact]
    public async Task A_health_effect_is_stored_once_per_window_and_the_review_counts_it()
    {
        var end = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        string Effect(long emitted, string effect) => $$"""
            {"record_kind":"HEALTH_EFFECT","loop_id":"{{Slave}}","window_kind":"12h","window_start_ms":{{end - 43_200_000}},"window_end_ms":{{end}},
             "health_mode":"WATCH","applied":false,"changed":["DIAGNOSIS"],"effects":["{{effect}}"],"with":{"diagnosis":"A"},"without":{"diagnosis":"B"},
             "emitted_at_ms":{{emitted}}}
            """;
        var writer = new InstrumentHealthMirrorWriter(_db);
        (await writer.ApplyContextAsync(Effect(end + 2, "NEWER"), default)).Should().BeTrue();
        (await writer.ApplyContextAsync(Effect(end + 1, "OLDER"), default)).Should().BeTrue();   // a late older emission changes nothing
        var page = await HealthEffectSql.QueryAsync(_db, new HealthEffectQuery(Slave, Unit, null, null, false, 10, 0), default);
        page.Total.Should().Be(1);
        page.Items.Single().Should().Match<HealthEffectItem>(i => i.Effects.Single() == "NEWER" && i.WithDiagnosis == "A" && i.WithoutDiagnosis == "B");
        page.Summary.ByEffect.Should().Equal(new Dictionary<string, int> { ["NEWER"] = 1 });
    }
}
