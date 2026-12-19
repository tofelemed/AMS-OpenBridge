using System.Text.RegularExpressions;

namespace Traverse.CplmApi.Services.Instruments;

// Loop types H1 (CHG-280..285): the shapes of the instrument catalogue, links, PRM state and coverage.

/// <summary>
/// The catalogue key: the tag with every space removed, upper case. A PRM message is matched to a device with exactly this
/// rule; it must stay identical to ingestion-service Health/Prm/PrmTagKey (CHG-284).
/// </summary>
public static class TagKey
{
    public const int MaxLength = 64;
    private static readonly Regex Pattern = new("^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.Compiled);

    public static string Normalize(string? tag) =>
        new string((tag ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();

    public static bool IsValid(string? key) => !string.IsNullOrEmpty(key) && key.Length <= MaxLength && Pattern.IsMatch(key);
}

public static class LinkKinds
{
    public const string Primary = "PRIMARY";
    public const string ValvePositioner = "VALVE_POSITIONER";
    public const string Redundant = "REDUNDANT";
    public const string Compensation = "COMPENSATION";
    public const string Dependency = "DEPENDENCY";
    public static readonly string[] All = { Primary, ValvePositioner, Redundant, Compensation, Dependency };

    /// <summary>A signal has at most one of these at a time; a new one replaces (ends) the old one.</summary>
    public static bool IsSingle(string kind) => kind is Primary or ValvePositioner;
}

public static class Ne107
{
    public static readonly string[] States = { "OK", "F", "C", "S", "M" };

    /// <summary>The exporter's health words to NE107 (null when empty or not understood).</summary>
    public static string? FromWord(string? word)
    {
        var w = (word ?? "").Trim().ToUpperInvariant().Replace(' ', '_').Replace('-', '_');
        return w switch
        {
            "" => null,
            "OK" or "GOOD" or "NORMAL" or "NO_FAULT" or "HEALTHY" => "OK",
            "F" or "FAILURE" or "FAILED" or "FAULT" => "F",
            "C" or "CHECK" or "CHECK_FUNCTION" or "FUNCTION_CHECK" => "C",
            "S" or "OUT_OF_SPEC" or "OUT_OF_SPECIFICATION" => "S",
            "M" or "MAINTENANCE" or "MAINTENANCE_REQUIRED" => "M",
            _ => null,
        };
    }
}

/// <summary>One catalogue entry: the 11 kept columns of the Instrumental export, keyed by tag.</summary>
public sealed record InstrumentRecord(
    string TagKey, string TagName, string? DeviceId, string? DeviceTypeCode, string? ManufacturerName, string? ModelNumber,
    string? Protocol, string? AreaId, string? UnitId, string? LifecycleStatus, string? ImportedHealth, DateTime? ImportedHealthAt)
{
    public bool IsDecommissioned => IsDecommissionedStatus(LifecycleStatus);
    public static bool IsDecommissionedStatus(string? s) => string.Equals(s?.Trim(), "DECOMMISSIONED", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A device's current state as CPA knows it (null fields: never reported, "not checked").</summary>
public sealed record InstrumentStateView(
    string? State, DateTime? StateSince, string? StateSource, bool NoComm, DateTime? NoCommSince, string? FaultCode,
    string? FaultDescription, string? FaultCause, string? FaultRemedy, DateTime? FirstSeenAt, DateTime? LastReceivedAt)
{
    /// <summary>CHG-412 (R02 14, H8): when the source last OBSERVED a real state (PRM ts_start, corrected) - kept apart from
    /// <see cref="LastReceivedAt"/>, when CPA received a message.</summary>
    public DateTime? LastObservedAt { get; init; }

    /// <summary>CHG-412: how freshness is known. CHANGE_ONLY = PRM sends changes only and no heartbeat (D12 pending): the
    /// state holds until the next change, its age says when the device last reported, not that it is unchecked now.
    /// IMPORTED = from the device list only.</summary>
    public string? FreshnessBasis { get; init; }

    /// <summary>CHG-412: wall-clock age of the last observation, for the live screen only (the engine judges history at
    /// event time, never by this age).</summary>
    public double? ObservationAgeSeconds { get; init; }
}

public sealed record InstrumentLinkView(
    Guid LinkId, string LoopId, string SignalRole, string TagKey, string LinkKind, DateTime ValidFrom, DateTime? ValidTo,
    string Origin, string? Note, string CreatedBy, DateTime CreatedAt, string? EndedBy, DateTime? EndedAt)
{
    public bool IsOpen(DateTime now) => ValidFrom <= now && (ValidTo is null || ValidTo > now);
}

public sealed record InstrumentListItem(
    InstrumentRecord Device, bool InLastImport, InstrumentStateView? Health, IReadOnlyList<InstrumentLinkRef> Links);

public sealed record InstrumentLinkRef(Guid LinkId, string LoopId, string SignalRole, string LinkKind);

public sealed record InstrumentHistoryRow(long HistoryId, string Action, string Changes, Guid? ImportId, string Actor, DateTime At);

public sealed record CreateLinkRequest(string? SignalRole, string? TagName, string? Kind, DateTime? ValidFrom, string? Note, bool? FromSuggestion);

public sealed record EndLinkRequest(DateTime? ValidTo, string? Note);

public sealed record LinkWriteResult(InstrumentLinkView Link, InstrumentLinkView? Ended);

public sealed class InstrumentValidationException : Exception
{
    public InstrumentValidationException(string message) : base(message) { }
}

public sealed class InstrumentConflictException : Exception
{
    public InstrumentConflictException(string message) : base(message) { }
}

public sealed class InstrumentNotFoundException : Exception
{
    public InstrumentNotFoundException(string message) : base(message) { }
}
