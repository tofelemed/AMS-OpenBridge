using System.Collections.Concurrent;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Pipeline;

/// <summary>The registry side of <see cref="OtLoopSubscriber"/> (CHG-236 fix, task 1.2j). On a cold start of the whole
/// stack cplm-api is often not ready, so the first pulls fail and the registry has 0 loops while the loop-state store is
/// restored. Restored loops the registry cannot resolve yet wait in <c>_pendingSeed</c> and are seeded (joiner and the
/// gap detector's STARTUP comparison) on the first successful registry load that knows them, or earlier when their first
/// new sample arrives (<see cref="SeedPending(string)"/> runs before the sample is accepted, so the sample can never
/// move the stored last-emitted value ahead of its comparison). Until the first success the registry is retried every
/// <see cref="RetryWhileEmptySeconds"/> s.</summary>
public sealed partial class OtLoopSubscriber
{
    internal const int RetryWhileEmptySeconds = 15;
    private readonly ConcurrentDictionary<string, LoopStateRow> _pendingSeed = new(StringComparer.OrdinalIgnoreCase);
    private int _registryAttempts, _restoredTotal, _seededTotal;

    internal int PendingSeedCount => _pendingSeed.Count;
    private bool RegistryLoaded => _registry.LastRefreshed is not null || _registry.Count > 0;

    internal static TimeSpan RegistryInterval(bool loaded, int refreshSeconds) =>
        TimeSpan.FromSeconds(loaded ? refreshSeconds : Math.Min(RetryWhileEmptySeconds, refreshSeconds));

    /// <summary>One registry pull; after a success the startup step runs if it has not (the start itself passes false: it seeds first).</summary>
    internal async Task RefreshRegistryAsync(CancellationToken ct, bool runStartup = true)
    {
        var attempt = Interlocked.Increment(ref _registryAttempts);
        if (OnRegistryPull is { } hook) await hook(attempt);
        var ok = await _registry.RefreshAsync(_registryClient, _logger, ct);
        _status.RegistryLoops = _registry.Count;
        _status.RegistryRefreshedAt = _registry.LastRefreshed;
        if (ok && runStartup) await RunStartupAsync(ct);
    }

    private async Task RegistryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(RegistryInterval(RegistryLoaded, _settings.RegistryRefreshSeconds), ct);
            await RegistryTickAsync(ct);
        }
    }

    /// <summary>Test hook: runs at the start of every registry pull (a test makes one throw).</summary>
    internal Func<int, Task>? OnRegistryPull;

    /// <summary>One loop pass. Any failure but a shutdown is logged and the loop goes on: 15 s retry until the first
    /// success, the normal interval after. An unhandled error here used to end the loop for good (registry never refreshed).</summary>
    internal async Task RegistryTickAsync(CancellationToken ct)
    {
        try { await RefreshRegistryAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Name}] registry pass failed ({Message}) - will retry", Name, ex.Message);
        }
    }

    private readonly SemaphoreSlim _startupGate = new(1, 1);
    private volatile bool _startupDone;

    /// <summary>The startup step, run ONCE after the first successful registry load, in this order: seed the restored
    /// loops (those the registry does not know, retired, are dropped), take over the open gap rows, then the source-wide
    /// STARTUP check (inside <c>AdoptOpenAsync</c>). Triggered by the registry refresh and by the sample path right after
    /// a loop resolves, whichever comes first; one semaphore and a "done" flag. A sample for a loop whose step has not
    /// run WAITS here (it is not queued), so it never touches the loop's tracker or stored value before the seed.</summary>
    internal async Task RunStartupAsync(CancellationToken ct)
    {
        if (_startupDone || !RegistryLoaded) return;
        await _startupGate.WaitAsync(ct);
        try
        {
            if (_startupDone || !RegistryLoaded) return;
            if (!_pendingSeed.IsEmpty)
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var key in _pendingSeed.Keys.ToList())
                {
                    if (!_pendingSeed.TryRemove(key, out var row)) continue;
                    if (_registry.TryResolve(row.LoopId, out var loop)) SeedRow(loop, row, nowMs);
                }
                _logger.LogInformation("[{Name}] seeded {Seeded} of {Restored} restored loops after {Attempts} registry attempts",
                    Name, _seededTotal, _restoredTotal, _registryAttempts);
            }
            if (_gaps is not null) await _gaps.AdoptOpenAsync(ct);   // open rows of the previous run, after the seed
            _startupDone = true;
            _status.PendingSeedLoops = 0;
        }
        finally { _startupGate.Release(); }
    }
}
