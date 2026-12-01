using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>v2.10.2 CHG-252: GET /backfills and GET /backfills/{id} carry loopsTotal and loopsDone (camelCase) for the
/// Backfill tab's "N of M loops". A loop is done when the runner's cursor reached the start of the run's last hour; every
/// loop is done once the run is past LOADING.</summary>
public class BackfillRunLoopCountsTests
{
    private static readonly string[] Loops = { "FIC101", "FIC102", "FIC103" };
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);   // the API's camelCase

    private static BackfillApi Api(FakeRunStore store) => new(store, new FakeSources(), new FakeRegistry(),
        new BackfillPreviewer(new FakeHistorian()), new FakeRunClock(), Bf.Options, new FakeAudit());

    private static JsonElement Json(IResult r) =>
        JsonDocument.Parse(JsonSerializer.Serialize(((IValueHttpResult)r).Value, WebJson)).RootElement;

    private static BackfillRunRow Row(string state, long toMs, string cursor) => new()
    {
        BackfillId = Guid.NewGuid(), DataSourceId = Bf.SourceId, LoopIds = Loops.ToArray(), FromMs = Bf.FromMs, ToMs = toMs,
        State = state, Trigger = BackfillTriggers.Manual, Cursor = cursor, CreatedBy = "alice", CreatedAt = Bf.Now.UtcDateTime,
    };

    /// <summary>What the runner writes for a 3 h run: FIC101 acknowledged its last hour (it starts at from + 2 h), FIC102
    /// only its first hour, FIC103 nothing yet.</summary>
    private static string OneLoopAtTheEnd => $"{{\"FIC101\":{Bf.FromMs + 2 * Bf.Hour},\"FIC102\":{Bf.FromMs}}}";

    private static long ThreeHours => Bf.FromMs + 3 * Bf.Hour;

    private static (int Total, int Done) Counts(JsonElement run) =>
        (run.GetProperty("loopsTotal").GetInt32(), run.GetProperty("loopsDone").GetInt32());   // exact camelCase keys

    [Fact]
    public async Task Run_list_carries_loop_counts()
    {
        var store = new FakeRunStore();
        var loading = Row(BackfillStates.Loading, ThreeHours, OneLoopAtTheEnd);
        var done = Row(BackfillStates.Done, ThreeHours, OneLoopAtTheEnd);   // a loop skipped mid-run never moves its cursor
        done.CreatedAt = done.CreatedAt.AddHours(-1);
        store.Rows.AddRange(new[] { loading, done });

        var list = Json(await Api(store).ListAsync(default)).EnumerateArray().ToList();

        Counts(list.Single(i => i.GetProperty("backfillId").GetGuid() == loading.BackfillId)).Should().Be((3, 1));
        Counts(list.Single(i => i.GetProperty("backfillId").GetGuid() == done.BackfillId)).Should().Be((3, 3));
    }

    [Fact]
    public async Task Run_detail_carries_loop_counts()
    {
        var store = new FakeRunStore();
        var loading = Row(BackfillStates.Loading, ThreeHours, OneLoopAtTheEnd);
        store.Rows.Add(loading);

        Counts(Json(await Api(store).GetAsync(loading.BackfillId, default))).Should().Be((3, 1));
    }

    [Theory]
    [InlineData(BackfillStates.Queued, 1)]          // a resumed run starts with the cursor it took over
    [InlineData(BackfillStates.Loading, 1)]
    [InlineData(BackfillStates.Failed, 1)]          // stopped early: only what the cursor confirms
    [InlineData(BackfillStates.Cancelled, 1)]
    [InlineData(BackfillStates.Verifying, 3)]
    [InlineData(BackfillStates.Loaded, 3)]
    [InlineData(BackfillStates.Recalculating, 3)]
    [InlineData(BackfillStates.Done, 3)]
    public void Loops_done_follow_the_cursor_until_the_run_is_past_loading(string state, int done)
    {
        var dto = BackfillRunDto.From(Row(state, ThreeHours, OneLoopAtTheEnd));

        dto.LoopsTotal.Should().Be(3);
        dto.LoopsDone.Should().Be(done);
    }

    [Theory]
    [InlineData("FIC101", 2 * 3_600_000L, 1)]       // the start of the last (half) hour: what the runner writes
    [InlineData("FIC101", 9_000_000L, 1)]           // at to_ms
    [InlineData("FIC101", 3_600_000L, 0)]           // one hour short
    [InlineData("FIC999", 2 * 3_600_000L, 0)]       // not a loop of this run
    public void A_loop_is_done_when_its_cursor_reached_the_start_of_the_last_hour(string loop, long offsetMs, int done)
    {
        var halfHourEnd = Bf.FromMs + 9_000_000;   // 2.5 h: hours start at from, from + 1 h, from + 2 h
        var row = Row(BackfillStates.Loading, halfHourEnd, $"{{\"{loop}\":{Bf.FromMs + offsetMs}}}");

        BackfillRunDto.From(row).LoopsDone.Should().Be(done);
    }

    [Fact]
    public void A_damaged_cursor_counts_no_loop_done() =>
        BackfillRunDto.From(Row(BackfillStates.Loading, ThreeHours, "not json")).LoopsDone.Should().Be(0);

    [Fact]
    public async Task The_count_moves_with_the_runners_own_cursor()
    {
        var store = new FakeRunStore();
        var registry = new FakeRegistry();
        var sources = new FakeSources();
        var ours = new FakeHistorian();
        var publisher = new FakePublisher();
        var clock = new FakeRunClock();
        foreach (var loop in new[] { "FIC101", "FIC102" })
        {
            registry.Loops.Add(Bf.Loop(loop));
            sources.History.Points[loop] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 3 * Bf.Hour);
        }
        var id = (await store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101", "FIC102" }, Bf.FromMs,
            Bf.FromMs + 2 * Bf.Hour, BackfillTriggers.Manual, "alice"), default)).BackfillId!.Value;
        BackfillRunRow Current() => store.Rows.Single(r => r.BackfillId == id);
        var seen = new List<(string State, int Done)>();
        publisher.AfterFlush = _ => seen.Add((Current().State, BackfillRunDto.From(Current()).LoopsDone));
        clock.OnDelay = _ =>   // the historian writer: what Kafka acknowledged lands in our historian
        {
            foreach (var g in publisher.Delivered.GroupBy(t => t.LoopId)) ours.Add(g.Key, g.Select(t => t.EventTsMs));
        };
        var runner = new BackfillRunner(store, sources, registry, ours, new BackfillPreviewer(ours), () => publisher,
            new FakeRollup(), clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

        await runner.RunOnceAsync(default);

        // Loops outer, hours inner; at each flush the cursor still holds the hour before the one just flushed. FIC101 is
        // done from FIC102's first flush on, while the run is still LOADING.
        seen.Select(s => s.Done).Should().Equal(0, 0, 0, 1, 1);
        seen.Skip(1).Should().OnlyContain(s => s.State == BackfillStates.Loading);
        Current().State.Should().Be(BackfillStates.Loaded);
        BackfillRunDto.From(Current()).LoopsDone.Should().Be(2);
    }
}
