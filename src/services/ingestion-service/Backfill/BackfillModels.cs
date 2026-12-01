using System.Globalization;
using System.Text.Json;

namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228: run states (lane contract). QUEUED -> LOADING -> VERIFYING -> LOADED -> RECALCULATING -> DONE;
/// FAILED and CANCELLED are the other end states. Ingestion owns QUEUED to LOADED; cplm-api reports the rest.</summary>
public static class BackfillStates
{
    public const string Queued = "QUEUED";
    public const string Loading = "LOADING";
    public const string Verifying = "VERIFYING";
    public const string Loaded = "LOADED";
    public const string Recalculating = "RECALCULATING";
    public const string Done = "DONE";
    public const string Failed = "FAILED";
    public const string Cancelled = "CANCELLED";

    /// <summary>The states that block a MANUAL start, that the runner drives and that cancel can stop.</summary>
    public static bool IsActive(string state) => state is Queued or Loading or Verifying;
    public static bool IsEnd(string state) => state is Done or Failed or Cancelled;
}

/// <summary>CHG-228 Task 1.5c: what cplm-api recalculates once a run's samples are loaded. Raw loading is the same for
/// both (only missing points; our value is kept where both exist). Stored in backfill_run.mode and in the run event.</summary>
public static class BackfillModes
{
    public const string FillGaps = "FILL_GAPS";
    public const string RecalculateAll = "RECALCULATE_ALL";

    /// <summary>The configured text as a mode; anything else gives the default RECALCULATE_ALL.</summary>
    public static string Parse(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        FillGaps => FillGaps,
        _ => RecalculateAll,
    };
}

public static class BackfillTriggers
{
    public const string Manual = "MANUAL";
    public const string Auto = "AUTO";
    public const string LateLive = "LATE_LIVE";
}

public enum StartDecision { Start, Queue, Conflict }

/// <summary>CHG-228: who may start while another run is active (controller ruling, 28 Nov).</summary>
public static class BackfillStartRule
{
    /// <summary>MANUAL: 409 while any run is QUEUED, LOADING or VERIFYING. AUTO (Phase 5): queues behind them.
    /// LATE_LIVE (Task 1.7): never blocked.</summary>
    public static StartDecision Decide(string trigger, int activeRuns) => trigger switch
    {
        BackfillTriggers.Manual => activeRuns > 0 ? StartDecision.Conflict : StartDecision.Start,
        BackfillTriggers.Auto => activeRuns > 0 ? StartDecision.Queue : StartDecision.Start,
        BackfillTriggers.LateLive => StartDecision.Start,
        _ => throw new ArgumentException($"unknown backfill trigger '{trigger}'", nameof(trigger)),
    };

    /// <summary>Same source, same loops (stored normalised, see <see cref="BackfillRequest.NormalizedLoopIds"/>)
    /// and same range: a later start of it resumes the earlier run.</summary>
    public static bool SameRequest(BackfillRunRow row, NewBackfillRun run) =>
        row.DataSourceId == run.DataSourceId && row.FromMs == run.FromMs && row.ToMs == run.ToMs
        && row.LoopIds.SequenceEqual(run.LoopIds, StringComparer.Ordinal);

    /// <summary>The newest run of the same request hands over its cursor, counts and hours only when it stopped
    /// early (FAILED or CANCELLED). After a LOADED one a new start begins afresh (and skips what we hold).</summary>
    public static BackfillRunRow? ResumeFrom(BackfillRunRow? newestSameRequest) =>
        newestSameRequest is { State: BackfillStates.Failed or BackfillStates.Cancelled } ? newestSameRequest : null;

    /// <summary>What a new start takes over (both stores call this). A LATE_LIVE run never takes over anything: the
    /// late-sample router keeps its own counts and hours (CHG-228 Task 1.7 review).</summary>
    public static BackfillRunRow? ResumeFor(NewBackfillRun run, BackfillRunRow? newestSameRequest) =>
        run.Trigger == BackfillTriggers.LateLive ? null : ResumeFrom(newestSameRequest);
}

/// <param name="GapIds">CHG-236 Task 5.2: the data gaps an AUTO run was started for (ingestion.backfill_run.gap_ids).</param>
public sealed record NewBackfillRun(
    Guid DataSourceId, IReadOnlyList<string> LoopIds, long FromMs, long ToMs, string Trigger, string CreatedBy,
    IReadOnlyList<Guid>? GapIds = null, string Mode = BackfillModes.RecalculateAll);

public sealed record StartResult(StartDecision Decision, Guid? BackfillId);

/// <summary>ingestion.backfill_run row (Dapper, MatchNamesWithUnderscores).</summary>
public sealed class BackfillRunRow
{
    public Guid BackfillId { get; set; }
    public Guid DataSourceId { get; set; }
    public string[] LoopIds { get; set; } = Array.Empty<string>();
    public long FromMs { get; set; }
    public long ToMs { get; set; }
    public string Mode { get; set; } = BackfillModes.RecalculateAll;
    public string State { get; set; } = BackfillStates.Queued;
    public string Trigger { get; set; } = BackfillTriggers.Manual;
    public long ReadCount { get; set; }
    public long PublishedCount { get; set; }
    public long SkippedCount { get; set; }
    public string Cursor { get; set; } = "{}";
    /// <summary>Not read by the store (it can be megabytes): only whether it was stored.</summary>
    public string? Preview { get; set; }
    public bool HasPreview { get; set; }
    /// <summary>Review I-2: the stored preview's skipped list as JSON ([{loopId, reason}]), read by GET /backfills and GET
    /// /backfills/{id} only; null until the runner stored its preview (when the run starts loading).</summary>
    public string? PreviewSkipped { get; set; }
    public string? Error { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    /// <summary>Stored by Task 1.5b from cplm-api's DONE event; null until then.</summary>
    public long? ResultsUpdated { get; set; }
    public long? DaysUpdated { get; set; }
    /// <summary>CHG-236 Task 5.2: the data gaps an AUTO run was started for; null for the other triggers.</summary>
    public Guid[]? GapIds { get; set; }
}

/// <summary>v2.10.2 (review M-4): a later note on a run is added to the earlier one, never put in its place, so a DONE
/// note from cplm-api keeps "Skipped during the load: ..." beside it. BackfillRunStore's SQL does the same.</summary>
public static class BackfillRunNotes
{
    public const string Separator = "; ";

    public static string? Join(string? earlier, string? note) =>
        string.IsNullOrEmpty(note) ? earlier : string.IsNullOrEmpty(earlier) ? note : earlier + Separator + note;
}

/// <summary>One loaded loop-hour (ingestion.backfill_run_hour): what we held before and what was published.
/// VERIFYING waits until our historian holds HeldBefore + Published in that hour.</summary>
public sealed record BackfillRunHour(Guid BackfillId, string LoopId, long HourMs, int HeldBefore, int Published)
{
    public int Target => HeldBefore + Published;
}

/// <summary>The resume cursor: per loop, the start of the last loop-hour whose samples Kafka acknowledged.</summary>
public sealed class BackfillCursor
{
    public Dictionary<string, long> Done { get; } = new(StringComparer.Ordinal);

    public bool IsDone(string loopId, long hourMs) => Done.TryGetValue(loopId, out var d) && hourMs <= d;
    public void MarkDone(string loopId, long hourMs) => Done[loopId] = hourMs;

    public string ToJson() => JsonSerializer.Serialize(Done);

    public static BackfillCursor FromJson(string? json)
    {
        var c = new BackfillCursor();
        if (string.IsNullOrWhiteSpace(json)) return c;
        try
        {
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, long>>(json) ?? new()) c.Done[k] = v;
        }
        catch (JsonException) { /* a damaged cursor restarts the run; already-held timestamps are still skipped */ }
        return c;
    }
}

public sealed record BackfillProgress(BackfillCursor Cursor, long Read, long Published, long Skipped);

/// <summary>v2.10.2 (CHG-252): how many of a run's loops finished loading, for the Backfill tab's "N of M loops".</summary>
public static class BackfillLoopCounts
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlySet<string> NoLoops = new HashSet<string>();

    /// <summary>Review I-2: the loops the runner loads. A start stores its skipped loops on the run too (unknown, not on the
    /// plant history: a resume classifies them again), and the runner loads only the rest. So the run's loop ids minus the
    /// loops its stored preview lists as skipped (case-insensitive). A loop the preview could not check in time
    /// (<see cref="BackfillPreviewer.NotCheckedInTime"/>) is still loaded, so it stays. Before the runner stored its
    /// preview (QUEUED, the first seconds of LOADING) or with a skipped list that cannot be read, every loop id counts.</summary>
    public static IReadOnlyList<string> Loaded(BackfillRunRow run)
    {
        var skipped = SkippedIds(run.PreviewSkipped);
        return skipped.Count == 0 ? run.LoopIds : run.LoopIds.Where(id => !skipped.Contains(id)).ToArray();
    }

    /// <summary>The rule follows the runner's cursor (<see cref="BackfillRunner"/> LoadAsync): per loop it holds the START
    /// of the last loop-hour Kafka acknowledged (MarkDone(loop, from)), never to_ms, and the runner walks loops outer,
    /// hours inner over <see cref="BackfillTime.Hours"/>. So a loop is done when its cursor reached the start of the run's
    /// last hour (the runner's own IsDone test for that hour). Loops dropped mid-run never move their cursor: in QUEUED
    /// (a resume takes over the cursor), LOADING, FAILED and CANCELLED they count as not done. Once the run is past LOADING
    /// (VERIFYING, LOADED, RECALCULATING, DONE) every loop it loads counts as done. Total and done count the same loops
    /// (<see cref="Loaded"/>).</summary>
    public static (int Total, int Done) Of(BackfillRunRow run)
    {
        var loops = Loaded(run);
        if (run.State is BackfillStates.Verifying or BackfillStates.Loaded or BackfillStates.Recalculating or BackfillStates.Done)
            return (loops.Count, loops.Count);
        if (run.ToMs <= run.FromMs) return (loops.Count, 0);
        var lastHourMs = run.FromMs + (run.ToMs - 1 - run.FromMs) / BackfillTime.HourMs * BackfillTime.HourMs;
        var cursor = BackfillCursor.FromJson(run.Cursor);
        return (loops.Count, loops.Count(loopId => cursor.IsDone(loopId, lastHourMs)));
    }

    private static IReadOnlySet<string> SkippedIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return NoLoops;
        try
        {
            return (JsonSerializer.Deserialize<List<SkippedLoop?>>(json, WebJson) ?? new())
                .Where(s => s?.LoopId is not null && s.Reason != BackfillPreviewer.NotCheckedInTime)
                .Select(s => s!.LoopId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { return NoLoops; }   // a damaged list: every loop id counts, as before the preview
    }
}

/// <summary>The run on the REST wire (camelCase; lane contract "Backfill REST JSON").</summary>
/// <param name="DataSourceId">v2.10.2 (review M-7), additive: the plant history source of the run, so the panel can find
/// its own source's run in GET /backfills.</param>
/// <param name="GapIds">v2.10.2, additive: the data gaps the run was started for (null when none). A gap-list Retry is a
/// MANUAL run too; this tells the panel it is not the panel's own run.</param>
/// <param name="LoopsTotal">v2.10.2 (CHG-252), additive: the loops the runner loads (<see cref="BackfillLoopCounts.Loaded"/>,
/// review I-2: the run's loop ids without the ones its preview skipped).</param>
/// <param name="LoopsDone">v2.10.2 (CHG-252), additive: those of them that finished loading (<see cref="BackfillLoopCounts.Of"/>).</param>
public sealed record BackfillRunDto(
    Guid BackfillId, string State, string Trigger, string FromUtc, string ToUtc, IReadOnlyList<string> LoopIds,
    long ReadCount, long PublishedCount, long SkippedCount, long? ResultsUpdated, long? DaysUpdated, string? Error,
    string CreatedBy, string CreatedAt, string? FinishedAt, string Mode, Guid DataSourceId, IReadOnlyList<Guid>? GapIds,
    int LoopsTotal, int LoopsDone)
{
    public static BackfillRunDto From(BackfillRunRow r)
    {
        var (loopsTotal, loopsDone) = BackfillLoopCounts.Of(r);
        return new(r.BackfillId, r.State, r.Trigger, BackfillTime.Iso(r.FromMs), BackfillTime.Iso(r.ToMs), r.LoopIds,
            r.ReadCount, r.PublishedCount, r.SkippedCount, r.ResultsUpdated, r.DaysUpdated, r.Error, r.CreatedBy,
            BackfillTime.Iso(r.CreatedAt), r.FinishedAt is { } f ? BackfillTime.Iso(f) : null, r.Mode, r.DataSourceId, r.GapIds,
            loopsTotal, loopsDone);
    }
}

/// <summary>Hour chunks, grid counts and the UTC text form shared by preview and runner.</summary>
public static class BackfillTime
{
    public const long HourMs = 3_600_000;

    /// <summary>[from + k h, from + (k+1) h) clipped at to: the buckets IoTDB's GROUP BY ([from, to), 1h) returns,
    /// so OT counts, our counts and the runner's chunks share their keys.</summary>
    public static IEnumerable<(long From, long To)> Hours(long fromMs, long toMs)
    {
        for (var s = fromMs; s < toMs; s += HourMs) yield return (s, Math.Min(s + HourMs, toMs));
    }

    /// <summary>Grid boundaries in [from, to): 3600 / grid seconds for a whole hour (720 at 5 s).</summary>
    public static int Expected(long fromMs, long toMs, int gridSeconds)
    {
        var g = gridSeconds * 1000L;
        return (int)Math.Max(0, (toMs - 1) / g - (fromMs - 1) / g);   // epoch ms are positive: / is floor
    }

    public static string Iso(long ms) => Iso(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);

    public static string Iso(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
