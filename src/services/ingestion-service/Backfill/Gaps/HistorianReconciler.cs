namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236 Task 5.3: once a day at Gaps:ReconcileAtUtc, counts per loop and hour over the last Gaps:ReconcileDays days
/// (the last two hours left out) the grid slots our historian holds a PV row in, and records every hour below 95 % of the
/// grid's slots as a RECONCILE gap. CHG-241 (v2.10.2): slots, the same rule the backfill fills by
/// (<see cref="BackfillSlots"/>), not rows: an hour where live put two rows in some slots and none in others looked
/// complete by its row count, and an hour a backfill filled reads complete afterwards. It finds what the live detector
/// cannot see, such as a historian write failure; the scheduler (Task 5.2) then handles the rows like any other gap. One
/// per-slot count per loop and 12 h (<see cref="IHistorianPresence.SlotCountsAsync"/>). Hours that any gap row already covers are
/// skipped, adjacent hours of a loop join into one row, and an hour 90 % of a source's loops miss becomes one
/// whole-source row (loop_id NULL), counted over the loops delivering at the hour's start (CHG-253,
/// <see cref="WholeSourceLoops"/>). A loop the historian cannot be read for is left out (never reported as missing), and
/// so is a loop that reaches 95 % of the grid in no hour of the window (stored on change, final review 5.3 #3).
/// Gaps:Enabled=false turns it off.
/// </summary>
public sealed class HistorianReconciler : BackgroundService
{
    private readonly IDataGapStore _gaps;
    private readonly IHistorianPresence _ours;
    private readonly IReconcileSources _sources;
    private readonly ILoopFeedState _feeds;
    private readonly IBackfillRegistry _registry;
    private readonly IBackfillRunClock _clock;
    private readonly ReconcileOptions _options;
    private readonly GapOptions _gapOptions;
    private readonly ILogger<HistorianReconciler> _log;

    public HistorianReconciler(IDataGapStore gaps, IHistorianPresence ours, IReconcileSources sources,
        ILoopFeedState feeds, IBackfillRegistry registry, IBackfillRunClock clock, ReconcileOptions options,
        GapOptions gapOptions, ILogger<HistorianReconciler> log)
    {
        _gaps = gaps;
        _ours = ours;
        _sources = sources;
        _feeds = feeds;
        _registry = registry;
        _clock = clock;
        _options = options;
        _gapOptions = gapOptions;
        _log = log;
    }

    /// <summary>Time from <paramref name="now"/> to the next <paramref name="atUtc"/> time of day.</summary>
    public static TimeSpan UntilNext(DateTimeOffset now, TimeSpan atUtc)
    {
        var next = now.UtcDateTime.Date + atUtc;
        if (next <= now.UtcDateTime) next = next.AddDays(1);
        return next - now.UtcDateTime;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_gapOptions.Enabled)
        {
            _log.LogInformation("Daily historian check is off (Gaps:Enabled=false)");
            return;
        }
        _log.LogInformation("Daily historian check at {At:hh\\:mm} UTC over the last {Days} days", _options.AtUtc, _options.Days);
        while (!stop.IsCancellationRequested)
        {
            try { await _clock.DelayAsync(UntilNext(_clock.UtcNow, _options.AtUtc), stop); }
            catch (OperationCanceledException) { return; }
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Daily historian check failed: {Message} - tried again tomorrow", ex.Message);
            }
        }
    }

    /// <summary>One check of every live loop source (tests call it directly). Returns the gap rows written.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var written = await RunCoreAsync(ct);
            LastResult = $"{written} gap row(s) recorded" + (_skippedSources > 0 ? $"; {_skippedSources} source(s) skipped" : "");
            LastError = null;
            return written;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = Traverse.IngestionService.Health.HealthText.Describe(ex);   // Task 6.1e: shown on /health
            throw;
        }
        finally
        {
            LastRunAt = _clock.UtcNow;
        }
    }

    /// <summary>Task 6.1e (/health): when the last run ended, what it recorded, and why it failed (null after a good one).</summary>
    public DateTimeOffset? LastRunAt { get; private set; }
    public string? LastResult { get; private set; }
    public string? LastError { get; private set; }
    private int _skippedSources;

    private async Task<int> RunCoreAsync(CancellationToken ct)
    {
        _skippedSources = 0;
        var (from, to) = ReconcileRules.Range(_clock.UtcNow.ToUnixTimeMilliseconds(), _options.Days);
        var active = (await _registry.LoopsAsync(ct)).Where(l => l.IsActive).Select(l => l.LoopId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var written = 0;
        foreach (var source in await _sources.ActiveAsync(ct))
        {
            try
            {
                var feeds = await _feeds.LastEmittedAsync(source.SourceId, ct);
                var loops = feeds.Keys.Where(active.Contains).Order().ToList();
                written += await CheckSourceAsync(source, loops, feeds, from, to, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _skippedSources++;
                _log.LogWarning(ex, "Daily historian check: source {Source} skipped: {Message}", source.SourceId, ex.Message);
            }
        }
        _log.LogInformation("Daily historian check: {Rows} gap row(s) recorded for {From:u} to {To:u}", written,
            DateTimeOffset.FromUnixTimeMilliseconds(from), DateTimeOffset.FromUnixTimeMilliseconds(to));
        return written;
    }

    private async Task<int> CheckSourceAsync(ReconcileSource source, List<string> loops,
        IReadOnlyDictionary<string, long> feeds, long from, long to, CancellationToken ct)
    {
        var expected = 3600 / Math.Max(1, source.GridSeconds);
        var missing = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var onChange = new List<string>();
        foreach (var loop in loops)
        {
            try
            {
                // CHG-241: slots held per hour, from per-slot counts (12 h per statement), not rows.
                var counts = BackfillSlots.PerHour(
                    BackfillSlots.Occupied(await _ours.SlotCountsAsync(loop, from, to, source.GridSeconds, ct)), from, to, source.GridSeconds);
                if (!counts.Values.Any(c => c > 0)) continue;
                if (ReconcileRules.NeverFull(counts, expected)) { onChange.Add(loop); continue; }   // final review 5.3 #3
                missing[loop] = ReconcileRules.MissingHours(counts, from, to, expected);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("Daily historian check: loop {Loop} skipped, the historian count failed: {Message}", loop, ex.Message);
            }
        }
        if (onChange.Count > 0)
            _log.LogInformation("Daily historian check: {Count} loop(s) never reach the grid in any hour (stored on change), " +
                                "not checked: {Loops}", onChange.Count, string.Join(", ", onChange.Take(20)));
        if (missing.Count == 0) return 0;
        var existing = await _gaps.ListOverlappingAsync(source.SourceId, from, to, ct);
        var sourceWideRows = existing.Where(g => g.LoopId is null).ToList();
        // CHG-253: in each hour only the loops delivering at its start (WholeSourceLoops) make or count in a whole-source
        // row; a loop silent since before the hour, or with an OPEN or DISMISSED gap of its own there, does neither.
        var wide = ReconcileRules.SourceWideHours(missing, _gapOptions.SourceWideShare,
            h => WholeSourceLoops.Delivering(h, feeds, existing));
        var changes = new List<GapChange>();
        foreach (var (start, end) in ReconcileRules.Join(ReconcileRules.Uncovered(wide, sourceWideRows)))
            changes.Add(Change(source, null, start, end));
        foreach (var (loop, hours) in missing)
        {
            var own = existing.Where(g => g.LoopId is null || string.Equals(g.LoopId, loop, StringComparison.OrdinalIgnoreCase));
            var uncovered = ReconcileRules.Uncovered(hours.Where(h => !wide.Contains(h)), own);
            foreach (var (start, end) in ReconcileRules.Join(uncovered)) changes.Add(Change(source, loop, start, end));
        }
        await _gaps.ApplyAsync(changes, ct);
        return changes.Count;
    }

    private static GapChange Change(ReconcileSource source, string? loop, long start, long end) => GapChange.Open(new DataGap
    {
        GapId = Guid.NewGuid(), DataSourceId = source.SourceId, LoopId = loop, StartMs = start, EndMs = end,
        State = GapStates.Closed, Origin = GapOrigins.Reconcile,
    });
}
