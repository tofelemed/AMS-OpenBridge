// CHG-236 Task 5.1: the Postgres gap register (ingestion.data_gap, database/scripts/73_). Needs a traverse_ingestion
// database with 73_ingestion_data_gaps.sql applied, named by INGESTION_TEST_DB. Tagged "Db": never run by the build
// lanes (the lab database is shared). Every row it writes carries its own data_source_id and is removed afterwards.
using Dapper;
using FluentAssertions;
using Npgsql;
using Traverse.IngestionService.Backfill.Gaps;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

[Trait("Category", "Db")]
public sealed class DataGapStoreDbTests : IAsyncLifetime
{
    private static readonly Guid Source = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000db36");
    private const long T = 1_764_230_400_000;
    private NpgsqlDataSource _db = null!;
    private DataGapStore _store = null!;

    public Task InitializeAsync()
    {
        var cs = Environment.GetEnvironmentVariable("INGESTION_TEST_DB")
                 ?? throw new InvalidOperationException("INGESTION_TEST_DB is not set (Db tests are run by hand only)");
        _db = NpgsqlDataSource.Create(cs);
        _store = new DataGapStore(_db);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM ingestion.data_gap WHERE data_source_id = @Source", new { Source });
        await _db.DisposeAsync();
    }

    private static DataGap Gap(string? loopId, long start, long? end = null) => new()
    {
        GapId = Guid.NewGuid(), DataSourceId = Source, LoopId = loopId, StartMs = start, EndMs = end,
        State = end is null ? GapStates.Open : GapStates.Closed, Origin = GapOrigins.Live,
    };

    [Fact]
    public async Task Open_then_close_by_id_and_close_by_source_loop_and_start()
    {
        var a = Gap("FIC101", T);
        var b = Gap(null, T);
        await _store.OpenAsync(a, default);
        await _store.OpenAsync(b, default);

        await _store.CloseAsync(a, T + 900_000, default);
        await _store.CloseAsync(b with { GapId = Guid.NewGuid() }, T + 1_200_000, default);   // same key, another id

        var rows = await _store.ListDueAsync(DateTimeOffset.UtcNow, default);
        rows.Where(r => r.DataSourceId == Source).Should().BeEquivalentTo(new[]
        {
            new { a.GapId, LoopId = (string?)"FIC101", EndMs = (long?)(T + 900_000), State = GapStates.Closed },
            new { b.GapId, LoopId = (string?)null, EndMs = (long?)(T + 1_200_000), State = GapStates.Closed },
        });
    }

    [Fact]
    public async Task A_second_row_with_the_same_source_loop_and_start_is_skipped_also_for_a_source_wide_row()
    {
        await _store.ApplyAsync(new[]
        {
            GapChange.Open(Gap(null, T)), GapChange.Open(Gap(null, T)),
            GapChange.Open(Gap("FIC101", T)), GapChange.Open(Gap("FIC101", T)),
        }, default);

        (await _store.ListOpenAsync(Source, default)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_delete_and_an_open_apply_together_in_one_transaction()
    {
        var a = Gap("FIC101", T);
        var sourceWide = Gap(null, T - 1000);
        await _store.OpenAsync(a, default);

        await _store.ApplyAsync(new[] { GapChange.Delete(a), GapChange.Open(sourceWide) }, default);

        (await _store.ListOpenAsync(Source, default)).Should().ContainSingle().Which.GapId.Should().Be(sourceWide.GapId);
    }

    [Fact]
    public async Task Delete_of_a_row_a_backfill_has_taken_only_sets_its_end()
    {
        var a = Gap("FIC101", T);
        await _store.OpenAsync(a, default);
        (await _store.SetStateAsync(a.GapId, GapStates.Loading, "loading", Guid.NewGuid(), default)).Should().BeTrue();

        await _store.ApplyAsync(new[] { GapChange.Delete(a, T + 300_000) }, default);

        (await _store.ListOpenAsync(Source, default)).Should().BeEmpty("its end is set");
        await using var conn = await _db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long?>("SELECT end_ms FROM ingestion.data_gap WHERE gap_id = @GapId", new { a.GapId }))
            .Should().Be(T + 300_000);
    }

    [Fact]
    public async Task Set_state_keeps_the_reason_and_backfill_when_given_null()
    {
        var a = Gap("FIC101", T, T + 900_000);
        await _store.OpenAsync(a, default);
        var run = Guid.NewGuid();
        await _store.SetStateAsync(a.GapId, GapStates.Waiting, "waiting for OT", run, default);

        (await _store.SetStateAsync(a.GapId, GapStates.Loading, null, null, default)).Should().BeTrue();

        (await _store.ListDueAsync(DateTimeOffset.UtcNow, default)).Should().NotContain(r => r.GapId == a.GapId,
            "a LOADING gap is not due");
        await using var conn = await _db.OpenConnectionAsync();
        var stored = await conn.QuerySingleAsync<(string State, string Reason, Guid BackfillId)>(
            "SELECT state, reason, backfill_id FROM ingestion.data_gap WHERE gap_id = @GapId", new { a.GapId });
        stored.Should().Be((GapStates.Loading, "waiting for OT", run));
    }

    [Fact]
    public async Task Update_is_a_compare_and_set_that_never_moves_the_start_onto_the_end_or_another_row()
    {
        // CHG-236 Task 5.2: the scheduler's write.
        var a = Gap("FIC101", T, T + 3_600_000);
        var b = Gap("FIC101", T + 600_000, T + 1_200_000);
        await _store.ApplyAsync(new[] { GapChange.Open(a), GapChange.Open(b) }, default);
        var next = DateTime.UtcNow.AddMinutes(15);

        (await _store.UpdateAsync(a with { State = GapStates.Waiting, OtCountLast = 42, OtChecks = 1, NextCheckAt = next },
            GapStates.Open, default)).Should().BeFalse("it is CLOSED, not OPEN");
        (await _store.UpdateAsync(a with { State = GapStates.Waiting, OtCountLast = 42, OtChecks = 1, NextCheckAt = next },
            GapStates.Closed, default)).Should().BeTrue();
        (await _store.UpdateAsync(a with { State = GapStates.Waiting, StartMs = T + 600_000 }, GapStates.Waiting, default))
            .Should().BeFalse("b already starts there");
        (await _store.UpdateAsync(a with { State = GapStates.Waiting, StartMs = T + 3_600_000 }, GapStates.Waiting, default))
            .Should().BeFalse("the start would reach the end");

        (await _store.ListByStateAsync(GapStates.Waiting, default)).Should().ContainSingle(r => r.DataSourceId == Source)
            .Which.Should().BeEquivalentTo(new { a.GapId, StartMs = T, OtCountLast = (long?)42, OtChecks = 1 });
        (await _store.ListDueAsync(DateTimeOffset.UtcNow, default)).Should().NotContain(r => r.GapId == a.GapId);
        (await _store.GetAsync(a.GapId, default))!.OtCountLast.Should().Be(42);
        (await _store.GetAsync(Guid.NewGuid(), default)).Should().BeNull();
    }

    [Fact]
    public async Task A_merge_marks_a_taken_row_and_the_scheduler_merges_it_into_the_source_wide_row()
    {
        // CHG-236 Task 5.2 (controller ruling): no taken row is left open with nobody to close it.
        var taken = Gap("FIC101", T);
        var sourceWide = Gap(null, T + 60_000);
        await _store.OpenAsync(taken, default);
        await _store.UpdateAsync(taken with { State = GapStates.Waiting }, GapStates.Open, default);

        await _store.ApplyAsync(new[] { GapChange.Delete(taken), GapChange.Open(sourceWide) }, default);
        var marked = (await _store.ListMergedAwayAsync(default)).Should().ContainSingle(r => r.DataSourceId == Source).Subject;
        marked.GapId.Should().Be(taken.GapId);

        (await _store.MergeIntoSourceWideAsync(marked, default)).Should().BeTrue();

        var open = await _store.ListOpenAsync(Source, default);
        open.Should().ContainSingle().Which.Should().BeEquivalentTo(new { sourceWide.GapId, StartMs = T }, "the union");
        (await _store.ListMergedAwayAsync(default)).Should().NotContain(r => r.DataSourceId == Source);
    }

    [Fact]
    public async Task Update_keeps_the_merge_marker_of_a_row_without_an_end()
    {
        // CHG-236 Task 5.2 review Important 2: following a run must not erase the marker of a row a merge replaced.
        var taken = Gap("FIC101", T);
        await _store.OpenAsync(taken, default);
        await _store.UpdateAsync(taken with { State = GapStates.Loading, BackfillId = Guid.NewGuid() }, GapStates.Open, default);
        await _store.ApplyAsync(new[] { GapChange.Delete(taken) }, default);

        (await _store.UpdateAsync(taken with { State = GapStates.Recalculated, Reason = "done" }, GapStates.Loading, default))
            .Should().BeTrue();

        (await _store.GetAsync(taken.GapId, default)).Should().BeEquivalentTo(new
            { State = GapStates.Recalculated, Reason = GapReasons.MergedAway });
    }

    [Fact]
    public async Task The_last_emitted_time_of_each_loop_of_a_live_source_comes_from_its_loop_state_rows()
    {
        // CHG-228 Task 1.2e fix round 1 (M1): the backfill follows the source that emitted a loop last.
        ILoopFeedState feeds = new LoopStateSourceLoops(_db);
        await using var conn = await _db.OpenConnectionAsync();
        try
        {
            await conn.ExecuteAsync("""
                INSERT INTO ingestion.loop_state (config_id, loop_id, last_emitted_ts_ms)
                VALUES (@Source, 'FIC101', 5000), (@Source, 'fic102', 0)
                """, new { Source });

            var last = await feeds.LastEmittedAsync(Source, default);
            last.Should().BeEquivalentTo(new Dictionary<string, long> { ["FIC101"] = 5000, ["fic102"] = 0 });
            last["FIC102"].Should().Be(0, "loop ids match in any case");
            (await feeds.LastEmittedAsync(Guid.NewGuid(), default)).Should().BeEmpty();
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM ingestion.loop_state WHERE config_id = @Source", new { Source });
        }
    }

    [Fact]
    public async Task The_loops_of_a_live_source_come_from_its_loop_state_rows()
    {
        // CHG-236 Task 5.2 review Important 1: a whole-source gap stands for its own source's loops.
        var catalog = new LoopStateSourceLoops(_db);
        await using var conn = await _db.OpenConnectionAsync();
        try
        {
            await conn.ExecuteAsync("""
                INSERT INTO ingestion.loop_state (config_id, loop_id) VALUES (@Source, 'FIC101'), (@Source, 'fic102')
                """, new { Source });

            (await catalog.LoopIdsAsync(Source, default)).Should().BeEquivalentTo(new[] { "FIC101", "fic102" });
            (await catalog.LoopIdsAsync(Source, default)).Contains("FIC102").Should().BeTrue("loop ids match in any case");
            (await catalog.LoopIdsAsync(Guid.NewGuid(), default)).Should().BeEmpty();
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM ingestion.loop_state WHERE config_id = @Source", new { Source });
        }
    }

    // CHG-236 Task 5.4: ListAsync SQL (null text[] / bigint parameters, ANY, LIMIT). Other rows in the database may exist,
    // so the asserts look at this source's rows only (the 500 cap test writes the newest rows there are).
    private async Task<List<Guid>> MineAsync(IReadOnlyList<string>? states, long? fromMs, int limit = 500) =>
        (await _store.ListAsync(states, fromMs, limit, default)).Where(g => g.DataSourceId == Source).Select(g => g.GapId).ToList();

    private async Task<DataGap> AddAsync(string loop, long start, long? end, string state)
    {
        var gap = Gap(loop, start, end) with { State = state };
        await _store.OpenAsync(gap, default);
        await _store.SetStateAsync(gap.GapId, state, null, null, default);
        return gap;
    }

    [Fact]
    public async Task List_with_no_filters_gives_every_state_newest_start_first()
    {
        var old = await AddAsync("FIC101", T, T + 1000, GapStates.Recalculated);
        var mid = await AddAsync("FIC102", T + 10_000, T + 11_000, GapStates.Waiting);
        var open = await AddAsync("FIC103", T + 20_000, null, GapStates.Open);

        (await MineAsync(null, null)).Should().Equal(open.GapId, mid.GapId, old.GapId);
        (await MineAsync(Array.Empty<string>(), null)).Should().Equal(open.GapId, mid.GapId, old.GapId);
    }

    [Fact]
    public async Task List_filters_by_state_list()
    {
        var a = await AddAsync("FIC101", T, T + 1000, GapStates.Recalculated);
        var b = await AddAsync("FIC102", T + 10_000, T + 11_000, GapStates.Waiting);
        var c = await AddAsync("FIC103", T + 20_000, T + 21_000, GapStates.Loading);

        (await MineAsync(new[] { GapStates.Waiting, GapStates.Loading }, null)).Should().Equal(c.GapId, b.GapId);
        (await MineAsync(new[] { GapStates.Recalculated }, null)).Should().Equal(a.GapId);
        (await MineAsync(new[] { GapStates.Dismissed }, null)).Should().BeEmpty();
    }

    [Fact]
    public async Task List_from_keeps_open_gaps_and_gaps_ended_at_or_after_it()
    {
        var old = await AddAsync("FIC101", T, T + 1000, GapStates.Closed);
        var edge = await AddAsync("FIC102", T + 5_000, T + 50_000, GapStates.Closed);
        var open = await AddAsync("FIC103", T + 1_000, null, GapStates.Open);

        (await MineAsync(null, T + 50_000)).Should().BeEquivalentTo(new[] { edge.GapId, open.GapId });
        (await MineAsync(null, T + 50_001)).Should().Equal(open.GapId);
        (await MineAsync(new[] { GapStates.Closed }, T + 50_000)).Should().Equal(edge.GapId);
        (await MineAsync(null, null)).Should().Contain(old.GapId);
    }

    [Fact]
    public async Task List_is_capped_at_the_limit_newest_first()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("""
                INSERT INTO ingestion.data_gap (gap_id, data_source_id, loop_id, start_ms, end_ms, state, origin)
                SELECT gen_random_uuid(), @Source, 'FIC' || g, 9000000000000 + g, 9000000000500 + g, 'CLOSED', 'LIVE'
                FROM generate_series(1, 510) g
                """, new { Source });

        var rows = await _store.ListAsync(null, null, 500, default);

        rows.Should().HaveCount(500);
        rows.Should().OnlyContain(r => r.DataSourceId == Source, "the newest 500 are all this test's rows");
        rows.Select(r => r.StartMs).Should().BeInDescendingOrder();
        (await _store.ListAsync(null, null, 3, default)).Should().HaveCount(3);
    }
}
