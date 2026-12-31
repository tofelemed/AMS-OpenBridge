namespace Traverse.IngestionService.Pipeline;

/// <summary>The timed work of <see cref="OtLoopSubscriber"/>. CHG-454: each kind has its own timer, so a slow database or
/// a stalled Kafka can delay its own work only. The grid does nothing but memory work; it used to publish its samples and
/// save the loop state itself, and every value that arrived while it waited was overwritten and lost.</summary>
public sealed partial class OtLoopSubscriber
{
    /// <summary>Persist cadence. Slow on purpose: the value of the store is surviving a
    /// restart, not being current to the second, and a write storm would cost more than
    /// the few minutes of re-learning it saves.</summary>
    private const int StateSaveIntervalMs = 60_000;
    /// <summary>A loop emitting nothing for this long is reported `idle`. Six grid
    /// ticks at the 5 s default: long enough that a steady loop with slow-moving
    /// signals is not flagged, short enough to notice a source going quiet.</summary>
    private int IdleAfterSeconds => Math.Max(30, _settings.GridSeconds * 6);

    /// <summary>Held while a tick moves from the joiner to the outbox, so the state saver never sees a sample that is
    /// emitted in one and unknown to the other.</summary>
    private readonly object _emitGate = new();
    private long _lastTouchMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // first stamp ≥30 s after start
    private long _lastStateSaveMs, _lastSkipped, _lastHealthMs;
    private bool _wasDegraded;

    private void StartTimers(CancellationToken ct)
    {
        var second = TimeSpan.FromSeconds(1);
        _workers.Add(Task.Run(() => EveryAsync("grid", second, Grid, ct), ct));
        _workers.Add(Task.Run(() => EveryAsync("feed-health", second, TakeFeedState, ct), ct));
        _workers.Add(Task.Run(() => EveryAsync("state", second, SaveAndTouchAsync, ct), ct));
        _workers.Add(Task.Run(() => EveryAsync("unknown-sources", TimeSpan.FromSeconds(_options.UnknownFlushSeconds),
            (_, c) => _inventory.FlushAsync(_unknownRepo, _logger, c), ct), ct));
        if (_gaps is not null)   // CHG-236: the data-gap register (keeps changes on failure)
            _workers.Add(Task.Run(() => EveryAsync("gaps", TimeSpan.FromSeconds(10), (_, c) => _gaps.FlushAsync(c), ct), ct));
        _ = Task.Run(() => _outbox.RunAsync(_sendCts.Token));   // stopped by DisposeAsync, after the grid
    }

    /// <summary>Runs one kind of work on its timer. An error is logged and the timer goes on: a grid that ended here
    /// would stop the whole source without a sign.</summary>
    private async Task EveryAsync(string what, TimeSpan period, Func<long, CancellationToken, Task> step, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await step(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.Log($"timer-{what}", LogLevel.Error, "[{Name}] {What} failed, going on: {Message}", Name, what, ex.Message);
            }
        }
    }

    // ── grid ticker: emit merged tuples ─────────────────────────────────────
    private Task Grid(long nowMs, CancellationToken ct)
    {
        lock (_emitGate) _outbox.Enqueue(_joiner.Tick(nowMs, _settings));
        var skipped = _joiner.SkippedNoAdvance;
        IngestionMetrics.TicksSkipped(Name, skipped - _lastSkipped);
        _lastSkipped = skipped;
        _status.ActiveLoops = _joiner.ActiveLoops;
        IngestionMetrics.JoinerActiveLoops(Name, _joiner.ActiveLoops);
        PublishLoopHealth(nowMs);
        _gaps?.Sweep(nowMs);   // CHG-236: decides in memory; its own timer writes
        return Task.CompletedTask;
    }

    /// <summary>CHG-454: is the feed late or stopped? One error line when it becomes so and one when it is over, so both
    /// show at a plant that logs errors only.</summary>
    private Task TakeFeedState(long nowMs, CancellationToken ct)
    {
        var state = _feed.Evaluate(nowMs, new FeedInputs(_channel.Reader.Count, _options.QueueCapacity,
            _outbox.OldestUnsentIngestMs, _status.Connected, _status.ConnectionError));
        _status.UnsentSamples = _outbox.Count;
        _status.Feed = state;
        IngestionMetrics.Feed(Name, state, _status.UnsentSamples);
        if (state.Degraded != _wasDegraded)
        {
            _wasDegraded = state.Degraded;
            if (state.Degraded) _logger.LogError("[{Name}] FEED DEGRADED: {Reasons}", Name, string.Join("; ", state.Reasons));
            else _logger.LogError("[{Name}] FEED RECOVERED (this line is not an error)", Name);
        }
        return Task.CompletedTask;
    }

    /// <summary>Merge what the joiner has heard with what the registry expects, so a
    /// loop that has never published anything appears as `silent` rather than simply
    /// being absent from the audit. Refreshed at most every 10 s -- the answer only
    /// changes on the grid cadence and this walks the whole fleet.</summary>
    private void PublishLoopHealth(long nowMs)
    {
        if (nowMs - _lastHealthMs < 10_000) return;
        _lastHealthMs = nowMs;

        var rows = _joiner.HealthSnapshot(nowMs, IdleAfterSeconds).ToList();
        var known = new HashSet<string>(rows.Select(r => r.LoopId), StringComparer.OrdinalIgnoreCase);
        foreach (var loop in _registry.ActiveLoops())
        {
            if (known.Contains(loop.LoopId)) continue;
            rows.Add(new LoopHealthRow(
                LoopId: loop.LoopId,
                State: LoopHealthState.Silent,
                Missing: LoopHealthRow.RequiredRoles,   // nothing has ever arrived
                Seen: Array.Empty<string>(),
                ModeSeen: false,
                LastSourceTsMs: null,
                LastEmittedTsMs: null,
                SecondsSinceEmit: null,
                SkippedTicks: 0,
                SourceFcs: null,
                MemberTsMs: null));   // nothing has ever arrived, so there is nothing to date
        }

        for (var i = 0; i < rows.Count; i++)
            rows[i] = rows[i] with
            {
                LagMs = _feed.LagOf(rows[i].LoopId),
                SecondsWithoutMessage = _feed.SecondsWithoutMessage(rows[i].LoopId, nowMs),
            };
        _status.LoopHealth = rows;
        IngestionMetrics.LoopHealth(Name, LoopHealthSummary.From(rows));
    }

    // ── database work ───────────────────────────────────────────────────────
    private async Task SaveAndTouchAsync(long nowMs, CancellationToken ct)
    {
        // A loop gaining a role it never had is exactly what the store exists to
        // keep: on a source that publishes a setpoint twice a week, that value is
        // the hardest to re-acquire. Save it now rather than risk the 60 s window.
        var gainedMember = _joiner.ConsumeNewMemberFlag();
        if (gainedMember || nowMs - _lastStateSaveMs >= StateSaveIntervalMs)
        {
            _lastStateSaveMs = nowMs;
            await SaveStateAsync(ct);
        }
        await TouchLastDataReceivedThrottledAsync(nowMs, ct);
    }

    private async Task TouchLastDataReceivedThrottledAsync(long nowMs, CancellationToken ct)
    {
        if (Interlocked.Read(ref _receivedSinceTouch) == 0 || nowMs - _lastTouchMs < 30_000) return;
        _lastTouchMs = nowMs;
        Interlocked.Exchange(ref _receivedSinceTouch, 0);
        try { await _configRepo.TouchLastDataReceivedAsync(_row.ConfigId, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Log("touch-fail", LogLevel.Warning,
                "[{Name}] last_data_received update failed: {Message}", Name, ex.Message);
        }
    }
}
