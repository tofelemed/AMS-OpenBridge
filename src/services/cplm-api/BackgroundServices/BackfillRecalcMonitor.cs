using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;

namespace Traverse.CplmApi.BackgroundServices;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - follows the bounded recalculation jobs of every open backfill (consumers instance
/// only). Every 30 s it reads each running job's state from Flink (GET /jobs/{id}, CplmRecomputeService's own client):
///   FINISHED -> the gate-results topic's end offsets are snapshotted and kept on the run (the job's records all lie below
///               them: the sink flushes on finish); the backfill's next segment / chunk is submitted (CHG-233 3.4b: a
///               segment longer than Cplm:Backfill:MaxMarkHoursPerJob runs as several chunks, one after another; the counts
///               and days below are taken over every chunk's run). When none is left, DONE waits
///               until the in-process result consumer has processed past every run's snapshot (GateResultsPositions) -
///               the job's rows reach analytics.cplm_gate_results only through it - then results_updated is counted in SQL
///               (rows carrying the runs' analysis_run_id), the plant days of the PLANNED target window ends get
///               cplm_kpi_day_invalidation rows, and DONE is published (origin cplm-api). After
///               Cplm:Backfill:CompletionTimeoutMinutes DONE goes out anyway, with the counts so far and the note
///               "some results were still arriving";
///   ARCHIVED (gone from Flink's cache) -> the same snapshot and wait, then the job's stored rows decide FINISHED / FAILED;
///   FAILED / CANCELED, refused, or never handed to Flink within 30 min -> the planned days are invalidated and FAILED is
///               published.
/// The analysis runs are then closed (manifest recalc_closed). Technical detail stays in the log and the run's error column;
/// the event's error text is for the backfill panel. A pass that hits a database or Kafka error is repeated on the next pass.
/// CHG-235 (Task 4.1): once DONE is published the backfill's episodes are marked to rebuild, and every pass rebuilds the
/// pending ones (BackfillEpisodeRebuilder; the counts go on the runs, never on the run event). FAILED rebuilds nothing.
/// Final-review fixes (CHG-233):
///   B-I1  one recalculation at a time across backfills: after the pass over the active backfills, when none is left open the
///         oldest queued backfill (BackfillRecalcQueue, by LOADED time) is planned and its first part submitted;
///   (b)   a job still running Cplm:Backfill:JobTimeoutMinutes (180) after its submission is cancelled through the Flink
///         client, its run marked FAILED, FAILED published ("took too long") and the next queued backfill started;
///   B-I2  a clean DONE whose runs changed no row (every recalculated row equal to the stored one) invalidates no plant day.
/// CHG-242 (v2.10.2): when the result consumer kept rows of the backfill's runs for assumed historian quality, DONE carries
/// one plain sentence saying how many and why (BackfillGateRule.KeptNote), after any other note; kept rows change no day.
/// </summary>
public sealed class BackfillRecalcMonitor : BackgroundService
{
    /// <summary>The jar upload and the job-graph build can each take minutes (6-minute client ceiling).</summary>
    internal static readonly TimeSpan NeverSubmittedAfter = TimeSpan.FromMinutes(30);
    public const string StillArriving = "some results were still arriving";
    public const string DidNotFinish = "The recalculation did not finish.";
    public const string NotStarted = "The recalculation could not be started.";
    /// <summary>Final-review minor (b): the backfill panel's text for a job stopped at the time limit.</summary>
    public const string TookTooLong = "The recalculation took too long and was stopped.";
    /// <summary>The run's own error column for that job (technical, for the log and the analysis run).</summary>
    public const string JobTimedOut = "cancelled: ran past Cplm:Backfill:JobTimeoutMinutes";
    private readonly ILogger<BackfillRecalcMonitor> _logger;
    private readonly BackfillRecalcOptions _options;
    private readonly IBackfillRecalcStore _store;
    private readonly ICplmRecomputeService _recompute;
    private readonly BackfillRecalcStarter _starter;
    private readonly PlantClock _clock;
    private readonly IGateResultsEndOffsets _endOffsets;
    private readonly GateResultsPositions _positions;
    private readonly BackfillEpisodeRebuilder? _episodes;
    private readonly BackfillRecalcHealth? _health;
    private readonly BackfillGateStats? _gateStats;
    /// <summary>Backfills whose last segment has been submitted (no replan while DONE waits for the result consumer).</summary>
    private readonly ConcurrentDictionary<Guid, byte> _allSubmitted = new();

    /// <param name="episodes">CHG-235 (Task 4.1): the episode rebuild after DONE (null = episodes are not rebuilt).</param>
    /// <param name="gateStats">CHG-242: the result consumer's per-run tally of rows kept for assumed quality (null = no note).</param>
    public BackfillRecalcMonitor(ILogger<BackfillRecalcMonitor> logger, IOptions<BackfillRecalcOptions> options, IBackfillRecalcStore store,
        ICplmRecomputeService recompute, BackfillRecalcStarter starter, PlantClock clock, IGateResultsEndOffsets endOffsets,
        GateResultsPositions positions, BackfillEpisodeRebuilder? episodes = null, BackfillRecalcHealth? health = null,
        BackfillGateStats? gateStats = null)
    {
        _gateStats = gateStats;
        _health = health;
        _episodes = episodes;
        _logger = logger;
        _options = options.Value;
        _store = store;
        _recompute = recompute;
        _starter = starter;
        _clock = clock;
        _endOffsets = endOffsets;
        _positions = positions;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!_options.Enabled) return;
        var period = TimeSpan.FromSeconds(Math.Max(5, _options.PollSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(DateTimeOffset.UtcNow, stoppingToken); }
            catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _health?.OnError(ex); _logger.LogWarning(ex, "Backfill recalculation pass failed; the next pass repeats it"); }
            try { await Task.Delay(period, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass over the open backfills (tests call it). Returns how many were finished (DONE or FAILED published).</summary>
    public async Task<int> TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        var finished = 0;
        var open = await _store.OpenRunsAsync(ct);
        foreach (var marker in BackfillRecalcQueue.StaleMarkers(open))
            await _store.MarkRunAsync(marker.AnalysisRunId, BackfillRecalcQueue.StartedState, null, ct);
        foreach (var runs in BackfillRecalcQueue.Active(open))
        {
            try
            {
                if (await AdvanceAsync(runs, now, ct)) finished++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _health?.OnError(ex);
                _logger.LogWarning(ex, "Backfill {Backfill}: recalculation not advanced; retried on the next pass", runs[0].Info.BackfillId);
            }
        }
        // B-I1: the next queued backfill, once no backfill job runs or drains (read again: one finished above is closed now)
        try
        {
            if (await StartQueuedAsync(now, ct)) finished++;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _health?.OnError(ex);
            _logger.LogWarning(ex, "Queued backfill recalculation not started; retried on the next pass");
        }
        if (_episodes is not null)
        {
            try { await _episodes.RebuildPendingAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _health?.OnError(ex);
                _logger.LogWarning(ex, "Backfill episode rebuild pass failed; the next pass repeats it");
            }
        }
        _health?.OnPass(now);   // /health: the monitor's last pass
        return finished;
    }

    private async Task<bool> AdvanceAsync(List<BackfillRunRow> runs, DateTimeOffset now, CancellationToken ct)
    {
        var backfill = runs[0].Info.BackfillId;
        for (var i = 0; i < runs.Count; i++) runs[i] = await RefreshAsync(runs[i], now, ct);
        if (runs.Any(r => !r.Terminal)) return false;

        var failed = runs.Where(r => !r.Succeeded).ToList();
        if (failed.Count > 0)
        {
            _logger.LogWarning("Backfill {Backfill}: recalculation failed - {Parts}", backfill,
                string.Join("; ", failed.Select(r => $"segment {r.Segment} chunk {r.Chunk} {r.State}{(string.IsNullOrWhiteSpace(r.Error) ? "" : ": " + r.Error)}")));
            return await FinishAsync(runs, now, ct, failed.Any(r => r.Error == JobTimedOut) ? TookTooLong : DidNotFinish);
        }

        if (!_allSubmitted.ContainsKey(backfill))
        {
            var plan = await _starter.PlanAsync(runs[0].Info, ct, runs[0].MaxLoopsPerJob ?? 0, runs[0].EvidenceEnabled ?? true,
                runs[0].PeerBatches, runs[0].PeerBatches is null, sendGap: runs[0].GapFromMs is not null);
            try
            {
                if (await _starter.SubmitNextAsync(plan, runs.Select(r => r.Part).ToHashSet(), ct) is not null) return false;
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Backfill {Backfill}: the next part of the recalculation could not be started", backfill);
                return await FinishAsync(runs, now, ct, NotStarted);
            }
            _allSubmitted[backfill] = 0;
        }

        // every job has finished: wait until the result consumer has stored what they wrote
        for (var i = 0; i < runs.Count; i++)
            if (runs[i].ResultEndOffsets is null) runs[i] = await SnapshotAsync(runs[i], now, ct);   // marked FINISHED elsewhere
        var target = runs.SelectMany(r => r.ResultEndOffsets!).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Max(e => e.Value));
        if (GateResultsPositions.Passed(target, _positions.Processed())) return await FinishAsync(runs, now, ct, null);
        var finishedAt = DateTimeOffset.FromUnixTimeMilliseconds(runs.Max(r => r.FinishedSeenMs ?? now.ToUnixTimeMilliseconds()));
        if (now - finishedAt < TimeSpan.FromMinutes(Math.Max(1, _options.CompletionTimeoutMinutes))) return false;
        _logger.LogWarning("Backfill {Backfill}: the result consumer has not stored every recalculated row {Minutes} min after the last job finished (end offsets {Target}, processed {Processed}); DONE with the rows stored so far",
            backfill, _options.CompletionTimeoutMinutes, string.Join(",", target.OrderBy(t => t.Key).Select(t => $"{t.Key}:{t.Value}")),
            string.Join(",", _positions.Processed().OrderBy(p => p.Key).Select(p => $"{p.Key}:{p.Value}")));
        return await FinishAsync(runs, now, ct, null, StillArriving);
    }

    /// <summary>The run with its Flink outcome stored (unchanged while the job runs or Flink cannot be read).</summary>
    private async Task<BackfillRunRow> RefreshAsync(BackfillRunRow run, DateTimeOffset now, CancellationToken ct)
    {
        if (run.Terminal) return run;
        if (run.FlinkJobId is null)
        {
            if (now - run.CreatedAt < NeverSubmittedAfter) return run;
            return await MarkAsync(run, "SUBMIT_FAILED", "never handed to Flink", ct);
        }
        var job = await _recompute.GetJobStateAsync(run.FlinkJobId, ct);
        return job switch
        {
            "FINISHED" => await MarkAsync(await SnapshotAsync(run, now, ct), "FINISHED", null, ct),
            "FAILED" => await MarkAsync(run, "FAILED", "the Flink job failed", ct),
            "CANCELED" => await MarkAsync(run, "CANCELED", "the Flink job was cancelled", ct),
            "ARCHIVED" => await ArchivedAsync(run, now, ct),
            _ => BackfillRecalcQueue.TimedOut(run, now, _options.JobTimeoutMinutes) ? await TimeOutAsync(run, job, ct) : run,
        };
    }

    /// <summary>Final-review minor (b): the job ran past Cplm:Backfill:JobTimeoutMinutes - cancel it through the Flink client,
    /// then mark the run FAILED. If Flink cannot be reached or refuses, the run is left as it is and tried again next pass (a
    /// job that may still hold its slots never lets the next backfill start).</summary>
    private async Task<BackfillRunRow> TimeOutAsync(BackfillRunRow run, string state, CancellationToken ct)
    {
        if (!await _recompute.CancelJobAsync(run.FlinkJobId!, ct))
        {
            _logger.LogWarning("Backfill {Backfill}: job {Job} (segment {Segment} chunk {Chunk}, {State}) ran past {Minutes} min and could not be cancelled; tried again on the next pass",
                run.Info.BackfillId, run.FlinkJobId, run.Segment, run.Chunk, state, _options.JobTimeoutMinutes);
            return run;
        }
        _logger.LogWarning("Backfill {Backfill}: job {Job} (segment {Segment} chunk {Chunk}, {State}) ran past {Minutes} min and was cancelled",
            run.Info.BackfillId, run.FlinkJobId, run.Segment, run.Chunk, state, _options.JobTimeoutMinutes);
        return await MarkAsync(run, "FAILED", JobTimedOut, ct);
    }

    /// <summary>B-I1: starts the oldest queued backfill when no backfill job runs or drains; true when it ended at once (DONE
    /// with nothing to recalculate, or FAILED because Flink refused the submission).</summary>
    private async Task<bool> StartQueuedAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (BackfillRecalcQueue.Next(await _store.OpenRunsAsync(ct)) is not { } marker) return false;
        var info = marker.Info;
        var plan = await _starter.PlanAsync(info, ct, marker.MaxLoopsPerJob ?? 0, marker.EvidenceEnabled ?? true, marker.PeerBatches, marker.PeerBatches is null, sendGap: marker.GapFromMs is not null);
        var (noWork, note) = BackfillRecalcQueue.NoWork(plan);
        if (noWork)
        {
            await _starter.PublishAsync(info, BackfillRunEvent.Done, now, ct, 0, 0, note);
            await _store.CloseAsync(info.BackfillId, ct);
            _logger.LogInformation("Backfill {Backfill}: queued recalculation has nothing left to do ({Reason}); DONE", info.BackfillId,
                note ?? "no missing or incomplete result");
            return true;
        }
        try
        {
            await _starter.SubmitNextAsync(plan, new HashSet<(int Segment, int Chunk)>(), ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Backfill {Backfill}: the queued recalculation could not be started", info.BackfillId);
            await _starter.PublishAsync(info, BackfillRunEvent.Failed, now, ct, error: NotStarted);
            await _store.CloseAsync(info.BackfillId, ct);
            return true;
        }
        await _store.MarkRunAsync(marker.AnalysisRunId, BackfillRecalcQueue.StartedState, null, ct);
        _logger.LogInformation("Backfill {Backfill}: queued recalculation started (queued {Minutes:F0} min before)", info.BackfillId,
            (now - marker.CreatedAt).TotalMinutes);
        return false;
    }

    /// <summary>
    /// Gone from Flink's REST cache (cplm-api was away longer than the cache keeps finished jobs): the rows decide - but, as for
    /// FINISHED, only once the result consumer has processed past the end offsets snapshotted when the job was first found gone
    /// (CHG-233, Task 3.5: deciding earlier could read a job that wrote everything as "wrote nothing"). Until then the run keeps
    /// its state and the snapshot is kept on it; after Cplm:Backfill:CompletionTimeoutMinutes the rows stored so far decide.
    /// </summary>
    private async Task<BackfillRunRow> ArchivedAsync(BackfillRunRow run, DateTimeOffset now, CancellationToken ct)
    {
        if (run.ResultEndOffsets is null) run = await SnapshotAsync(run, now, ct);
        var seen = DateTimeOffset.FromUnixTimeMilliseconds(run.FinishedSeenMs ?? now.ToUnixTimeMilliseconds());
        if (!GateResultsPositions.Passed(run.ResultEndOffsets!, _positions.Processed())
            && now - seen < TimeSpan.FromMinutes(Math.Max(1, _options.CompletionTimeoutMinutes)))
            return run;
        return (await _store.UpdatedWindowsAsync(new[] { run.AnalysisRunId }, run.FirstMarkMs, run.LastMarkMs, ct)).Count > 0
            ? await MarkAsync(run, "FINISHED", null, ct)
            : await MarkAsync(run, "FAILED", "Flink no longer knows the job and it wrote no result", ct);
    }

    /// <summary>The gate-results end offsets now, kept on the run before it is marked FINISHED (a failed read leaves the run as
    /// it was: retried on the next pass; a later snapshot is still above every record of the job).</summary>
    private async Task<BackfillRunRow> SnapshotAsync(BackfillRunRow run, DateTimeOffset now, CancellationToken ct)
    {
        var ends = await _endOffsets.EndOffsetsAsync(ct);
        await _store.SetResultEndOffsetsAsync(run.AnalysisRunId, ends, now.ToUnixTimeMilliseconds(), ct);
        return run with { ResultEndOffsets = ends, FinishedSeenMs = now.ToUnixTimeMilliseconds() };
    }

    private async Task<BackfillRunRow> MarkAsync(BackfillRunRow run, string state, string? error, CancellationToken ct)
    {
        await _store.MarkRunAsync(run.AnalysisRunId, state, error, ct);
        return run with { State = state, Error = error };
    }

    /// <summary>Invalidate the planned plant days, publish DONE (counts, optional note) or FAILED (error), close the backfill.</summary>
    private async Task<bool> FinishAsync(List<BackfillRunRow> runs, DateTimeOffset now, CancellationToken ct, string? error, string? note = null)
    {
        var info = runs[0].Info;
        var runIds = runs.Select(r => r.AnalysisRunId).ToList();
        var (first, last) = (runs[0].FirstMarkMs, runs[0].LastMarkMs);
        var days = new SortedDictionary<DateOnly, Guid>();
        foreach (var run in runs)
            foreach (var day in BackfillRecalcPlanner.PlantDays(BackfillRecalcPlanner.Expand(run.TargetEnds), _clock, first, last))
                days.TryAdd(day, run.AnalysisRunId);
        var results = error is null ? (await _store.UpdatedWindowsAsync(runIds, first, last, ct)).Sum(u => u.Rows) : 0;
        // B-I2: an unchanged row is not written, so no row carrying a run's id = no gate row changed = no plant day changed
        // (CHG-242: a kept row is not written either, so the kept note below never keeps a day)
        if (error is null && note is null && results == 0) days.Clear();
        await _store.InvalidateDaysAsync(days.Select(d => (d.Key, d.Value)).ToList(), ct);
        if (error is null)
        {
            // CHG-242: read, not taken - a failed publish repeats this pass with the same count
            var kept = _gateStats?.KeptAssumedQualityOf(runIds) ?? 0;
            var doneNote = JoinNotes(note, BackfillGateRule.KeptNote(kept, _options.AssumedQualityMayReplace));
            await _starter.PublishAsync(info, BackfillRunEvent.Done, now, ct, results, days.Count, doneNote);
            // CHG-235: before the close, so a crash in between repeats it (once only: a rebuilt backfill stays rebuilt)
            if (_episodes is not null) await _episodes.MarkPendingAsync(info.BackfillId, ct);
            _logger.LogInformation("Backfill {Backfill}: recalculation DONE - {Runs} part(s), {Results} result(s) updated, {Kept} kept on assumed quality, {Days} plant day(s) to store again{Note}",
                info.BackfillId, runs.Count, results, kept, days.Count, doneNote is null ? "" : " (" + doneNote + ")");
        }
        else
        {
            await _starter.PublishAsync(info, BackfillRunEvent.Failed, now, ct, error: error);
            _logger.LogInformation("Backfill {Backfill}: recalculation FAILED - {Runs} part(s), {Days} plant day(s) to store again",
                info.BackfillId, runs.Count, days.Count);
        }
        await _store.CloseAsync(info.BackfillId, ct);
        _allSubmitted.TryRemove(info.BackfillId, out _);
        _gateStats?.ForgetRuns(runIds);
        return true;
    }

    /// <summary>CHG-242: the DONE notes in order ("some results were still arriving; 3 results unchanged: ..."); null when none.</summary>
    internal static string? JoinNotes(params string?[] notes)
    {
        var present = notes.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        return present.Count == 0 ? null : string.Join("; ", present);
    }
}
