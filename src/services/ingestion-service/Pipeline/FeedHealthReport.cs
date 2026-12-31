namespace Traverse.IngestionService.Pipeline;

/// <summary>CHG-454: the live-feed part of /health and the overall answer.</summary>
public static class FeedHealthReport
{
    /// <summary>A late feed is not a dead service: it answers 200 with "Degraded". 503 means the database is lost.</summary>
    public static (string Status, int Code) Overall(bool databaseOk, bool feedDegraded) =>
        !databaseOk ? ("Unhealthy", StatusCodes.Status503ServiceUnavailable)
        : (feedDegraded ? "Degraded" : "Healthy", StatusCodes.Status200OK);

    /// <summary>Null payload when no live loop source is running. Registered loops without a message for longer than the
    /// stall time are only counted: a loop not connected yet, or a stopped unit, is not a fault of the feed. /health needs no
    /// login, so the loop names are not here but in /loop-health.</summary>
    public static (bool Degraded, object? Payload) Build(IReadOnlyList<SubscriberStatus> subscribers)
    {
        var sources = subscribers.Select(s => (Status: s, s.Feed)).Where(s => s.Feed is not null).ToList();
        if (sources.Count == 0) return (false, null);
        var degraded = sources.Any(s => s.Feed!.Degraded);
        return (degraded, new
        {
            status = degraded ? "Degraded" : "Running",
            sources = sources.Select(s =>
            {
                return new
                {
                    name = s.Status.Name,
                    feed = s.Feed!.ToPayload(),
                    unsentSamples = s.Status.UnsentSamples,
                    samplesDropped = Interlocked.Read(ref s.Status.SamplesDropped),
                    loopsWithoutData = (s.Status.LoopHealth ?? Array.Empty<LoopHealthRow>())
                        .Count(r => r.SecondsWithoutMessage > s.Feed!.StallSeconds),
                };
            }).ToList(),
        });
    }
}
