using System.Text.Json;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>Where one record goes. The two drops are misplaced records: they are counted and logged, never stored.</summary>
public enum BackfillRoute { Live, Backfill, DropLiveOnBackfillTopic, DropBackfillOnLiveTopic }

/// <summary>
/// CHG-235 (data-gap backfill, controller ruling 28 Nov) - recalculated condition and System Response events never travel
/// on the live topics: the live Flink jobs (Fusion among them) read those and would take a past event for a current one.
/// They come on their own topics, read only by cplm-api (traverse.cpa.clpm.condition.backfill.v1,
/// traverse.cpa.clpm.response.results.backfill.v1). A consumer reads its live topic and its backfill topic in one
/// single-member group, and routes each record by (topic, purpose):
///   live topic, not BACKFILL       -> the live path, unchanged;
///   backfill topic, BACKFILL       -> the backfill writer;
///   backfill topic, not BACKFILL   -> dropped and counted (a live producer pointed at the wrong topic);
///   live topic, BACKFILL           -> dropped and counted (a recalculation pointed at the live topic).
/// A blank backfill topic, or one equal to the live topic, is not read (logged as an Error): a typo must never route
/// live records to the backfill writer or drop them.
/// </summary>
public sealed class BackfillTopicGuard
{
    private const int LogEvery = 100;
    private readonly string _consumer;
    private readonly ILogger _logger;
    private long _liveOnBackfill;
    private long _backfillOnLive;

    /// <param name="drops">CHG-235 (final review, minor 8): the registry /health reads the drop counters from (null = none).</param>
    public BackfillTopicGuard(string consumer, string liveTopic, string? backfillTopic, ILogger logger, BackfillTopicDrops? drops = null)
    {
        _consumer = consumer;
        _logger = logger;
        drops?.Add(this);
        var usable = !string.IsNullOrWhiteSpace(backfillTopic) && !string.Equals(backfillTopic.Trim(), liveTopic, StringComparison.Ordinal);
        BackfillTopic = usable ? backfillTopic!.Trim() : null;
        Topics = BackfillTopic is null ? new[] { liveTopic } : new[] { liveTopic, BackfillTopic };
        if (!usable)
            _logger.LogError("[{Consumer}] backfill topic '{Backfill}' is blank or the live topic '{Live}': not read, recalculated records will not be stored",
                consumer, backfillTopic, liveTopic);
    }

    /// <summary>The topics to subscribe to: the live one, then the backfill one when it is usable.</summary>
    public IReadOnlyList<string> Topics { get; }

    /// <summary>The consumer this guard routes for ("conditions", "response").</summary>
    public string Consumer => _consumer;

    public string? BackfillTopic { get; }

    /// <summary>Records without purpose BACKFILL that arrived on the backfill topic, since start.</summary>
    public long LiveOnBackfillDropped => Interlocked.Read(ref _liveOnBackfill);

    /// <summary>Records with purpose BACKFILL that arrived on the live topic, since start.</summary>
    public long BackfillOnLiveDropped => Interlocked.Read(ref _backfillOnLive);

    public static BackfillRoute Route(bool fromBackfillTopic, bool backfillRecord) => (fromBackfillTopic, backfillRecord) switch
    {
        (true, true) => BackfillRoute.Backfill,
        (true, false) => BackfillRoute.DropLiveOnBackfillTopic,
        (false, true) => BackfillRoute.DropBackfillOnLiveTopic,
        _ => BackfillRoute.Live,
    };

    /// <summary>The route of one record; a drop is counted and logged (Warning on the first and every 100th of its kind).</summary>
    public BackfillRoute Classify(string topic, bool backfillRecord)
    {
        var route = Route(BackfillTopic is not null && string.Equals(topic, BackfillTopic, StringComparison.Ordinal), backfillRecord);
        if (route == BackfillRoute.DropLiveOnBackfillTopic)
            Warn(Interlocked.Increment(ref _liveOnBackfill), "record without purpose BACKFILL", topic);
        else if (route == BackfillRoute.DropBackfillOnLiveTopic)
            Warn(Interlocked.Increment(ref _backfillOnLive), "purpose BACKFILL record", topic);
        return route;
    }

    /// <summary>True for a record with top-level purpose BACKFILL (case and spaces ignored, as BackfillGateRule.IsBackfill).
    /// A record without the key (the live Condition job writes none) is not parsed.</summary>
    public static bool IsBackfillRecord(string json)
    {
        if (!json.Contains("\"purpose\"", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("purpose", out var p)
                   && p.ValueKind == JsonValueKind.String && BackfillGateRule.IsBackfill(p.GetString());
        }
        catch (JsonException) { return false; }
    }

    private void Warn(long count, string what, string topic)
    {
        if (count == 1 || count % LogEvery == 0)
            _logger.LogWarning("[{Consumer}] {What} on {Topic} dropped ({Count} dropped since start)", _consumer, what, topic, count);
    }
}

/// <summary>
/// CHG-235 (final review, minor 8) - the topic guards of this process, so /health shows their drop counters
/// (consumers.backfillTopicDrops: per consumer, the live records dropped from the backfill topic and the recalculated records
/// dropped from the live topic). A guard registers itself when it is built; a second guard of the same consumer replaces it.
/// </summary>
public sealed class BackfillTopicDrops
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BackfillTopicGuard> _guards = new(StringComparer.Ordinal);

    public void Add(BackfillTopicGuard guard) => _guards[guard.Consumer] = guard;

    /// <summary>{ consumer: { liveOnBackfillDropped, backfillOnLiveDropped } }, consumers in name order.</summary>
    public IReadOnlyDictionary<string, BackfillTopicDropCounts> Snapshot() =>
        _guards.OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new BackfillTopicDropCounts(g.Value.LiveOnBackfillDropped, g.Value.BackfillOnLiveDropped));
}

/// <summary>One guard's drop counters since start (serialised camelCase by /health).</summary>
public sealed record BackfillTopicDropCounts(long LiveOnBackfillDropped, long BackfillOnLiveDropped);
