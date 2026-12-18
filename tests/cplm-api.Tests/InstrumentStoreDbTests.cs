// Loop types H1 (CHG-280..285) against the REAL traverse_cplm database (lab Postgres, TestDb), like the other registry
// integration tests. PENDING THE LAB: run only when the lab database is free. Probe rows use the prefix ZZIN<random> and are
// deleted at the end (instrument rows are never deleted by the service, so the test removes its own).
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

[Trait("Category", "Integration")]
[Collection("instrument-bindings-lab")]   // writes the shared lab registry: serialised with the other lab tests
public sealed class InstrumentStoreDbTests : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private InstrumentCatalogueStore _catalogue = null!;
    private InstrumentLinkStore _links = null!;
    private readonly string _p = "ZZIN" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    private string Loop => "FIC" + _p;

    private string Csv(string model = "EJA110E") => $"""
        tag_name,device_type_code,model_number,lifecycle_status,current_device_health,last_health_update,serial_number
        FT-{_p},Flow Transmitter,{model},OPERATIONAL,M,2026-12-17T08:00:00Z,PENDING-1
        FV-{_p},Valve Positioner,YVP110,OPERATIONAL,,,PENDING-2
        FT2-{_p},Flow Transmitter,EJA110E,OPERATIONAL,,,PENDING-3
        """;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _catalogue = new InstrumentCatalogueStore(_db);
        _links = new InstrumentLinkStore(_db);
        await InstrumentSchema.EnsureAsync(_db, default);
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, monitoring, is_active)
            VALUES (@loop, 'instrument probe', 'FIC', 'in_site', '{"enabled":true}'::jsonb, TRUE)
            """, new { loop = Loop });
    }

    public async Task DisposeAsync()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id = @loop", new { loop = Loop });   // links cascade
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_link WHERE tag_key LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_history WHERE tag_key LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_state WHERE tag_key LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_health_observation WHERE device_id LIKE '%' || @p", new { p = _p });
        await conn.ExecuteAsync("DELETE FROM cpm.instrument WHERE tag_key LIKE '%' || @p", new { p = _p });
        // CHG-286 (lab): the probe's own import rows (the store never deletes them). NOTE: each probe apply also marks every
        // other catalogue device "not in the last file" - run these tests before a real import, never on a live catalogue.
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_history WHERE import_id IN (SELECT import_id FROM cpm.instrument_import WHERE actor = 'tester' AND file_name = 'probe.csv')");
        await conn.ExecuteAsync("DELETE FROM cpm.instrument_import WHERE actor = 'tester' AND file_name = 'probe.csv'");
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Import_apply_stores_history_and_a_starting_state_and_reimport_is_idempotent()
    {
        var dry = await _catalogue.DryRunAsync(Csv(), default);
        dry.Rows.Count(r => r.Outcome == ImportOutcomes.New).Should().Be(3);
        (await _catalogue.GetAsync("FT-" + _p, default)).Should().BeNull("a dry run stores nothing");

        await _catalogue.ApplyAsync(Csv(), "probe.csv", "tester", default);
        var d = await _catalogue.GetAsync("ft-" + _p, default);
        d!.Item.Health!.State.Should().Be("M");
        d.Item.Health.StateSource.Should().Be("IMPORT");

        var again = await _catalogue.ApplyAsync(Csv(), "probe.csv", "tester", default);
        again.Plan.Rows.Where(r => r.TagKey!.EndsWith(_p)).Should().OnlyContain(r => r.Outcome == ImportOutcomes.Unchanged);
        await _catalogue.ApplyAsync(Csv("EJA999"), "probe.csv", "tester", default);
        var h = await _catalogue.HistoryAsync("FT-" + _p, default);
        h!.Select(x => x.Action).Should().Equal("CHANGE", "ADD");
    }

    [Fact]
    public async Task Replacing_a_device_ends_the_old_link_and_the_database_refuses_overlaps()
    {
        await _catalogue.ApplyAsync(Csv(), "probe.csv", "tester", default);
        var first = await _links.CreateAsync(Loop, new CreateLinkRequest("PV", "FT-" + _p, null, DateTime.UtcNow.AddDays(-10), null, true), "tester", default);
        first.Link.Origin.Should().Be("SUGGESTION");
        var second = await _links.CreateAsync(Loop, new CreateLinkRequest("PV", "FT2-" + _p, null, DateTime.UtcNow.AddDays(-1), null, null), "tester", default);
        second.Ended!.LinkId.Should().Be(first.Link.LinkId);
        second.Ended.ValidTo.Should().BeCloseTo(DateTime.UtcNow.AddDays(-1), TimeSpan.FromSeconds(5));
        (await _links.ForLoopAsync(Loop, false, default))!.Should().ContainSingle().Which.TagKey.Should().Be("FT2-" + _p);
        (await _links.ForLoopAsync(Loop, true, default))!.Should().HaveCount(2);
        await FluentActions.Invoking(() => _links.CreateAsync(Loop,
                new CreateLinkRequest("PV", "FT-" + _p, null, DateTime.UtcNow.AddDays(-5), null, null), "tester", default))
            .Should().ThrowAsync<InstrumentConflictException>();
        var coverage = await _links.CoverageAsync(default);
        coverage.LoopsWithoutDevice.Single(g => g.LoopId == Loop).Missing.Should().Equal("VALVE");
    }

    [Fact]
    public async Task A_prm_record_through_the_mirror_moves_the_state_once()
    {
        await _catalogue.ApplyAsync(Csv(), "probe.csv", "tester", default);
        var writer = new InstrumentHealthMirrorWriter(_db);
        string Record(string ev, bool commLoss, string? state, string ts) => $$$"""
            {"gateway":{"received_at":"{{{ts}}}","flags":[],"prm":{"relay":"r1","tag_name":"FT-{{{_p}}}","tag_key":"FT-{{{_p}}}","event_id":"{{{ev}}}",
              "fault_code":"{{{(commLoss ? "30" : "50")}}}","fault_description":"x","comm_loss":{{{(commLoss ? "true" : "false")}}},
              "state":{{{(state is null ? "null" : $"\"{state}\"")}}},"ts_start_utc":"{{{ts}}}"}},
             "observation":{"schema_version":"1.0","message_kind":"STATE_SNAPSHOT","observation_id":"{{{ev}}}","tenant_id":"default",
              "site_id":"default","producer_id":"cpa-prm-adapter","producer_epoch":1,"sequence":1,"source_id":"prm",
              "device_id":"FT-{{{_p}}}","observed_at":"{{{ts}}}","verified_at":"{{{ts}}}","published_at":"{{{ts}}}","state_revision":0,
              "state_complete":{{{(commLoss ? "false" : "true")}}},"verification_kind":"UPSTREAM_DATABASE_POLL",
              "state":{"active_flags":[],"native_status":"","collection_state":"VERIFIED","measurement_impact":"VALID","diagnostics":[]}}
            }
            """;
        var f = Guid.NewGuid().ToString("N");
        (await writer.ApplyObservationAsync(Record(f, false, "F", "2026-12-18T07:00:00.000Z"), default)).Should().BeTrue();
        await writer.ApplyObservationAsync(Record(f, false, "F", "2026-12-18T07:00:00.000Z"), default);   // redelivery
        await writer.ApplyObservationAsync(Record(Guid.NewGuid().ToString("N"), true, null, "2026-12-18T08:00:00.000Z"), default);
        var h = (await _catalogue.GetAsync("FT-" + _p, default))!.Item.Health!;
        h.State.Should().Be("F");
        h.StateSource.Should().Be("PRM");
        h.NoComm.Should().BeTrue();
        await using var conn = await _db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<int>("SELECT message_count FROM cpm.instrument_state WHERE tag_key = @k", new { k = "FT-" + _p }))
            .Should().Be(2, "the redelivered row is a duplicate in the ledger and does not move the state");
        (await _catalogue.PrmHistoryAsync("FT-" + _p, 10, default)).Should().HaveCount(2);
    }
}
