using Prometheus;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.2: tells a person about a gap the automatic backfill will not handle (one message per gap,
/// sent once: the gap then sits in an end state).</summary>
public interface IGapNotifier
{
    /// <param name="reason">One of <see cref="GapNotices"/>.</param>
    Task NotifyAsync(DataGap gap, string reason, CancellationToken ct);
}

/// <summary>Why a gap needs a person: the metric's reason label (a fixed set, so the label stays bounded).</summary>
public static class GapNotices
{
    /// <summary>Ended more than Gaps:AutoMaxAgeHours ago with data on the OT side: start it by hand.</summary>
    public const string TooOld = "too_old";
    /// <summary>Longer than one run may be (Backfill:MaxSpanDays): start it by hand, in parts.</summary>
    public const string TooLong = "too_long";
    /// <summary>Nothing on the OT side after Gaps:AutoMaxAgeHours: the data is not there to load.</summary>
    public const string NotOnOt = "not_on_ot";
    /// <summary>Gaps:MaxAutoAttempts automatic runs for it failed: no more automatic runs.</summary>
    public const string AutoFailed = "auto_failed";
}

/// <summary>
/// The notifier in use: a structured warning log line plus <c>ingestion_gap_notifications_total{reason}</c> for an alert
/// rule. notification-service has no usable inbound path for this today: its only way in from another service is the
/// Kafka topic traverse.alarm.lifecycle-alerts, which the plant compose leaves out (the service is in the
/// "later-module" profile, the topic is not in migration/kafka/topics.txt) and whose recipients are a hard-coded
/// placeholder policy. Replace this class through DI when such a path exists.
/// </summary>
public sealed class LogGapNotifier : IGapNotifier
{
    private static readonly Counter Notices = Metrics.CreateCounter(
        "ingestion_gap_notifications_total",
        "Data gaps (CHG-236) the automatic backfill leaves to a person, by reason: too_old, too_long, not_on_ot or auto_failed",
        "reason");

    private readonly ILogger<LogGapNotifier> _log;

    public LogGapNotifier(ILogger<LogGapNotifier> log) => _log = log;

    public Task NotifyAsync(DataGap gap, string reason, CancellationToken ct)
    {
        Notices.WithLabels(reason).Inc();
        _log.LogWarning(
            "Data gap needs a person ({Notice}): {Loop} from {Start:o} to {End:o} - {Reason} (gap {GapId}, source {SourceId})",
            reason, gap.LoopId ?? "all loops", DateTimeOffset.FromUnixTimeMilliseconds(gap.StartMs),
            gap.EndMs is { } end ? DateTimeOffset.FromUnixTimeMilliseconds(end) : null, gap.Reason, gap.GapId,
            gap.DataSourceId);
        return Task.CompletedTask;
    }

    /// <summary>Tests: the counter's value for one reason.</summary>
    internal static double Count(string reason) => Notices.WithLabels(reason).Value;
}
