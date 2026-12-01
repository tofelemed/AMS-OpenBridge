using System.Globalization;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - one state change of a backfill run on traverse.cpa.backfill.runs.v1 (key = backfill
/// id), the contract ingestion-service writes (its Backfill/BackfillRunEvent.cs): backfill_id, state, loop_ids, from_ms, to_ms,
/// mode, published, origin ("ingestion" | "cplm-api"), at (ISO-8601). cplm-api adds results_updated / days_updated on DONE
/// (null otherwise) and error: the reason of a FAILED run, or why a DONE run updated nothing ("results too old to recalculate").
/// </summary>
public sealed record BackfillRunEvent(
    Guid BackfillId, string State, IReadOnlyList<string> LoopIds, long FromMs, long ToMs, string Mode,
    long Published, string Origin, DateTimeOffset At)
{
    public const string IngestionOrigin = "ingestion";
    public const string CplmApiOrigin = "cplm-api";
    public const string Loaded = "LOADED";
    public const string Recalculating = "RECALCULATING";
    public const string Done = "DONE";
    public const string Failed = "FAILED";

    public long? ResultsUpdated { get; init; }
    public long? DaysUpdated { get; init; }
    public string? Error { get; init; }

    public string ToJson() => JsonSerializer.Serialize(new
    {
        backfill_id = BackfillId,
        state = State,
        loop_ids = LoopIds,
        from_ms = FromMs,
        to_ms = ToMs,
        mode = Mode,
        published = Published,
        origin = Origin,
        at = At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        results_updated = ResultsUpdated,
        days_updated = DaysUpdated,
        error = Error,
    });

    /// <summary>The event, or null when it is not one (no JSON object, no backfill id, no state). A missing time reads as
    /// <see cref="DateTimeOffset.MinValue"/>; state upper case, origin lower case, mode FILL_GAPS unless RECALCULATE_ALL.</summary>
    public static BackfillRunEvent? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !Guid.TryParse(S(r, "backfill_id"), out var id)) return null;
            var state = S(r, "state");
            if (string.IsNullOrWhiteSpace(state)) return null;
            var loops = r.TryGetProperty("loop_ids", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToList()
                : new List<string>();
            var at = DateTimeOffset.TryParse(S(r, "at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var a) ? a : DateTimeOffset.MinValue;
            return new BackfillRunEvent(id, state.Trim().ToUpperInvariant(), loops, N(r, "from_ms") ?? 0, N(r, "to_ms") ?? 0,
                BackfillGateRule.NormalizeMode(S(r, "mode")), N(r, "published") ?? 0, (S(r, "origin") ?? "").Trim().ToLowerInvariant(), at)
            {
                ResultsUpdated = N(r, "results_updated"),
                DaysUpdated = N(r, "days_updated"),
                Error = S(r, "error"),
            };
        }
        catch (JsonException) { return null; }
    }

    private static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long? N(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
}

/// <summary>Puts cplm-api's run events on the runs topic (an interface so the flow tests run without Kafka).</summary>
public interface IBackfillRunEventPublisher
{
    Task PublishAsync(BackfillRunEvent evt, CancellationToken ct);
}

/// <summary>CHG-233 - "Cplm:Backfill": the recalculation after a backfill (consumers instance only).</summary>
public sealed class BackfillRecalcOptions
{
    public const string SectionName = "Cplm:Backfill";
    /// <summary>False = LOADED events are left unread and no recalculation is followed.</summary>
    public bool Enabled { get; set; } = true;
    public string RunsTopic { get; set; } = "traverse.cpa.backfill.runs.v1";
    /// <summary>The run-event consumer's group: ONE member only (the consumers instance), like every CPLM consumer group.</summary>
    public string ConsumerGroupId { get; set; } = "traverse-cpa-cplm-backfill-runs";
    /// <summary>How often the monitor reads the bounded jobs' state from Flink.</summary>
    public int PollSeconds { get; set; } = 30;
    /// <summary>How long DONE waits, after the last job FINISHED, for the result consumer to store the job's rows; then DONE
    /// goes out with the counts so far and the note "some results were still arriving".</summary>
    public int CompletionTimeoutMinutes { get; set; } = 30;
    /// <summary>Final-review minor (b): the longest one bounded job may run (from its submission). Past it the job is cancelled
    /// through the Flink client, its backfill ends FAILED ("took too long") and the next queued backfill starts. Below 1 = 180.</summary>
    public int JobTimeoutMinutes { get; set; } = 180;
    /// <summary>CHG-235 (Task 4.1): how long the episode rebuild of one loop and window kind waits to be in step with the live
    /// episode service; then that loop / kind is left as it is (counted in episodes_left, reason "not in step") and not retried.</summary>
    public int EpisodeRebuildMaxWaitMinutes { get; set; } = 60;
    /// <summary>
    /// The gate window kinds a recalculation targets, comma separated: the live Fusion job's fuse-window-kinds (default
    /// 12h,24h). No other kind of gate result exists, so a 4 h target would insert a row the live job never writes.
    /// Change it together with the Fusion job's setting.
    /// </summary>
    public string WindowKinds { get; set; } = "12h,24h";

    public const int DefaultMaxMarkHoursPerJob = 48;
    /// <summary>
    /// CHG-233 (3.4b): the most hours of 15-min marks one bounded recalculation job calculates. The job holds each loop's whole
    /// read range (its marks + 24 h + the persistence history) in memory, so after the cuts at configuration deployments every
    /// segment is split into chunks of at most this many hours, run one after another (7 days in one job: about 0.6 GB per
    /// subtask for a 5 s loop with 2 peers, up to about 2.9 GB for a 1 s loop, on a TaskManager of about 3.5 GB). Below 1 = 48.
    /// </summary>
    public int MaxMarkHoursPerJob { get; set; } = DefaultMaxMarkHoursPerJob;

    public const int DefaultMaxLoopsPerJob = 20;
    /// <summary>
    /// CHG-233 (6.2d): the most loops one bounded recalculation job holds. A plant-wide run (about 161 loops, no bundles at
    /// Marun) would otherwise be ONE job of unknown length against <see cref="JobTimeoutMinutes"/>; each part is cut into
    /// batches of at most this many loops, one job each, run one after another. 0 or less = no limit.
    /// </summary>
    public int MaxLoopsPerJob { get; set; } = DefaultMaxLoopsPerJob;

    /// <summary>
    /// CHG-239 (6.2f): false = every recalculation job gets <c>--evidence-emit none</c> (no evidence set for the recalculated
    /// windows; rebuilt on demand from the historian). Recorded on each part (<c>evidence_enabled</c>) and re-used by a re-plan.
    /// </summary>
    public bool EvidenceEnabled { get; set; } = true;

    public const int DefaultSeriesCache = 4;
    /// <summary>CHG-239 (Task 3.6, 6.2g): <c>--series-cache</c>, how many decoded historian series one subtask keeps so a series
    /// read for one loop serves its linked loops too (0 = off). Costs up to N + 1 decoded series per subtask on the heap.</summary>
    public int SeriesCache { get; set; } = DefaultSeriesCache;

    /// <summary>
    /// CHG-242 (v2.10.2, owner decision Q2, 1 Dec): a recalculated result whose window holds historian samples stored before
    /// quality was recorded (historian_quality_assumed) may replace the stored result when it holds MORE samples; the same
    /// or fewer keeps the stored one (counted keptAssumedQuality, named in the DONE note). False restores ruling (b) of the
    /// v2.10.1 final review (C-I3): such a result only fills a missing window. Read by the result consumer (the rule) and
    /// the monitor (the note's wording). A value that is not true / false stops cplm-api when the configuration binds.
    /// </summary>
    public bool AssumedQualityMayReplace { get; set; } = true;

    /// <summary><see cref="WindowKinds"/> parsed (shortest first).</summary>
    public IReadOnlyList<string> Kinds => ParseWindowKinds(WindowKinds);

    /// <summary>The kinds of a setting: trimmed, lower case, distinct, shortest first; blank = 12h,24h.</summary>
    public static IReadOnlyList<string> ParseWindowKinds(string? setting)
    {
        var kinds = (setting ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.ToLowerInvariant()).Distinct(StringComparer.Ordinal)
            .OrderBy(KindMinutes).ThenBy(k => k, StringComparer.Ordinal).ToList();
        return kinds.Count == 0 ? new[] { "12h", "24h" } : kinds;
    }

    /// <summary>A window kind's length in minutes ("12h" = 720, "30m" = 30, "1d" = 1440); unreadable = int.MaxValue.</summary>
    public static int KindMinutes(string kind)
    {
        if (kind.Length < 2 || !int.TryParse(kind[..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return int.MaxValue;
        return char.ToLowerInvariant(kind[^1]) switch { 'm' => n, 'h' => n * 60, 'd' => n * 1440, _ => int.MaxValue };
    }
}

public sealed class KafkaBackfillRunEventPublisher : IBackfillRunEventPublisher, IDisposable
{
    private readonly Lazy<IProducer<string, string>> _producer;
    private readonly string _topic;

    public KafkaBackfillRunEventPublisher(IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions> kafka, IOptions<BackfillRecalcOptions> options)
    {
        _topic = options.Value.RunsTopic;
        var brokers = kafka.Value.BootstrapServers;
        // built on first use; acknowledged by every replica (a lost DONE would leave the run RECALCULATING on the screen)
        _producer = new Lazy<IProducer<string, string>>(() => new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = brokers, Acks = Acks.All, EnableIdempotence = true, MessageTimeoutMs = 30_000,
        }).Build());
    }

    public async Task PublishAsync(BackfillRunEvent evt, CancellationToken ct)
        => await _producer.Value.ProduceAsync(_topic, new Message<string, string> { Key = evt.BackfillId.ToString(), Value = evt.ToJson() }, ct);

    public void Dispose()
    {
        if (!_producer.IsValueCreated) return;
        _producer.Value.Flush(TimeSpan.FromSeconds(5));
        _producer.Value.Dispose();
    }
}
