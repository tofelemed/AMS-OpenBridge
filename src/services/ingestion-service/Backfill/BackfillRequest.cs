namespace Traverse.IngestionService.Backfill;

/// <summary>CHG-228: body of POST /backfills/preview and POST /backfills (camelCase on the wire).</summary>
public sealed record BackfillRequest(Guid DataSourceId, string[]? LoopIds, DateTimeOffset FromUtc, DateTimeOffset ToUtc)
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
public sealed record BackfillOptions(
    int MaxSpanDays = 7, int MaxAgeDays = 90, int VerifyTimeoutMinutes = 15, int VerifyPollSeconds = 10,
    int PollSeconds = 5, string RecalcMode = BackfillModes.RecalculateAll)
{
    /// <summary>The end of a range stays this far behind now, so a backfill never races the live feed.</summary>
    public static readonly TimeSpan MinEndAge = TimeSpan.FromMinutes(10);

    public static BackfillOptions From(IConfiguration c) => new(
        Int(c, "Backfill:MaxSpanDays", 7), Int(c, "Backfill:MaxAgeDays", 90),
        Int(c, "Backfill:VerifyTimeoutMinutes", 15), Int(c, "Backfill:VerifyPollSeconds", 10),
        Int(c, "Backfill:PollSeconds", 5),
        // CHG-228 Task 1.5c: FILL_GAPS | RECALCULATE_ALL; the server decides, never the client. Default: recalculate all.
        BackfillModes.Parse(c["Backfill:RecalcMode"]));

    private static int Int(IConfiguration c, string key, int fallback) =>
        int.TryParse(c[key], out var v) && v > 0 ? v : fallback;
}

/// <summary>CHG-228: the range rules, the same for preview and start (400 with error + field).</summary>
public static class BackfillRules
{
    public static (string Error, string Field)? Validate(BackfillRequest r, DateTimeOffset now, BackfillOptions o)
    {
        if (r.DataSourceId == Guid.Empty) return ("Choose a data source", "dataSourceId");
        if (r.NormalizedLoopIds().Length == 0) return ("Enter at least one loop", "loopIds");
        if (r.FromUtc >= r.ToUtc) return ("From must be before To", "fromUtc");
        if (r.ToUtc - r.FromUtc > TimeSpan.FromDays(o.MaxSpanDays))
            return ($"The range can be at most {o.MaxSpanDays} days", "toUtc");
        if (r.FromUtc < now - TimeSpan.FromDays(o.MaxAgeDays))
            return ($"From can be at most {o.MaxAgeDays} days ago", "fromUtc");
        if (r.ToUtc > now - BackfillOptions.MinEndAge) return ("To must be at least 10 minutes ago", "toUtc");
        return null;
    }
}

/// <summary>Preview on the REST wire (camelCase; lane contract "Backfill REST JSON").</summary>
public sealed record PreviewHour(string HourUtc, int Expected, int OnOt, int InOurs, int ToLoad);

public sealed record PreviewLoop(string LoopId, string? FirstOtUtc, string? LastOtUtc, IReadOnlyList<PreviewHour> Hours);

public sealed record SkippedLoop(string LoopId, string Reason);

public sealed record BackfillPreviewResult(IReadOnlyList<PreviewLoop> Loops, IReadOnlyList<SkippedLoop> Skipped);
