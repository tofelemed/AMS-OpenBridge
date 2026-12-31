using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Pipeline;

/// <summary>The loop-state store side of <see cref="OtLoopSubscriber"/>: restore at start, save on a cadence and at
/// stop. Moved out unchanged (CHG-236 final review, 5.1 #8) so the subscriber has room for the live-door fixes.</summary>
public sealed partial class OtLoopSubscriber
{
    /// <summary>Restore last-known values saved by a previous run. Best-effort by
    /// design: a state store that is empty, unreachable or stale must degrade to
    /// today's behaviour (wait for the wire) and never block ingestion from starting.</summary>
    internal async Task SeedFromStateStoreAsync(CancellationToken ct)
    {
        if (_stateRepo is null) return;
        try
        {
            var rows = await _stateRepo.LoadAsync(_row.ConfigId, ct);
            if (rows.Count == 0) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _restoredTotal = rows.Count;
            var loaded = RegistryLoaded;
            foreach (var row in rows)
            {
                // Only for loops still registered and active: a retired loop must not be resurrected from the store.
                if (_registry.TryResolve(row.LoopId, out var loop)) SeedRow(loop, row, nowMs);
                // CHG-236 fix: a registry that never loaded knows nothing yet; the loop waits instead of being skipped.
                else if (!loaded) _pendingSeed[row.LoopId] = row;
            }
            var seeded = _seededTotal;
            if (_pendingSeed.Count > 0)
                _logger.LogWarning("[{Name}] registry not loaded yet, {Pending} loops waiting to seed", Name, _pendingSeed.Count);
            _status.PendingSeedLoops = _pendingSeed.Count;
            _logger.LogInformation(
                "[{Name}] restored last-known values for {Seeded} loop(s) from the state store " +
                "({Stored} stored) - signals that have not changed since are available immediately",
                Name, seeded, rows.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Name}] could not restore loop state - starting from the wire only", Name);
        }
    }

    private void SeedRow(RegistryLoop loop, LoopStateRow row, long nowMs)
    {
        _joiner.Seed(loop, row.SourceFcs,
            row.Members.ToDictionary(kv => kv.Key, kv => (kv.Value.V, kv.Value.Ts, kv.Value.Good)),
            row.Extras.ToDictionary(kv => kv.Key, kv => (kv.Value.V, kv.Value.Ts, kv.Value.Good)),
            row.ModeToken, row.ModeTsMs ?? 0, row.LastEmittedTsMs, _settings, nowMs);
        _gaps?.Seed(loop.LoopId, row.LastEmittedTsMs);   // CHG-236: the STARTUP comparison
        Interlocked.Increment(ref _seededTotal);
    }

    /// <summary>Persist what we have learned. Failures are logged and retried on the next
    /// cycle; losing a save costs re-learning, losing ingestion costs data.</summary>
    private async Task SaveStateAsync(CancellationToken ct)
    {
        if (_stateRepo is null) return;
        try
        {
            IReadOnlyList<LoopStateSnapshot> snapshot;
            IReadOnlyDictionary<string, long> unsent;
            lock (_emitGate) { snapshot = _joiner.StateSnapshot(); unsent = _outbox.FirstUnsentEventTs(); }
            if (snapshot.Count == 0) return;
            // CHG-454: "last emitted" is stored only up to what Kafka confirmed. After a crash the gap check compares with
            // it, so samples that were still waiting here are noticed as missing and backfilled.
            long Confirmed(LoopStateSnapshot x) =>
                unsent.TryGetValue(x.LoopId, out var first) ? Math.Min(x.LastEmittedTsMs, first - 1) : x.LastEmittedTsMs;
            await _stateRepo.SaveAsync(_row.ConfigId, snapshot.Select(x => new LoopStateRow(
                x.LoopId,
                x.Members.ToDictionary(kv => kv.Key, kv => new StoredMember(kv.Value.Value, kv.Value.TsMs, kv.Value.Good)),
                x.Extras.ToDictionary(kv => kv.Key, kv => new StoredMember(kv.Value.Value, kv.Value.TsMs, kv.Value.Good)),
                x.ModeToken, x.ModeTsMs == 0 ? null : x.ModeTsMs, Confirmed(x), x.SourceFcs)), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Name}] loop-state save failed - will retry", Name);
        }
    }
}
