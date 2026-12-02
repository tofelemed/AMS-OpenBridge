using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236 Task 5.2: waits for the OT data, then backfills each recorded gap automatically. Every
/// Gaps:CheckEveryMinutes:
/// <list type="number">
/// <item>LOADING gaps follow their run: DONE -> RECALCULATED; FAILED -> WAITING (tried again 15 min x attempt later, which
/// resumes the run; final review I4) until Gaps:MaxAutoAttempts runs of the gap have failed, then WAITING for a person
/// (notified once, never started automatically again); CANCELLED -> DISMISSED (a person stopped it).</item>
/// <item>A per-loop row a source-wide merge could not delete (it had been taken) is merged into the source-wide row.</item>
/// <item>Each due gap: a retired loop's gap is DISMISSED; a closed gap longer than one run is TOO_OLD. Otherwise
/// its range is counted on the OT side (the single active OT IoTDB source, or Gaps:OtSourceId). A gap that ended more
/// than Gaps:AutoMaxAgeHours ago becomes NOT_ON_OT (count 0) or TOO_OLD, with a notification. A ready gap (95 % of the
/// grid steps, or a count above zero unchanged since the previous check) joins this check's runs when the switch is on;
/// any other gap is WAITING with its count. A whole-source gap counts a sample of Gaps:SourceWideSampleLoops loops.</item>
/// <item>Open gaps (Gaps:BackfillOpenGaps): [start, now - 10 min), at most one run long, is loaded once the OT side holds
/// 95 % of it, and the start moves to that run's end once it has loaded. An open row never gets a run id or another state, so a source-wide
/// merge can always delete it (no orphan rows). The start also follows a person's Retry of the open gap (final review
/// I1), whatever the switches. CHG-243: when that load published nothing for the gap, the range it covered is kept as a
/// CLOSED row in NOT_ON_OT carrying the run id (AutoBackfillScheduler.NotOnOt.cs).</item>
/// <item>The ready gaps go into AUTO runs: gaps of one live source whose ranges overlap or lie at most 1 h apart share a
/// run (loops joined, the union of the ranges, at most Backfill:MaxSpanDays); every other gap gets a run of its own
/// (final review I3). The run register queues them behind any active run.</item>
/// </list>
/// Gaps:AutoEnabled=false (shipped) keeps everything but the run starts. Gaps:Enabled=false turns the check off.
/// </summary>
public sealed partial class AutoBackfillScheduler : BackgroundService
{
    public const string CreatedBy = "automatic";
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    /// <summary>An open gap's load is started only once it covers at least this much.</summary>
    private const long MinOpenLoadMs = 60_000;
    private static readonly long MinEndAgeMs = (long)BackfillOptions.MinEndAge.TotalMilliseconds;

    private readonly IDataGapStore _gaps;
    private readonly IBackfillRunStore _runs;
    private readonly IBackfillSourceFactory _sources;
    private readonly IBackfillRegistry _registry;
    private readonly IOtSourceCatalog _catalog;
    private readonly ILoopFeedState _feeds;
    private readonly IGapNotifier _notifier;
    private readonly IBackfillRunClock _clock;
    private readonly AutoBackfillOptions _options;
    private readonly GapOptions _gapOptions;
    private readonly BackfillOptions _backfill;
    private readonly ILogger<AutoBackfillScheduler> _log;

    public AutoBackfillScheduler(IDataGapStore gaps, IBackfillRunStore runs, IBackfillSourceFactory sources,
        IBackfillRegistry registry, IOtSourceCatalog catalog, ILoopFeedState feeds, IGapNotifier notifier,
        IBackfillRunClock clock,
        AutoBackfillOptions options, GapOptions gapOptions, BackfillOptions backfill, ILogger<AutoBackfillScheduler> log)
    {
        _gaps = gaps;
        _runs = runs;
        _sources = sources;
        _registry = registry;
        _catalog = catalog;
        _feeds = feeds;
        _notifier = notifier;
        _clock = clock;
        _options = options;
        _gapOptions = gapOptions;
        _backfill = backfill;
        _log = log;
    }

    private TimeSpan Interval => TimeSpan.FromMinutes(_options.CheckEveryMinutes);
    private long MaxSpanMs => _backfill.MaxSpanDays * 86_400_000L;
    private long MaxAgeMs => _options.AutoMaxAgeHours * 3_600_000L;
    /// <summary>The reason of a gap out of automatic attempts; such a gap is skipped (left to a person).</summary>
    private string OutOfAttempts => GapReasons.AttemptsExhausted(_options.MaxAutoAttempts);

    /// <summary>One check's view: the clock, the loop registry and the OT source (or why there is none).</summary>
    private sealed record Pass(DateTimeOffset Now, IReadOnlyList<RegistryLoop> Registry,
        IReadOnlyDictionary<string, RegistryLoop> ById, BackfillSource? Source, string? NoSource)
    {
        public long NowMs => Now.ToUnixTimeMilliseconds();
        /// <summary>ingestion.loop_state (loop -> last_emitted_ts_ms) per live source, read once per check.</summary>
        public Dictionary<Guid, IReadOnlyDictionary<string, long>> Feeds { get; } = new();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_gapOptions.Enabled)
        {
            _log.LogInformation("Data-gap check is off (Gaps:Enabled=false)");
            return;
        }
        _log.LogInformation("Data-gap check every {Minutes} min; automatic backfill {Switch}", _options.CheckEveryMinutes,
            _options.AutoEnabled ? "on" : "off (Gaps:AutoEnabled)");
        var delay = FirstCheckDelay;
        while (!stop.IsCancellationRequested)
        {
            try { await _clock.DelayAsync(delay, stop); }
            catch (OperationCanceledException) { return; }
            delay = Interval;
            try { await CheckOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Data-gap check failed: {Message} - tried again in {Minutes} min", ex.Message,
                    _options.CheckEveryMinutes);
            }
        }
    }

    /// <summary>One check (tests call it directly). Throws when the gap register or the loop registry cannot be read.</summary>
    public async Task CheckOnceAsync(CancellationToken ct)
    {
        try
        {
            await CheckCoreAsync(ct);
            LastError = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = Traverse.IngestionService.Health.HealthText.Describe(ex);   // Task 6.1e: shown on /health
            throw;
        }
        finally
        {
            LastPassAt = _clock.UtcNow;
        }
    }

    /// <summary>Task 6.1e (/health): when the last check ended, and why it failed (null after a good one).</summary>
    public DateTimeOffset? LastPassAt { get; private set; }
    public string? LastError { get; private set; }

    private async Task CheckCoreAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        // Merged first: following a run must not act on a row a merge replaced (review Important 2).
        await MergeReplacedAsync(ct);
        await FollowRunsAsync(now, ct);
        var due = await _gaps.ListDueAsync(now, ct);
        if (due.Count == 0) return;
        var registry = await _registry.LoopsAsync(ct);
        if (registry.Count == 0)
        {
            _log.LogWarning("Data-gap check skipped: the loop list is empty");
            return;
        }
        var (source, noSource) = await OpenOtSourceAsync(ct);
        var pass = new Pass(now, registry, registry.GroupBy(l => l.LoopId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase), source, noSource);

        var ready = new List<ReadyGap>();
        foreach (var gap in due)
        {
            try
            {
                if (await CheckGapAsync(gap, pass, ct) is { } r) ready.Add(r);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Data gap {GapId} ({Loop}) could not be checked: {Message}", gap.GapId, LoopName(gap),
                    ex.Message);
            }
        }
        if (ready.Count > 0) await StartRunsAsync(ready, pass, ct);
    }

    private async Task<ReadyGap?> CheckGapAsync(DataGap gap, Pass pass, CancellationToken ct)
    {
        var open = gap.EndMs is null;
        if (gap.LoopId is { } loopId && pass.ById.TryGetValue(loopId, out var known) && !known.IsActive)
        {
            await WriteAsync(gap, gap with { State = GapStates.Dismissed, Reason = GapReasons.LoopRetired, NextCheckAt = null }, ct);
            return null;
        }
        if (gap.Reason == OutOfAttempts) return null;   // left to a person (Task 5.4's Retry)
        if (gap.Reason == GapReasons.MergedAway) return null;   // waits for its source-wide row, then is merged into it

        // The run that last carried this gap: wait while it is active. A gap that never had a run of its own (only the
        // loads of its open part, which leave backfill_id unset: automatic, or a person's Retry of the open gap, final
        // review I1) starts again where such a run that has loaded ended - whatever the switches.
        var last = await _runs.LatestForGapAsync(gap.GapId, ct);
        if (last is not null && BackfillStates.IsActive(last.State)) return null;
        if (gap.BackfillId is null && last is { State: BackfillStates.Loaded or BackfillStates.Recalculating or BackfillStates.Done }
            && last.ToMs > gap.StartMs)
        {
            if (gap.EndMs is { } end && last.ToMs >= end)
            {
                await WriteAsync(gap, gap with
                {
                    State = last.State == BackfillStates.Done ? GapStates.Recalculated : GapStates.Loading,
                    BackfillId = last.BackfillId, Reason = null, NextCheckAt = null,
                }, ct);
                return null;
            }
            // CHG-243: decided before the start moves (a failed read leaves the row as it was, checked again next time).
            var notOnOt = open ? await NotOnOtPartAsync(gap, last, ct) : null;
            var moved = gap with { StartMs = last.ToMs, OtCountLast = null, OtChecks = 0 };
            if (!await WriteAsync(gap, moved, ct)) return null;
            if (notOnOt is not null) await RecordNotOnOtAsync(notOnOt, ct);
            gap = moved;
        }
        if (open && !(_options.AutoEnabled && _options.BackfillOpenGaps)) return null;
        // Final review I4: an open row has no next check of its own, so its last failed run sets the wait.
        if (open && last is { State: BackfillStates.Failed, FinishedAt: { } failedAt } && pass.Now.UtcDateTime
            < failedAt + AutoBackfillRules.RetryDelay(await _runs.CountFailedForGapAsync(gap.GapId, ct)))
            return null;

        if (!open && gap.EndMs!.Value - gap.StartMs > MaxSpanMs)
        {
            await EndAsync(gap, GapStates.TooOld, GapReasons.TooLong(_backfill.MaxSpanDays), GapNotices.TooLong, ct);
            return null;
        }
        var from = gap.StartMs;
        var to = open ? pass.NowMs - MinEndAgeMs : gap.EndMs!.Value;
        // An open gap longer than one run waits for a person too: once it closes it is TOO_OLD, with a notification.
        if (open && (to - from < MinOpenLoadMs || to - from > MaxSpanMs)) return null;

        var (count, expected, loopIds, cannot) = await CountAsync(gap, from, to, pass, ct);
        if (!open && pass.NowMs - gap.EndMs!.Value > MaxAgeMs)
        {
            var known0 = count ?? gap.OtCountLast;
            if (known0 == 0) await EndAsync(gap with { OtCountLast = 0 }, GapStates.NotOnOt, GapReasons.NotOnOt, GapNotices.NotOnOt, ct);
            else await EndAsync(gap with { OtCountLast = known0 }, GapStates.TooOld,
                GapReasons.TooOld(_options.AutoMaxAgeHours), GapNotices.TooOld, ct);
            return null;
        }
        if (open)   // only the share rule (the range grows at every check), and the row is not written
        {
            if (count is not { } n || !AutoBackfillRules.IsReady(n, expected, null, _options.StartShare)) return null;
            return await OutOfAttemptsAsync(gap, gap, ct) ? null : new ReadyGap(gap, gap.State, loopIds, from, to);
        }

        var nextCheck = (pass.Now + Interval).UtcDateTime;
        if (count is not { } c)
        {
            await WriteAsync(gap, gap with { State = GapStates.Waiting, Reason = cannot, NextCheckAt = nextCheck }, ct);
            return null;
        }
        var counted = gap with { OtCountLast = c, OtChecks = gap.OtChecks + 1 };
        var ready = AutoBackfillRules.IsReady(c, expected, gap.OtCountLast, _options.StartShare);
        if (ready && _options.AutoEnabled && to <= pass.NowMs - MinEndAgeMs)
            return await OutOfAttemptsAsync(gap, counted, ct) ? null : new ReadyGap(counted, gap.State, loopIds, from, to);
        await WriteAsync(gap, counted with
        {
            State = GapStates.Waiting, Reason = ready && !_options.AutoEnabled ? GapReasons.AutoOff : null,
            NextCheckAt = nextCheck,
        }, ct);
        return null;
    }

    /// <summary>The single active OT IoTDB source; with several, Gaps:OtSourceId (controller ruling). Null with the reason
    /// the gaps wait for (they are checked again: no failure).</summary>
    private async Task<(BackfillSource? Source, string? Reason)> OpenOtSourceAsync(CancellationToken ct)
    {
        var active = await _catalog.ActiveOtSourcesAsync(ct);
        Guid id;
        if (_options.OtSourceId is { } chosen && active.Contains(chosen)) id = chosen;
        else if (active.Count == 1) id = active[0];
        else
        {
            if (active.Count == 0) _log.LogWarning("Data gaps wait: there is no active OT IoTDB data source");
            else _log.LogWarning("Data gaps wait: {Count} OT IoTDB data sources are active - set Gaps:OtSourceId", active.Count);
            return (null, active.Count == 0 ? GapReasons.NoOtSource : GapReasons.SeveralOtSources);
        }
        try
        {
            if (await _sources.OpenAsync(id, ct) is { } source) return (source, null);
            _log.LogWarning("Data gaps wait: OT IoTDB data source {Id} is not a loop history source", id);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Data gaps wait: OT IoTDB data source {Id} cannot be opened: {Message}", id, ex.Message);
        }
        return (null, GapReasons.OtSourceUnavailable);
    }

    /// <summary>The OT count of the range with the grid steps expected, over the gap's loop or, for a whole-source gap, a
    /// sample of Gaps:SourceWideSampleLoops of its loops (coordinator ruling: about 30 OT queries, not 480 per check). The
    /// loop ids returned are every loadable loop: the run covers them all. A null count says why it could not be taken.
    /// CHG-253: a whole-source gap's loops are those delivering when it started (<see cref="WholeSourceLoops"/>), so a
    /// run grouping it with per-loop gaps gets only those besides the per-loop gaps' own loops.</summary>
    private async Task<(long? Count, long Expected, IReadOnlyList<string> LoopIds, string? Cannot)> CountAsync(
        DataGap gap, long from, long to, Pass pass, CancellationToken ct)
    {
        if (pass.Source is not { } source) return (null, 0, Array.Empty<string>(), pass.NoSource);
        var delivering = NoLoops;
        if (gap.LoopId is null)
        {
            if (!pass.Feeds.TryGetValue(gap.DataSourceId, out var feeds))
                pass.Feeds[gap.DataSourceId] = feeds = await _feeds.LastEmittedAsync(gap.DataSourceId, ct);
            delivering = await WholeSourceLoops.OfAsync(gap, _feeds, _gaps, ct, feeds);
        }
        var loops = AutoBackfillRules.LoopsOf(gap, pass.Registry, delivering);
        if (loops.Count == 0) return (null, 0, Array.Empty<string>(), GapReasons.NoDeliveringLoops);
        LoopSelection selection;
        try
        {
            selection = await BackfillPreviewer.ClassifyAsync(loops, pass.Registry, source, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)   // Task 1.2b: the OT device lookup of a ** pattern
        {
            _log.LogWarning("Data gap {GapId} ({Loop}): the OT device lookup failed: {Message}", gap.GapId, LoopName(gap), ex.Message);
            return (null, 0, Array.Empty<string>(), GapReasons.OtUnreadable);
        }
        if (selection.Loadable.Count == 0)
            return (null, 0, Array.Empty<string>(), selection.Skipped.FirstOrDefault()?.Reason ?? BackfillPreviewer.UnknownLoop);
        var sample = gap.LoopId is null
            ? AutoBackfillRules.Sample(selection.Loadable, _options.SourceWideSampleLoops, gap.GapId)
            : selection.Loadable;
        long count = 0, expected = 0;
        try
        {
            foreach (var loop in sample)
            {
                count += (await source.History.CountPerHourAsync(loop, from, to, ct)).Sum(h => (long)h.Count);
                expected += BackfillTime.Expected(from, to, source.SettingsOf(loop.LoopId).GridSeconds);   // Task 1.2e
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Data gap {GapId} ({Loop}): the OT IoTDB count failed: {Message}", gap.GapId, LoopName(gap), ex.Message);
            return (null, 0, Array.Empty<string>(), GapReasons.OtUnreadable);
        }
        return (count, expected, selection.Loadable.Select(l => l.LoopId).ToList(), null);
    }

    private async Task StartRunsAsync(IReadOnlyList<ReadyGap> ready, Pass pass, CancellationToken ct)
    {
        foreach (var plan in AutoBackfillRules.Group(ready, MaxSpanMs))
        {
            // Closed gaps wait for the run as LOADING; an open gap stays OPEN and run-less (see the class note).
            var closed = plan.Gaps.Where(g => g.Gap.EndMs is not null).ToList();
            Guid id;
            try
            {
                var started = await _runs.TryStartAsync(new NewBackfillRun(pass.Source!.DataSourceId, plan.LoopIds,
                    plan.FromMs, plan.ToMs, BackfillTriggers.Auto, CreatedBy, plan.Gaps.Select(g => g.Gap.GapId).ToList(),
                    _backfill.RecalcMode), ct);
                id = started.BackfillId ?? throw new InvalidOperationException("the run register refused it");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("Automatic backfill of {Gaps} gap(s) could not be queued: {Message} - tried again at the next check",
                    plan.Gaps.Count, ex.Message);
                foreach (var g in closed)
                    await _gaps.UpdateAsync(g.Gap with { State = GapStates.Waiting, NextCheckAt = (pass.Now + Interval).UtcDateTime },
                        g.ExpectedState, ct);
                continue;
            }
            var linked = plan.Gaps.Count - closed.Count;   // open gaps follow the run by its gap ids
            foreach (var g in closed)
                if (await _gaps.UpdateAsync(g.Gap with { State = GapStates.Loading, BackfillId = id, Reason = null, NextCheckAt = null },
                        g.ExpectedState, ct)) linked++;
            if (linked == 0)
            {
                // Final review M4: a Retry or Dismiss took every gap of the run meanwhile: nothing waits for it.
                await _runs.TryCancelAsync(id, ct);
                continue;
            }
            _log.LogInformation("Automatic backfill {Id} queued: {Loops} loop(s) from {From:o} to {To:o} for {Gaps} gap(s)", id,
                plan.LoopIds.Length, DateTimeOffset.FromUnixTimeMilliseconds(plan.FromMs),
                DateTimeOffset.FromUnixTimeMilliseconds(plan.ToMs), plan.Gaps.Count);
        }
    }

    /// <summary>LOADING gaps follow the run they wait for.</summary>
    private async Task FollowRunsAsync(DateTimeOffset now, CancellationToken ct)
    {
        foreach (var gap in await _gaps.ListByStateAsync(GapStates.Loading, ct))
        {
            var run = gap.BackfillId is { } id ? await _runs.GetAsync(id, ct) : null;
            var failed = run is { State: BackfillStates.Failed } ? await _runs.CountFailedForGapAsync(gap.GapId, ct) : 0;
            var outOfAttempts = failed > 0 && failed >= _options.MaxAutoAttempts;
            var next = run switch
            {
                null => gap with { State = GapStates.Waiting, Reason = GapReasons.RunGone, NextCheckAt = null },
                { State: BackfillStates.Done } => gap with { State = GapStates.Recalculated, Reason = run.Error, NextCheckAt = null },
                { State: BackfillStates.Failed } when outOfAttempts => gap with
                {
                    State = GapStates.Waiting, Reason = OutOfAttempts, NextCheckAt = null,
                },
                { State: BackfillStates.Failed } => gap with
                {
                    State = GapStates.Waiting, Reason = GapReasons.RunFailed(run.Error),
                    NextCheckAt = (now + AutoBackfillRules.RetryDelay(failed)).UtcDateTime,   // final review I4
                },
                { State: BackfillStates.Cancelled } => gap with
                {
                    State = GapStates.Dismissed, Reason = GapReasons.RunCancelled, NextCheckAt = null,
                },
                _ => null,
            };
            if (next is null || !await _gaps.UpdateAsync(next, GapStates.Loading, ct)) continue;
            _log.LogInformation("Data gap {GapId} ({Loop}): automatic backfill {Run} is {RunState}, the gap is {State}",
                gap.GapId, LoopName(gap), gap.BackfillId, run?.State ?? "gone", next.State);
            if (outOfAttempts) await NotifyAsync(next, GapNotices.AutoFailed, ct);
        }
    }

    /// <summary>Per-loop rows a source-wide merge replaced while they were taken: merged into the source-wide row (union
    /// of the ranges; the runs keep their gap ids), instead of being left open with nobody to close them.</summary>
    private async Task MergeReplacedAsync(CancellationToken ct)
    {
        foreach (var row in await _gaps.ListMergedAwayAsync(ct))
        {
            if (await _gaps.MergeIntoSourceWideAsync(row, ct))
                _log.LogInformation("Data gap {GapId} ({Loop}) merged into the whole-source gap of its source", row.GapId, row.LoopId);
            else
                _log.LogWarning("Data gap {GapId} ({Loop}) was replaced by a whole-source gap that is not recorded yet; tried " +
                    "again at the next check", row.GapId, row.LoopId);
        }
    }

    /// <summary>An end state (TOO_OLD, NOT_ON_OT) with its reason; notified once, when the write lands.</summary>
    private async Task EndAsync(DataGap gap, string state, string reason, string notice, CancellationToken ct)
    {
        var ended = gap with { State = state, Reason = reason, NextCheckAt = null };
        if (await WriteAsync(gap, ended, ct)) await NotifyAsync(ended, notice, ct);
    }

    /// <summary>Gaps:MaxAutoAttempts FAILED runs already carry the gap (any trigger): no automatic run starts. The gap is
    /// marked from <paramref name="basis"/> (a closed one WAITING, an open one keeps its state so a merge can still delete
    /// it) and notified once: the mark makes later checks skip it.</summary>
    private async Task<bool> OutOfAttemptsAsync(DataGap gap, DataGap basis, CancellationToken ct)
    {
        if (await _runs.CountFailedForGapAsync(gap.GapId, ct) < _options.MaxAutoAttempts) return false;
        var marked = basis with
        {
            State = gap.EndMs is null ? gap.State : GapStates.Waiting, Reason = OutOfAttempts, NextCheckAt = null,
        };
        if (await WriteAsync(gap, marked, ct)) await NotifyAsync(marked, GapNotices.AutoFailed, ct);
        return true;
    }

    private async Task NotifyAsync(DataGap gap, string notice, CancellationToken ct)
    {
        try { await _notifier.NotifyAsync(gap, notice, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Data gap {GapId}: the notification failed: {Message}", gap.GapId, ex.Message);
        }
    }

    /// <summary>Compare-and-set on the state the row was read in.</summary>
    private Task<bool> WriteAsync(DataGap read, DataGap updated, CancellationToken ct) =>
        _gaps.UpdateAsync(updated, read.State, ct);

    private static string LoopName(DataGap gap) => gap.LoopId ?? "all loops";

    private static readonly IReadOnlySet<string> NoLoops = new HashSet<string>();
}
