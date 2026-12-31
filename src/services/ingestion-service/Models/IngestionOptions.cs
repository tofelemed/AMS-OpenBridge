namespace Traverse.IngestionService.Models;

/// <summary>What happens to a message whose loop is not registered (it is always counted in the unknown-source list).</summary>
public enum UnregisteredPolicy
{
    /// <summary>Counted, then dropped.</summary>
    Count,
    /// <summary>Counted, and a dead letter is written as well.</summary>
    DeadLetter,
}

/// <summary>CHG-454 (CPA-DEV-ING-001): the message path and feed-alarm settings (Ingestion:* in configuration).</summary>
/// <param name="UnknownFlushSeconds">How often the unknown-source counts go to the database.</param>
/// <param name="QueueCapacity">Messages accepted from MQTT and not yet processed. They are already acknowledged, so this
/// is also the most a killed process can lose.</param>
/// <param name="OutboxCapacity">Samples kept while Kafka does not confirm; beyond it the oldest are dropped and counted.</param>
/// <param name="DeadLetterCapacity">Dead letters waiting for Kafka; beyond it new ones are dropped and counted.</param>
/// <param name="LagWarnSeconds">The feed is degraded when its data is this late.</param>
/// <param name="StallSeconds">The feed is degraded when no message at all arrived for this long.</param>
public sealed record IngestionOptions(
    UnregisteredPolicy Unregistered = UnregisteredPolicy.Count, int UnknownFlushSeconds = 60, int QueueCapacity = 2_000,
    int OutboxCapacity = 50_000, int DeadLetterCapacity = 10_000, int LagWarnSeconds = 60, int StallSeconds = 120)
{
    public static IngestionOptions From(IConfiguration config, ILogger logger)
    {
        var d = new IngestionOptions();
        return new IngestionOptions(
            Policy(), Int("UnknownFlushSeconds", d.UnknownFlushSeconds), Int("QueueCapacity", d.QueueCapacity),
            Int("OutboxCapacity", d.OutboxCapacity), Int("DeadLetterCapacity", d.DeadLetterCapacity),
            Int("LagWarnSeconds", d.LagWarnSeconds), Int("StallSeconds", d.StallSeconds));

        UnregisteredPolicy Policy()
        {
            var text = config["Ingestion:UnregisteredPolicy"]?.Trim();
            if (string.IsNullOrEmpty(text)) return d.Unregistered;
            // By name only: Enum.TryParse would also take "1".
            foreach (var p in Enum.GetValues<UnregisteredPolicy>())
                if (string.Equals(text, p.ToString(), StringComparison.OrdinalIgnoreCase)) return p;
            Report("UnregisteredPolicy", text, "count or deadletter", d.Unregistered);
            return d.Unregistered;
        }

        int Int(string key, int fallback)
        {
            var text = config["Ingestion:" + key]?.Trim();
            if (string.IsNullOrEmpty(text)) return fallback;
            if (int.TryParse(text, out var v) && v > 0) return v;
            Report(key, text, "a whole number above 0", fallback);
            return fallback;
        }

        void Report(string key, string value, string expected, object used) => logger.LogError(
            "Ingestion__{Key}='{Value}' is not valid (expected {Expected}); using {Used}", key, value, expected, used);
    }
}
