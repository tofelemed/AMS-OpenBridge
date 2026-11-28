// CHG-235 (data-gap backfill, Task 4.1): the episodes of a recalculated range are rebuilt once the backfill is DONE - the
// official rows of the loop and window kind, in window-end order, through the live EventFrameLifecycle; in fill-gaps mode an
// episode is only extended or split, never deleted, and the part holding the user actions keeps the id. Pure: in-memory
// episode table and rows (BackfillEpisodeFakes), the real gate shared with a simulated live service (EpisodeRig).
// RECALCULATE_ALL (Task 4.1b): BackfillEpisodeRecalculateAllTests.
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;
using static Traverse.CplmApi.Tests.Backfill.EpisodeRig;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillEpisodeRebuilderTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly BackfillEpisodeOutcome Nothing = new(0, 0, 0, 0, 0);

    private static void CloseAndReopenInTheGap(EpisodeRig rig)
    {
        rig.Recalc(4, 7, "NO_CALL");                 // recovered at M4
        rig.Recalc(8, 27, "CONFIRMED_STICTION");     // back at M8
    }

    [Fact]
    public async Task Fill_gaps_extends_an_episode_open_across_the_gap()
    {
        var rig = await StoredAcrossTheGap();
        var before = rig.Episodes.Single();
        rig.Recalc(4, 27, "CONFIRMED_STICTION", confidence: 0.95);

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 0, Extended: 1, Closed: 0, Left: 0, Deferred: 0));
        var after = rig.Episodes.Should().ContainSingle().Subject;
        after.Id.Should().Be(before.Id);
        (after.State.OpenedAt, after.State.ClosedAt).Should().Be((M(0), (DateTime?)null));
        after.State.QualifiedSupportMs.Should().Be(before.State.QualifiedSupportMs + (long)TimeSpan.FromMinutes(135).TotalMilliseconds,
            "M3..M12 lay in the gap and no later window covered them; now the recalculated windows do");
        (after.State.PeakDiagnosis, after.State.PeakConfidence).Should().Be(("CONFIRMED_STICTION", 0.95));
        after.State.Should().Be(rig.Truth().Single());
    }

    [Fact]
    public async Task Fill_gaps_splits_when_recalculated_verdicts_close_and_reopen()
    {
        var rig = await StoredAcrossTheGap();
        var id = rig.Episodes.Single().Id;
        CloseAndReopenInTheGap(rig);

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 1, Extended: 0, Closed: 1, Left: 0, Deferred: 0));
        var episodes = rig.Episodes;
        episodes.Should().HaveCount(2);
        episodes[0].Id.Should().Be(id, "without user actions the episode keeps its opening");
        (episodes[0].State.OpenedAt, episodes[0].State.ClosedAt, episodes[0].State.CloseReason).Should().Be((M(0), (DateTime?)M(4), "RECOVERED"));
        (episodes[1].State.OpenedAt, episodes[1].State.ClosedAt).Should().Be((M(8), (DateTime?)null));
        episodes.Select(e => e.State).Should().Equal(rig.Truth());
    }

    [Fact]
    public async Task Fill_gaps_never_deletes_an_episode()
    {
        // stiction, then oscillation twice (a candidate), the gap, oscillation a third time: the family changed at M5 and the
        // oscillation episode recovered at M6. Recalculated stiction in the gap resets the candidate, so the oscillation
        // episode would have no counterpart: it is never deleted, and the episodes of this loop and kind stay as they are.
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 0, "CONFIRMED_STICTION");
        await rig.LiveAsync(1, 2, "CONFIRMED_OSCILLATION");
        await rig.LiveAsync(3, 4, "INSUFFICIENT_DATA");
        await rig.LiveAsync(5, 5, "CONFIRMED_OSCILLATION");
        await rig.LiveAsync(6, 6, "NO_CALL");
        var before = rig.Episodes;
        before.Select(e => (e.State.Family, e.State.ClosedAt, e.State.CloseReason)).Should().Equal(
            ("STICTION", (DateTime?)M(5), "FAMILY_CHANGED"), ("OSCILLATION", (DateTime?)M(6), "RECOVERED"));
        rig.Recalc(3, 4, "CONFIRMED_STICTION");

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(3, 4), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 0, Extended: 0, Closed: 0, Left: 1, Deferred: 0));
        rig.Episodes.Should().Equal(before);
        rig.Store.Writes.Should().Be(0);
        rig.Log.Has(LogLevel.Warning, $"episode {before[1].Id}").Should().BeTrue("the loop and kind left as they are is logged");
    }

    [Fact]
    public async Task Episode_with_user_actions_keeps_its_id_and_actions()
    {
        // shelved after the gap, while it showed again: the part still open holds the shelf, so it keeps the id
        var rig = await StoredAcrossTheGap();
        var id = rig.Episodes.Single().Id;
        rig.Store.SetActions(id, M(29).AddMinutes(5));
        CloseAndReopenInTheGap(rig);

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 1, Extended: 1, Closed: 0, Left: 0, Deferred: 0));
        rig.Episodes.Should().HaveCount(2);
        var kept = rig.Store.Episode(id);
        (kept.State.OpenedAt, kept.State.ClosedAt, kept.HasActions).Should().Be((M(8), (DateTime?)null, true));
        var cut = rig.Episodes.Single(e => e.Id != id);
        (cut.State.OpenedAt, cut.State.ClosedAt, cut.HasActions).Should().Be((M(0), (DateTime?)M(4), false));
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
        rig.Log.Has(LogLevel.Information, $"episode {id} carries user actions").Should().BeTrue("the split is logged");
    }

    [Fact]
    public async Task Actions_taken_before_the_split_keep_the_id_on_the_first_part()
    {
        var rig = await StoredAcrossTheGap();
        var id = rig.Episodes.Single().Id;
        rig.Store.SetActions(id, M(2));
        CloseAndReopenInTheGap(rig);

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(new BackfillEpisodeOutcome(1, 0, 1, 0, 0));

        var kept = rig.Store.Episode(id);
        (kept.State.OpenedAt, kept.State.ClosedAt, kept.HasActions).Should().Be((M(0), (DateTime?)M(4), true));
        rig.Episodes.Single(e => e.Id != id).State.OpenedAt.Should().Be(M(8));
    }

    [Fact]
    public async Task Rebuild_is_idempotent()
    {
        var rig = await StoredAcrossTheGap();
        CloseAndReopenInTheGap(rig);
        await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct);
        var once = rig.Episodes;
        var writes = rig.Store.Writes;

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(Nothing, "a second rebuild of the same run changes nothing");
        rig.Store.Writes.Should().Be(writes);
        rig.Episodes.Should().Equal(once);

        await rig.LiveAsync(30, 31, "CONFIRMED_STICTION");
        var later = rig.Episodes;
        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(Nothing, "live results applied since then replay the same");
        rig.Episodes.Should().Equal(later);
    }

    // Task 4.1b (CHG-235, owner decision 28 Nov) replaced Recalculate_all_run_is_refused_for_episode_rebuild: RECALCULATE_ALL
    // is now the default mode, so its episodes are rebuilt too (the rules: BackfillEpisodeRecalculateAllTests) and the backfill
    // is recorded DONE with its counts. No mode is refused any more; the manifest never says REFUSED.
    [Fact]
    public async Task Recalculate_all_backfill_is_rebuilt_and_recorded_done()
    {
        var rig = await StoredAcrossTheGap();
        var id = rig.Episodes.Single().Id;
        rig.Recalc(4, 27, "CONFIRMED_STICTION", confidence: 0.95);
        var rebuilder = rig.Rebuilder();
        rig.Store.WorkFor = _ => rig.Work(4, 27, "RECALCULATE_ALL");
        await rig.Store.MarkPendingAsync(BackfillGuid, Ct);

        (await rebuilder.RebuildPendingAsync(Ct)).Should().Be(1);

        rig.Store.Rebuilt[BackfillGuid].Should().Be(("DONE", new BackfillEpisodeOutcome(Created: 0, Extended: 1, Closed: 0, Left: 0, Deferred: 0)));
        rig.Store.SeriesReads.Should().Be(1);
        rig.Episodes.Should().ContainSingle().Which.Id.Should().Be(id);
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
        rig.Log.Lines.Should().NotContain(l => l.Text.Contains("not supported in this release"));
    }

    [Fact]
    public async Task Live_verdict_during_rebuild_is_not_lost_or_doubled()
    {
        var rig = await StoredAcrossTheGap();
        CloseAndReopenInTheGap(rig);
        // the result consumer stored M30 before the frame service applied it: replaying M30 now would apply it twice
        rig.Store.AddRow(V(30, "CONFIRMED_STICTION"));
        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Deferred.Should().Be(1);
        rig.Store.Writes.Should().Be(0);
        await rig.Live.ApplyAsync(V(30, "CONFIRMED_STICTION"));

        // in step now; M31 arrives while the rebuild writes: it waits at the gate, then lands on the rebuilt episodes
        rig.Store.HoldWrites = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuild = rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct);
        await rig.Store.WriteReached.Task;
        var live = rig.Live.ApplyAsync(V(31, "CONFIRMED_STICTION"));
        (await Task.WhenAny(live, Task.Delay(200))).Should().NotBeSameAs(live, "the live verdict waits for the rebuild");
        rig.Store.HoldWrites.SetResult();
        (await rebuild).Should().Be(new BackfillEpisodeOutcome(1, 0, 1, 0, 0));
        await live;

        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth(), "M30 and M31 are each applied once and none is lost");
        rig.Episodes.Last().State.SupportUntil.Should().Be(M(31));
    }

    [Fact]
    public async Task Rebuild_waits_while_the_stored_results_are_behind_the_live_service()
    {
        var rig = await StoredAcrossTheGap();
        CloseAndReopenInTheGap(rig);
        await rig.Live.ApplyAsync(V(30, "CONFIRMED_STICTION"), rowStored: false);

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Deferred.Should().Be(1, "M30 is not stored yet: it would be lost");
        rig.Store.Writes.Should().Be(0);

        rig.Store.AddRow(V(30, "CONFIRMED_STICTION"));
        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(new BackfillEpisodeOutcome(1, 0, 1, 0, 0));
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
    }

    [Fact]
    public async Task Unknown_live_position_waits_until_the_gate_has_settled()
    {
        var rig = await StoredAcrossTheGap();
        CloseAndReopenInTheGap(rig);
        var restarted = new EpisodeWriteGate(() => rig.Clock);   // a new process: the live position is not known yet

        (await rig.Rebuilder(restarted).RebuildAsync(rig.Work(4, 27), Ct)).Deferred.Should().Be(1);

        rig.Clock += EpisodeWriteGate.SettleAfter;
        (await rig.Rebuilder(restarted).RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(new BackfillEpisodeOutcome(1, 0, 1, 0, 0),
            "no live result since the start: nothing flows for this loop and kind");
    }

    [Fact]
    public async Task Loop_never_in_step_is_left_as_it_is_after_the_maximum_wait()
    {
        // M30 was stored but the frame service never applied it (its apply failed, then the loop went silent): never in step
        var rig = await StoredAcrossTheGap();
        CloseAndReopenInTheGap(rig);
        rig.Store.AddRow(V(30, "CONFIRMED_STICTION"));
        var before = rig.Episodes;
        var start = rig.Clock;
        var rebuilder = rig.Rebuilder();
        rig.Store.WorkFor = _ => rig.Work(4, 27);
        await rig.Store.MarkPendingAsync(BackfillGuid, Ct);

        (await rebuilder.RebuildPendingAsync(Ct)).Should().Be(0);
        rig.Clock = start + TimeSpan.FromMinutes(59);
        (await rebuilder.RebuildPendingAsync(Ct)).Should().Be(0, "Cplm:Backfill:EpisodeRebuildMaxWaitMinutes defaults to 60");
        rig.Log.Lines.Count(l => l.Text.Contains("wait to be in step")).Should().Be(1, "the wait is logged once, not every pass");

        rig.Clock = start + TimeSpan.FromMinutes(60);
        (await rebuilder.RebuildPendingAsync(Ct)).Should().Be(1);

        rig.Store.Rebuilt[BackfillGuid].Should().Be(("DONE", new BackfillEpisodeOutcome(Created: 0, Extended: 0, Closed: 0, Left: 1, Deferred: 0)));
        rig.Episodes.Should().Equal(before);
        rig.Store.Writes.Should().Be(0);
        rig.Log.Lines.Count(l => l.Level == LogLevel.Warning && l.Text.Contains("not in step")).Should().Be(1);
        var reads = rig.Store.VerdictReads;
        (await rebuilder.RebuildPendingAsync(Ct)).Should().Be(0, "nothing is pending any more");
        rig.Store.VerdictReads.Should().Be(reads, "a loop left as it is is not retried");
    }

    [Fact]
    public async Task Episodes_outside_the_range_are_untouched()
    {
        var rig = await StoredAcrossTheGap();
        await rig.LiveAsync(30, 30, "NO_CALL");                 // the episode recovers after the range
        await rig.LiveAsync(31, 32, "CONFIRMED_OSCILLATION");   // and a new one opens, apart from it
        var outside = rig.Episodes.Last();
        rig.Store.Tamper(outside.Id, s => s with { PeakConfidence = 0.42 });   // a replay would rewrite it
        CloseAndReopenInTheGap(rig);

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(new BackfillEpisodeOutcome(1, 0, 1, 0, 0));

        rig.Store.Episode(outside.Id).State.PeakConfidence.Should().Be(0.42);
        rig.Episodes.Should().HaveCount(3);
    }

    [Fact]
    public async Task Episode_opened_before_the_kept_results_is_left_as_it_is()
    {
        var rig = await StoredAcrossTheGap();
        rig.Store.DropRowsBefore(M(2));                         // the opening window is past the gate-result retention
        CloseAndReopenInTheGap(rig);
        var before = rig.Episodes;

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 27), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 0, 0, 1, 0));

        rig.Episodes.Should().Equal(before);
        rig.Log.Has(LogLevel.Warning, "cannot be replayed").Should().BeTrue();
    }

    private static string Loaded() =>
        new BackfillRunEvent(BackfillGuid, "LOADED", new[] { "FIC-101" }, Ms("2026-11-25T10:00Z"), Ms("2026-11-28T10:00Z"), "FILL_GAPS", 4321,
            "ingestion", DateTimeOffset.Parse("2026-11-28T14:05Z")).ToJson();

    [Fact]
    public async Task Done_backfill_rebuilds_its_episodes_once()
    {
        var episodes = new FakeEpisodeStore();
        // one job for the 3 days (CHG-233 3.4b would run two 48 h chunks; DONE after the last: BackfillRecalcChunkTests)
        var rig = BackfillRecalcRig.Create(episodes: new BackfillEpisodeRebuilder(episodes, new EpisodeWriteGate(), NullLogger.Instance, 3),
            settings: BackfillRecalcRig.OneJobPerSegment());
        rig.Store.Loops.Add(Loop("FIC-101"));
        var now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
        await rig.Consumer.HandleAsync(Loaded(), now, Ct);
        var run = rig.Store.Runs.Single();
        episodes.WorkFor = id => new BackfillEpisodeWork(id, "FILL_GAPS", new[] { run.AnalysisRunId }, run.FirstMarkMs, run.LastMarkMs);

        (await rig.Monitor.TickAsync(now.AddSeconds(30), Ct)).Should().Be(0);
        episodes.Pending.Should().BeEmpty("not DONE yet");
        rig.Flink.JobStates["job-0"] = "FINISHED";
        (await rig.Monitor.TickAsync(now.AddSeconds(60), Ct)).Should().Be(1);

        rig.Published.Events.Last().State.Should().Be("DONE");
        episodes.Rebuilt[BackfillGuid].State.Should().Be("DONE");
        await rig.Monitor.TickAsync(now.AddSeconds(90), Ct);
        episodes.SeriesReads.Should().Be(1, "once per run");
    }

    [Fact]
    public async Task Failed_backfill_leaves_its_episodes_alone()
    {
        var episodes = new FakeEpisodeStore();
        var rig = BackfillRecalcRig.Create(episodes: new BackfillEpisodeRebuilder(episodes, new EpisodeWriteGate(), NullLogger.Instance, 3));
        rig.Store.Loops.Add(Loop("FIC-101"));
        var now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
        await rig.Consumer.HandleAsync(Loaded(), now, Ct);
        rig.Flink.JobStates["job-0"] = "FAILED";

        (await rig.Monitor.TickAsync(now.AddSeconds(60), Ct)).Should().Be(1);

        rig.Published.Events.Last().State.Should().Be("FAILED");
        episodes.Pending.Should().BeEmpty();
        episodes.Rebuilt.Should().BeEmpty();
    }
}
