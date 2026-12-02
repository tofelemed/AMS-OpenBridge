namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236: a row of ingestion.data_gap (database/scripts/73_ingestion_data_gaps.sql).</summary>
public sealed record DataGap
{
    public Guid GapId { get; init; }
    public Guid DataSourceId { get; init; }
    /// <summary>Null: the whole source (most of its loops went silent together).</summary>
    public string? LoopId { get; init; }
    /// <summary>The event time of the last sample before the gap.</summary>
    public long StartMs { get; init; }
    /// <summary>The event time of the first sample after the gap; null while it is open.</summary>
    public long? EndMs { get; init; }
    public string State { get; init; } = GapStates.Open;
    public string Origin { get; init; } = GapOrigins.Live;
    public long? OtCountLast { get; init; }
    public int OtChecks { get; init; }
    /// <summary>UTC (Npgsql reads timestamptz as a UTC DateTime).</summary>
    public DateTime? NextCheckAt { get; init; }
    public Guid? BackfillId { get; init; }
    public string? Reason { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>Gap states (plan Phase 5): OPEN -> CLOSED -> WAITING -> LOADING -> RECALCULATED; end states NOT_ON_OT (the OT
/// side never had the data), TOO_OLD (beyond the automatic limit) and DISMISSED (a person closed it).</summary>
public static class GapStates
{
    public const string Open = "OPEN";
    public const string Closed = "CLOSED";
    public const string Waiting = "WAITING";
    public const string Loading = "LOADING";
    public const string Recalculated = "RECALCULATED";
    public const string NotOnOt = "NOT_ON_OT";
    public const string TooOld = "TOO_OLD";
    public const string Dismissed = "DISMISSED";
}

/// <summary>Who found the gap: the live detector, the startup check against ingestion.loop_state, or the daily historian
/// check (Task 5.3).</summary>
public static class GapOrigins
{
    public const string Live = "LIVE";
    public const string Startup = "STARTUP";
    public const string Reconcile = "RECONCILE";
}

/// <summary>CHG-236 Task 5.2: the reason texts the scheduler stores (shown with the gap).</summary>
public static class GapReasons
{
    public const string NoOtSource = "no OT IoTDB source";
    public const string SeveralOtSources = "several OT IoTDB sources";
    public const string OtSourceUnavailable = "OT IoTDB source cannot be opened";
    public const string OtUnreadable = "OT IoTDB cannot be read";
    public const string LoopRetired = "loop retired";
    public const string AutoOff = "automatic backfill is off";
    public const string NotOnOt = "not in the OT IoTDB";
    public const string RunCancelled = "automatic backfill cancelled";
    public const string RunGone = "automatic backfill not found";
    /// <summary>Set by a source-wide merge on a per-loop row it could not delete because it was taken (Task 5.2 merges
    /// the row into the source-wide one at its next check).</summary>
    public const string MergedAway = "merged into the whole-source gap";
    /// <summary>CHG-253: a whole-source gap none of whose loops was delivering when it started.</summary>
    public const string NoDeliveringLoops = "no loop was delivering when this gap started";
    public static string TooOld(int hours) => $"older than {hours} h: start it by hand";
    public static string TooLong(int days) => $"longer than {days} days: start it by hand";
    /// <summary>Gaps:MaxAutoAttempts reached: no more automatic runs (also the scheduler's marker to skip the gap).</summary>
    public static string AttemptsExhausted(int attempts) =>
        $"automatic backfill failed {attempts} time{(attempts == 1 ? "" : "s")} - needs a person";
    public static string RunFailed(string? error) =>
        "automatic backfill failed: " + (error is { Length: > 200 } ? error[..200] : error ?? "unknown error");
}

/// <summary>CHG-236 Task 5.2: how a per-loop row a source-wide merge replaced is merged into the source-wide row
/// (controller ruling). Shared by the Postgres store and the test fake.</summary>
/// <param name="SourceWideStartMs">The source-wide row's new start (the union), or null to keep it.</param>
/// <param name="CloseRowAtMs">Null: delete the row. Otherwise close it there instead (the part before a source-wide row
/// that is already being loaded stays a gap of its own).</param>
public sealed record GapMergePlan(long? SourceWideStartMs, long? CloseRowAtMs);

public static class GapMerge
{
    /// <summary>Null when there is no source-wide row to merge into (yet).</summary>
    public static GapMergePlan? Plan(DataGap row, DataGap? sourceWide)
    {
        if (sourceWide is null) return null;
        var earlier = row.StartMs < sourceWide.StartMs;
        if (sourceWide.State is GapStates.Open or GapStates.Closed or GapStates.Waiting)
            return new GapMergePlan(earlier ? row.StartMs : null, null);
        return new GapMergePlan(null, earlier ? sourceWide.StartMs : null);
    }
}

public enum GapChangeKind { Open, Close, Delete }

/// <summary>One write the detector decided. Close and Delete find the row by its id or by (source, loop, start), so a
/// row an earlier process wrote under another id is still found.</summary>
/// <param name="EndMs">Close: the end. Delete: the end to set instead when the row can no longer be deleted (a backfill
/// has taken it).</param>
public sealed record GapChange(GapChangeKind Kind, DataGap Gap, long? EndMs = null)
{
    public static GapChange Open(DataGap gap) => new(GapChangeKind.Open, gap);
    public static GapChange Close(DataGap gap, long endMs) => new(GapChangeKind.Close, gap, endMs);
    public static GapChange Delete(DataGap gap, long? endMs = null) => new(GapChangeKind.Delete, gap, endMs);
}

/// <summary>CHG-236 Task 1.2f: an open source-wide gap as /health shows it (read from the detector's memory).</summary>
/// <param name="Needed">Members that must be back to end it (Gaps:SourceWideShare of the active members).</param>
/// <param name="LastRecoveryAt">Wall clock of the newest member's first new sample; null while none is back.</param>
/// <param name="MinutesUntilStall">Countdown in minutes (fractional) to the stall end; null while none is back or the rule is off.</param>
public sealed record SourceWideStatus(
    string Source, DateTimeOffset Start, int Members, int Recovered, int Needed, DateTimeOffset? LastRecoveryAt,
    double? MinutesUntilStall);
