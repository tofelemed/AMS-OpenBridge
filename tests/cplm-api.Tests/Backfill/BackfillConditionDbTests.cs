// CHG-235 (data-gap backfill, Task 4.3 Part B): the condition consumer against the real table (analytics.condition_event).
// A BACKFILL condition is stored once, from its CLOSED record, with analysis_run_id and recalculated_at in its evidence; the
// live condition the gap closed (SOURCE_GAP) and the live restart after the gap are replaced and recorded on it; a complete
// live condition is never touched; a late live SOURCE_GAP record never brings the gap-closed version back; a BACKFILL record
// without analysis_run_id writes nothing.
// Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes.
// Rows are tagged with their own loop id and removed.
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillConditionDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_CONDITION_DB_LOOP";
    private const long Min = 60_000;
    private const long T0 = 1_789_600_000_000;
    private const long GapFrom = T0 + 10 * Min;
    private const long GapTo = T0 + 70 * Min;
    private const long TEnd = T0 + 180 * Min;
    private readonly Guid _run = Guid.NewGuid();
    private readonly CplmOptions _options = new();
    private NpgsqlDataSource _db = null!;
    private BackfillConditionWriter _writer = null!;
    private BackfillTopicGuard _topics = null!;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _writer = new BackfillConditionWriter(NullLogger.Instance);
        _topics = new BackfillTopicGuard("conditions", _options.ConditionTopic, _options.ConditionBackfillTopic, NullLogger.Instance);
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync(ConditionEventStore.EnsureSchemaSql);
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM analytics.condition_event WHERE loop_id = @Loop", new { Loop });
        await _db.DisposeAsync();
    }

    private Task Apply(string topic, string json) =>
        CplmConditionConsumerService.ApplyAsync(_db, _writer, _topics, NullLogger.Instance, topic, json, CancellationToken.None);

    private Task Live(string state, long start, long last, long? end, string reason = "") =>
        Apply(_options.ConditionTopic, BackfillConditionJson.Make(Loop, state, start, last, end, reason, null, null));

    /// <summary>Recalculated records come on their own topic (ruling 28 Nov), never on the live one.</summary>
    private Task Backfill(string state, long start = T0, long last = TEnd, long? end = TEnd, string reason = "LEFT_LIMIT", string? runId = null) =>
        Apply(_options.ConditionBackfillTopic, BackfillConditionJson.Make(Loop, state, start, last, end, reason, "BACKFILL", runId ?? _run.ToString()));

    private async Task<List<dynamic>> Rows()
    {
        await using var conn = await _db.OpenConnectionAsync();
        return (await conn.QueryAsync("""
            SELECT start_ms, last_ms, end_ms, state, close_reason, evidence::text AS evidence
            FROM analytics.condition_event WHERE loop_id = @Loop ORDER BY start_ms
            """, new { Loop })).ToList();
    }

    /// <summary>Live split the condition at the gap: closed SOURCE_GAP at the last sample, opened again when samples resumed.</summary>
    private async Task LiveSplitAtTheGap()
    {
        await Live("OPEN", T0, T0 + Min, null);
        await Live("CLOSED", T0, GapFrom, GapFrom + 5_000, "SOURCE_GAP");
        await Live("OPEN", GapTo, GapTo + Min, null);
        await Live("CLOSED", GapTo, TEnd, TEnd, "LEFT_LIMIT");
    }

    [Fact]
    public async Task condition_event_inserted_once()
    {
        await Backfill("OPEN", last: T0 + Min, end: null, reason: "");
        await Backfill("UPDATE", last: T0 + 30 * Min, end: null, reason: "");
        (await Rows()).Should().BeEmpty("only the CLOSED record of a recalculated condition is stored");

        await Backfill("CLOSED");
        await Backfill("CLOSED");   // redelivered

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((string)rows[0].state).Should().Be("CLOSED");
        ((long?)rows[0].end_ms).Should().Be(TEnd);
        var evidence = JsonNode.Parse((string)rows[0].evidence)!;
        evidence["analysis_run_id"]!.GetValue<string>().Should().Be(_run.ToString());
        evidence["recalculated_at"].Should().NotBeNull();
        evidence["limit_source"]!.GetValue<string>().Should().Be("DECLARED_RANGE");
    }

    [Fact]
    public async Task source_gap_closed_condition_replaced()
    {
        await LiveSplitAtTheGap();
        (await Rows()).Should().HaveCount(2);

        await Backfill("CLOSED");

        var rows = await Rows();
        rows.Should().ContainSingle("the gap-closed part and the restart are one condition");
        ((long)rows[0].start_ms).Should().Be(T0);
        ((long?)rows[0].end_ms).Should().Be(TEnd);
        ((string)rows[0].close_reason).Should().Be("LEFT_LIMIT");
        var replaced = JsonNode.Parse((string)rows[0].evidence)!["replaced_conditions"]!.AsArray();
        replaced.Select(r => r!["start_ms"]!.GetValue<long>()).Should().BeEquivalentTo(new[] { T0, GapTo });
        replaced.Select(r => r!["close_reason"]!.GetValue<string>()).Should().BeEquivalentTo(new[] { "SOURCE_GAP", "LEFT_LIMIT" });
    }

    [Fact]
    public async Task Complete_live_condition_is_never_touched()
    {
        await Live("CLOSED", T0, T0 + 20 * Min, T0 + 20 * Min, "LEFT_LIMIT");

        await Backfill("CLOSED");

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((long?)rows[0].end_ms).Should().Be(T0 + 20 * Min);
        JsonNode.Parse((string)rows[0].evidence)!["analysis_run_id"].Should().BeNull();
    }

    [Fact]
    public async Task Late_live_gap_closed_record_never_overwrites_the_recalculated_condition()
    {
        // a consumer restart or a replay delivers the live SOURCE_GAP close again after the recalculation stored the condition
        await Live("CLOSED", T0, GapFrom, GapFrom + 5_000, "SOURCE_GAP");
        await Backfill("CLOSED");
        await Live("CLOSED", T0, GapFrom, GapFrom + 5_000, "SOURCE_GAP");

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((long?)rows[0].end_ms).Should().Be(TEnd);
        ((string)rows[0].close_reason).Should().Be("LEFT_LIMIT");
    }

    [Fact]
    public async Task Live_records_are_stored_as_before()
    {
        await Live("OPEN", T0, T0 + Min, null);
        await Live("CLOSED", T0, T0 + 5 * Min, T0 + 5 * Min, "PV_MOVED");
        await Live("UPDATE", T0, T0 + 2 * Min, null);   // late: never reopens a closed condition

        var rows = await Rows();
        rows.Should().ContainSingle();
        ((string)rows[0].state).Should().Be("CLOSED");
        ((string)rows[0].close_reason).Should().Be("PV_MOVED");
    }

    [Fact]
    public async Task condition_event_without_run_id_skipped()
    {
        await Backfill("CLOSED", runId: "");
        (await Rows()).Should().BeEmpty();
    }

    // ── fix round 1 (ruling): the backfill topic has no order against the live topic, so the live insert is guarded too ──

    [Fact]
    public async Task Live_restart_redelivered_after_the_runs_record_is_skipped_without_duplicate()
    {
        await LiveSplitAtTheGap();
        await Backfill("CLOSED");          // replaces both live parts
        await LiveSplitAtTheGap();         // a consumer restart redelivers every live record after the run's record
        await Backfill("CLOSED");          // and the run's record again: still one row

        var rows = await Rows();
        rows.Should().ContainSingle("a live condition a recalculation covers is never inserted again");
        ((long)rows[0].start_ms).Should().Be(T0);
        ((long?)rows[0].end_ms).Should().Be(TEnd);
        JsonNode.Parse((string)rows[0].evidence)!["analysis_run_id"]!.GetValue<string>().Should().Be(_run.ToString());
        _writer.LiveSupersededCount.Should().Be(4, "the four redelivered live records were skipped and counted");
    }

    [Fact]
    public async Task Live_condition_outside_any_recalculated_span_is_inserted_as_before()
    {
        await Backfill("CLOSED");
        await Live("CLOSED", TEnd, TEnd + 10 * Min, TEnd + 10 * Min, "LEFT_LIMIT");          // starts where it ended: touching
        await Live("OPEN", TEnd + 60 * Min, TEnd + 61 * Min, null);                         // later
        await Live("CLOSED", T0 - 30 * Min, T0, T0, "PV_MOVED");                            // ends where it started: touching

        (await Rows()).Select(r => (long)r.start_ms).Should().Equal(T0 - 30 * Min, T0, TEnd, TEnd + 60 * Min);
        _writer.LiveSupersededCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_live_row_blocking_a_recalculated_condition_logs_a_warning_and_is_counted()
    {
        // the consumer lags on the live topic: live's restart is still open when the run's record arrives
        await Live("CLOSED", T0, GapFrom, GapFrom + 5_000, "SOURCE_GAP");
        await Live("UPDATE", GapTo, GapTo + 30 * Min, null);
        var log = new ListLog();
        var writer = new BackfillConditionWriter(log);

        await CplmConditionConsumerService.ApplyAsync(_db, writer, _topics, log, _options.ConditionBackfillTopic,
            BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", "BACKFILL", _run.ToString()), CancellationToken.None);

        writer.BlockedByOpenCount.Should().Be(1);
        log.Lines.Should().Contain(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning && l.Text.Contains(Loop));
        (await Rows()).Should().HaveCount(2, "nothing is replaced while live still has the condition open");
    }
}
