using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.BackgroundServices;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>A DONE backfill whose episodes are still to rebuild: its mode, its analysis runs and the plan's marks.</summary>
public sealed record BackfillEpisodeWork(Guid BackfillId, string Mode, IReadOnlyList<Guid> RunIds, long FirstMarkMs, long LastMarkMs);

/// <summary>A loop and window kind the run recalculated, and its first recalculated window end.</summary>
public sealed record RecalculatedSeries(string LoopId, string WindowKind, DateTime FirstRecalculated);

/// <summary>What the rebuild of one backfill did. <see cref="Left"/> = loop / kinds left as they were (logged with the reason);
/// <see cref="Deferred"/> = loop / kinds not in step with the live service yet (the backfill stays pending). RECALCULATE_ALL
/// (Task 4.1b): <see cref="Deleted"/> = episodes without user actions removed; <see cref="KeptUserActions"/> = episodes kept
/// only for their user actions (an open one closed and marked <see cref="BackfillEpisodePlanner.NotSupportedReason"/>; a closed
/// one unchanged, so a repeated rebuild counts it again).</summary>
public sealed record BackfillEpisodeOutcome(int Created, int Extended, int Closed, int Left, int Deferred, int Deleted = 0, int KeptUserActions = 0);

/// <summary>CHG-235 (Task 4.1) - what the episode rebuild reads and writes (an interface so the tests run without a database).</summary>
public interface IBackfillEpisodeStore
{
    /// <summary>DONE was published for the backfill: its episodes are to rebuild (once; a backfill already rebuilt stays so).</summary>
    Task MarkPendingAsync(Guid backfillId, CancellationToken ct);
    Task<IReadOnlyList<BackfillEpisodeWork>> PendingAsync(CancellationToken ct);
    /// <summary>The rebuild finished (state DONE): the counts go on the backfill's runs (manifest episodes_*).</summary>
    Task MarkRebuiltAsync(Guid backfillId, string state, BackfillEpisodeOutcome outcome, CancellationToken ct);
    Task<IReadOnlyList<RecalculatedSeries>> RecalculatedSeriesAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct);
    /// <summary>The episodes of the loop and kind still open, or closed at or after <paramref name="closedFrom"/>, oldest first.</summary>
    Task<IReadOnlyList<StoredEpisode>> EpisodesAsync(string loopId, string windowKind, DateTime closedFrom, CancellationToken ct);
    /// <summary>The official rows of the loop and kind from <paramref name="from"/> on, in window-end order.</summary>
    Task<IReadOnlyList<EpisodeVerdictRow>> VerdictsAsync(string loopId, string windowKind, DateTime from, CancellationToken ct);
    /// <summary>The plan's writes in one transaction.</summary>
    Task ApplyAsync(string loopId, string windowKind, BackfillEpisodePlan plan, CancellationToken ct);
}

/// <summary>
/// CHG-235 (data-gap backfill, Tasks 4.1 / 4.1b) - rebuilds the episodes (event frames) of a recalculated range once the
/// backfill is DONE. The live frame service skips recalculated rows (purpose BACKFILL), so the episodes of a gap still show
/// it as unobservable; here every loop and window kind the run recalculated is replayed through the live lifecycle
/// (<see cref="BackfillEpisodePlanner"/>). FILL_GAPS: the stored episodes are extended or split, never deleted.
/// RECALCULATE_ALL (the default mode since the owner's decision of 28 Nov): the episodes are rebuilt as live would have built
/// them - those without user actions may also be merged or deleted; those with user actions are never deleted, and one the
/// results no longer support is kept (logged at Warning, counted in episodes_kept_user_actions): closed and marked when still
/// open, unchanged when already closed.
///
/// Live episodes keep flowing: each loop and kind is rewritten holding the gate the live service applies its verdicts
/// through (<see cref="EpisodeWriteGate"/>), and only when the stored rows end exactly at the window the live service applied
/// last; otherwise it waits for a later pass. Rows are read before the gate is taken, so a live verdict waits only for the
/// episode read and the write. A loop and kind still not in step Cplm:Backfill:EpisodeRebuildMaxWaitMinutes (60) after its
/// first wait is left as it is (counted in episodes_left, reason "not in step", logged once) and not retried.
///
/// The monitor (BackfillRecalcMonitor) marks a backfill pending when it publishes DONE and calls
/// <see cref="RebuildPendingAsync"/> on every pass; the counts go on the runs (manifest episodes_*) and into the log.
/// </summary>
public sealed class BackfillEpisodeRebuilder
{
    /// <summary>The longest window kind (24 h): the range starts this long before the first mark.</summary>
    public static readonly TimeSpan LongestWindow = TimeSpan.FromHours(24);
    /// <summary>A loop and kind whose rebuild fails this often in a row is left as it is.</summary>
    internal const int MaxAttempts = 5;
    private readonly IBackfillEpisodeStore _store;
    private readonly EpisodeWriteGate _gate;
    private readonly ILogger _logger;
    private readonly int _familyChangeWindows;
    private readonly TimeSpan _maxWait;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<(Guid Backfill, string Loop, string Kind), SeriesResult> _done = new();
    private readonly ConcurrentDictionary<(Guid Backfill, string Loop, string Kind), int> _failures = new();
    /// <summary>When each loop and kind first waited to be in step (the wait is bounded from there).</summary>
    private readonly ConcurrentDictionary<(Guid Backfill, string Loop, string Kind), DateTimeOffset> _waitingSince = new();

    public BackfillEpisodeRebuilder(IBackfillEpisodeStore store, EpisodeWriteGate gate, ILogger<BackfillEpisodeRebuilder> logger, IConfiguration config,
        IOptions<BackfillRecalcOptions> options)
        : this(store, gate, logger, CplmEventFrameService.FamilyChangeWindowsFrom(config),
            TimeSpan.FromMinutes(Math.Max(1, options.Value.EpisodeRebuildMaxWaitMinutes))) { }

    /// <param name="familyChangeWindows">The live service's Cplm:FamilyChangeWindows (the replay must debounce as live does).</param>
    /// <param name="maxWait">How long a loop and kind may wait to be in step (default: the option's default, 60 min).</param>
    internal BackfillEpisodeRebuilder(IBackfillEpisodeStore store, EpisodeWriteGate gate, ILogger logger, int familyChangeWindows,
        TimeSpan? maxWait = null, Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _gate = gate;
        _logger = logger;
        _familyChangeWindows = Math.Max(1, familyChangeWindows);
        _maxWait = maxWait ?? TimeSpan.FromMinutes(new BackfillRecalcOptions().EpisodeRebuildMaxWaitMinutes);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public Task MarkPendingAsync(Guid backfillId, CancellationToken ct) => _store.MarkPendingAsync(backfillId, ct);

    /// <summary>One pass over the DONE backfills whose episodes are not rebuilt yet; returns how many were finished.</summary>
    public async Task<int> RebuildPendingAsync(CancellationToken ct)
    {
        var finished = 0;
        foreach (var work in await _store.PendingAsync(ct))
        {
            var outcome = await RebuildAsync(work, ct);
            if (outcome.Deferred > 0)
            {
                _logger.LogDebug("Backfill {Backfill}: episodes of {Deferred} loop window(s) wait for the live episode service; retried on the next pass",
                    work.BackfillId, outcome.Deferred);
                continue;
            }
            await _store.MarkRebuiltAsync(work.BackfillId, "DONE", outcome, ct);
            Forget(work.BackfillId);
            _logger.LogInformation("Backfill {Backfill} ({Mode}): episodes rebuilt - {Created} created, {Extended} extended, {Closed} closed, {Deleted} deleted, {Kept} kept for their user actions; {Left} loop window(s) left as they were",
                work.BackfillId, BackfillGateRule.NormalizeMode(work.Mode), outcome.Created, outcome.Extended, outcome.Closed, outcome.Deleted,
                outcome.KeptUserActions, outcome.Left);
            finished++;
        }
        return finished;
    }

    /// <summary>Rebuilds the episodes of one backfill (loop / kinds already rebuilt by this process are not done again).</summary>
    public async Task<BackfillEpisodeOutcome> RebuildAsync(BackfillEpisodeWork work, CancellationToken ct)
    {
        // Task 4.1b: both modes are rebuilt (4.1 refused RECALCULATE_ALL; it is the default mode since 28 Nov)
        var recalculateAll = BackfillGateRule.NormalizeMode(work.Mode) == BackfillGateRule.RecalculateAll;
        var rangeStart = Utc(work.FirstMarkMs) - LongestWindow;
        var lastMark = Utc(work.LastMarkMs);
        var deferred = 0;
        foreach (var series in await _store.RecalculatedSeriesAsync(work.RunIds, work.FirstMarkMs, work.LastMarkMs, ct))
        {
            var key = (work.BackfillId, series.LoopId, series.WindowKind);
            if (_done.ContainsKey(key)) continue;
            SeriesResult result;
            try { result = await RebuildSeriesAsync(series, rangeStart, lastMark, recalculateAll, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var attempts = _failures.AddOrUpdate(key, 1, (_, n) => n + 1);
                if (attempts < MaxAttempts)
                {
                    _logger.LogWarning(ex, "Backfill {Backfill}: episodes of {Loop} ({Kind}) not rebuilt (attempt {Attempt} of {Max}); retried on the next pass",
                        work.BackfillId, series.LoopId, series.WindowKind, attempts, MaxAttempts);
                    deferred++;
                    continue;
                }
                _logger.LogError(ex, "Backfill {Backfill}: episodes of {Loop} ({Kind}) left as they are after {Max} failed attempts",
                    work.BackfillId, series.LoopId, series.WindowKind, MaxAttempts);
                result = SeriesResult.LeftAsIs;
            }
            if (result.Waiting)
            {
                if (!GiveUp(work.BackfillId, series, result.Why)) { deferred++; continue; }
                result = SeriesResult.LeftAsIs;
            }
            _waitingSince.TryRemove(key, out _);
            _done[key] = result;
        }
        var done = _done.Where(d => d.Key.Backfill == work.BackfillId).Select(d => d.Value).ToList();
        return new BackfillEpisodeOutcome(done.Sum(d => d.Created), done.Sum(d => d.Extended), done.Sum(d => d.Closed),
            done.Count(d => d.Left), deferred, done.Sum(d => d.Deleted), done.Sum(d => d.Kept));
    }

    private async Task<SeriesResult> RebuildSeriesAsync(RecalculatedSeries series, DateTime rangeStart, DateTime lastMark, bool recalculateAll,
        CancellationToken ct)
    {
        var (loop, kind, first) = (series.LoopId, series.WindowKind, series.FirstRecalculated);
        var seed = BackfillEpisodePlanner.SeedFrom(await _store.EpisodesAsync(loop, kind, rangeStart, ct), first);
        var rows = await _store.VerdictsAsync(loop, kind, seed, ct);
        return await _gate.RebuildAsync(loop, kind, async live =>
        {
            if (!BackfillEpisodePlanner.InStepWithLive(live, rows, seed))
            {
                var end = rows.Count == 0 ? "none" : rows[^1].Verdict.WindowEnd.ToString("o");
                return SeriesResult.Wait($"the live service is at {live.LatestApplied?.ToString("o") ?? "an unknown window"}, the stored results end at {end}");
            }
            var stored = await _store.EpisodesAsync(loop, kind, rangeStart, ct);
            if (BackfillEpisodePlanner.SeedFrom(stored, first) != seed)
                return SeriesResult.Wait("the episodes changed while the results were read");   // read again on the next pass
            var replayed = BackfillEpisodePlanner.Replay(rows.Select(r => r.Verdict), _familyChangeWindows);
            var plan = BackfillEpisodePlanner.Plan(stored, replayed, first, rangeStart, lastMark, recalculateAll);
            if (plan.Refused is not null)
            {
                _logger.LogWarning("Episodes of {Loop} ({Kind}) left as they are after the backfill: {Reason}", loop, kind, plan.Refused);
                return SeriesResult.LeftAsIs;
            }
            if (plan.HasWrites) await _store.ApplyAsync(loop, kind, plan, ct);
            foreach (var note in plan.Notes) _logger.LogInformation("Episodes of {Loop} ({Kind}): {Note}", loop, kind, note);
            foreach (var k in plan.Kept)
            {
                if (k.Before.State.ClosedAt is null)
                    _logger.LogWarning("Episodes of {Loop} ({Kind}): episode {Id} ({Family}, opened {Opened:o}) {Note}; closed at {Closed:o}, marked {Reason}",
                        loop, kind, k.Id, k.Before.State.Family, k.Before.State.OpenedAt, BackfillEpisodePlanner.KeptNote, k.Target.State.ClosedAt,
                        BackfillEpisodePlanner.NotSupportedReason);
                else   // ruling 28 Nov: an episode already closed keeps its own close; the mark is this line and the count
                    _logger.LogWarning("Episodes of {Loop} ({Kind}): episode {Id} ({Family}, opened {Opened:o}) {Note}; it stays closed at {Closed:o} ({CloseReason})",
                        loop, kind, k.Id, k.Before.State.Family, k.Before.State.OpenedAt, BackfillEpisodePlanner.KeptNote, k.Before.State.ClosedAt,
                        k.Before.State.CloseReason ?? "no close reason");
            }
            return new SeriesResult(plan.Created, plan.Extended, plan.Closed, Left: false, Waiting: false, Deleted: plan.Deleted, Kept: plan.KeptUserActions);
        }, ct);
    }

    /// <summary>A loop and kind not in step: the first wait is logged once; after the maximum wait it is given up (true), with
    /// one warning, and left as it is.</summary>
    private bool GiveUp(Guid backfillId, RecalculatedSeries series, string? why)
    {
        var key = (backfillId, series.LoopId, series.WindowKind);
        var now = _clock();
        if (_waitingSince.TryAdd(key, now))
            _logger.LogInformation("Backfill {Backfill}: episodes of {Loop} ({Kind}) wait to be in step with the live episode service ({Why}); retried on each pass for up to {Minutes} min",
                backfillId, series.LoopId, series.WindowKind, why, _maxWait.TotalMinutes);
        if (now - _waitingSince[key] < _maxWait) return false;
        _logger.LogWarning("Backfill {Backfill}: episodes of {Loop} ({Kind}) left as they are: not in step with the live episode service after {Minutes} min ({Why})",
            backfillId, series.LoopId, series.WindowKind, _maxWait.TotalMinutes, why);
        return true;
    }

    private void Forget(Guid backfillId)
    {
        foreach (var key in _done.Keys.Where(k => k.Backfill == backfillId).ToList()) _done.TryRemove(key, out _);
        foreach (var key in _failures.Keys.Where(k => k.Backfill == backfillId).ToList()) _failures.TryRemove(key, out _);
        foreach (var key in _waitingSince.Keys.Where(k => k.Backfill == backfillId).ToList()) _waitingSince.TryRemove(key, out _);
    }

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private sealed record SeriesResult(int Created, int Extended, int Closed, bool Left, bool Waiting, string? Why = null, int Deleted = 0, int Kept = 0)
    {
        public static SeriesResult Wait(string why) => new(0, 0, 0, Left: false, Waiting: true, why);
        public static readonly SeriesResult LeftAsIs = new(0, 0, 0, Left: true, Waiting: false);
    }
}
