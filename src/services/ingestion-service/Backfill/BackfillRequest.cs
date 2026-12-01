namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228: body of POST /backfills/preview and POST /backfills (camelCase on the wire).</summary>
/// <param name="AllLoops">CHG-245 (DEF-3, owner decision Q3), JSON <c>allLoops</c>: every active loop. The server expands it
/// (<see cref="Gaps.AutoBackfillRules.ActiveLoops"/>) and a start stores the expanded list on the run; loopIds must then be
/// empty or left out. An empty loopIds never means "all".</param>
public sealed record BackfillRequest(Guid DataSourceId, string[]? LoopIds, DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    bool AllLoops = false)
{
    public long FromMs => FromUtc.ToUnixTimeMilliseconds();
    public long ToMs => ToUtc.ToUnixTimeMilliseconds();

    public string[] NormalizedLoopIds() => Normalize(LoopIds ?? Array.Empty<string>());

    /// <summary>Trimmed, once each (case-insensitive, first spelling kept), in a stable order: the run register
    /// compares loop sets as arrays when a later start resumes an earlier run.</summary>
    public static string[] Normalize(IEnumerable<string> loopIds) => loopIds
        .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

/// <summary>CHG-228 settings (Backfill:* in configuration).</summary>
/// <param name="PreviewBudgetSeconds">CHG-245 (F1) Backfill:PreviewBudgetSeconds: the whole Check, below nginx's 60 s; loops
/// not finished by then are listed as "Not checked in time".</param>
/// <param name="PreviewStatementSeconds">CHG-245 (F1) Backfill:PreviewStatementSeconds: one preview statement on either
/// IoTDB (the run keeps the clients' own timeouts).</param>
public sealed record BackfillOptions(
    int MaxSpanDays = 7, int MaxAgeDays = 90, int VerifyTimeoutMinutes = 15, int VerifyPollSeconds = 10,
    int PollSeconds = 5, string RecalcMode = BackfillModes.RecalculateAll, int PreviewBudgetSeconds = 40,
    int PreviewStatementSeconds = 10)
{
    /// <summary>The end of a range stays this far behind now, so a backfill never races the live feed.</summary>
    public static readonly TimeSpan MinEndAge = TimeSpan.FromMinutes(10);

    public static BackfillOptions From(IConfiguration c) => new(
        Int(c, "Backfill:MaxSpanDays", 7), Int(c, "Backfill:MaxAgeDays", 90),
        Int(c, "Backfill:VerifyTimeoutMinutes", 15), Int(c, "Backfill:VerifyPollSeconds", 10),
        Int(c, "Backfill:PollSeconds", 5),
        // CHG-228 Task 1.5c: FILL_GAPS | RECALCULATE_ALL; the server decides, never the client. Default: recalculate all.
        BackfillModes.Parse(c["Backfill:RecalcMode"]),
        Int(c, "Backfill:PreviewBudgetSeconds", 40), Int(c, "Backfill:PreviewStatementSeconds", 10));

    private static int Int(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], out var v) && v > 0 ? v : fallback;
}

/// <summary>CHG-228: the range rules, the same for preview and start (400 with error + field).</summary>
public static class BackfillRules
{
    /// <summary>CHG-245: both "All loops" and a list of loops were sent.</summary>
    public const string BothLoopChoices = "Choose All loops or enter loops, not both";

    public static (string Error, string Field)? Validate(BackfillRequest r, DateTimeOffset now, BackfillOptions o)
    {
        if (r.DataSourceId == Guid.Empty) return ("Choose a data source", "dataSourceId");
        var listed = r.NormalizedLoopIds().Length > 0;
        if (r.AllLoops && listed) return (BothLoopChoices, "loopIds");   // CHG-245
        if (!r.AllLoops && !listed) return ("Enter at least one loop", "loopIds");
        if (r.FromUtc >= r.ToUtc) return ("From must be before To", "fromUtc");
        if (r.ToUtc - r.FromUtc > TimeSpan.FromDays(o.MaxSpanDays))
            return ($"The range can be at most {o.MaxSpanDays} days", "toUtc");
        if (r.FromUtc < now - TimeSpan.FromDays(o.MaxAgeDays))
            return ($"From can be at most {o.MaxAgeDays} days ago", "fromUtc");
        if (r.ToUtc > now - BackfillOptions.MinEndAge) return ("To must be at least 10 minutes ago", "toUtc");
        return null;
    }
}

/// <summary>Preview on the REST wire (camelCase; lane contract "Backfill REST JSON"). CHG-241 (v2.10.2) counts slots, the
/// grid steps [k*g, (k+1)*g) of the loop's grid (<see cref="BackfillSlots"/>); the shape is unchanged:
/// <list type="bullet">
/// <item>expected: the slots of the hour (720 at 5 s; the first hour of a range that starts inside a slot also has that
/// slot).</item>
/// <item>onOt: OT PV samples in the hour (a sample count, not slots: at the plant's 1.5 s PV it is above expected).</item>
/// <item>inOurs: slots our historian already holds (at least one pv row, any quality). Before v2.10.2 it was the row
/// count, which can pass expected where live put two rows in one slot. So expected - inOurs is the empty slots.</item>
/// <item>toLoad: empty slots that hold OT PV data, which is what the run publishes (one sample per empty slot). It reads 0
/// after the run.</item>
/// </list></summary>
public sealed record PreviewHour(string HourUtc, int Expected, int OnOt, int InOurs, int ToLoad);

public sealed record PreviewLoop(string LoopId, string? FirstOtUtc, string? LastOtUtc, IReadOnlyList<PreviewHour> Hours);

public sealed record SkippedLoop(string LoopId, string Reason);

public sealed record BackfillPreviewResult(IReadOnlyList<PreviewLoop> Loops, IReadOnlyList<SkippedLoop> Skipped);
