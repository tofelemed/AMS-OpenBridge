using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2e (P1): the runner joins, skips and counts each loop on its own live source's grid. FIC101
/// is fed on the 5 s grid, FIC201 on the 10 s grid; the OT side holds both every 5 s.</summary>
public class BackfillRunnerLoopGridTests
{
    private readonly FakeSources _sources = new() { Loops = Bf.TwoGrids() };
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerLoopGridTests()
    {
        foreach (var id in new[] { "FIC101", "FIC201" })
        {
            _registry.Loops.Add(Bf.Loop(id));
            _sources.History.Points[id] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 2 * Bf.Hour);
        }
        // The historian writer: whatever Kafka acknowledged lands in our historian.
        _clock.OnDelay = _ =>
        {
            foreach (var g in _publisher.Delivered.GroupBy(t => t.LoopId)) _ours.Add(g.Key, g.Select(t => t.EventTsMs));
        };
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours),
        () => _publisher, new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    private Guid Start() => _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101", "FIC201" }, Bf.FromMs,
        Bf.FromMs + Bf.Hour, BackfillTriggers.Manual, "tester"), default).Result.BackfillId!.Value;

    private List<long> Join(string loopId, int grid) => BackfillJoiner.Join(Bf.Loop(loopId), "",
        _sources.History.Points[loopId], Bf.FromMs, Bf.FromMs + Bf.Hour,
        new Traverse.IngestionService.Models.LoopIngestConfig { GridSeconds = grid }.Resolve(), "x").Select(t => t.EventTsMs).ToList();

    private List<LoopTuple> Delivered(string loopId) => _publisher.Delivered.Where(t => t.LoopId == loopId).ToList();

    [Fact]
    public async Task Each_loops_backfilled_samples_follow_its_own_live_sources_grid()
    {
        Start();

        (await Runner().RunOnceAsync(default)).Should().BeTrue();

        Delivered("FIC101").Should().HaveCount(720).And.OnlyContain(t => t.GridSeconds == 5);
        Delivered("FIC101").Select(t => t.EventTsMs).Should().Equal(Join("FIC101", 5));
        Delivered("FIC201").Should().HaveCount(360).And.OnlyContain(t => t.GridSeconds == 10);
        Delivered("FIC201").Select(t => t.EventTsMs).Should().Equal(Join("FIC201", 10));
    }

    [Fact]
    public async Task An_hour_we_hold_on_the_loops_own_grid_is_skipped_whole_and_counted_on_it()
    {
        _ours.Add("FIC201", Join("FIC201", 10));   // 360 samples: complete on the 10 s grid, half of a 5 s grid
        var id = Start();

        await Runner().RunOnceAsync(default);

        _sources.History.Reads.Should().NotContain(r => r.Loop == "FIC201", "the hour is complete on FIC201's grid");
        Delivered("FIC201").Should().BeEmpty();
        Delivered("FIC101").Should().HaveCount(720);
        _store.Rows.Single(r => r.BackfillId == id).SkippedCount.Should().Be(360);
    }
}

/// <summary>CHG-228 Task 1.2e (P1): the preview's expected count per hour is the loop's own grid steps.</summary>
public class BackfillPreviewLoopGridTests
{
    private readonly FakeSources _sources = new() { Loops = Bf.TwoGrids() };
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();

    [Fact]
    public async Task Preview_expected_counts_each_loops_own_grid_steps()
    {
        foreach (var id in new[] { "FIC101", "FIC201" })
        {
            _registry.Loops.Add(Bf.Loop(id));
            _sources.History.Points[id] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 2 * Bf.Hour);
        }
        var api = new BackfillApi(new FakeRunStore(), _sources, _registry, new BackfillPreviewer(_ours), new FakeRunClock(),
            Bf.Options, new FakeAudit());

        var r = await api.PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101", "FIC201"), default);

        var p = (BackfillPreviewResult)((IValueHttpResult)r).Value!;
        p.Loops.Single(l => l.LoopId == "FIC101").Hours.Single()
            .Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 720, 0, 720));
        p.Loops.Single(l => l.LoopId == "FIC201").Hours.Single()
            .Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 360, 720, 0, 360));
    }
}
