namespace Traverse.IngestionService.Health;

// CHG-228 / CHG-236 Task 6.1e: the values behind the backfill, lateRouting and gaps parts of /health.
// Property names are the JSON names (camelCase by the web defaults); the dictionary-valued ones keep their keys.

/// <summary>The run the backfill runner is driving now (MANUAL or AUTO), counts as of the call.</summary>
public sealed record ActiveRunInfo(
    Guid BackfillId, string State, string Trigger, string FromUtc, string ToUtc, int LoopCount, long ReadCount,
    long PublishedCount, long SkippedCount, string StartedAt);

/// <summary>The OT reader's transient-error retries so far (process lifetime) and the reads that failed after the last one.</summary>
public sealed record RetryCounters(long Retries, long Exhausted);

public sealed record LateRoutingLive(
    bool Enabled, int OpenRuns, DateTimeOffset? OldestOpenedAt, long BufferedSamples, int MaxBufferedPerLoop,
    IReadOnlyDictionary<string, double> Outcomes);

public sealed record GapsLive(
    bool DetectorEnabled, bool AutoBackfillEnabled, DateTimeOffset? SchedulerLastPassAt, string? SchedulerLastError,
    DateTimeOffset? ReconcilerLastRunAt, string? ReconcilerLastResult,
    IReadOnlyList<Backfill.Gaps.SourceWideStatus>? SourceWide = null);

public sealed record LastRunInfo(Guid BackfillId, string State, string? Error, DateTimeOffset? FinishedAt);

/// <summary>What the one cached query returns.</summary>
public sealed record HealthDbRead(int Queued, LastRunInfo? LastRun, IReadOnlyDictionary<string, int> GapsByState);

/// <summary>Everything /health reads from the live objects (no database).</summary>
public interface IHealthLive
{
    ActiveRunInfo? ActiveRun();
    RetryCounters OtRetries();
    LateRoutingLive Late();
    GapsLive Gaps();
}

/// <summary>The ONE database read of the three parts (queued runs, last finished run, gap counts by state).</summary>
public interface IHealthDbReader
{
    Task<HealthDbRead> ReadAsync(CancellationToken ct);
}

/// <summary>The three parts, ready to sit beside "status" and "checks" in the /health JSON.</summary>
public sealed record IngestionHealthParts(object Backfill, object LateRouting, object Gaps);

public static class HealthText
{
    /// <summary>An exception as /health shows it: the type and a short message, never more than 160 characters.
    /// (A database failure is reported by type only; see <see cref="IngestionHealthReport"/>.)</summary>
    public static string Describe(Exception ex)
    {
        var message = ex.Message.ReplaceLineEndings(" ");
        var text = $"{ex.GetType().Name}: {message}";
        return text.Length <= 160 ? text : text[..160];
    }
}
