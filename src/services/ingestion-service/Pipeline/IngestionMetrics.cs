using Prometheus;

namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// Prometheus counters for the OT subscriber pipeline. Labels carry the data-source
/// NAME (bounded cardinality) — never individual loop tags; per-loop truth lives in
/// Kafka/IoTDB, per-reason truth in the reason label and the unknown_sources table.
/// </summary>
public static class IngestionMetrics
{
    private static readonly Counter Received = Metrics.CreateCounter(
        "ingestion_mqtt_messages_received_total", "OT MQTT messages received", "source");
    private static readonly Counter DeadLettered = Metrics.CreateCounter(
        "ingestion_ot_deadletter_total", "Messages sent to the OT DLQ", "source", "reason");
    private static readonly Counter Parked = Metrics.CreateCounter(
        "ingestion_ot_parked_total", "Messages parked in the unknown-source inventory", "source", "reason");
    private static readonly Counter Tuples = Metrics.CreateCounter(
        "ingestion_loop_tuples_emitted_total", "Merged loop tuples published", "source");
    private static readonly Counter KafkaFailures = Metrics.CreateCounter(
        "ingestion_kafka_publish_failures_total", "Kafka publish failures (retried)", "source");
    private static readonly Counter SamplesDropped_ = Metrics.CreateCounter(
        "ingestion_samples_dropped_total", "Samples dropped: the outbox was full (Kafka stalled too long), or Kafka cannot take the sample", "source");
    private static readonly Counter DeadLettersDropped_ = Metrics.CreateCounter(
        "ingestion_ot_deadletter_dropped_total", "Dead letters not written: Kafka refused them or too many were waiting", "source");
    private static readonly Gauge FeedLagSeconds = Metrics.CreateGauge(
        "ingestion_feed_lag_seconds",
        "How late the data is when it arrives, over the loops heard in the last minute (stat: p95, max)", "source", "stat");
    private static readonly Gauge FeedDegraded = Metrics.CreateGauge(
        "ingestion_feed_degraded", "1 while the live feed is late or stopped (the reasons are on /health)", "source");
    private static readonly Gauge QueueDepth = Metrics.CreateGauge(
        "ingestion_message_queue_depth", "MQTT messages accepted and not processed yet", "source");
    private static readonly Gauge UnsentSamples = Metrics.CreateGauge(
        "ingestion_unsent_samples", "Samples not confirmed by Kafka yet", "source");
    private static readonly Counter Reconnects = Metrics.CreateCounter(
        "ingestion_mqtt_reconnects_total", "MQTT reconnect events", "source");
    private static readonly Counter ClassMismatch = Metrics.CreateCounter(
        "ingestion_class_mismatch_total", "Topic class vs payload line/process_unit disagreements (warn-only)", "source");
    private static readonly Counter UnitMismatch = Metrics.CreateCounter(
        "ingestion_unit_mismatch_total", "Source engineering-unit disagreements (warn-only)", "source");
    private static readonly Counter ModeUnrecognised_ = Metrics.CreateCounter(
        "ingestion_mode_unrecognised_total",
        "MODE values the CPLM engine cannot classify (loop will be excluded on G1)", "source");
    private static readonly Counter TicksSkipped_ = Metrics.CreateCounter(
        "ingestion_loop_ticks_skipped_total",
        "Grid ticks that produced no tuple because no source timestamp advanced", "source");
    private static readonly Counter BackfillRollupFailures = Metrics.CreateCounter(
        "ingestion_backfill_rollup_failures_total",
        "1-minute rollup rebuilds (CHG-228) that failed after a backfill load; the run still reaches LOADED");
    private static readonly Counter LateSamples = Metrics.CreateCounter(
        "ingestion_late_samples_total",
        "Messages older than their loop's newest value (CHG-228 live door), by outcome: routed to the backfill " +
        "path, too_old (dead-lettered) or buffer_full (pushed out of a full buffer, dead-lettered)", "outcome");
    private static readonly Counter JoinerOlderIgnored_ = Metrics.CreateCounter(
        "ingestion_joiner_older_ignored_total",
        "Updates the live joiner ignored because they were older than the value the loop already held for that " +
        "signal (CHG-228 Task 1.2e: a replayed or out-of-order message), by role", "role");
    private static readonly Gauge LoopsByState = Metrics.CreateGauge(
        "ingestion_loops_by_state",
        "Registered loops by ingestion state (flowing/idle/held/silent)", "source", "state");
    private static readonly Gauge LoopsMissingRole = Metrics.CreateGauge(
        "ingestion_loops_missing_role",
        "Loops that can never emit because this required signal has never been received",
        "source", "role");
    private static readonly Gauge ActiveLoops = Metrics.CreateGauge(
        "ingestion_joiner_active_loops", "Loops currently held in joiner state", "source");
    private static readonly Histogram SourceLatencyMs = Metrics.CreateHistogram(
        "ingestion_source_latency_ms", "Source timestamp → ingestion latency (ms)",
        new HistogramConfiguration
        {
            Buckets = Histogram.ExponentialBuckets(50, 2, 17), // 50 ms … ~55 min (CHG-454: a backlog is minutes)
        });

    public static void MessagesReceived(string source) => Received.WithLabels(source).Inc();
    public static void MessagesDeadLettered(string source, string reason) => DeadLettered.WithLabels(source, reason).Inc();
    public static void MessagesParked(string source, string reason) => Parked.WithLabels(source, reason).Inc();
    public static void TuplesEmitted(string source, double count = 1) => Tuples.WithLabels(source).Inc(count);
    public static void KafkaPublishFailure(string source) => KafkaFailures.WithLabels(source).Inc();
    public static void SamplesDropped(string source, int count) => SamplesDropped_.WithLabels(source).Inc(count);
    public static void DeadLettersDropped(string source, int count) => DeadLettersDropped_.WithLabels(source).Inc(count);
    /// <summary>CHG-454: the feed state, once a second.</summary>
    public static void Feed(string source, FeedState state, int unsentSamples)
    {
        FeedLagSeconds.WithLabels(source, "p95").Set((state.LagP95Ms ?? 0) / 1000.0);
        FeedLagSeconds.WithLabels(source, "max").Set((state.LagMaxMs ?? 0) / 1000.0);
        FeedDegraded.WithLabels(source).Set(state.Degraded ? 1 : 0);
        QueueDepth.WithLabels(source).Set(state.QueueDepth);
        UnsentSamples.WithLabels(source).Set(unsentSamples);
    }
    public static void MqttReconnect(string source) => Reconnects.WithLabels(source).Inc();
    public static void ClassMismatchWarning(string source) => ClassMismatch.WithLabels(source).Inc();
    public static void UnitMismatchWarning(string source) => UnitMismatch.WithLabels(source).Inc();
    public static void ModeUnrecognised(string source) => ModeUnrecognised_.WithLabels(source).Inc();
    public static void TicksSkipped(string source, double count) { if (count > 0) TicksSkipped_.WithLabels(source).Inc(count); }
    public static void BackfillRollupFailed() => BackfillRollupFailures.Inc();
    public static void LateSample(string outcome, double count = 1) => LateSamples.WithLabels(outcome).Inc(count);
    internal static double LateSampleCount(string outcome) => LateSamples.WithLabels(outcome).Value;   // tests
    /// <summary>CHG-228 Task 6.1e: the late-sample counters by outcome, for /health.</summary>
    public static IReadOnlyDictionary<string, double> LateSampleCounts() =>
        LateOutcomes.All.ToDictionary(o => o, o => LateSamples.WithLabels(o).Value);
    public static void JoinerActiveLoops(string source, int count) => ActiveLoops.WithLabels(source).Set(count);
    public static void JoinerOlderIgnored(string role) => JoinerOlderIgnored_.WithLabels(role).Inc();
    internal static double JoinerOlderIgnoredCount(string role) => JoinerOlderIgnored_.WithLabels(role).Value;   // tests

    /// <summary>Publish the fleet roll-up. Alert on `held` climbing: it means the OT
    /// side stopped publishing a required signal and those loops are silently lost.</summary>
    public static void LoopHealth(string source, LoopHealthSummary summary)
    {
        LoopsByState.WithLabels(source, LoopHealthState.Flowing).Set(summary.Flowing);
        LoopsByState.WithLabels(source, LoopHealthState.Idle).Set(summary.Idle);
        LoopsByState.WithLabels(source, LoopHealthState.Held).Set(summary.Held);
        LoopsByState.WithLabels(source, LoopHealthState.Silent).Set(summary.Silent);
        foreach (var (role, count) in summary.MissingByRole)
            LoopsMissingRole.WithLabels(source, role).Set(count);
    }
    public static void SourceLatency(double ms) { if (ms >= 0) SourceLatencyMs.Observe(ms); }
}
