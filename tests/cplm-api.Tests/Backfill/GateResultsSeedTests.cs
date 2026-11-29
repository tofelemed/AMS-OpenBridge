// CHG-233 fix (Task 6.2c): at partition assignment the gate positions are seeded from the group's committed offsets, so a
// partition with no record since the restart does not hold the backfill DONE check back for the completion timeout.
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcQueueTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class GateResultsSeedTests
{
    private const string Gate = "gate-topic";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static TopicPartition Tp(int p, string topic = Gate) => new(topic, p);

    private static Func<IReadOnlyList<TopicPartition>, IReadOnlyList<TopicPartitionOffset>> Committed(params (int P, long O)[] c) =>
        parts => parts.Select(tp => new TopicPartitionOffset(tp, c.Any(x => x.P == tp.Partition.Value)
            ? new Offset(c.First(x => x.P == tp.Partition.Value).O) : Offset.Unset)).ToList();

    private static int Seed(GateResultsPositions pos, IEnumerable<TopicPartition> assigned,
        Func<IReadOnlyList<TopicPartition>, IReadOnlyList<TopicPartitionOffset>> committed) =>
        GateResultsSeed.Seed(pos, Gate, assigned, committed, NullLogger.Instance);

    [Fact]
    public void Committed_offsets_let_untouched_partitions_pass_with_no_record_processed()
    {
        var pos = new GateResultsPositions();
        var ends = new Dictionary<int, long> { [4] = 11300, [7] = 10632 };

        Seed(pos, new[] { Tp(4), Tp(7) }, Committed((4, 11300), (7, 10632))).Should().Be(2);

        GateResultsPositions.Passed(ends, pos.Processed()).Should().BeTrue();
    }

    [Fact]
    public void Seed_never_lowers_a_higher_position()
    {
        var pos = new GateResultsPositions();
        pos.Record(4, 20000);
        Seed(pos, new[] { Tp(4) }, Committed((4, 11300)));
        pos.Processed()[4].Should().Be(20000);
    }

    [Fact]
    public void Unset_or_zero_committed_seeds_nothing_and_an_end_of_zero_still_passes()
    {
        var pos = new GateResultsPositions();
        Seed(pos, new[] { Tp(1), Tp(2) }, Committed((2, 0))).Should().Be(0);
        pos.Processed().Should().BeEmpty();
        GateResultsPositions.Passed(new Dictionary<int, long> { [1] = 0, [2] = 0 }, pos.Processed()).Should().BeTrue();
    }

    [Fact]
    public void Other_topics_are_ignored()
    {
        var pos = new GateResultsPositions();
        Seed(pos, new[] { Tp(0, "short-features") }, Committed((0, 50))).Should().Be(0);
        pos.Processed().Should().BeEmpty();
    }

    [Fact]
    public void Failing_committed_read_leaves_positions_and_does_not_throw()
    {
        var pos = new GateResultsPositions();
        pos.Record(3, 9);
        var act = () => Seed(pos, new[] { Tp(3), Tp(4) }, _ => throw new KafkaException(new Error(ErrorCode.Local_TimedOut)));
        act.Should().NotThrow();
        pos.Processed().Should().BeEquivalentTo(new Dictionary<int, long> { [3] = 9 });
    }

    [Fact]
    public async Task Unchanged_recalculate_all_with_seeded_partitions_finishes_at_once_and_invalidates_no_day()
    {
        var rig = Rig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        rig.EndOffsets.EndOffsets = new() { [0] = 100, [4] = 11300, [7] = 10632 };
        rig.Positions.Record(0, 99);                      // the one partition a recalculated loop hashes to
        Seed(rig.Positions, new[] { Tp(0), Tp(4), Tp(7) }, Committed((4, 11300), (7, 10632)));

        (await rig.Monitor.TickAsync(Now.AddMinutes(1), Ct)).Should().Be(1);

        rig.Store.Invalidated.Should().BeEmpty();
        var done = rig.Published.Events.Last();
        (done.State, done.Error).Should().Be(("DONE", (string?)null));
    }
}
