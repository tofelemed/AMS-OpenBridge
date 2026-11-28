// CHG-235 (data-gap backfill, Task 4.2 Part B): the response store against the real tables (analytics.response_event,
// response_metric, system_model). A BACKFILL event is stored once as purpose LIVE with its run id; a live event censored
// by the gap (CENSORED / SOURCE_GAP) that overlaps it is replaced and recorded on the new event's result; an accepted or
// reviewed event is never touched; a BACKFILL event without analysis_run_id writes nothing.
// Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes.
// Rows are tagged with their own loop id and removed.
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillResponseDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_RESPONSE_DB_LOOP";
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 1_800_000;
    private readonly Guid _run = Guid.NewGuid();
    private readonly List<Guid> _methodRuns = new();
    private NpgsqlDataSource _db = null!;
    private ResponseResultStore _store = null!;

    public Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _store = new ResponseResultStore(_db);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("DELETE FROM analytics.system_model WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.response_metric WHERE method_run_id = ANY(@runs)", new { runs = _methodRuns.ToArray() });
            await conn.ExecuteAsync("DELETE FROM analytics.response_event WHERE loop_id = @Loop", new { Loop });
        }
        await _db.DisposeAsync();
    }

    private Guid MethodRun()
    {
        var id = Guid.NewGuid();
        _methodRuns.Add(id);
        return id;
    }

    private Task<bool> Live(Guid eventId, Guid methodRun, long t0, long tEnd, string capture, string censor) =>
        _store.ApplyAsync(BackfillResponseJson.Make(eventId, methodRun, t0, tEnd, capture, censor, "LIVE", "", Loop), CancellationToken.None);

    private Task<bool> Backfill(Guid eventId, Guid methodRun, string? runId = null, string capture = "COMPLETE", string modelState = "NONE") =>
        _store.ApplyAsync(BackfillResponseJson.Make(eventId, methodRun, T0, TEnd, capture, capture == "COMPLETE" ? "" : "SOURCE_GAP",
            "BACKFILL", runId ?? _run.ToString(), Loop, modelState), CancellationToken.None);

    private async Task<List<dynamic>> Rows()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return (await conn.QueryAsync("""
            SELECT event_id, method_run_id, capture_state, censor_reason, purpose, analysis_run_id, t_end_ms, result::text AS result
            FROM analytics.response_event WHERE loop_id = @Loop ORDER BY t0_ms
            """, new { Loop })).ToList();
    }

    private async Task<long> MetricCount(Guid methodRun)
    {
        await using var conn = await _db.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.response_metric WHERE method_run_id = @methodRun", new { methodRun });
    }

    [Fact]
    public async Task backfill_event_inserted_once()
    {
        var eventId = Guid.NewGuid();
        var methodRun = MethodRun();
        (await Backfill(eventId, methodRun)).Should().BeTrue();
        (await Backfill(eventId, methodRun)).Should().BeTrue();   // redelivered

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].event_id).Should().Be(eventId);
        ((string)rows[0].purpose).Should().Be("LIVE", "the System Response page lists LIVE events; the run id marks it recalculated");
        ((Guid?)rows[0].analysis_run_id).Should().Be(_run);
        JsonNode.Parse((string)rows[0].result)!["recalculated_at"].Should().NotBeNull();
        (await MetricCount(methodRun)).Should().Be(1);
    }

    [Fact]
    public async Task censored_live_event_replaced_and_recorded()
    {
        // the live job censored the open event at the gap (another id: a step found one sample apart)
        var liveId = Guid.NewGuid();
        var liveRun = MethodRun();
        (await Live(liveId, liveRun, T0 - 60_000, T0 + 30_000, "CENSORED", "SOURCE_GAP")).Should().BeTrue();
        (await MetricCount(liveRun)).Should().Be(1);

        var newId = Guid.NewGuid();
        var newRun = MethodRun();
        (await Backfill(newId, newRun)).Should().BeTrue();

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].event_id).Should().Be(newId);
        ((string)rows[0].capture_state).Should().Be("COMPLETE");
        var record = JsonNode.Parse((string)rows[0].result)!["replaced_events"]!.AsArray().Should().ContainSingle().Subject!;
        record["event_id"]!.GetValue<string>().Should().Be(liveId.ToString());
        record["censor_reason"]!.GetValue<string>().Should().Be("SOURCE_GAP");
        (await MetricCount(liveRun)).Should().Be(0, "the replaced event's quantities go with it");
        (await MetricCount(newRun)).Should().Be(1);
    }

    [Fact]
    public async Task censored_event_replaced_once()
    {
        // the same step under the same bundle: the same event id, replaced in place, then the redelivery is skipped
        var eventId = Guid.NewGuid();
        var liveRun = MethodRun();
        (await Live(eventId, liveRun, T0, T0 + 120_000, "CENSORED", "SOURCE_GAP")).Should().BeTrue();
        var newRun = MethodRun();
        (await Backfill(eventId, newRun)).Should().BeTrue();
        (await Backfill(eventId, newRun)).Should().BeTrue();

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].method_run_id).Should().Be(newRun);
        ((long?)rows[0].t_end_ms).Should().Be(TEnd);
        ((Guid?)rows[0].analysis_run_id).Should().Be(_run);
        JsonNode.Parse((string)rows[0].result)!["replaced_events"]!.AsArray().Should().ContainSingle();
        (await MetricCount(liveRun)).Should().Be(0);
    }

    [Fact]
    public async Task reviewed_event_never_replaced()
    {
        var eventId = Guid.NewGuid();
        var liveRun = MethodRun();
        (await Live(eventId, liveRun, T0, T0 + 120_000, "CENSORED", "SOURCE_GAP")).Should().BeTrue();
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("""
                INSERT INTO analytics.system_model (model_id, loop_id, path_id, family, parameters, model_state, created_from_event,
                                                    method_run_id, revision, reviewed_by, reviewed_at)
                VALUES (@id, @Loop, 'OP_TO_PV', 'FOPDT', '{}'::jsonb, 'REJECTED', @eventId, @liveRun, 2, 'tester', now())
                """, new { id = Guid.NewGuid(), Loop, eventId, liveRun });
        }

        (await Backfill(eventId, MethodRun())).Should().BeTrue();

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].method_run_id).Should().Be(liveRun, "a reviewed event keeps its row");
        ((string)rows[0].capture_state).Should().Be("CENSORED");
        ((Guid?)rows[0].analysis_run_id).Should().BeNull();
    }

    [Fact]
    public async Task Accepted_live_event_of_the_same_step_is_never_touched()
    {
        var liveId = Guid.NewGuid();
        var liveRun = MethodRun();
        (await Live(liveId, liveRun, T0, T0 + 900_000, "COMPLETE", "")).Should().BeTrue();

        (await Backfill(Guid.NewGuid(), MethodRun())).Should().BeTrue();

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].event_id).Should().Be(liveId);
        ((long?)rows[0].t_end_ms).Should().Be(T0 + 900_000);
    }

    [Fact]
    public async Task Late_live_gap_censored_record_never_overwrites_the_recalculated_event()
    {
        // the live job emits the censored event only when the first sample after the gap arrives; a replay of that record
        // after the recalculation stored the event must not bring the censored version back
        var eventId = Guid.NewGuid();
        var newRun = MethodRun();
        (await Backfill(eventId, newRun)).Should().BeTrue();
        var liveRun = MethodRun();
        (await Live(eventId, liveRun, T0, T0 + 120_000, "CENSORED", "SOURCE_GAP")).Should().BeTrue();

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((Guid)rows[0].method_run_id).Should().Be(newRun);
        ((string)rows[0].capture_state).Should().Be("COMPLETE");
        (await MetricCount(liveRun)).Should().Be(0, "nothing of the kept-out record is written");
    }

    [Fact]
    public async Task event_without_run_id_skipped()
    {
        (await Backfill(Guid.NewGuid(), MethodRun(), runId: "")).Should().BeTrue();
        (await Rows()).Should().BeEmpty();
    }
}
