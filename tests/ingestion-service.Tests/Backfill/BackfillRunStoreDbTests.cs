// CHG-228 Task 1.5: the Postgres run register (ingestion.backfill_run + backfill_run_hour, database/scripts/71_).
// Needs a traverse_ingestion database with 71_ingestion_backfill.sql applied, named by INGESTION_TEST_DB. Tagged "Db":
// never run by the build lanes (the lab database is shared). Every row it writes carries created_by = zz-db-test and
// is removed afterwards. It assumes no other run is active in that database.
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillRunStoreDbTests : IAsyncLifetime
{
    private const string Tag = "zz-db-test";
    private NpgsqlDataSource _db = null!;
    private BackfillRunStore _store = null!;

    public Task InitializeAsync()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        var cs = Environment.GetEnvironmentVariable("INGESTION_TEST_DB")
                 ?? throw new InvalidOperationException("INGESTION_TEST_DB is not set (Db tests are run by hand only)");
        _db = NpgsqlDataSource.Create(cs);
        _store = new BackfillRunStore(_db);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM ingestion.backfill_run WHERE created_by = @Tag", new { Tag });
        await _db.DisposeAsync();
    }

    private static NewBackfillRun Run(string trigger = BackfillTriggers.Manual, long from = 1_764_230_400_000) =>
        new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), new[] { "AIC7", "FIC101" }, from, from + 7_200_000,
            trigger, Tag);

    [Fact]
    public async Task Manual_start_conflicts_while_a_run_is_active_and_late_live_is_never_blocked()
    {
        (await _store.TryStartAsync(Run(), default)).Decision.Should().Be(StartDecision.Start);
        var second = await _store.TryStartAsync(Run(from: 1), default);
        second.Decision.Should().Be(StartDecision.Conflict);
        second.BackfillId.Should().BeNull();
        (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 2), default)).Decision.Should().Be(StartDecision.Queue);
        (await _store.TryStartAsync(Run(BackfillTriggers.LateLive, 3), default)).Decision.Should().Be(StartDecision.Start);
    }

    [Fact]
    public async Task A_failed_run_hands_its_cursor_counts_and_hours_to_the_next_start_of_the_same_request()
    {
        var first = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;
        var cursor = new BackfillCursor();
        cursor.MarkDone("FIC101", 1_764_230_400_000);
        await _store.SaveProgressAsync(first, new BackfillProgress(cursor, 10, 720, 3),
            new BackfillRunHour(first, "FIC101", 1_764_230_400_000, 0, 720), default);
        (await _store.TryTransitionAsync(first, BackfillStates.Queued, BackfillStates.Failed, "boom", default)).Should().BeTrue();

        var second = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;

        var row = (await _store.GetAsync(second, default))!;
        BackfillCursor.FromJson(row.Cursor).Done.Should().ContainKey("FIC101");
        (row.ReadCount, row.PublishedCount, row.SkippedCount).Should().Be((10L, 720L, 3L));
        (await _store.ListHoursAsync(second, default)).Should().ContainSingle().Which.Published.Should().Be(720);
    }

    [Fact]
    public async Task A_loaded_run_hands_nothing_over()
    {
        var first = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;
        await _store.TryTransitionAsync(first, BackfillStates.Queued, BackfillStates.Loaded, null, default);

        var second = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;

        (await _store.GetAsync(second, default))!.Cursor.Should().Be("{}");
    }

    [Fact]
    public async Task Transitions_are_compare_and_set_and_cancel_only_hits_active_runs()
    {
        var id = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;

        (await _store.TryTransitionAsync(id, BackfillStates.Loading, BackfillStates.Verifying, null, default)).Should().BeFalse();
        (await _store.TryTransitionAsync(id, BackfillStates.Queued, BackfillStates.Loading, null, default)).Should().BeTrue();
        (await _store.TryCancelAsync(id, default)).Should().BeTrue();
        (await _store.TryCancelAsync(id, default)).Should().BeFalse();
        var row = (await _store.GetAsync(id, default))!;
        row.State.Should().Be(BackfillStates.Cancelled);
        row.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Next_runnable_resumes_loading_before_queued_and_skips_late_live_runs()
    {
        var late = (await _store.TryStartAsync(Run(BackfillTriggers.LateLive), default)).BackfillId!.Value;
        var queued = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 5), default)).BackfillId!.Value;
        var loading = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 6), default)).BackfillId!.Value;
        await _store.TryTransitionAsync(loading, BackfillStates.Queued, BackfillStates.Loading, null, default);

        (await _store.NextRunnableAsync(default))!.BackfillId.Should().Be(loading);
        await _store.TryTransitionAsync(loading, BackfillStates.Loading, BackfillStates.Failed, "x", default);
        (await _store.NextRunnableAsync(default))!.BackfillId.Should().Be(queued);
        late.Should().NotBe(queued);
    }

    [Fact]
    public async Task Done_completes_from_verifying_and_never_reopens_an_ended_run()
    {
        var id = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;
        await _store.TryTransitionAsync(id, BackfillStates.Queued, BackfillStates.Verifying, null, default);

        (await _store.TryCompleteRecalculationAsync(id, 9, 2, null, default)).Should().BeTrue();
        (await _store.TryCompleteRecalculationAsync(id, 1, 1, null, default)).Should().BeFalse();

        var row = (await _store.GetAsync(id, default))!;
        (row.State, row.ResultsUpdated, row.DaysUpdated).Should().Be((BackfillStates.Done, (long?)9, (long?)2));
    }

    [Fact]
    public async Task Preview_and_hours_are_stored()
    {
        var id = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;
        await _store.SavePreviewAsync(id, "{\"loops\":[],\"skipped\":[]}", default);
        var hour = new BackfillRunHour(id, "FIC101", 1, 5, 700);
        await _store.SaveProgressAsync(id, new BackfillProgress(new BackfillCursor(), 0, 700, 0), hour, default);
        await _store.SaveProgressAsync(id, new BackfillProgress(new BackfillCursor(), 0, 710, 0), hour with { Published = 710 }, default);

        var row = (await _store.GetAsync(id, default))!;
        row.HasPreview.Should().BeTrue();
        row.Preview.Should().BeNull("the store never reads the preview back");
        (await _store.GetStateAsync(id, default)).Should().Be(BackfillStates.Queued);
        (await _store.ListHoursAsync(id, default)).Should().ContainSingle().Which.Published.Should().Be(710);
    }

    [Fact]
    public async Task Get_and_list_read_the_previews_skipped_list_only()
    {
        // Review I-2: loopsTotal leaves out the loops the runner's preview skipped.
        var id = (await _store.TryStartAsync(Run(), default)).BackfillId!.Value;
        (await _store.GetAsync(id, default))!.PreviewSkipped.Should().BeNull("no preview yet");
        await _store.SavePreviewAsync(id,
            "{\"loops\":[{\"loopId\":\"FIC101\",\"hours\":[]}],\"skipped\":[{\"loopId\":\"AIC7\",\"reason\":\"Unknown loop\"}]}", default);

        var row = (await _store.GetAsync(id, default))!;
        var listed = (await _store.ListAsync(50, default)).Single(r => r.BackfillId == id);

        foreach (var r in new[] { row, listed })
        {
            r.Preview.Should().BeNull("the store never reads the preview back");
            System.Text.Json.JsonDocument.Parse(r.PreviewSkipped!).RootElement[0].GetProperty("loopId").GetString().Should().Be("AIC7");
            BackfillRunDto.From(r).LoopsTotal.Should().Be(1);
        }
    }

    [Fact]
    public async Task Range_of_a_late_run_only_widens_and_other_runs_are_left_alone()
    {
        // CHG-228 Task 1.7: the late-sample router keeps a LATE_LIVE run at the loops and min / max it has seen.
        var late = (await _store.TryStartAsync(Run(BackfillTriggers.LateLive), default)).BackfillId!.Value;
        var auto = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 3), default)).BackfillId!.Value;
        const long from = 1_764_230_400_000;

        await _store.SaveRangeAsync(late, new[] { "AIC7", "FIC101", "PIC9" }, from - 60_000, from + 1000, default);
        await _store.SaveRangeAsync(auto, new[] { "X" }, 1, 2, default);

        var row = (await _store.GetAsync(late, default))!;
        (row.FromMs, row.ToMs).Should().Be((from - 60_000, from + 7_200_000), "the end never moves back");
        row.LoopIds.Should().Equal("AIC7", "FIC101", "PIC9");
        var other = (await _store.GetAsync(auto, default))!;
        (other.FromMs, other.LoopIds.Length).Should().Be((3L, 2));
    }

    [Fact]
    public async Task Active_runs_of_a_trigger_are_listed_oldest_first()
    {
        // CHG-228 Task 1.7 review minor 7: the router's recovery scan reads its own active runs directly.
        var late1 = (await _store.TryStartAsync(Run(BackfillTriggers.LateLive, 11), default)).BackfillId!.Value;
        var late2 = (await _store.TryStartAsync(Run(BackfillTriggers.LateLive, 12), default)).BackfillId!.Value;
        await _store.TryStartAsync(Run(BackfillTriggers.Auto, 13), default);
        await _store.TryTransitionAsync(late2, BackfillStates.Queued, BackfillStates.Cancelled, null, default);

        (await _store.ActiveRunsAsync(BackfillTriggers.LateLive, default)).Select(r => r.BackfillId)
            .Should().Equal(late1);
    }

    [Fact]
    public async Task Gap_ids_of_an_auto_run_are_stored_and_the_newest_run_of_a_gap_is_found()
    {
        // CHG-236 Task 5.2: an AUTO run carries the data gaps it was started for (gap_ids, script 71).
        var gap = Guid.NewGuid();
        var first = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 21) with { GapIds = new[] { gap } }, default))
            .BackfillId!.Value;
        var second = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, 22) with { GapIds = new[] { gap, Guid.NewGuid() } },
            default)).BackfillId!.Value;
        var late = (await _store.TryStartAsync(Run(BackfillTriggers.LateLive, 23), default)).BackfillId!.Value;

        (await _store.GetAsync(first, default))!.GapIds.Should().Equal(gap);
        (await _store.GetAsync(late, default))!.GapIds.Should().BeNull();
        (await _store.LatestForGapAsync(gap, default))!.BackfillId.Should().Be(second);
        (await _store.LatestForGapAsync(Guid.NewGuid(), default)).Should().BeNull();

        (await _store.CountFailedForGapAsync(gap, default)).Should().Be(0);
        await _store.TryTransitionAsync(first, BackfillStates.Queued, BackfillStates.Failed, "boom", default);
        (await _store.CountFailedForGapAsync(gap, default)).Should().Be(1, "the attempt limit counts FAILED runs of the gap");
    }

    [Fact]
    public async Task A_failed_run_that_published_is_found_by_loop_and_range_overlap()
    {
        // CHG-228 final re-review N1: an empty AUTO / LATE_LIVE run still announces when such a run overlaps it.
        const long from = 1_764_230_400_000;
        var failed = (await _store.TryStartAsync(Run(BackfillTriggers.Auto, from), default)).BackfillId!.Value;
        await _store.SaveProgressAsync(failed, new BackfillProgress(new BackfillCursor(), 10, 720, 0), null, default);
        await _store.TryTransitionAsync(failed, BackfillStates.Queued, BackfillStates.Failed, "boom", default);
        var self = Guid.NewGuid();

        (await _store.FailedLoadSharedLoopsAsync(self, new[] { "FIC101" }, from + 3_600_000, from + 9_000_000, default)).Should().Equal("FIC101");
        (await _store.FailedLoadSharedLoopsAsync(self, new[] { "PIC9" }, from, from + 7_200_000, default)).Should().BeEmpty();
        (await _store.FailedLoadSharedLoopsAsync(self, new[] { "FIC101" }, from + 7_200_000, from + 9_000_000, default)).Should().BeEmpty();
        (await _store.FailedLoadSharedLoopsAsync(failed, new[] { "FIC101" }, from, from + 7_200_000, default)).Should().BeEmpty();
    }
}
