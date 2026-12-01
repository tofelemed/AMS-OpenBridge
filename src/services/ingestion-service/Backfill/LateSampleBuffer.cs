using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>One buffered late sample; Seq keeps arrival order between samples of the same time.</summary>
internal sealed record LatePoint(OtParameterPoint Point, long Seq);

/// <summary>A loop's waiting samples taken out for one flush, ascending by time.</summary>
internal sealed record LateBatch(RegistryLoop Loop, string SourceFcs, LateSource Source, List<LatePoint> Points)
{
    public long FirstTs => Points[0].Point.TsMs;
    public long LastTs => Points[^1].Point.TsMs;
}

/// <summary>A sample pushed out of a full buffer, waiting for the DLQ.</summary>
internal sealed record EvictedPoint(LateSource Source, string LoopId, OtParameterPoint Point);

/// <summary>
/// CHG-228 Task 1.7: the late samples waiting for the next flush, per loop, at most MaxBufferedPerLoop each (beyond
/// that the OLDEST sample by time is pushed out, for the DLQ). Thread-safe: subscribers add, the router takes.
/// </summary>
internal sealed class LateSampleBuffer
{
    private sealed class Lane
    {
        public RegistryLoop Loop = default!;
        public string SourceFcs = "";
        public LateSource Source = default!;
        public long MaxTs = long.MinValue;
        public readonly PriorityQueue<LatePoint, (long Ts, long Seq)> Queue = new();
    }

    /// <summary>Pushed-out samples waiting for the DLQ, at most; beyond it they are only counted.</summary>
    internal const int MaxEvictedWaiting = 10_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EvictedPoint> _evicted = new();
    private readonly int _max;
    private long _seq;
    private long _unrecorded;

    public LateSampleBuffer(int maxPerLoop) => _max = Math.Max(1, maxPerLoop);

    /// <summary>Adds one sample. Returns how many of the loop's oldest samples had to make room (they wait for the DLQ).</summary>
    public int Add(RegistryLoop loop, string sourceFcs, OtParameterPoint point, LateSource source)
    {
        lock (_gate)
        {
            var lane = LaneOf(loop, sourceFcs, source);
            Enqueue(lane, new LatePoint(point, ++_seq));
            return Trim(lane);
        }
    }

    /// <summary>A batch whose flush failed waits again, in its original order, for the next flush. Returns how many
    /// samples were pushed out (later samples arrived meanwhile).</summary>
    public int Return(LateBatch batch)
    {
        lock (_gate)
        {
            var lane = LaneOf(batch.Loop, batch.SourceFcs, batch.Source);
            foreach (var p in batch.Points) Enqueue(lane, p);
            return Trim(lane);
        }
    }

    public LateBatch? Take(string loopId)
    {
        lock (_gate)
        {
            if (!_lanes.Remove(loopId, out var lane) || lane.Queue.Count == 0) return null;
            var points = new List<LatePoint>(lane.Queue.Count);
            while (lane.Queue.TryDequeue(out var p, out _)) points.Add(p);
            return new LateBatch(lane.Loop, lane.SourceFcs, lane.Source, points);
        }
    }

    /// <summary>Drops every waiting sample (their late-run was cancelled). Returns how many.</summary>
    public int Clear()
    {
        lock (_gate)
        {
            var dropped = _lanes.Values.Sum(l => l.Queue.Count);
            _lanes.Clear();
            return dropped;
        }
    }

    public IReadOnlyList<string> LoopsWaiting()
    {
        lock (_gate) return _lanes.Where(kv => kv.Value.Queue.Count > 0).Select(kv => kv.Key).ToList();
    }

    /// <summary>Task 6.1e (/health): samples waiting across all loops.</summary>
    public long TotalWaiting()
    {
        lock (_gate) return _lanes.Values.Sum(l => (long)l.Queue.Count);
    }

    public int Waiting(string loopId)
    {
        lock (_gate) return _lanes.TryGetValue(loopId, out var lane) ? lane.Queue.Count : 0;
    }

    public bool Any
    {
        get { lock (_gate) return _lanes.Values.Any(l => l.Queue.Count > 0); }
    }

    /// <summary>What a new late-run starts with: a source, the waiting loops and their min / max sample time.</summary>
    public (Guid DataSourceId, string[] LoopIds, long FromMs, long MaxTs)? Range()
    {
        lock (_gate)
        {
            var lanes = _lanes.Values.Where(l => l.Queue.Count > 0).ToList();
            if (lanes.Count == 0) return null;
            return (lanes[0].Source.DataSourceId, BackfillRequest.Normalize(lanes.Select(l => l.Loop.LoopId)),
                lanes.Min(l => l.Queue.Peek().Point.TsMs), lanes.Max(l => l.MaxTs));
        }
    }

    /// <summary>The samples waiting for the DLQ, and how many more were pushed out beyond MaxEvictedWaiting.</summary>
    public (List<EvictedPoint> Points, long Unrecorded) TakeEvicted()
    {
        lock (_gate)
        {
            var taken = (_evicted.ToList(), _unrecorded);
            _evicted.Clear();
            _unrecorded = 0;
            return taken;
        }
    }

    private Lane LaneOf(RegistryLoop loop, string sourceFcs, LateSource source)
    {
        if (!_lanes.TryGetValue(loop.LoopId, out var lane)) _lanes[loop.LoopId] = lane = new Lane();
        lane.Loop = loop;            // the newest registry row and source win
        lane.SourceFcs = sourceFcs;
        lane.Source = source;
        return lane;
    }

    private static void Enqueue(Lane lane, LatePoint p)
    {
        lane.Queue.Enqueue(p, (p.Point.TsMs, p.Seq));
        if (p.Point.TsMs > lane.MaxTs) lane.MaxTs = p.Point.TsMs;
    }

    private int Trim(Lane lane)
    {
        var trimmed = 0;
        for (; lane.Queue.Count > _max; trimmed++)
        {
            var point = lane.Queue.Dequeue().Point;
            if (_evicted.Count < MaxEvictedWaiting) _evicted.Add(new EvictedPoint(lane.Source, lane.Loop.LoopId, point));
            else _unrecorded++;   // memory stays bounded however fast a replay overflows
        }
        return trimmed;
    }
}

/// <summary>
/// CHG-228 Task 1.7: the open LATE_LIVE run of the current burst, in memory. Only the router's pump touches it. Hour
/// rows are keyed on whole UTC hours, so verification counts with GROUP BY ([HourOf(from), HourOf(to-1)+1h), 1h).
/// </summary>
internal sealed class LateRun
{
    /// <summary>CHG-241: per loop, the grid slots this run sent a sample into.</summary>
    private readonly Dictionary<string, HashSet<long>> _sentSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Loop, long Hour), BackfillRunHour> _hours = new();
    private readonly HashSet<(string Loop, long Hour)> _dirtyHours = new();

    public LateRun(Guid id, IEnumerable<string> loopIds, long fromMs, long toMs, DateTimeOffset openedAt)
    {
        Id = id;
        OpenedAt = openedAt;
        FromMs = fromMs;
        ToMs = toMs;
        foreach (var l in loopIds) LoopIds.Add(l);
    }

    public Guid Id { get; }
    /// <summary>Router clock time the run opened: LateRouting:MaxOpenMinutes counts from here.</summary>
    public DateTimeOffset OpenedAt { get; }
    public long FromMs { get; private set; }
    /// <summary>Exclusive: the newest sample time + 1, so that sample is inside [from, to).</summary>
    public long ToMs { get; private set; }
    public SortedSet<string> LoopIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long Read { get; private set; }
    public long Published { get; private set; }
    public long Skipped { get; private set; }
    public bool Dirty { get; private set; }
    public IReadOnlyList<BackfillRunHour> DirtyHours => _dirtyHours.Select(k => _hours[k]).ToList();

    public static long HourOf(long ms) => ms / BackfillTime.HourMs * BackfillTime.HourMs;

    /// <summary>CHG-241: a grid slot this run already sent a sample into (that sample may not be in our historian yet).</summary>
    public bool SentSlot(string loopId, long slot) => _sentSlots.TryGetValue(loopId, out var s) && s.Contains(slot);

    /// <summary>Called only after the publisher's FlushAsync acknowledged the batch. <paramref name="heldPerHour"/> is our
    /// historian's row count per whole hour of the batch (keys: hour starts): an hour's HeldBefore is taken when this run
    /// first publishes in it. <paramref name="gridSeconds"/>: the loop's grid, whose slots the sent samples are recorded
    /// under.</summary>
    public void Commit(LateBatch batch, int skipped, IReadOnlyList<long> sent, IReadOnlyDictionary<long, int> heldPerHour,
        int gridSeconds)
    {
        var loopId = batch.Loop.LoopId;
        LoopIds.Add(loopId);
        FromMs = Math.Min(FromMs, batch.FirstTs);
        ToMs = Math.Max(ToMs, batch.LastTs + 1);
        Read += batch.Points.Count;
        Skipped += skipped;
        Published += sent.Count;
        Dirty = true;
        if (!_sentSlots.TryGetValue(loopId, out var set)) _sentSlots[loopId] = set = new HashSet<long>();
        foreach (var ts in sent)
        {
            set.Add(BackfillSlots.SlotOf(ts, gridSeconds));
            var key = (loopId, HourOf(ts));
            if (!_hours.TryGetValue(key, out var hour))
                hour = new BackfillRunHour(Id, loopId, key.Item2, heldPerHour.GetValueOrDefault(key.Item2), 0);
            _hours[key] = hour with { Published = hour.Published + 1 };
            _dirtyHours.Add(key);
        }
    }

    public void Saved()
    {
        _dirtyHours.Clear();
        Dirty = false;
    }
}
