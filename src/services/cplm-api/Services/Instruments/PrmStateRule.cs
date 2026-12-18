namespace Traverse.CplmApi.Services.Instruments;

/// <summary>One PRM row as the ingestion adapter forwarded it (gateway.prm, CHG-284): time already corrected to UTC.</summary>
public sealed record PrmRowFacts(
    string TagKey, string EventId, bool CommLoss, string? State, DateTime TsUtc, DateTime ReceivedAt,
    string? FaultCode, string? FaultDescription, string? FaultCause, string? FaultRemedy,
    string? Relay, string? PrmTagName, string? PrmDeviceType);

/// <summary>A device's stored state (cpm.instrument_state). StateSource PRM = from a live message, IMPORT = from the CSV.</summary>
public sealed record DeviceState(
    string? State, DateTime? StateSince, string? StateSource, DateTime? LastRealAt, bool NoComm, DateTime? NoCommSince,
    string? FaultCode, string? FaultDescription, string? FaultCause, string? FaultRemedy, string? LastEventId,
    string? Relay, string? PrmTagName, string? PrmDeviceType, DateTime? FirstSeenAt, DateTime? LastReceivedAt, int MessageCount)
{
    public static readonly DeviceState Empty = new(null, null, null, null, false, null, null, null, null, null, null,
        null, null, null, null, null, 0);
}

/// <summary>
/// CHG-284 (H1.5, plan 4.3): how a PRM row changes a device's state. Kept simple, as Instrumental does:
/// <list type="bullet">
/// <item>The last real change holds until the next one (no "stale" rule: the feed sends changes only).</item>
/// <item>Communication loss (a code from the comm-loss setting, 30 at Marun) keeps the last real state and adds the
///   "No comm" mark. It is never counted as F, whatever the exporter labelled it.</item>
/// <item>A real state is compared with the last REAL state only, so a real F that arrives right after a comm-loss row is
///   never hidden. A real state at or after the comm-loss time clears the mark; an older one keeps it.</item>
/// <item>A row older than the last real state changes nothing (it is kept in the ledger only).</item>
/// <item>A state from the CSV import is replaced by the first live real row, whatever its time.</item>
/// </list>
/// </summary>
public static class PrmStateRule
{
    public const string SourcePrm = "PRM";
    public const string SourceImport = "IMPORT";

    /// <summary>The next state, and whether the row changed the state or the mark (false: older than what is known).</summary>
    public static (DeviceState Next, bool Applied) Apply(DeviceState? current, PrmRowFacts row)
    {
        var cur = current ?? DeviceState.Empty;
        var seen = cur with
        {
            FirstSeenAt = cur.FirstSeenAt ?? row.ReceivedAt,
            LastReceivedAt = row.ReceivedAt,
            MessageCount = cur.MessageCount + 1,
            LastEventId = row.EventId,
            Relay = row.Relay ?? cur.Relay,
            PrmTagName = row.PrmTagName ?? cur.PrmTagName,
            PrmDeviceType = row.PrmDeviceType ?? cur.PrmDeviceType,
        };
        var live = cur.StateSource == SourcePrm && cur.LastRealAt is not null;
        if (live && row.TsUtc < cur.LastRealAt!.Value) return (seen, false);

        if (row.CommLoss)
        {
            var since = cur.NoComm && cur.NoCommSince is { } s && s < row.TsUtc ? s : row.TsUtc;
            return (seen with { NoComm = true, NoCommSince = since }, true);
        }

        var changed = !live || !string.Equals(cur.State, row.State, StringComparison.Ordinal);
        var clearsMark = cur.NoComm && (cur.NoCommSince is null || row.TsUtc >= cur.NoCommSince.Value);
        return (seen with
        {
            State = row.State,
            StateSince = changed ? row.TsUtc : cur.StateSince,
            StateSource = SourcePrm,
            LastRealAt = row.TsUtc,
            NoComm = cur.NoComm && !clearsMark,
            NoCommSince = cur.NoComm && !clearsMark ? cur.NoCommSince : null,
            FaultCode = row.FaultCode,
            FaultDescription = row.FaultDescription,
            FaultCause = row.FaultCause,
            FaultRemedy = row.FaultRemedy,
        }, true);
    }

    /// <summary>The starting state from the CSV import ("from import"); never overwrites a live PRM state.</summary>
    public static DeviceState? SeedFromImport(DeviceState? current, string? health, DateTime? at)
    {
        if (current?.StateSource == SourcePrm) return null;   // live state wins; nothing to write
        var cur = current ?? DeviceState.Empty;
        if (health is null)
            return cur.StateSource == SourceImport ? cur with { State = null, StateSince = null, StateSource = null } : null;
        if (cur.StateSource == SourceImport && cur.State == health && cur.StateSince == at) return null;
        return cur with { State = health, StateSince = at, StateSource = SourceImport };
    }
}
