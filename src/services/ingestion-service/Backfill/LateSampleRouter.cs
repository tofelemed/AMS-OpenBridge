using System.Collections.Concurrent;
using System.Text.Json;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.7 (owner decision 11): late live messages take the backfill path instead of the live joiner.
/// <list type="bullet">
/// <item><see cref="Offer"/> (the live door) buffers a sample per loop and never blocks
/// (<see cref="LateSampleBuffer"/>: at most LateRouting:MaxBufferedPerLoop, the oldest go to the DLQ).</item>
/// <item>The first late message opens one LATE_LIVE run for the burst. The manual 409 rule never blocks it; while it
/// is active it blocks manual starts (BackfillStartRule).</item>
/// <item>Every LateRouting:FlushSeconds each loop's waiting samples are joined by <see cref="BackfillJoiner"/> over
/// their own span, seeded with OUR historian's last row before the earliest one (late MQTT has no OT IoTDB source).
/// CHG-241: a joined sample goes to the backfill topic, with the run's id, only when its grid slot is empty on our side
/// and this run has not sent a sample into it yet (<see cref="BackfillSlots"/>); the rest is skipped. Samples count as
/// published only after FlushAsync: a failed flush leaves them waiting for the next one.</item>
/// <item>After LateRouting:QuietMinutes with no late message the run goes VERIFYING -> LOADED through the runner's own
/// <see cref="BackfillVerifier"/>, which publishes the LOADED event. LateRouting:MaxOpenMinutes closes a run that
/// never goes quiet. A cancelled run is never reopened: its waiting samples are dropped.</item>
/// </list>
/// The router has its own publisher instance: the runner drains its publisher at every run start, which would clear
/// this router's latched delivery error. A late-run left LOADING or VERIFYING by an earlier process is closed with what
/// it saved (its waiting samples were in memory). Assumes one ingestion-service process.
/// </summary>
public sealed class LateSampleRouter : BackgroundService, ILateSampleRouter
{
    public const string CreatedBy = "system";
    private static readonly TimeSpan WakeEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecoverEvery = TimeSpan.FromMinutes(1);
    private const int DlqBatch = 256;
    private static readonly ConcurrentDictionary<string, string> Tokens = new(StringComparer.Ordinal);

    private readonly IBackfillRunStore _store;
    private readonly IHistorianPresence _ours;
    private readonly BackfillVerifier _verifier;
    private readonly Func<IBackfillPublisher> _publisherFactory;
    private readonly ILoopSampleSink _dlq;
    private readonly IBackfillRunClock _clock;
    private readonly LateRoutingOptions _options;
    private readonly BackfillOptions _backfill;
    private readonly ILogger<LateSampleRouter> _log;
    private readonly LateSampleBuffer _buffer;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly List<Task> _closing = new();
    private readonly HashSet<Guid> _verifying = new();
    /// <summary>Per run: when its VERIFYING retries end (first attempt + Backfill:VerifyTimeoutMinutes). Under _verifying.</summary>
    private readonly Dictionary<Guid, DateTimeOffset> _verifyDeadline = new();
    private readonly object _publisherGate = new();
    private IBackfillPublisher? _publisher;
    private volatile LateRun? _run;
    private long _lastLateTicks;
    private DateTimeOffset? _nextFlushAt;
    private DateTimeOffset? _nextRecoverAt;

    public LateSampleRouter(IBackfillRunStore store, IHistorianPresence ours, BackfillVerifier verifier,
        Func<IBackfillPublisher> publisherFactory, ILoopSampleSink dlq, IBackfillRunClock clock,
        LateRoutingOptions options, BackfillOptions backfill, ILogger<LateSampleRouter> log)
    {
        _store = store;
        _ours = ours;
        _verifier = verifier;
        _publisherFactory = publisherFactory;
        _dlq = dlq;
        _clock = clock;
        _options = options;
        _backfill = backfill;
        _log = log;
        _buffer = new LateSampleBuffer(options.MaxBufferedPerLoop);
    }

    /// <summary>Task 6.1e (/health): open late-runs (0 or 1), when the open one began, and the samples waiting.</summary>
    public (int OpenRuns, DateTimeOffset? OpenedAt, long Buffered) Status()
    {
        var run = _run;
        return (run is null ? 0 : 1, run?.OpenedAt, _buffer.TotalWaiting());
    }

    public int MaxAgeDays => _backfill.MaxAgeDays;
    public Guid? OpenRunId => _run?.Id;
    public int Pending(string loopId) => _buffer.Waiting(loopId);
    private DateTimeOffset LastLate => new(Interlocked.Read(ref _lastLateTicks), TimeSpan.Zero);

    public void Offer(RegistryLoop loop, string sourceFcs, OtParameterPoint point, LateSource source)
    {
        // Parameter and quality tokens repeat: share one string each, the buffer can hold millions of samples.
        var evicted = _buffer.Add(loop, sourceFcs, point with { Parameter = Shared(point.Parameter)!, Quality = Shared(point.Quality) }, source);
        Interlocked.Exchange(ref _lastLateTicks, _clock.UtcNow.UtcTicks);
        IngestionMetrics.LateSample(LateOutcomes.Routed);
        if (evicted > 0) IngestionMetrics.LateSample(LateOutcomes.BufferFull, evicted);
        if (evicted > 0 || _run is null) Signal();   // open the run at the first late message, not at the next flush
    }

    /// <summary>One pass; the host runs it every few seconds (and at once on a first late message).</summary>
    public async Task PumpAsync(CancellationToken ct)
    {
        _closing.RemoveAll(t => t.IsCompleted);
        await DeadLetterEvictedAsync(ct);
        var now = _clock.UtcNow;
        if (!(_nextRecoverAt > now))
        {
            _nextRecoverAt = now + RecoverEvery;   // a failed scan waits a minute and never holds up the pass
            try { await RecoverAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning("Late-sample recovery scan failed ({Message}); next try in a minute", ex.Message);
            }
        }
        if (_run is { } current && await _store.GetStateAsync(current.Id, ct) != BackfillStates.Loading)
        {
            // Ruling (review minor 6): a cancelled late-run is never reopened. Its waiting samples go with it, so the
            // cancel lets a manual start through; only late messages that arrive after this open a new run.
            var dropped = _buffer.Clear();
            _log.LogWarning("Late-sample run {Id} was cancelled: {Dropped} waiting late sample(s) dropped; new late " +
                            "messages open a new run", current.Id, dropped);
            _run = null;
            _nextFlushAt = null;
        }
        if (_run is null && _buffer.Any) await OpenAsync(now, ct);
        // Ruling (review minor 5): LateRouting:MaxOpenMinutes caps a run that never goes quiet.
        var tooLong = _run is { } opened && now - opened.OpenedAt >= TimeSpan.FromMinutes(_options.MaxOpenMinutes);
        if (_run is { } run && (_nextFlushAt <= now || tooLong))
        {
            await FlushAsync(run, ct);
            _nextFlushAt = now + TimeSpan.FromSeconds(_options.FlushSeconds);
        }
        if (_run is { } open)
        {
            if (!_buffer.Any && now - LastLate >= TimeSpan.FromMinutes(_options.QuietMinutes))
                await CloseAsync(open, ct);
            else if (tooLong)
            {
                _log.LogWarning("Late-sample run {Id} has been open {Minutes} min and late messages keep arriving (check " +
                                "the gateway clock); it closes now and later messages open a new run", open.Id,
                    _options.MaxOpenMinutes);
                await CloseAsync(open, ct);
            }
        }
        await DeadLetterEvictedAsync(ct);   // a failed batch going back can push samples out
    }

    /// <summary>Completes when every VERIFYING step started so far has ended.</summary>
    public Task WhenClosedAsync() => Task.WhenAll(_closing);

    internal IBackfillPublisher ResolvePublisher()
    {
        lock (_publisherGate) return _publisher ??= _publisherFactory();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await PumpAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Late-sample router pass failed: {Message} - retrying", ex.Message); }
            try { await _wake.WaitAsync(WakeEvery, stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>A planned stop gives the open run one last flush (bounded by the host's shutdown timeout).</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Never beside a pass that is still running (the shutdown budget ran out first): LateRun is the pump's alone.
        if (ExecuteTask is { IsCompleted: false } || _run is not { } run || !_buffer.Any) return;
        try { await FlushAsync(run, cancellationToken); }
        catch (Exception ex) { _log.LogWarning("Late samples not flushed at shutdown: {Message}", ex.Message); }
    }

    public override void Dispose()
    {
        base.Dispose();
        _wake.Dispose();
    }

    private async Task OpenAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_buffer.Range() is not { } range) return;
        var start = await _store.TryStartAsync(new NewBackfillRun(range.DataSourceId, range.LoopIds, range.FromMs,
            range.MaxTs + 1, BackfillTriggers.LateLive, CreatedBy, Mode: _backfill.RecalcMode), ct);
        var id = start.BackfillId ?? throw new InvalidOperationException("The run register refused a late-sample run");
        if (!await _store.TryTransitionAsync(id, BackfillStates.Queued, BackfillStates.Loading, null, ct)) return;
        _run = new LateRun(id, range.LoopIds, range.FromMs, range.MaxTs + 1, now);
        _nextFlushAt ??= now + TimeSpan.FromSeconds(_options.FlushSeconds);
        _log.LogInformation("Late samples: run {Id} opened for {Loops} loop(s), first sample {From}",
            id, range.LoopIds.Length, BackfillTime.Iso(range.FromMs));
    }

    private async Task FlushAsync(LateRun run, CancellationToken ct)
    {
        try
        {
            var loops = _buffer.LoopsWaiting();
            if (loops.Count == 0) return;
            var publisher = ResolvePublisher();
            var failed = 0;
            string? firstError = null;
            foreach (var loopId in loops)
            {
                if (_buffer.Take(loopId) is not { } batch) continue;
                try { await FlushLoopAsync(run, batch, publisher, ct); }
                catch (Exception ex)
                {
                    var pushedOut = _buffer.Return(batch);
                    if (pushedOut > 0) IngestionMetrics.LateSample(LateOutcomes.BufferFull, pushedOut);
                    await DrainAsync(publisher, ct);
                    if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
                    failed++;
                    firstError ??= ex.Message;
                    if (ex is DeliveryFailedException) break;   // Kafka is failing: the other batches wait as well
                }
            }
            if (failed > 0)
                _log.LogWarning("Late samples of {Failed} loop(s) not published yet ({Message}); they wait for the next flush",
                    failed, firstError);
        }
        finally
        {
            // Also after a cancelled pass (a deploy): what was committed is in Kafka already, so the run's range, counts
            // and hour rows must follow it (review I1). PersistAsync is not cancellable.
            await PersistAsync(run);
        }
    }

    private async Task FlushLoopAsync(LateRun run, LateBatch batch, IBackfillPublisher publisher, CancellationToken ct)
    {
        var loopId = batch.Loop.LoopId;
        var settings = batch.Source.Settings;
        var seeds = SeedsFor(await _ours.LastRowBeforeAsync(loopId, batch.FirstTs, ct), settings);
        // CHG-241: our slots over the batch's whole hours (per-slot counts, the preview's and the runner's rule), and each
        // hour's rows in the buckets the verifier reads (HeldBefore).
        var grid = settings.GridSeconds;
        var (hoursFrom, hoursTo) = (LateRun.HourOf(batch.FirstTs), LateRun.HourOf(batch.LastTs) + BackfillTime.HourMs);
        var occupied = BackfillSlots.Occupied(await _ours.SlotCountsAsync(loopId, hoursFrom, hoursTo, grid, ct));
        var held = await _ours.CountPerHourAsync(loopId, hoursFrom, hoursTo, ct);
        var claimed = new HashSet<long>();
        var toSend = new List<LoopTuple>();
        var skipped = 0;
        // BackfillJoiner's grid rule: seeds before the window, then every point up to toMs + grid (all we have).
        foreach (var tuple in BackfillJoiner.Join(batch.Loop, batch.SourceFcs,
                     seeds.Concat(batch.Points.Select(p => p.Point)), batch.FirstTs, batch.LastTs + 1, settings, run.Id.ToString()))
        {
            // CHG-241, fill gaps only: one sample per slot that is empty on our side and not yet sent by this run.
            if (run.SentSlot(loopId, BackfillSlots.SlotOf(tuple.EventTsMs, grid))
                || !BackfillSlots.TryClaim(tuple.EventTsMs, grid, occupied, claimed)) { skipped++; continue; }
            toSend.Add(tuple);
        }
        try
        {
            foreach (var tuple in toSend) await publisher.PublishAsync(tuple, ct);
            await publisher.FlushAsync(ct);   // acknowledged (throws on a lost delivery) before the samples count as published
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new DeliveryFailedException(ex);
        }
        run.Commit(batch, skipped, toSend.Select(t => t.EventTsMs).ToList(), held, grid);
    }

    /// <summary>Range, counts and hour rows of the run. Not cancellable: Kafka already holds what they describe.</summary>
    private async Task PersistAsync(LateRun run)
    {
        if (!run.Dirty) return;
        await _store.SaveRangeAsync(run.Id, run.LoopIds.ToList(), run.FromMs, run.ToMs, CancellationToken.None);
        var progress = new BackfillProgress(new BackfillCursor(), run.Read, run.Published, run.Skipped);
        var hours = run.DirtyHours;
        if (hours.Count == 0) await _store.SaveProgressAsync(run.Id, progress, null, CancellationToken.None);
        foreach (var hour in hours) await _store.SaveProgressAsync(run.Id, progress, hour, CancellationToken.None);
        run.Saved();
    }

    private async Task CloseAsync(LateRun run, CancellationToken ct)
    {
        await PersistAsync(run);   // a failure keeps the run open: the next pass tries again
        var moved = await _store.TryTransitionAsync(run.Id, BackfillStates.Loading, BackfillStates.Verifying, null, ct);
        _run = null;
        _nextFlushAt = null;
        if (moved) StartVerify(run.Id, ct);
        else _log.LogWarning("Late-sample run {Id} left LOADING before it closed (cancelled)", run.Id);
    }

    /// <summary>Late-runs that are not this process's open run: left by an earlier process, or a VERIFYING attempt that
    /// will be tried again. QUEUED ones loaded nothing and are cancelled; the others are verified.</summary>
    private async Task RecoverAsync(CancellationToken ct)
    {
        foreach (var row in await _store.ActiveRunsAsync(BackfillTriggers.LateLive, ct))
        {
            if (row.BackfillId == _run?.Id) continue;
            lock (_verifying) if (_verifying.Contains(row.BackfillId)) continue;
            if (row.State == BackfillStates.Queued)
                await _store.TryTransitionAsync(row.BackfillId, row.State, BackfillStates.Cancelled,
                    "Stopped before anything was loaded", ct);
            else if (row.State == BackfillStates.Verifying
                     || await _store.TryTransitionAsync(row.BackfillId, row.State, BackfillStates.Verifying, null, ct))
                StartVerify(row.BackfillId, ct);
        }
    }

    private void StartVerify(Guid id, CancellationToken ct)
    {
        lock (_verifying)
        {
            _verifying.Add(id);
            _verifyDeadline.TryAdd(id, _clock.UtcNow + TimeSpan.FromMinutes(_backfill.VerifyTimeoutMinutes));
        }
        _closing.Add(VerifyAsync(id, ct));
    }

    /// <summary>One VERIFYING attempt. Nothing else can restart a LATE_LIVE run, so an error (the register, the
    /// announcement) leaves it VERIFYING for the next recovery scan, until Backfill:VerifyTimeoutMinutes after its first
    /// attempt; only then is it FAILED (review I2). Read errors while polling are retried inside the verifier.</summary>
    private async Task VerifyAsync(Guid id, CancellationToken ct)
    {
        var again = false;
        try
        {
            var row = await _store.GetAsync(id, ct);
            if (row is null || row.State != BackfillStates.Verifying) return;
            // Final review I2: a burst of samples we already hold published nothing: DONE, nothing recalculated.
            if (await _verifier.EndIfNothingLoadedAsync(row, row.PublishedCount, ct)) return;
            // Hour rows are whole UTC hours (LateRun), so count over the whole hours of the range.
            await _verifier.VerifyAndAnnounceAsync(row, row.LoopIds, row.PublishedCount, ResolvePublisher(),
                LateRun.HourOf(row.FromMs), LateRun.HourOf(Math.Max(row.FromMs, row.ToMs - 1)) + BackfillTime.HourMs, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { again = true; /* closed after the restart */ }
        catch (Exception ex)
        {
            lock (_verifying) again = _clock.UtcNow < _verifyDeadline[id];
            if (again)
                _log.LogWarning("Late-sample run {Id}: {Message}; it stays VERIFYING and the next scan tries again", id, ex.Message);
            else
            {
                _log.LogError(ex, "Late-sample run {Id} failed in VERIFYING", id);
                try { await _store.TryTransitionAsync(id, BackfillStates.Verifying, BackfillStates.Failed, ex.Message, CancellationToken.None); }
                catch (Exception inner) { _log.LogWarning("Late-sample run {Id}: could not record the failure ({Message})", id, inner.Message); }
            }
        }
        finally
        {
            lock (_verifying)
            {
                _verifying.Remove(id);
                if (!again) _verifyDeadline.Remove(id);
            }
        }
    }

    private async Task DeadLetterEvictedAsync(CancellationToken ct)
    {
        var (evicted, unrecorded) = _buffer.TakeEvicted();
        if (unrecorded > 0)
            _log.LogError("{Count} late sample(s) left a full buffer with no DLQ record (more than {Max} were waiting for the DLQ)",
                unrecorded, LateSampleBuffer.MaxEvictedWaiting);
        foreach (var e in evicted) IngestionMetrics.MessagesDeadLettered(e.Source.Name, DlqReasons.LateBufferFull);
        if (evicted.Count == 0 || !_dlq.Enabled) return;
        var failed = 0;
        string? firstError = null;
        foreach (var chunk in evicted.Chunk(DlqBatch))   // concurrent per batch, not one awaited acknowledgement each
            foreach (var error in await Task.WhenAll(chunk.Select(e => DeadLetterAsync(e, ct))))
                if (error is not null) { failed++; firstError ??= error; }
        if (failed > 0) _log.LogError("DLQ publish failed for {Failed} late sample(s): {Message}", failed, firstError);
    }

    /// <summary>Null when the DLQ took the sample, else the error. A DLQ outage must not halt the router: the counters
    /// carry the truth, as in the subscriber.</summary>
    private async Task<string?> DeadLetterAsync(EvictedPoint e, CancellationToken ct)
    {
        try
        {
            await _dlq.PublishDeadLetterAsync(e.LoopId, new DeadLetterRecord(DlqReasons.LateBufferFull,
                e.Source.DataSourceId, "", PointJson(e), _clock.UtcNow.ToUnixTimeMilliseconds(),
                $"more than {_options.MaxBufferedPerLoop} late samples waiting for loop {e.LoopId}"), ct);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            IngestionMetrics.KafkaPublishFailure(e.Source.Name);
            return ex.Message;
        }
    }

    private static string PointJson(EvictedPoint e) => JsonSerializer.Serialize(new
    {
        loop_id = e.LoopId, parameter = e.Point.Parameter, ts = e.Point.TsMs, value = e.Point.NumericValue,
        raw = e.Point.RawValue, quality = e.Point.Quality,
    });

    /// <summary>The producer latches a lost delivery until a FlushAsync (Task 1.4); the failed batch already waits again.
    /// Skipped while stopping: the latch no longer matters, the shutdown budget does.</summary>
    private static async Task DrainAsync(IBackfillPublisher publisher, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        try { await publisher.FlushAsync(ct); }
        catch (Exception) { /* this clears the latch */ }
    }

    /// <summary>The publisher lost a delivery: Kafka is failing, so the pass ends and every batch waits.</summary>
    private sealed class DeliveryFailedException : Exception
    {
        public DeliveryFailedException(Exception inner) : base(inner.Message, inner) { }
    }

    /// <summary>Our row's PV/SP/OP/VP/MODE under the names this source maps to those roles (canonical name first); a
    /// role the source does not map is left out.</summary>
    private static IEnumerable<OtParameterPoint> SeedsFor(IReadOnlyList<OtParameterPoint> row, LoopIngestSettings s)
    {
        foreach (var p in row)
            if (ParameterFor(s, p.Parameter) is { } name) yield return p with { Parameter = name };
    }

    private static string? ParameterFor(LoopIngestSettings s, string canonical)
    {
        string? found = null;
        foreach (var (parameter, role) in s.ParamRoles)
        {
            if (!string.Equals(role.Trim(), canonical, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(parameter, canonical, StringComparison.OrdinalIgnoreCase)) return parameter;
            found ??= parameter;
        }
        return found;
    }

    private static string? Shared(string? s) =>
        s is null ? null : Tokens.Count < 256 ? Tokens.GetOrAdd(s, s) : Tokens.TryGetValue(s, out var t) ? t : s;

    private void Signal()
    {
        if (_wake.CurrentCount > 0) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* already signalled */ }
    }
}
