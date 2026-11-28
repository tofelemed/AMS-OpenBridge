using System.Net;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 final review I4: the read errors a backfill run waits out instead of failing on: a timeout, a dropped
/// connection or a busy gateway, on either IoTDB or the loop registry. Such a read is tried again after 5 s, 30 s and
/// 120 s; a fourth failure fails the run. Safe because every retried read comes before anything of its hour is
/// published (the cursor has not moved, and held timestamps are skipped). Anything else (a refused statement, a missing
/// source, a device found twice) fails or skips at once, as before.
/// </summary>
public static class TransientReads
{
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120) };

    private static long _retries;
    private static long _exhausted;

    /// <summary>CHG-228 Task 6.1e (/health): retries made so far and reads that failed after the last retry.</summary>
    public static (long Retries, long Exhausted) Snapshot() =>
        (Interlocked.Read(ref _retries), Interlocked.Read(ref _exhausted));

    public static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException => !ct.IsCancellationRequested,   // an HttpClient timeout, not a host stop
        IotDbException iot => iot.IsTransient,
        HttpRequestException http => http.StatusCode is not { } code
                                     || code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                                     || (int)code >= 500,
        TimeoutException or IOException => true,
        _ => ex.InnerException is { } inner && IsTransient(inner, ct),
    };

    /// <param name="what">For the log line, e.g. "reading FIC101 at 2026-11-28T06:00:00.000Z".</param>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> read, IBackfillRunClock clock, ILogger log, string what,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await read(); }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                if (attempt >= Backoff.Count)
                {
                    Interlocked.Increment(ref _exhausted);
                    throw;
                }
                Interlocked.Increment(ref _retries);
                log.LogWarning("Backfill: {What} failed ({Message}); trying again in {Seconds} s (attempt {Attempt} of {Max})",
                    what, ex.Message, Backoff[attempt].TotalSeconds, attempt + 2, Backoff.Count + 1);
                await clock.DelayAsync(Backoff[attempt], ct);
            }
        }
    }
}
