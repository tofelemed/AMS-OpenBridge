using Confluent.Kafka;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 fix (Task 6.2c): on partition assignment, seed <see cref="GateResultsPositions"/> from the group's committed
/// offsets. An offset is committed only after its record was settled (CHG-238), so everything below it was stored by an
/// earlier run of this service. Without it, a partition with no gate record since the restart never appears in
/// Processed() and the backfill DONE check waits the whole completion timeout. Runs on the consumer's own handle inside
/// its assigned-handler: it never creates a consumer, subscribes or commits (STR-06: one member per group).
/// </summary>
public static class GateResultsSeed
{
    /// <summary>Returns how many partitions were seeded. Never throws: a failed read is one warning and the completion timeout stays the fallback.</summary>
    public static int Seed(GateResultsPositions positions, string gateTopic, IEnumerable<TopicPartition> assigned,
        Func<IReadOnlyList<TopicPartition>, IReadOnlyList<TopicPartitionOffset>> committed, ILogger logger)
    {
        try
        {
            var gate = assigned.Where(tp => tp.Topic == gateTopic).ToList();
            if (gate.Count == 0) return 0;
            var seeded = 0;
            foreach (var c in committed(gate))
            {
                if (c.Topic != gateTopic || c.Offset.Value <= 0) continue;   // Unset (-1001) or 0: nothing was stored
                positions.Record(c.Partition.Value, c.Offset.Value - 1);
                seeded++;
            }
            return seeded;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Gate results positions not seeded from the committed offsets ({Type}: {Message}); the backfill completion timeout is the fallback",
                ex.GetType().Name, ex.Message);
            return 0;
        }
    }
}
