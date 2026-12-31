using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236 Task 5.1: finds each data gap of one live data source (one per <see cref="OtLoopSubscriber"/>) and records
/// its start and end in ingestion.data_gap, so the scheduler (Task 5.2) can backfill it.
/// <list type="bullet">
/// <item>The subscriber calls <see cref="OnSample"/> only for messages the live joiner accepted (never late-routed or
/// dead-lettered ones). It changes memory only: no I/O on the live message path.</item>
/// <item>A sample is NEW when it is later than the newest the loop has sent. Only a new sample counts: it restarts the
/// silence clock and it can close a gap. A retained replay of an old value changes nothing.</item>
/// <item>A gap opens when an active loop has sent nothing new for Gaps:OpenAfterMinutes on the wall clock. It starts at
/// that last sample's event time and closes at the first new sample later than its start; a gap shorter than
/// Gaps:OpenAfterMinutes is deleted. Retired loops never open one.</item>
/// <item>When Gaps:SourceWideShare of the source's active loops open gaps within Gaps:SourceWideWindowMinutes of each
/// other, one row with loop_id NULL replaces them. It closes when that share has data again; loops still silent then
/// get their own gap from its start.</item>
/// <item>STARTUP: the last emitted time saved in ingestion.loop_state (<see cref="Seed"/>) is compared with the loop's
/// first new sample; more than Gaps:OpenAfterMinutes apart records a gap from the saved time. When the share of the
/// active loops was saved that long ago and within the window (ingestion-service itself was down), the start opens one
/// source-wide STARTUP gap instead (<see cref="AdoptOpenAsync"/>).</item>
/// <item><see cref="Sweep"/> (the subscriber's 1 s grid loop) decides in memory; <see cref="FlushAsync"/> (its 10 s flush
/// loop and its stop) writes.</item>
/// </list>
/// </summary>
public sealed class GapDetector : IAsyncDisposable
{
    /// <summary>A source-wide gap needs at least this many active loops.</summary>
    private const int MinLoopsForSourceWide = 2;
    /// <summary>One register write may take this long; then it is kept for the next flush (the subscriber's flush loop
    /// also writes the parking inventory).</summary>
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(60);

    private class Gap
    {
        public Gap(Guid id, long startMs, string origin, long openedWallMs) =>
            (Id, StartMs, Origin, OpenedWallMs) = (id, startMs, origin, openedWallMs);
        public Guid Id { get; }
        public long StartMs { get; }
        public string Origin { get; }
        public long OpenedWallMs { get; }
        public bool Written { get; set; }
        /// <summary>Made for a member still silent when a source-wide row ended. Never merged into a new source-wide row
        /// (memory only: after a restart an adopted row is an ordinary own gap).</summary>
        public bool Split { get; set; }
        /// <summary>Set by the first new sample later than the start; the next sweep writes the close.</summary>
        public long? EndMs { get; set; }
    }

    private sealed class SourceGap : Gap
    {
        public SourceGap(Guid id, long startMs, string origin, long openedWallMs) : base(id, startMs, origin, openedWallMs) { }
        public HashSet<string> Members { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Recovered { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Threshold { get; set; }
        /// <summary>The event time of the latest member's first new sample.</summary>
        public long LastRecoveryMs { get; set; }
        /// <summary>Members that sent a new sample AFTER the row existed (OnSample): event time and wall clock of the first
        /// one. Only these arm the stall clock; loops counted back when a merge created the row never do, and a taken-over
        /// row starts empty, so its clock starts at its first recovery after the restart.</summary>
        public Dictionary<string, (long EventMs, long WallMs)> Recoveries { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Set when the row ended by stall: the members needed then (for the log line).</summary>
        public int StalledNeeded { get; set; }
    }

    private sealed class Track
    {
        public long NewestMs;     // the newest event time the loop has sent
        public long LastWallMs;   // wall clock when NewestMs last moved (or the seed instant)
        public long? SavedMs;     // ingestion.loop_state's last emitted time, until the first new sample
        public Gap? Gap;          // its own open gap
    }

    private readonly Guid _sourceId;
    private readonly string _source;
    private readonly LoopRegistryCache _registry;
    private readonly IDataGapStore _store;
    private readonly GapOptions _options;
    private readonly Func<long> _clock;
    private readonly ILogger _log;
    private readonly GapOutbox _outbox;
    private readonly object _gate = new();
    /// <summary>The factory's list of live detectors (for /health) drops this one when it stops.</summary>
    internal Action<GapDetector>? Disposed;
    private readonly Dictionary<string, Track> _loops = new(StringComparer.OrdinalIgnoreCase);
    private SourceGap? _sw;
    /// <summary>The end of the last source-wide row closed: a new one never starts before it (same key = skipped insert).</summary>
    private long _lastSourceWideEndMs;

    /// <summary>Tests: how many samples reached the detector.</summary>
    internal long SamplesObserved;

    public GapDetector(Guid dataSourceId, string sourceName, LoopRegistryCache registry, IDataGapStore store,
        GapOptions options, Func<long> clock, ILogger log)
    {
        _sourceId = dataSourceId;
        _source = sourceName;
        _registry = registry;
        _store = store;
        _options = options;
        _clock = clock;
        _log = log;
        _outbox = new GapOutbox(store, log, sourceName, clock);
    }

    private long StallMs => _options.SourceWideStallMinutes * 60_000L;

    /// <summary>The newest recovery (event, wall) among the ACTIVE recovered members that armed the stall; null when none.</summary>
    private static (long EventMs, long WallMs)? NewestRecovery(SourceGap sw, Func<string, bool> active)
    {
        (long EventMs, long WallMs)? best = null;
        foreach (var (loop, r) in sw.Recoveries)
            if (active(loop) && (best is null || r.WallMs > best.Value.WallMs || r.EventMs > best.Value.EventMs))
                best = (Math.Max(r.EventMs, best?.EventMs ?? 0), Math.Max(r.WallMs, best?.WallMs ?? 0));
        return best;
    }

    /// <summary>The open source-wide gap for /health, read from memory under the lock (no I/O); null when none is open.</summary>
    public SourceWideStatus? SourceWideSnapshot()
    {
        lock (_gate)
        {
            if (_sw is not { EndMs: null } sw) return null;
            int members = 0, recovered = 0;
            foreach (var m in sw.Members)
                if (Active(m))
                {
                    members++;
                    if (sw.Recovered.Contains(m)) recovered++;
                }
            var newest = NewestRecovery(sw, Active);
            double? left = newest is { } n && recovered > 0 && StallMs > 0
                ? Math.Max(0, (n.WallMs + StallMs - _clock()) / 60_000.0) : null;
            return new SourceWideStatus(_source, DateTimeOffset.FromUnixTimeMilliseconds(sw.StartMs), members, recovered,
                Need(members), newest is { } r ? DateTimeOffset.FromUnixTimeMilliseconds(r.WallMs) : null, left);
        }
    }

    private long OpenAfterMs => _options.OpenAfterMinutes * 60_000L;

    /// <summary>A loop restored from ingestion.loop_state at start (registered, active loops only).</summary>
    public void Seed(string loopId, long lastEmittedTsMs)
    {
        if (lastEmittedTsMs <= 0) return;
        var now = _clock();
        lock (_gate)
            _loops.TryAdd(loopId, new Track { NewestMs = lastEmittedTsMs, LastWallMs = now, SavedMs = lastEmittedTsMs });
    }

    /// <summary>One sample the live joiner accepted. Memory only.</summary>
    public void OnSample(string loopId, long eventTsMs)
    {
        var now = _clock();
        lock (_gate)
        {
            SamplesObserved++;
            if (!_loops.TryGetValue(loopId, out var t))
            {
                _loops[loopId] = new Track { NewestMs = eventTsMs, LastWallMs = now };
                // A source-wide row taken over with no known loop (empty loop_state) ends at the first sample after it.
                if (_sw is { Members.Count: 0, EndMs: null } empty && eventTsMs > empty.StartMs) empty.EndMs = eventTsMs;
                return;
            }
            if (eventTsMs <= t.NewestMs) return;   // not new
            t.NewestMs = eventTsMs;
            t.LastWallMs = now;
            if (t.Gap is { EndMs: null } own && eventTsMs > own.StartMs) own.EndMs = eventTsMs;
            // A member back after the 90 % sample (before the sweep writes the end) still counts as back: no split gap.
            if (_sw is { } sw && eventTsMs > sw.StartMs && sw.Members.Contains(loopId) && sw.Recovered.Add(loopId)
                && sw.EndMs is null)
            {
                sw.LastRecoveryMs = eventTsMs;
                sw.Recoveries[loopId] = (eventTsMs, now);
                if (sw.Recovered.Count >= sw.Threshold) sw.EndMs = eventTsMs;
            }
            if (t.SavedMs is not { } saved) return;
            t.SavedMs = null;
            if (t.Gap is null && !Covered(loopId) && eventTsMs - saved > OpenAfterMs)
                t.Gap = new Gap(Guid.NewGuid(), saved, GapOrigins.Startup, now) { EndMs = eventTsMs };
        }
    }

    /// <summary>CHG-454: samples made here that Kafka never got (away for longer than the sample outbox lasts). The feed
    /// itself was not silent, so nothing else notices this hole at once. It is always the whole source's.</summary>
    public void RecordLost(long startMs, long endMs)
    {
        lock (_gate) End(new Gap(Guid.NewGuid(), startMs, GapOrigins.Live, _clock()), null, endMs);
    }

    /// <summary>Opens, closes, merges and splits gaps in memory and queues their writes. Never throws.</summary>
    public void Sweep(long nowMs)
    {
        try
        {
            lock (_gate)
            {
                var closedSourceWide = EndFinishedGaps(nowMs);
                foreach (var (loopId, t) in _loops)
                    if (t.Gap is null && !Covered(loopId) && nowMs - t.LastWallMs >= OpenAfterMs && Active(loopId))
                        t.Gap = new Gap(Guid.NewGuid(), t.NewestMs, t.SavedMs is null ? GapOrigins.Live : GapOrigins.Startup, nowMs);
                if (_sw is null && !closedSourceWide) MergeWhenMostAreSilent(nowMs);
                WriteNewGaps();
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[{Source}] data-gap sweep failed", _source);
        }
    }

    /// <summary>Writes the queued changes (one transaction, at most <see cref="FlushTimeout"/>). False when the register
    /// could not be reached; they are kept (and the outbox logs it). Throws only when <paramref name="ct"/> is cancelled.</summary>
    public async Task<bool> FlushAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FlushTimeout);
        try
        {
            return await _outbox.FlushAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;   // waited too long for the previous write
        }
    }

    /// <summary>The start, once, after <see cref="Seed"/> and before the first sample. (1) Takes over the source's rows
    /// still without an end, left by an earlier process, so the first new sample closes them and no second row is opened;
    /// a failed read is logged. (2) Then, unless a source-wide row was taken over, opens one source-wide STARTUP gap when
    /// the share of the active loops were saved more than Gaps:OpenAfterMinutes ago, within the window of each other.</summary>
    public async Task AdoptOpenAsync(CancellationToken ct)
    {
        try
        {
            Adopt(await _store.ListOpenAsync(_sourceId, ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("[{Source}] could not read the open data gaps: {Message}", _source, ex.Message);
        }
        lock (_gate) OpenStartupSourceWide(_clock());
    }

    /// <summary>The source-wide STARTUP check after loops were seeded late (the registry loaded after the start).</summary>
    public void OpenStartupSourceWide()
    {
        lock (_gate) OpenStartupSourceWide(_clock());
    }

    private void OpenStartupSourceWide(long nowMs)
    {
        if (_sw is not null) return;
        var active = _loops.Where(kv => Active(kv.Key)).ToList();
        if (active.Count < MinLoopsForSourceWide) return;
        var old = active.Where(kv => kv.Value is { Gap: null, SavedMs: { } saved } && nowMs - saved > OpenAfterMs)
            .OrderBy(kv => kv.Value.SavedMs).ToList();
        var (from, count) = DensestWindow(old, kv => kv.Value.SavedMs!.Value);
        if (count < Need(active.Count)) return;
        var members = old.GetRange(from, count);
        var sw = new SourceGap(Guid.NewGuid(), members[0].Value.SavedMs!.Value, GapOrigins.Startup, nowMs);
        foreach (var (loopId, _) in members) sw.Members.Add(loopId);
        sw.Threshold = Need(sw.Members.Count);
        _sw = sw;
        _log.LogWarning("[{Source}] source-wide data gap across the restart: {Count} of {Loops} loops last saved at {Start:o}",
            _source, count, active.Count, DateTimeOffset.FromUnixTimeMilliseconds(sw.StartMs));
    }

    private void Adopt(IReadOnlyList<DataGap> open)
    {
        var now = _clock();
        lock (_gate)
        {
            DataGap? sourceWide = null;
            var taken = 0;
            foreach (var group in open.GroupBy(g => g.LoopId ?? "", StringComparer.OrdinalIgnoreCase))
            {
                var rows = group.OrderBy(g => g.StartMs).ToList();
                for (var i = 0; i < rows.Count - 1; i++)   // an older duplicate ended where the next one began
                    _outbox.Add(GapChange.Close(rows[i], rows[i + 1].StartMs));
                var row = rows[^1];
                if (row.LoopId is null) { sourceWide = row; continue; }
                if (!Active(row.LoopId)) continue;
                if (!_loops.TryGetValue(row.LoopId, out var t))
                    _loops[row.LoopId] = t = new Track { NewestMs = row.StartMs, LastWallMs = now };
                // The earlier process decided about this row (possibly a split gap): it never merges into a new source-wide row.
                t.Gap = new Gap(row.GapId, row.StartMs, row.Origin, OpenedAt(row, now)) { Written = true, Split = true };
                taken++;
            }
            if (sourceWide is not null)
            {
                var sw = new SourceGap(sourceWide.GapId, sourceWide.StartMs, sourceWide.Origin, OpenedAt(sourceWide, now))
                    { Written = true };
                foreach (var (loopId, t) in _loops)
                    if (t.Gap is null && Active(loopId)) sw.Members.Add(loopId);
                sw.Threshold = Need(sw.Members.Count);
                _sw = sw;
                taken++;
            }
            if (taken > 0)
                _log.LogInformation("[{Source}] took over {Count} open data gap(s) left by the previous run", _source, taken);
        }
    }

    /// <summary>A taken-over row keeps its original open time in the merge window (review Minor 2).</summary>
    private static long OpenedAt(DataGap row, long now) => row.CreatedAt == default
        ? now
        : new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <returns>True when a source-wide gap ended in this sweep.</returns>
    private bool EndFinishedGaps(long nowMs)
    {
        // Members retired meanwhile no longer count: the share is taken over the active members.
        if (_sw is { EndMs: null } open && open.Members.Count > 0)
        {
            var activeMembers = open.Members.Count(Active);
            var back = open.Members.Where(m => Active(m) && open.Recovered.Contains(m)).ToList();
            if (activeMembers == 0)
            {
                // Every loop of it is retired: forget it so later outages are found; the row is left for a person.
                _log.LogWarning("[{Source}] source-wide data gap from {Start:o} left open: all its loops are retired",
                    _source, DateTimeOffset.FromUnixTimeMilliseconds(open.StartMs));
                _sw = null;
            }
            else if (back.Count > 0 && back.Count >= Need(activeMembers))
                open.EndMs = open.LastRecoveryMs > 0 ? open.LastRecoveryMs : back.Max(m => _loops[m].NewestMs);
            else if (StallMs > 0 && NewestRecovery(open, Active) is { } r && nowMs - r.WallMs >= StallMs)
            {
                // Recovery stalled below the share: end it at the newest ACTIVE member's recovery (event time); the silent
                // members get their own gaps.
                open.EndMs = r.EventMs;
                open.StalledNeeded = Need(activeMembers);
            }
        }
        foreach (var (loopId, t) in _loops)
            if (t.Gap is { EndMs: { } end } g)
            {
                t.Gap = null;
                End(g, loopId, end);
            }
        if (_sw is not { EndMs: { } swEnd } sw) return false;
        _sw = null;
        _lastSourceWideEndMs = swEnd;
        End(sw, null, swEnd);
        var silent = 0;
        foreach (var loopId in sw.Members)
            if (!sw.Recovered.Contains(loopId) && _loops.TryGetValue(loopId, out var t) && t.Gap is null && Active(loopId))
            {
                t.Gap = new Gap(Guid.NewGuid(), sw.StartMs, sw.Origin, nowMs) { Split = true };
                silent++;
            }
        if (sw.StalledNeeded > 0)
        {
            _log.LogWarning("[{Source}] source-wide data gap from {Start:o} ended because its recovery stalled: {Back} of {Loops} " +
                "loops have data again, {Needed} needed, {Silent} still silent (no loop back for {Stall} min); the silent loops " +
                "get their own gaps from its start", _source, DateTimeOffset.FromUnixTimeMilliseconds(sw.StartMs),
                sw.Recovered.Count, sw.Members.Count, sw.StalledNeeded, silent, _options.SourceWideStallMinutes);
            return true;
        }
        _log.LogInformation("[{Source}] source-wide data gap ended: {Back} of {Loops} loops have data again, {Silent} still silent",
            _source, sw.Recovered.Count, sw.Members.Count, silent);
        return true;
    }

    private void End(Gap g, string? loopId, long endMs)
    {
        var keep = endMs - g.StartMs >= OpenAfterMs;
        if (g.Written)
            _outbox.Add(keep ? GapChange.Close(Row(g, loopId), endMs) : GapChange.Delete(Row(g, loopId), endMs));
        else if (keep)
            _outbox.Add(GapChange.Open(Row(g, loopId) with { EndMs = endMs, State = GapStates.Closed }));
        if (keep)
            _log.LogInformation("[{Source}] data gap recorded: {Loop} {Origin} from {Start:o} to {End:o}", _source,
                loopId ?? "all loops", g.Origin, DateTimeOffset.FromUnixTimeMilliseconds(g.StartMs),
                DateTimeOffset.FromUnixTimeMilliseconds(endMs));
    }

    private void MergeWhenMostAreSilent(long nowMs)
    {
        // Counted first, without allocating: most sweeps end here (review Minor 3).
        int activeCount = 0, gapped = 0;
        foreach (var (loopId, t) in _loops)
            if (Active(loopId) && t.Gap is not { Split: true })
            {
                activeCount++;
                if (t.Gap is not null) gapped++;
            }
        var need = Need(activeCount);
        if (activeCount < MinLoopsForSourceWide || gapped < need) return;

        var active = _loops.Where(kv => Active(kv.Key) && kv.Value.Gap is not { Split: true }).ToList();
        var silent = active.Where(kv => kv.Value.Gap is not null).OrderBy(kv => kv.Value.Gap!.OpenedWallMs).ToList();
        var (from, count) = DensestWindow(silent, kv => kv.Value.Gap!.OpenedWallMs);
        if (count < need) return;

        var replaced = silent.GetRange(from, count);
        var origin = replaced.All(kv => kv.Value.Gap!.Origin == GapOrigins.Startup) ? GapOrigins.Startup : GapOrigins.Live;
        // The time up to the last source-wide row's end is already recorded by it (review Minor 1).
        var start = Math.Max(replaced.Min(kv => kv.Value.Gap!.StartMs), _lastSourceWideEndMs);
        var sw = new SourceGap(Guid.NewGuid(), start, origin, nowMs);
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (loopId, t) in replaced)
        {
            if (t.Gap!.Written) _outbox.Add(GapChange.Delete(Row(t.Gap, loopId)));
            t.Gap = null;
            gone.Add(loopId);
        }
        // Members: every active loop except one with an older gap of its own (that gap stays). The loops still sending
        // count as having data.
        foreach (var (loopId, t) in active)
        {
            if (t.Gap is not null) continue;
            sw.Members.Add(loopId);
            if (!gone.Contains(loopId) && t.NewestMs > sw.StartMs) sw.Recovered.Add(loopId);
        }
        sw.Threshold = Need(sw.Members.Count);
        _sw = sw;
        _log.LogWarning("[{Source}] source-wide data gap opened: {Silent} of {Loops} loops silent since {Start:o}",
            _source, count, active.Count, DateTimeOffset.FromUnixTimeMilliseconds(sw.StartMs));
    }

    private void WriteNewGaps()
    {
        if (_sw is { Written: false } sw)
        {
            _outbox.Add(GapChange.Open(Row(sw, null)));
            sw.Written = true;
        }
        foreach (var (loopId, t) in _loops)
            if (t.Gap is { Written: false, EndMs: null } g)
            {
                _outbox.Add(GapChange.Open(Row(g, loopId)));
                g.Written = true;
                _log.LogInformation("[{Source}] data gap opened: {Loop} silent since {Start:o} ({Origin})", _source, loopId,
                    DateTimeOffset.FromUnixTimeMilliseconds(g.StartMs), g.Origin);
            }
    }

    private DataGap Row(Gap g, string? loopId) => new()
    {
        GapId = g.Id, DataSourceId = _sourceId, LoopId = loopId, StartMs = g.StartMs, State = GapStates.Open,
        Origin = g.Origin,
    };

    /// <summary>The largest run of the sorted items whose keys lie within Gaps:SourceWideWindowMinutes of each other.</summary>
    private (int From, int Count) DensestWindow<T>(List<T> sorted, Func<T, long> key)
    {
        var windowMs = _options.SourceWideWindowMinutes * 60_000L;
        int from = 0, count = 0;
        for (int i = 0, j = 0; j < sorted.Count; j++)
        {
            while (key(sorted[j]) - key(sorted[i]) > windowMs) i++;
            if (j - i + 1 > count) (from, count) = (i, j - i + 1);
        }
        return (from, count);
    }

    private bool Covered(string loopId) => _sw is not null && _sw.Members.Contains(loopId);

    private bool Active(string loopId) => _registry.TryResolve(loopId, out _);

    private int Need(int loops) => Math.Max(1, (int)Math.Ceiling(_options.SourceWideShare * loops - 1e-9));

    /// <summary>Writes what is still queued (at most 5 s): a planned stop loses nothing, and says so when it does.</summary>
    public async ValueTask DisposeAsync()
    {
        Disposed?.Invoke(this);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (!await FlushAsync(cts.Token))
                _log.LogWarning("[{Source}] {Count} data-gap change(s) not written at stop: they are lost (the next start's " +
                    "STARTUP check finds most of them again)", _source, _outbox.Count);
        }
        catch (Exception ex)
        {
            _log.LogWarning("[{Source}] {Count} data-gap change(s) not written at stop: {Message}", _source, _outbox.Count, ex.Message);
        }
    }
}
