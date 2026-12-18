using System.Text.Json;
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>
/// CHG-284 (H1.5): reads and writes cpm.instrument_state, the last state of every device CPA heard of (catalogue or not), so
/// nothing needs re-sending after a restart. Called inside the health mirror's transaction (one PRM record = one ledger row +
/// one state update, retried together) and by the CSV import for starting states.
/// </summary>
public static class InstrumentStateSql
{
    private const string Columns = """
        state AS State, state_since AS StateSince, state_source AS StateSource, last_real_at AS LastRealAt, no_comm AS NoComm,
        no_comm_since AS NoCommSince, fault_code AS FaultCode, fault_description AS FaultDescription, fault_cause AS FaultCause,
        fault_remedy AS FaultRemedy, last_event_id AS LastEventId, relay AS Relay, prm_tag_name AS PrmTagName,
        prm_device_type AS PrmDeviceType, first_seen_at AS FirstSeenAt, last_received_at AS LastReceivedAt, message_count AS MessageCount
        """;

    public static async Task<DeviceState?> LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tagKey) =>
        (await conn.QueryAsync<DeviceRow>($"SELECT {Columns} FROM cpm.instrument_state WHERE tag_key = @tagKey FOR UPDATE",
            new { tagKey }, tx)).Select(r => r.ToState()).FirstOrDefault();

    public static Task UpsertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tagKey, DeviceState s) =>
        conn.ExecuteAsync("""
            INSERT INTO cpm.instrument_state (tag_key, state, state_since, state_source, last_real_at, no_comm, no_comm_since,
                fault_code, fault_description, fault_cause, fault_remedy, last_event_id, relay, prm_tag_name, prm_device_type,
                first_seen_at, last_received_at, message_count, updated_at)
            VALUES (@tagKey, @State, @StateSince, @StateSource, @LastRealAt, @NoComm, @NoCommSince, @FaultCode, @FaultDescription,
                @FaultCause, @FaultRemedy, @LastEventId, @Relay, @PrmTagName, @PrmDeviceType, @FirstSeenAt, @LastReceivedAt,
                @MessageCount, NOW())
            ON CONFLICT (tag_key) DO UPDATE SET state = EXCLUDED.state, state_since = EXCLUDED.state_since,
                state_source = EXCLUDED.state_source, last_real_at = EXCLUDED.last_real_at, no_comm = EXCLUDED.no_comm,
                no_comm_since = EXCLUDED.no_comm_since, fault_code = EXCLUDED.fault_code,
                fault_description = EXCLUDED.fault_description, fault_cause = EXCLUDED.fault_cause,
                fault_remedy = EXCLUDED.fault_remedy, last_event_id = EXCLUDED.last_event_id, relay = EXCLUDED.relay,
                prm_tag_name = EXCLUDED.prm_tag_name, prm_device_type = EXCLUDED.prm_device_type,
                first_seen_at = EXCLUDED.first_seen_at, last_received_at = EXCLUDED.last_received_at,
                message_count = EXCLUDED.message_count, updated_at = NOW()
            """, new
        {
            tagKey, s.State, s.StateSince, s.StateSource, s.LastRealAt, s.NoComm, s.NoCommSince,
            FaultCode = Cut(s.FaultCode, 64), s.FaultDescription, s.FaultCause, s.FaultRemedy, LastEventId = Cut(s.LastEventId, 128),
            Relay = Cut(s.Relay, 128), PrmTagName = Cut(s.PrmTagName, 128), PrmDeviceType = Cut(s.PrmDeviceType, 128),
            s.FirstSeenAt, s.LastReceivedAt, s.MessageCount,
        }, tx);

    /// <summary>One PRM record (gateway.prm) into the state table. Called after its ledger row was newly inserted.</summary>
    public static async Task ApplyPrmAsync(NpgsqlConnection conn, NpgsqlTransaction tx, PrmRowFacts row)
    {
        var current = await LockAsync(conn, tx, row.TagKey);
        var (next, _) = PrmStateRule.Apply(current, row);
        await UpsertAsync(conn, tx, row.TagKey, next);
    }

    /// <summary>gateway.prm of a health record, or null when the record is not from the PRM adapter or lacks what is needed.</summary>
    public static PrmRowFacts? ParsePrm(JsonElement root, DateTime receivedAt)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("gateway", out var gw) || gw.ValueKind != JsonValueKind.Object
            || !gw.TryGetProperty("prm", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        var key = TagKey.Normalize(S(p, "tag_key") ?? S(p, "tag_name"));
        var eventId = S(p, "event_id");
        if (!TagKey.IsValid(key) || string.IsNullOrEmpty(eventId)) return null;
        if (!DateTimeOffset.TryParse(S(p, "ts_start_utc"), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var ts)) return null;
        var commLoss = p.TryGetProperty("comm_loss", out var c) && c.ValueKind == JsonValueKind.True;
        var state = commLoss ? null : S(p, "state")?.Trim().ToUpperInvariant();
        if (!commLoss && !Ne107.States.Contains(state)) return null;
        return new PrmRowFacts(key, eventId, commLoss, state, ts.UtcDateTime, receivedAt, S(p, "fault_code"),
            S(p, "fault_description"), S(p, "fault_cause"), S(p, "fault_remedy"), S(p, "relay"), S(p, "tag_name"),
            S(p, "device_type_code"));
    }

    private static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.GetRawText(),
        _ => null,
    } : null;

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    private sealed class DeviceRow
    {
        public string? State { get; set; }
        public DateTime? StateSince { get; set; }
        public string? StateSource { get; set; }
        public DateTime? LastRealAt { get; set; }
        public bool NoComm { get; set; }
        public DateTime? NoCommSince { get; set; }
        public string? FaultCode { get; set; }
        public string? FaultDescription { get; set; }
        public string? FaultCause { get; set; }
        public string? FaultRemedy { get; set; }
        public string? LastEventId { get; set; }
        public string? Relay { get; set; }
        public string? PrmTagName { get; set; }
        public string? PrmDeviceType { get; set; }
        public DateTime? FirstSeenAt { get; set; }
        public DateTime? LastReceivedAt { get; set; }
        public int MessageCount { get; set; }

        public DeviceState ToState() => new(State, StateSince, StateSource, LastRealAt, NoComm, NoCommSince, FaultCode,
            FaultDescription, FaultCause, FaultRemedy, LastEventId, Relay, PrmTagName, PrmDeviceType, FirstSeenAt, LastReceivedAt,
            MessageCount);
    }
}
