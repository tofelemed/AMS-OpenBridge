using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-422 (SME review R02 16): a replaced or decommissioned valve device ends the applicability of the loop's open
/// final-element episodes - an administrative end with its own reason (DEVICE_REPLACED / DEVICE_DECOMMISSIONED), never
/// RECOVERED: the old device's fault was not shown to be gone, the device is no longer there. Runs inside the instrument
/// link write's transaction, so the link change and the episode end land together.
/// </summary>
public static class EpisodeApplicability
{
    /// <summary>The loop signals whose device carries the final element (command and valve position).</summary>
    private static readonly HashSet<string> ValveRoles = new(StringComparer.OrdinalIgnoreCase) { "OP", "VP" };

    /// <summary>Whether ending a link of this role / kind ends the valve episodes.</summary>
    public static bool EndsValveEpisodes(string signalRole, string linkKind) =>
        ValveRoles.Contains(signalRole) || string.Equals(linkKind, "VALVE_POSITIONER", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Closes the loop's open final-element episodes that opened before <paramref name="at"/>, at that time, with
    /// <paramref name="reason"/>; returns how many. An episode opened after the change belongs to the new device and stays.
    /// </summary>
    public static Task<int> EndValveEpisodesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string loopId, DateTime at, string reason) =>
        conn.ExecuteAsync("""
            UPDATE analytics.cplm_event_frames
            SET closed_at = @at, condition_state = 'CLOSED', close_reason = @reason,
                candidate_family = NULL, candidate_windows = 0, updated_at = NOW()
            WHERE loop_id = @loopId AND family = ANY(@families) AND closed_at IS NULL AND opened_at < @at
            """, new { loopId, at, reason, families = new[] { EventFrameLifecycle.ValveFamily, "STICTION" } }, tx);
}
