// CHG-235 (data-gap backfill, Task 4.1b): RECALCULATE_ALL - the default mode since the owner's decision of 28 Nov - rebuilds the
// episodes of the recalculated range [first mark - 24 h, last mark] from the official rows, in window-end order, through the
// live EventFrameLifecycle, as live would have built them. Episodes without user actions may be closed, re-opened, merged or
// deleted; episodes with user actions are never deleted and keep their id and actions (the id stays with the part holding the
// newest action), and one the recalculated results no longer support is kept, closed and marked. Pure (EpisodeRig).
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;
using static Traverse.CplmApi.Tests.Backfill.EpisodeRig;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillEpisodeRecalculateAllTests
{
    private const string All = "RECALCULATE_ALL";
    private const string Stiction = "CONFIRMED_STICTION";
    private const string Oscillation = "CONFIRMED_OSCILLATION";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly BackfillEpisodeOutcome Nothing = new(0, 0, 0, 0, 0);

    /// <summary>Stiction M0..M9, recovered at M10 (M10..M13 clear), stiction again M14..M19: two episodes. The recalculation
    /// says stiction at M10..M13.</summary>
    private static async Task<EpisodeRig> RecoveredBetweenTwoEpisodes()
    {
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 9, Stiction);
        await rig.LiveAsync(10, 13, "NO_CALL");
        await rig.LiveAsync(14, 19, Stiction);
        rig.Episodes.Select(e => (e.State.OpenedAt, e.State.ClosedAt)).Should().Equal((M(0), (DateTime?)M(10)), (M(14), (DateTime?)null));
        rig.Recalc(10, 13, Stiction);
        return rig;
    }

    /// <summary>Stiction M0..M3, recovered at M4; oscillation M8..M10, still open. The recalculation says the loop was clear at
    /// M8..M10: nothing supports the oscillation episode any more.</summary>
    private static async Task<EpisodeRig> OscillationNotSupported()
    {
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 3, Stiction);
        await rig.LiveAsync(4, 4, "NO_CALL");
        await rig.LiveAsync(8, 10, Oscillation);
        rig.Episodes.Select(e => e.State.Family).Should().Equal("STICTION", "OSCILLATION");
        rig.Recalc(8, 10, "NO_CALL");
        return rig;
    }

    /// <summary>Stiction M0..M29, one open episode; the recalculation says it recovered at M4 and came back at M8.</summary>
    private static async Task<EpisodeRig> OneEpisodeTheRecalculationSplits()
    {
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 29, Stiction);
        rig.Episodes.Should().ContainSingle();
        rig.Recalc(4, 7, "NO_CALL");
        rig.Recalc(8, 27, Stiction);
        return rig;
    }

    /// <summary>The newest episode carries a user action, taken just after its last window.</summary>
    private static void ActOnTheNewest(EpisodeRig rig) =>
        rig.Store.SetActions(rig.Episodes[^1].Id, rig.Episodes[^1].State.SupportUntil!.Value.AddMinutes(5));

    [Fact]
    public async Task Recalculate_all_rebuilds_episodes_without_user_actions()
    {
        // the first episode is re-opened across M10..M13 and runs on to the live point; the second, now its continuation, is
        // merged into it (deleted: no user actions)
        var rig = await RecoveredBetweenTwoEpisodes();
        var (first, second) = (rig.Episodes[0].Id, rig.Episodes[1].Id);

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(10, 13, All), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 0, Extended: 1, Closed: 0, Left: 0, Deferred: 0, Deleted: 1));
        var after = rig.Episodes.Should().ContainSingle().Subject;
        after.Id.Should().Be(first, "without user actions the older episode keeps its id");
        (after.State.OpenedAt, after.State.ClosedAt).Should().Be((M(0), (DateTime?)null));
        after.State.Should().Be(rig.Truth().Single(), "as live would have built it from the recalculated results");
        rig.Log.Has(LogLevel.Information, $"episode {second}").Should().BeTrue("the removal is logged");
    }

    [Fact]
    public async Task Recalculate_all_moves_a_close_and_an_opening()
    {
        // recalculated M4..M13: recovered at M4, stiction from M8. The first episode now closes at M4 and the second opens at
        // M8 instead of M14; both keep their ids, nothing is deleted (fill-gaps would refuse this as a merge)
        var rig = new EpisodeRig();
        await rig.LiveAsync(0, 9, Stiction);
        await rig.LiveAsync(10, 13, "NO_CALL");
        await rig.LiveAsync(14, 19, Stiction);
        var ids = rig.Episodes.Select(e => e.Id).ToList();
        rig.Recalc(4, 7, "NO_CALL");
        rig.Recalc(8, 13, Stiction);

        (await rig.Rebuilder().RebuildAsync(rig.Work(4, 13, All), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 1, 1, 0, 0));

        rig.Episodes.Select(e => e.Id).Should().Equal(ids);
        rig.Episodes.Select(e => (e.State.OpenedAt, e.State.ClosedAt)).Should().Equal((M(0), (DateTime?)M(4)), (M(8), (DateTime?)null));
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
    }

    [Fact]
    public async Task Recalculate_all_deletes_unsupported_episode_without_actions()
    {
        var rig = await OscillationNotSupported();
        var (stiction, oscillation) = (rig.Episodes[0], rig.Episodes[1]);
        rig.Store.WorkFor = _ => rig.Work(8, 10, All);
        await rig.Store.MarkPendingAsync(BackfillGuid, Ct);

        (await rig.Rebuilder().RebuildPendingAsync(Ct)).Should().Be(1);

        rig.Store.Rebuilt[BackfillGuid].Should().Be(("DONE", new BackfillEpisodeOutcome(0, 0, 0, 0, 0, Deleted: 1)), "the count goes on the run");
        rig.Episodes.Should().Equal(new[] { stiction }, "the episode before the range is untouched");
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
        rig.Log.Has(LogLevel.Information, $"episode {oscillation.Id}").Should().BeTrue("the removal is logged");
    }

    [Fact]
    public async Task Recalculate_all_keeps_and_marks_unsupported_episode_with_actions()
    {
        var rig = await OscillationNotSupported();
        ActOnTheNewest(rig);
        var oscillation = rig.Episodes[1];
        rig.Store.WorkFor = _ => rig.Work(8, 10, All);
        await rig.Store.MarkPendingAsync(BackfillGuid, Ct);

        (await rig.Rebuilder().RebuildPendingAsync(Ct)).Should().Be(1);

        rig.Store.Rebuilt[BackfillGuid].Should().Be(("DONE", new BackfillEpisodeOutcome(0, 0, 0, 0, 0, KeptUserActions: 1)), "the count goes on the run");
        var kept = rig.Store.Episode(oscillation.Id);
        kept.Should().Be(oscillation with
        {
            State = oscillation.State with { ClosedAt = M(10), ConditionState = "CLOSED", CloseReason = BackfillEpisodePlanner.NotSupportedReason },
        }, "kept with its id and actions, closed at the end of its support and marked");
        rig.Log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Text.Contains($"episode {oscillation.Id}")
                                                  && l.Text.Contains(BackfillEpisodePlanner.KeptNote));

        await rig.LiveAsync(11, 11, Oscillation);
        rig.Store.Episode(oscillation.Id).Should().Be(kept, "the kept episode no longer takes live results");
        rig.Episodes.Should().HaveCount(3);
    }

    [Fact]
    public async Task Recalculate_all_closed_kept_episode_keeps_its_close_reason()
    {
        // controller ruling (28 Nov): only an episode still open is closed and marked; one the live verdicts had already closed
        // keeps its own close reason - its "not supported" mark goes to the log line and the count only
        var rig = await OscillationNotSupported();
        await rig.LiveAsync(11, 11, "NO_CALL");   // the oscillation episode recovered at M11
        ActOnTheNewest(rig);
        var closed = rig.Episodes[1];
        (closed.State.ClosedAt, closed.State.CloseReason).Should().Be(((DateTime?)M(11), "RECOVERED"));
        rig.Store.WorkFor = _ => rig.Work(8, 10, All);
        await rig.Store.MarkPendingAsync(BackfillGuid, Ct);

        (await rig.Rebuilder().RebuildPendingAsync(Ct)).Should().Be(1);

        rig.Store.Rebuilt[BackfillGuid].Should().Be(("DONE", new BackfillEpisodeOutcome(0, 0, 0, 0, 0, KeptUserActions: 1)), "counted on the run");
        rig.Store.Episode(closed.Id).Should().Be(closed, "nothing about it changes");
        rig.Store.Writes.Should().Be(0);
        rig.Log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Text.Contains($"episode {closed.Id}")
                                                  && l.Text.Contains(BackfillEpisodePlanner.KeptNote) && l.Text.Contains("RECOVERED"));
    }

    [Fact]
    public async Task Recalculate_all_split_keeps_id_with_user_actions()
    {
        var rig = await OneEpisodeTheRecalculationSplits();
        var id = rig.Episodes.Single().Id;
        ActOnTheNewest(rig);   // acknowledged after the range, while it still showed

        var outcome = await rig.Rebuilder().RebuildAsync(rig.Work(4, 27, All), Ct);

        outcome.Should().Be(new BackfillEpisodeOutcome(Created: 1, Extended: 1, Closed: 0, Left: 0, Deferred: 0));
        var kept = rig.Store.Episode(id);
        (kept.State.OpenedAt, kept.State.ClosedAt, kept.HasActions).Should().Be((M(8), (DateTime?)null, true));
        var cut = rig.Episodes.Single(e => e.Id != id);
        (cut.State.OpenedAt, cut.State.ClosedAt, cut.HasActions).Should().Be((M(0), (DateTime?)M(4), false));
        rig.Episodes.Select(e => e.State).Should().Equal(rig.Truth());
        rig.Log.Has(LogLevel.Information, $"episode {id} carries user actions").Should().BeTrue("the split is logged");
    }

    [Fact]
    public async Task Recalculate_all_merge_gives_the_id_with_the_newest_action()
    {
        // both episodes carry user actions and the recalculation merges them: the newer action holder takes the merged
        // episode; the other is never deleted - kept, and as it was already closed, left exactly as it was (ruling 28 Nov)
        var rig = await RecoveredBetweenTwoEpisodes();
        rig.Store.SetActions(rig.Episodes[0].Id, M(5));
        rig.Store.SetActions(rig.Episodes[1].Id, M(19).AddMinutes(5));
        var (first, second) = (rig.Episodes[0], rig.Episodes[1]);

        (await rig.Rebuilder().RebuildAsync(rig.Work(10, 13, All), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 1, 0, 0, 0, KeptUserActions: 1));

        rig.Store.Episode(second.Id).State.Should().Be(rig.Truth().Single(), "the newest action holder carries the merged episode");
        first.State.CloseReason.Should().Be("RECOVERED");
        rig.Store.Episode(first.Id).Should().Be(first, "already closed: kept exactly as it was, its own close reason included");
        rig.Log.Lines.Should().Contain(l => l.Level == LogLevel.Information && l.Text.Contains($"episode {first.Id} (")
                                            && l.Text.Contains($"was merged into episode {second.Id}"), "the log says where its windows went");

        // only the later episode has an (undated) action: it still takes the merged episode before the older one without
        // actions, which is deleted
        rig = await RecoveredBetweenTwoEpisodes();
        (first, second) = (rig.Episodes[0], rig.Episodes[1]);
        rig.Store.SetActions(second.Id, null);

        (await rig.Rebuilder().RebuildAsync(rig.Work(10, 13, All), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 1, 0, 0, 0, Deleted: 1));

        rig.Episodes.Should().ContainSingle().Which.Id.Should().Be(second.Id);
        rig.Episodes.Single().State.Should().Be(rig.Truth().Single());

        // review fix 1, minor 2: the older (closed) episode holds the newest action and the later one is still open. The older
        // takes the merged episode and re-opens; the open loser is kept, closed at its support end and marked - and that close
        // is written before the re-open (BackfillEpisodePlan.Writes; the fake checks uq_cplm_event_frames_open after each write)
        rig = await RecoveredBetweenTwoEpisodes();
        rig.Store.SetActions(rig.Episodes[0].Id, M(19).AddMinutes(10));
        rig.Store.SetActions(rig.Episodes[1].Id, M(15));
        (first, second) = (rig.Episodes[0], rig.Episodes[1]);
        second.State.ClosedAt.Should().BeNull();

        (await rig.Rebuilder().RebuildAsync(rig.Work(10, 13, All), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 1, 0, 0, 0, KeptUserActions: 1));

        rig.Store.Writes.Should().Be(1, "the close and the re-open land in one transaction");
        rig.Store.Episode(first.Id).State.Should().Be(rig.Truth().Single(), "the newest action holder carries the merged episode");
        rig.Store.Episode(second.Id).Should().Be(second with
        {
            State = second.State with { ClosedAt = M(19), ConditionState = "CLOSED", CloseReason = BackfillEpisodePlanner.NotSupportedReason },
        });
    }

    [Fact]
    public async Task Recalculate_all_rebuild_is_idempotent()
    {
        // the open kept episode is closed and marked by the first rebuild; from then on it is a closed kept episode, which no
        // field records as kept (ruling 28 Nov: no mark on a closed one), so a later rebuild finds and counts it again - and
        // writes nothing
        var keptAgain = new BackfillEpisodeOutcome(0, 0, 0, 0, 0, KeptUserActions: 1);
        foreach (var (build, first, last, acted, next, then, again) in new (Func<Task<EpisodeRig>>, int, int, bool, int, string, BackfillEpisodeOutcome)[]
                 {
                     (RecoveredBetweenTwoEpisodes, 10, 13, false, 20, Stiction, Nothing),          // re-open, merge, delete
                     (OscillationNotSupported, 8, 10, true, 11, Oscillation, keptAgain),           // kept, closed and marked
                     (OneEpisodeTheRecalculationSplits, 4, 27, true, 30, Stiction, Nothing),       // split, the id with the actions
                 })
        {
            var rig = await build();
            if (acted) ActOnTheNewest(rig);
            await rig.Rebuilder().RebuildAsync(rig.Work(first, last, All), Ct);
            var once = rig.Episodes;
            rig.Store.Writes.Should().Be(1);

            (await rig.Rebuilder().RebuildAsync(rig.Work(first, last, All), Ct)).Should().Be(again, "a second rebuild of the same run changes nothing");
            rig.Store.Writes.Should().Be(1);
            rig.Episodes.Should().Equal(once);

            await rig.LiveAsync(next, next + 1, then);
            var later = rig.Episodes;
            (await rig.Rebuilder().RebuildAsync(rig.Work(first, last, All), Ct)).Should().Be(again, "live results applied since then replay the same");
            rig.Store.Writes.Should().Be(1);
            rig.Episodes.Should().Equal(later);
        }
    }

    [Fact]
    public async Task Fill_gaps_unchanged()
    {
        // what RECALCULATE_ALL merges, deletes or keeps and marks, FILL_GAPS still refuses: extend or split only, never delete
        foreach (var (build, first, last, acted, why) in new (Func<Task<EpisodeRig>>, int, int, bool, string)[]
                 {
                     (RecoveredBetweenTwoEpisodes, 10, 13, false, "would merge episodes"),
                     (OscillationNotSupported, 8, 10, false, "is never deleted"),
                     (OscillationNotSupported, 8, 10, true, "is never deleted"),
                 })
        {
            var rig = await build();
            if (acted) ActOnTheNewest(rig);
            var before = rig.Episodes;

            (await rig.Rebuilder().RebuildAsync(rig.Work(first, last), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 0, 0, Left: 1, Deferred: 0));

            rig.Episodes.Should().Equal(before);
            rig.Store.Writes.Should().Be(0);
            rig.Log.Has(LogLevel.Warning, why).Should().BeTrue();
        }
    }

    [Fact]
    public async Task Episode_acted_on_during_the_rebuild_is_kept_not_deleted()
    {
        // the delete was planned while the episode had no user actions; an operator shelves it before the write: the store locks
        // and re-checks it (BackfillEpisodeSql.LockForDelete / ActedOn), nothing is written, and the next pass keeps and marks it
        var rig = await OscillationNotSupported();
        var id = rig.Episodes[1].Id;
        rig.Store.HoldWrites = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuilder = rig.Rebuilder();
        var attempt = rebuilder.RebuildAsync(rig.Work(8, 10, All), Ct);
        await rig.Store.WriteReached.Task.WaitAsync(TimeSpan.FromSeconds(10));   // a rebuild that never writes fails here, not hangs
        ActOnTheNewest(rig);
        rig.Store.HoldWrites.SetResult();

        (await attempt).Deferred.Should().Be(1, "the refused write is retried on the next pass");
        rig.Store.Writes.Should().Be(0);
        rig.Store.HoldWrites = null;

        (await rebuilder.RebuildAsync(rig.Work(8, 10, All), Ct)).Should().Be(new BackfillEpisodeOutcome(0, 0, 0, 0, 0, KeptUserActions: 1));
        rig.Store.Episode(id).State.CloseReason.Should().Be(BackfillEpisodePlanner.NotSupportedReason);
    }
}
