namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228: the VERIFYING -> LOADED step, shared by <see cref="BackfillRunner"/> (MANUAL and AUTO runs) and
/// <see cref="LateSampleRouter"/> (LATE_LIVE runs, Task 1.7). Poll our historian until every loaded hour holds what it
/// held before plus what was published (per hour, not in total; timeout Backfill:VerifyTimeoutMinutes -> FAILED), run
/// the rollup hook per loop, publish the LOADED run event, then set LOADED. Announce first, then LOADED (controller
/// ruling): a crash in between leaves VERIFYING, the restart verifies and announces again, and cplm-api submits once
/// per backfill id. A read error while polling (IoTDB, Postgres, an HTTP timeout, the loop registry) only means "not
/// confirmed yet": the deadline is the one thing that fails a run here. Stateless.
/// </summary>
public sealed class BackfillVerifier
{
    public const string NotConfirmed = "historian did not confirm the load";
    /// <summary>CHG-228 final review I2: the DONE note of an AUTO or LATE_LIVE run that published nothing.</summary>
    public const string NothingToLoad = "nothing to load";

    private readonly IBackfillRunStore _store;
    private readonly IHistorianPresence _ours;
    private readonly IRollupRebuilder _rollup;
    private readonly IBackfillRunClock _clock;
    private readonly BackfillOptions _options;
    private readonly ILogger _log;

    public BackfillVerifier(IBackfillRunStore store, IHistorianPresence ours, IRollupRebuilder rollup,
        IBackfillRunClock clock, BackfillOptions options, ILogger log)
    {
        _store = store;
        _ours = ours;
        _rollup = rollup;
        _clock = clock;
        _options = options;
        _log = log;
    }

    /// <summary>Drives a run that is in VERIFYING. True when it reached LOADED; false when it left VERIFYING meanwhile
    /// (cancelled, or cplm-api already answered), when the historian never confirmed before the deadline (then it is
    /// FAILED here), or when LOADED could not be stored after the announcement (then it stays VERIFYING, and the next
    /// pass verifies and announces again). A failed announcement throws. Our counts are read per hour bucket of
    /// <c>GROUP BY ([countFromMs, countToMs), 1h)</c>, so the run's hour rows must be keyed on those buckets.</summary>
    /// <param name="loopIds">The loops the LOADED event names.</param>
    /// <param name="published">The run's total, carried by the event.</param>
    public Task<bool> VerifyAndAnnounceAsync(BackfillRunRow row, IReadOnlyList<string> loopIds, long published,
        IBackfillPublisher publisher, long countFromMs, long countToMs, CancellationToken ct) =>
        VerifyAndAnnounceAsync(row, _ => Task.FromResult(loopIds), published, publisher, countFromMs, countToMs, ct);

    /// <param name="loopIdsAsync">Read once the counts match. CHG-228 final review I4: an error there (the loop registry
    /// while cplm-api restarts) counts as "not confirmed yet", never as a failure of a run whose data is loaded.</param>
    public async Task<bool> VerifyAndAnnounceAsync(BackfillRunRow row,
        Func<CancellationToken, Task<IReadOnlyList<string>>> loopIdsAsync, long published, IBackfillPublisher publisher,
        long countFromMs, long countToMs, CancellationToken ct)
    {
        var id = row.BackfillId;
        IReadOnlyList<BackfillRunHour>? hours = null;
        IReadOnlyList<string> loopIds;
        var deadline = _clock.UtcNow + TimeSpan.FromMinutes(_options.VerifyTimeoutMinutes);
        while (true)
        {
            try
            {
                hours ??= await _store.ListHoursAsync(id, ct);
                if (await ConfirmedAsync(hours, countFromMs, countToMs, ct))
                {
                    loopIds = await AnnouncedLoopsAsync(row, hours, await loopIdsAsync(ct), published, ct);
                    break;
                }
                if (await LeftAsync(id, ct)) return false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)   // an HttpClient timeout is an OCE too
            {
                _log.LogWarning("Backfill {Id}: the historian check failed ({Message}); retrying until the deadline",
                    id, ex.Message);
            }
            if (_clock.UtcNow >= deadline)
            {
                await _store.TryTransitionAsync(id, BackfillStates.Verifying, BackfillStates.Failed, NotConfirmed, ct);
                return false;
            }
            await _clock.DelayAsync(TimeSpan.FromSeconds(_options.VerifyPollSeconds), ct);
        }

        foreach (var loopId in hours!.Select(h => h.LoopId).Distinct(StringComparer.Ordinal))   // set: the loop broke on confirmed
            await _rollup.RebuildAsync(loopId, row.FromMs, row.ToMs, ct);
        if (await LeftAsync(id, ct)) return false;   // cancelled meanwhile: announce nothing

        try
        {
            await publisher.PublishRunEventAsync(new BackfillRunEvent(id, BackfillStates.Loaded, loopIds, row.FromMs,
                row.ToMs, row.Mode, published, "ingestion", _clock.UtcNow), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The data is in, but nothing will recalculate it yet. The runner fails the run (a new start of the same
            // request takes over every loaded hour and announces again); the late-sample router retries to its deadline.
            throw new InvalidOperationException(
                "The load is complete, but the recalculation could not be started: " + ex.Message, ex);
        }
        // Not cancellable: the event is out, so the state must follow it even if the host is stopping.
        try
        {
            if (await _store.TryTransitionAsync(id, BackfillStates.Verifying, BackfillStates.Loaded, null, CancellationToken.None))
                return true;
            _log.LogWarning("Backfill {Id} was announced as loaded but left VERIFYING meanwhile (cancelled, or cplm-api already answered)", id);
        }
        catch (Exception ex)
        {
            // Not FAILED: the recalculation is under way. The run stays VERIFYING and is announced again (idempotent).
            _log.LogWarning("Backfill {Id} was announced, but LOADED could not be stored ({Message}); it stays VERIFYING",
                id, ex.Message);
        }
        return false;
    }

    /// <summary>CHG-228 Task 1.2g: the loops the LOADED event names. A MANUAL run names all of them (a person asked).
    /// An AUTO or LATE_LIVE run names the union of (a) the loops that published a sample in the run (they have hour rows)
    /// and (b) the loops it shares with a FAILED run that published in the range (<see cref="EndIfNothingLoadedAsync"/>:
    /// that run's data may be in our historian with no recalculation), whatever the run's size. Loops whose samples we
    /// already held are not named, by design. The register keeps the full list; only the event narrows. If the union
    /// finds no loop (a register gap), all loops are named with a warning: a needless recalculation is safe, a missed
    /// one is not.</summary>
    private async Task<IReadOnlyList<string>> AnnouncedLoopsAsync(BackfillRunRow row, IReadOnlyList<BackfillRunHour> hours,
        IReadOnlyList<string> loopIds, long published, CancellationToken ct)
    {
        if (row.Trigger is not (BackfillTriggers.Auto or BackfillTriggers.LateLive)) return loopIds;
        var keep = hours.Where(h => h.Published > 0).Select(h => h.LoopId).ToHashSet(StringComparer.Ordinal);
        keep.UnionWith(await _store.FailedLoadSharedLoopsAsync(row.BackfillId, row.LoopIds, row.FromMs, row.ToMs, ct));
        var narrowed = loopIds.Where(keep.Contains).ToList();
        if (narrowed.Count == 0)
        {
            _log.LogWarning("Backfill {Id} ({Trigger}): published {Published} but no loop could be matched to the run's loops; " +
                            "all {InRun} loop(s) announced for recalculation", row.BackfillId, row.Trigger, published, loopIds.Count);
            return loopIds;
        }
        _log.LogInformation("Backfill {Id} ({Trigger}): {InRun} loop(s) in the run, {Announced} announced for recalculation",
            row.BackfillId, row.Trigger, loopIds.Count, narrowed.Count);
        return narrowed;
    }

    /// <summary>CHG-228 final review I2: an AUTO or LATE_LIVE run that published nothing ends DONE with the note
    /// <see cref="NothingToLoad"/> and announces nothing, so no recalculation follows (a gateway re-flush or a redelivery
    /// of samples we hold). A MANUAL run still announces LOADED: a person asked for the recalculation. Final re-review
    /// N1: so does a run whose loops and range overlap a FAILED run that published samples (it may have failed in
    /// VERIFYING after its data landed, and nothing recalculated it). True when the run was ended here.</summary>
    public async Task<bool> EndIfNothingLoadedAsync(BackfillRunRow row, long published, CancellationToken ct)
    {
        if (published > 0 || row.Trigger is not (BackfillTriggers.Auto or BackfillTriggers.LateLive)) return false;
        if ((await _store.FailedLoadSharedLoopsAsync(row.BackfillId, row.LoopIds, row.FromMs, row.ToMs, ct)).Count > 0)
        {
            _log.LogInformation("Backfill {Id} ({Trigger}) loaded nothing new, but an earlier failed run loaded part of its " +
                                "range: announced so the recalculation follows", row.BackfillId, row.Trigger);
            return false;
        }
        var ended = await _store.TryTransitionAsync(row.BackfillId, BackfillStates.Verifying, BackfillStates.Done,
            NothingToLoad, ct);
        if (ended) _log.LogInformation("Backfill {Id} ({Trigger}) found nothing to load: done, no recalculation", row.BackfillId, row.Trigger);
        return ended;
    }

    private async Task<bool> ConfirmedAsync(IReadOnlyList<BackfillRunHour> hours, long countFromMs, long countToMs,
        CancellationToken ct)
    {
        foreach (var loop in hours.GroupBy(h => h.LoopId, StringComparer.Ordinal))
        {
            var counts = await _ours.CountPerHourAsync(loop.Key, countFromMs, countToMs, ct);
            if (loop.Any(h => counts.GetValueOrDefault(h.HourMs) < h.Target)) return false;
        }
        return true;
    }

    private async Task<bool> LeftAsync(Guid id, CancellationToken ct) =>
        await _store.GetStateAsync(id, ct) != BackfillStates.Verifying;
}
