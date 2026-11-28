using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Traverse.Tests.IngestionService.Backfill;
using Traverse.Tests.IngestionService.Gaps;
using Xunit;

namespace Traverse.Tests.IngestionService.Health;

/// <summary>CHG-228 / CHG-236 Task 6.1e: the in-process values /health reads.</summary>
[Collection("late-samples")]
public class HealthCountersTests
{
    [Fact]
    public async Task Ot_reader_retries_and_exhausted_reads_are_counted()
    {
        var before = TransientReads.Snapshot();
        var clock = new FakeRunClock();
        var calls = 0;

        await TransientReads.RetryAsync(() => ++calls < 3 ? throw new TimeoutException("t") : Task.FromResult(1),
            clock, NullLogger.Instance, "reading", default);
        var mid = TransientReads.Snapshot();
        var failing = () => TransientReads.RetryAsync<int>(() => throw new TimeoutException("t"), clock, NullLogger.Instance,
            "reading", default);
        await failing.Should().ThrowAsync<TimeoutException>();
        var after = TransientReads.Snapshot();

        (mid.Retries - before.Retries).Should().Be(2);
        (mid.Exhausted - before.Exhausted).Should().Be(0);
        (after.Retries - mid.Retries).Should().Be(3);
        (after.Exhausted - mid.Exhausted).Should().Be(1);
    }

    [Fact]
    public void Late_outcome_counts_list_every_outcome()
    {
        var counts = IngestionMetrics.LateSampleCounts();

        counts.Keys.Should().BeEquivalentTo(LateOutcomes.All);
        counts.Keys.Should().Contain(new[] { LateOutcomes.Routed, LateOutcomes.TooOld, LateOutcomes.BufferFull });
    }

    [Fact]
    public async Task The_scheduler_remembers_its_last_pass_and_its_last_error()
    {
        var rig = new AutoBackfillRig("FIC101");
        var scheduler = rig.Scheduler();
        scheduler.LastPassAt.Should().BeNull();

        await scheduler.CheckOnceAsync(default);
        scheduler.LastPassAt.Should().Be(rig.Clock.UtcNow);
        scheduler.LastError.Should().BeNull();

        rig.Add("FIC101", rig.NowMs - 2 * AutoBackfillRig.Hour, null);
        rig.Registry.Faults.Enqueue(new InvalidOperationException("loop list down"));
        rig.Clock.UtcNow += AutoBackfillRig.Check;
        var act = () => scheduler.CheckOnceAsync(default);
        await act.Should().ThrowAsync<InvalidOperationException>();

        scheduler.LastError.Should().Contain("loop list down");
        scheduler.LastPassAt.Should().Be(rig.Clock.UtcNow);
    }

    [Fact]
    public async Task The_reconciler_remembers_its_last_run_and_result()
    {
        var rig = new HistorianReconcilerTests.ReconcileRig("FIC101");
        var reconciler = rig.Reconciler();
        reconciler.LastRunAt.Should().BeNull();

        var written = await reconciler.RunOnceAsync(default);

        reconciler.LastRunAt.Should().Be(rig.Clock.UtcNow);
        reconciler.LastResult.Should().Contain($"{written} gap row(s)");
        reconciler.LastError.Should().BeNull();
    }
}
