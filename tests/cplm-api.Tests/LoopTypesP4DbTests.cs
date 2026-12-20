// Loop types Phase 4 (CHG-341 / CHG-343) on a throwaway PLAIN database built from the fresh-install script: the fresh install
// carries the KPI daily cascade columns and the event-frame pair columns; a stored day writes the cascade columns for a
// cascade member and NULL for a standalone loop (whose stored inputs keep their keys), and reads the Cascade open count back.
// Needs the lab Postgres (TestDb); never touches the lab's traverse_cplm.
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class LoopTypesP4CplmDb : PlainCplmDb
{
    public LoopTypesP4CplmDb() : base("cplm_loop_types_p4_test") { }
}

[Trait("Category", "Integration")]
public sealed class LoopTypesP4DbTests : IClassFixture<LoopTypesP4CplmDb>
{
    private readonly LoopTypesP4CplmDb _fx;
    private NpgsqlDataSource Db => _fx.Db;
    private static readonly PlantClock Clock = PlantClock.Utc;
    private const string Site = "p4";

    public LoopTypesP4DbTests(LoopTypesP4CplmDb fx) => _fx = fx;

    [Fact]
    public async Task The_fresh_install_has_the_phase_4_columns_and_index()
    {
        await using var conn = await Db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<int>(Traverse.CplmApi.Data.FleetKpiDailySql.CascadeColumns)).Should().Be(4);
        (await conn.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM information_schema.columns WHERE table_schema = 'analytics' AND table_name = 'cplm_event_frames'
              AND column_name IN ('structure_id', 'pair_cause', 'cause_loop_id', 'affected_loop_ids', 'partner_loop_id')
            """)).Should().Be(5);
        (await conn.ExecuteScalarAsync<string?>("SELECT to_regclass('analytics.idx_cplm_event_frames_affected')::text")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_stored_day_counts_the_cascade_once_and_leaves_standalone_rows_as_they_were()
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var end = Clock.DayEnd(day);
        await using (var conn = await Db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("TRUNCATE analytics.cplm_kpi_daily, analytics.cplm_kpi_daily_run; DELETE FROM analytics.cplm_gate_results; DELETE FROM cpm.loop_registry;");
            // R02 (CHG-420): "cascade open" is a duty verdict, so the cascade probes declare a required duty of ALWAYS
            var probes = new (string Loop, string Payload)[]
            {
                ("P4_FIC", """{"auto_pct":1.0,"normal_mode":"CAS","normal_mode_pct":0.97,"normal_mode_detail":{"required_duty":"ALWAYS"},"cascade":{"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"SLAVE","partner_loop_id":"P4_TIC","state_shares":{"CLOSED":0.5,"UNKNOWN":0.0}}}"""),
                ("P4_TIC", """{"auto_pct":1.0,"normal_mode_detail":{"required_duty":"ALWAYS"},"cascade":{"structure_id":"6f1c2a5e-0000-4000-8000-000000000001","role":"MASTER","partner_loop_id":"P4_FIC","state_shares":{"CLOSED":0.5,"UNKNOWN":0.0}}}"""),
                ("P4_ALONE", """{"auto_pct":1.0,"saturation_pct":0.0}"""),
            };
            foreach (var (loop, payload) in probes)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO cpm.loop_registry (loop_id, display_name, loop_type, site, area, unit, monitoring)
                    VALUES (@loop, 'phase 4 probe', 'FIC', @site, 'a', 'u', '{"enabled":true}'::jsonb)
                    """, new { loop, site = Site });
                await conn.ExecuteAsync("""
                    INSERT INTO analytics.cplm_gate_results (loop_id, window_kind, window_end, diagnosis, confidence, purpose, payload, created_at)
                    VALUES (@loop, '12h', @at, 'NO_CALL', 0.9, 'LIVE', @payload::jsonb, @at)
                    """, new { loop, at = end.AddMinutes(-5), payload });
            }
        }

        (await FleetKpiDaily.StoreDayAsync(Db, Clock, new KpiThresholds(), day, DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(3);

        await using (var conn = await Db.OpenConnectionAsync())
        {
            var rows = (await conn.QueryAsync<(string LoopId, bool? Measured, bool? Open, Guid? Sid, string? Role, string Inputs)>("""
                SELECT loop_id, cascade_measured, cascade_open, cascade_structure_id, cascade_role, inputs::text
                FROM analytics.cplm_kpi_daily WHERE day = @day::date AND window_kind = '12h' ORDER BY loop_id
                """, new { day = day.ToString("yyyy-MM-dd") })).ToList();
            rows.Select(r => r.LoopId).Should().Equal("P4_ALONE", "P4_FIC", "P4_TIC");
            var alone = rows[0];
            (alone.Measured, alone.Open, alone.Sid, alone.Role).Should().Be((null, null, null, null));
            alone.Inputs.Should().NotContain("cascade").And.NotContain("normalMode");
            (rows[1].Measured, rows[1].Open, rows[1].Role).Should().Be((true, true, "SLAVE"));
            rows[1].Inputs.Should().Contain("\"normalMode\": \"CAS\"");
        }

        var stored = await FleetKpiDaily.ReadDayAtAsync(Db, "12h", end, Site, null, null, CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.Loops.Count(l => FleetKpiClassifier.Matches(l, FleetKpiCascade.OpenKey)).Should().Be(1, "once per cascade, on the slave");
        // R02 (CHG-420): with a declared duty the normal-mode verdict uses the engine's required-time share; none is measured here
        stored.Loops.Single(l => l.Row.LoopId == "P4_FIC").InNormalMode.Should().BeFalse("no required-time share measured, so no normal-mode verdict");
        var flags = await FleetKpiDaily.ReadFlagsAsync(Db, "12h", day, day, Site, null, null, CancellationToken.None);
        flags[day].Count(l => FleetKpiClassifier.Matches(l, FleetKpiCascade.OpenKey)).Should().Be(1, "the trend counts the stored flags");
    }
}
