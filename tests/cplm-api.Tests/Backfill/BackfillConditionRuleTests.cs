// CHG-235 (data-gap backfill, Task 4.3 Part B): a condition (G10 limit dwell, G11 freeze) the bounded recalculation's
// detector replay found over a gap (purpose BACKFILL, analysis_run_id set) is stored by cplm-api's condition consumer,
// without a database here. The id is the condition identity (loop, gate, kind, start_ms), as live:
//   only the CLOSED record is stored (the run's OPEN / UPDATE records are skipped);
//   no stored condition                                 -> inserted once (analysis_run_id + recalculated_at in evidence);
//   a live condition closed by SOURCE_GAP overlapping it -> replaced, recorded on the new condition;
//   the live restart after the gap (same kind, starts inside the new span, closed inside it) -> replaced too;
//   a complete or open live condition                    -> never touched (the new condition is skipped);
//   no analysis_run_id                                   -> skipped before any database work.
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillConditionRuleTests
{
    private static readonly Guid Run = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid OtherRun = Guid.Parse("99999999-8888-4777-8666-555555555555");
    private const string Loop = "ZZ_BACKFILL_CONDITION_LOOP";
    private const long Min = 60_000;
    private const long T0 = 1_789_600_000_000;      // the valve reached its high limit
    private const long GapFrom = T0 + 10 * Min;     // live samples stopped (the live detector closed the condition SOURCE_GAP)
    private const long GapTo = T0 + 70 * Min;       // live samples resumed (the live detector opened the condition again)
    private const long TEnd = T0 + 180 * Min;       // the valve left the limit

    private static IncomingCondition Closed(long start = T0, long end = TEnd, string reason = "LEFT_LIMIT", string state = "CLOSED") =>
        new(Loop, "G10", "LIMIT_HIGH", state, start, end, reason, Run);

    private static StoredCondition Stored(long start, long? end, string reason, string state = "CLOSED", Guid? run = null, long? last = null) =>
        new(Loop, start, last ?? end ?? start, end, state, reason, run);

    private static StoredCondition GapClosedLive(long start = T0, long end = GapFrom + 5_000) => Stored(start, end, "SOURCE_GAP");

    private static StoredCondition LiveRestart(long end = TEnd, string reason = "LEFT_LIMIT") => Stored(GapTo, end, reason);

    [Fact]
    public void condition_event_inserted_once()
    {
        BackfillConditionRule.Decide(Closed(), Array.Empty<StoredCondition>()).Action.Should().Be(BackfillConditionAction.Insert);
        // the redelivered record (or the same run's second pass) finds its own row: nothing is written again
        var own = Stored(T0, TEnd, "LEFT_LIMIT", run: Run);
        BackfillConditionRule.Decide(Closed(), new[] { own }).Action.Should().Be(BackfillConditionAction.Skip);
    }

    [Fact]
    public void condition_events_written_once_per_run()
    {
        // the replay emits OPEN (and maybe UPDATE) before CLOSED for one condition: only the CLOSED record is stored, so a
        // condition still open at the end of the run never becomes an open row nobody closes
        BackfillConditionRule.Decide(Closed(state: "OPEN", reason: ""), Array.Empty<StoredCondition>()).Action
            .Should().Be(BackfillConditionAction.Skip);
        BackfillConditionRule.Decide(Closed(state: "UPDATE", reason: ""), Array.Empty<StoredCondition>()).Action
            .Should().Be(BackfillConditionAction.Skip);
        BackfillConditionRule.Decide(Closed(), Array.Empty<StoredCondition>()).Action.Should().Be(BackfillConditionAction.Insert);
        BackfillConditionRule.Decide(Closed(), new[] { Stored(T0, TEnd, "LEFT_LIMIT", run: Run) }).Action
            .Should().Be(BackfillConditionAction.Skip);
    }

    [Fact]
    public void source_gap_closed_condition_replaced()
    {
        // the same start names the same condition: the live row the gap closed is replaced in place
        var gapClosed = GapClosedLive();
        var d = BackfillConditionRule.Decide(Closed(), new[] { gapClosed });
        d.Action.Should().Be(BackfillConditionAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(gapClosed);

        // a gap-closed condition under another id (a freeze found one sample apart) overlapping the new span: replaced as well
        var other = GapClosedLive(start: T0 - 5_000);
        d = BackfillConditionRule.Decide(Closed(), new[] { other });
        d.Action.Should().Be(BackfillConditionAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(other);

        // the record: the replaced conditions, the run and the time it was stored go into the new condition's evidence
        var stamped = JsonNode.Parse(BackfillConditionRule.StampEvidence("""{"limit_source":"DECLARED_RANGE","dwell_warn_s":60.0}""",
            Run, new DateTimeOffset(2026, 11, 28, 9, 30, 0, TimeSpan.Zero), d.Replaced))!;
        stamped["limit_source"]!.GetValue<string>().Should().Be("DECLARED_RANGE", "the detector's evidence is kept as received");
        stamped["analysis_run_id"]!.GetValue<string>().Should().Be(Run.ToString());
        stamped["recalculated_at"]!.GetValue<string>().Should().Be("2026-11-28T09:30:00.000Z");
        var replaced = stamped["replaced_conditions"]!.AsArray().Should().ContainSingle().Subject!;
        replaced["start_ms"]!.GetValue<long>().Should().Be(other.StartMs);
        replaced["end_ms"]!.GetValue<long>().Should().Be(other.EndMs!.Value);
        replaced["close_reason"]!.GetValue<string>().Should().Be("SOURCE_GAP");
        replaced["analysis_run_id"].Should().BeNull("a live row has no run");
    }

    [Fact]
    public void Live_restart_after_the_gap_is_replaced_with_the_gap_closed_part()
    {
        // live split the condition at the gap: the part before (closed SOURCE_GAP) and the restart after it (another start)
        var gapClosed = GapClosedLive();
        var restart = LiveRestart();
        var d = BackfillConditionRule.Decide(Closed(), new[] { gapClosed, restart });
        d.Action.Should().Be(BackfillConditionAction.Replace);
        d.Replaced.Should().BeEquivalentTo(new[] { gapClosed, restart });

        // the condition began inside the gap: live only has the restart, which the recalculated condition covers
        d = BackfillConditionRule.Decide(Closed(start: T0 + 30 * Min), new[] { restart });
        d.Action.Should().Be(BackfillConditionAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(restart);
    }

    [Theory]
    [InlineData("PV_MOVED")]
    [InlineData("LEFT_LIMIT")]
    public void Complete_live_condition_is_never_touched(string reason)
    {
        // the same start: skipped
        BackfillConditionRule.Decide(Closed(), new[] { Stored(T0, T0 + 20 * Min, reason) }).Action
            .Should().Be(BackfillConditionAction.Skip);
        // an earlier start overlapping: the condition is already recorded from that start, the new one is skipped
        var d = BackfillConditionRule.Decide(Closed(), new[] { Stored(T0 - 20 * Min, T0 + 5 * Min, reason) });
        d.Action.Should().Be(BackfillConditionAction.Skip);
        d.Replaced.Should().BeEmpty();
    }

    [Fact]
    public void Open_live_condition_is_never_touched()
    {
        BackfillConditionRule.Decide(Closed(), new[] { Stored(T0, null, "", state: "UPDATE", last: T0 + 30 * Min) }).Action
            .Should().Be(BackfillConditionAction.Skip);
        // a restart live still has open: live owns it, the recalculated condition is not stored beside it
        BackfillConditionRule.Decide(Closed(), new[] { GapClosedLive(), Stored(GapTo, null, "", state: "OPEN", last: GapTo + Min) }).Action
            .Should().Be(BackfillConditionAction.Skip);
    }

    [Fact]
    public void Restart_that_outlasts_the_recalculated_condition_is_not_replaced()
    {
        var d = BackfillConditionRule.Decide(Closed(), new[] { GapClosedLive(), LiveRestart(end: TEnd + 30 * Min) });
        d.Action.Should().Be(BackfillConditionAction.Skip);
        d.Replaced.Should().BeEmpty();
    }

    [Fact]
    public void Touching_conditions_do_not_overlap()
    {
        // a freeze closed by PV_MOVED at a sample; the next freeze starts at that same sample
        BackfillConditionRule.Decide(Closed(), new[] { Stored(T0 - 30 * Min, T0, "PV_MOVED") }).Action
            .Should().Be(BackfillConditionAction.Insert);
        BackfillConditionRule.Decide(Closed(), new[] { Stored(TEnd, TEnd + 10 * Min, "PV_MOVED") }).Action
            .Should().Be(BackfillConditionAction.Insert);
    }

    [Fact]
    public void Condition_closed_by_a_gap_again_replaces_only_when_it_reaches_further()
    {
        var gapClosed = GapClosedLive();
        // the backfill loaded part of the gap: the condition is known further, still closed by the historian's hole
        var further = Closed(end: GapFrom + 30 * Min, reason: "SOURCE_GAP");
        BackfillConditionRule.Decide(further, new[] { gapClosed }).Action.Should().Be(BackfillConditionAction.Replace);
        // no further than the stored row: nothing gained
        BackfillConditionRule.Decide(Closed(end: gapClosed.EndMs!.Value, reason: "SOURCE_GAP"), new[] { gapClosed }).Action
            .Should().Be(BackfillConditionAction.Skip);
        // a condition that ended at a hole does not stand in for a live restart that began before that hole ended
        BackfillConditionRule.Decide(Closed(end: GapTo + 10 * Min, reason: "SOURCE_GAP"), new[] { gapClosed, LiveRestart(end: GapTo + 5 * Min) })
            .Action.Should().Be(BackfillConditionAction.Skip);
    }

    [Fact]
    public void Gap_closed_condition_of_an_earlier_run_is_replaced_by_a_later_run()
    {
        var earlier = Stored(T0, GapFrom + 30 * Min, "SOURCE_GAP", run: OtherRun);
        var d = BackfillConditionRule.Decide(Closed(), new[] { earlier });
        d.Action.Should().Be(BackfillConditionAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(earlier);
        // a complete condition of an earlier run is kept
        BackfillConditionRule.Decide(Closed(), new[] { Stored(T0, TEnd, "LEFT_LIMIT", run: OtherRun) }).Action
            .Should().Be(BackfillConditionAction.Skip);
    }

    [Fact]
    public void Redelivered_live_restart_is_removed_again_by_the_runs_record()
    {
        // a consumer restart redelivers the live restart's records just before this run's record: the restart comes back,
        // and the run's redelivered record removes it again; the run's own row is kept as it is
        var own = Stored(T0, TEnd, "LEFT_LIMIT", run: Run);
        var restart = LiveRestart();
        var d = BackfillConditionRule.Decide(Closed(), new[] { own, restart });
        d.Action.Should().Be(BackfillConditionAction.Clean);
        d.Replaced.Should().ContainSingle().Which.Should().Be(restart);
    }

    [Fact]
    public void Gap_closed_condition_that_does_not_overlap_is_left_alone()
    {
        var d = BackfillConditionRule.Decide(Closed(), new[] { Stored(T0 - 180 * Min, T0 - 120 * Min, "SOURCE_GAP") });
        d.Action.Should().Be(BackfillConditionAction.Insert);
        d.Replaced.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-run")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void condition_event_without_run_id_skipped(string? raw)
        => BackfillConditionRule.RunIdOf(BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", "BACKFILL", raw))
            .Should().BeNull();

    [Fact]
    public void Run_id_is_read_from_the_record()
        => BackfillConditionRule.RunIdOf(BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", "BACKFILL", Run.ToString()))
            .Should().Be(Run);

    [Theory]
    [InlineData("BACKFILL", true)]
    [InlineData(" backfill ", true)]
    [InlineData("LIVE", false)]
    [InlineData(null, false)]   // the live Condition job's records carry no purpose
    public void Backfill_record_is_recognised_by_its_purpose(string? purpose, bool backfill)
        => BackfillConditionRule.IsBackfillRecord(BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", purpose, Run.ToString()))
            .Should().Be(backfill);

    [Fact]
    public void Incoming_condition_is_read_from_the_wire_record()
    {
        var row = ConditionEventStore.Parse(BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd - 5_000, TEnd, "LEFT_LIMIT", "BACKFILL", Run.ToString()))!;
        BackfillConditionRule.Incoming(row, Run).Should().Be(new IncomingCondition(Loop, "G10", "LIMIT_HIGH", "CLOSED", T0, TEnd, "LEFT_LIMIT", Run));
        // no end (an OPEN / UPDATE record): the span ends at the last sample
        var open = ConditionEventStore.Parse(BackfillConditionJson.Make(Loop, "UPDATE", T0, T0 + 30 * Min, null, "", "BACKFILL", Run.ToString()))!;
        BackfillConditionRule.Incoming(open, Run).EndMs.Should().Be(T0 + 30 * Min);
    }

    [Fact]
    public void Live_upsert_keeps_a_recalculated_condition_from_a_late_gap_closed_record()
    {
        // the guard on the live path's ON CONFLICT: a live record closed by SOURCE_GAP never overwrites a condition a
        // recalculation stored; the terminal-state rule stays as it was
        ConditionEventStore.UpsertSql.Should().Contain(BackfillConditionRule.LiveUpsertGuard)
            .And.Contain("analytics.condition_event.state <> 'CLOSED' OR EXCLUDED.state = 'CLOSED'");
        BackfillConditionRule.LiveUpsertGuard.Should().Contain("analytics.condition_event.evidence->>'analysis_run_id'")
            .And.Contain("EXCLUDED.close_reason = 'SOURCE_GAP'");
    }
}

/// <summary>A condition record as the Condition job writes it (ConditionEvent.toJson), with the BACKFILL keys when given.</summary>
internal static class BackfillConditionJson
{
    public static string Make(string loop, string state, long start, long last, long? end, string reason, string? purpose,
        string? analysisRunId, string gate = "G10", string kind = "LIMIT_HIGH")
    {
        var d = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["eventType"] = "CPLM_CONDITION", ["loop_id"] = loop, ["gate"] = gate, ["kind"] = kind,
            ["state"] = state, ["start_ms"] = start, ["last_ms"] = last, ["end_ms"] = end, ["duration_s"] = ((end ?? last) - start) / 1000.0,
            ["close_reason"] = reason,
            ["evidence"] = new Dictionary<string, object?> { ["limit_source"] = "DECLARED_RANGE", ["limit_high_pp"] = 95.0, ["dwell_warn_s"] = 60.0 },
            ["emitted_at_ms"] = end ?? last, ["sourceCommit"] = "abc", ["jarSha256"] = "def", ["contractVersion"] = "v1",
        };
        if (purpose is not null) d["purpose"] = purpose;
        if (analysisRunId is not null) d["analysis_run_id"] = analysisRunId;
        return JsonSerializer.Serialize(d);
    }
}
