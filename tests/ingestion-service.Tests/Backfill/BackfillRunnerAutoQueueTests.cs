using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-236 Task 5.2 - an AUTO run started while another run is active queues behind it (no 409) and the
/// runner loads it afterwards, keeping the gap ids it was started for; a MANUAL start still gets 409 meanwhile.</summary>
public class BackfillRunnerAutoQueueTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerAutoQueueTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _registry.Loops.Add(Bf.Loop("FIC102"));
        foreach (var loop in new[] { "FIC101", "FIC102" })
            _sources.History.Points[loop] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + 3 * Bf.Hour);
        // The historian writer: whatever Kafka acknowledged lands in our historian.
        _clock.OnDelay = _ =>
        {
            foreach (var g in _publisher.Delivered.GroupBy(t => t.LoopId)) _ours.Add(g.Key, g.Select(t => t.EventTsMs));
        };
    }

    private BackfillRunner Runner() => new(_store, _sources, _registry, _ours, new BackfillPreviewer(_ours),
        () => _publisher, new FakeRollup(), _clock, Bf.Options, NullLogger<BackfillRunner>.Instance);

    [Fact]
    public async Task Auto_run_started_while_another_is_active_queues_and_is_loaded_after_it()
    {
        var manual = await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, Bf.FromMs,
            Bf.FromMs + Bf.Hour, BackfillTriggers.Manual, "alice"), default);
        var gapIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var auto = await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC102" }, Bf.FromMs,
            Bf.FromMs + 2 * Bf.Hour, BackfillTriggers.Auto, "automatic", gapIds), default);
        var another = await _store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC102" }, Bf.FromMs,
            Bf.FromMs + Bf.Hour, BackfillTriggers.Manual, "bob"), default);

        auto.Decision.Should().Be(StartDecision.Queue);
        another.Decision.Should().Be(StartDecision.Conflict, "a person still gets 409 while any run is active");
        var autoRow = _store.Rows.Single(r => r.BackfillId == auto.BackfillId);
        autoRow.Should().BeEquivalentTo(new { State = BackfillStates.Queued, Trigger = BackfillTriggers.Auto, GapIds = gapIds });

        (await Runner().RunOnceAsync(default)).Should().BeTrue();
        _store.Rows.Single(r => r.BackfillId == manual.BackfillId).State.Should().Be(BackfillStates.Loaded);
        autoRow.State.Should().Be(BackfillStates.Queued, "it waits for the run ahead of it");

        (await Runner().RunOnceAsync(default)).Should().BeTrue();
        autoRow.State.Should().Be(BackfillStates.Loaded);
        _publisher.Delivered.Where(t => t.LoopId == "FIC102").Should().HaveCount(1440)
            .And.OnlyContain(t => t.BackfillId == auto.BackfillId.ToString());
        (await _store.LatestForGapAsync(gapIds[1], default))!.BackfillId.Should().Be(auto.BackfillId!.Value);
        (await _store.LatestForGapAsync(Guid.NewGuid(), default)).Should().BeNull();
    }
}
