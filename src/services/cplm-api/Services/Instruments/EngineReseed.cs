using System.Globalization;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>Where a device's PRM records came from (the last ledger row of the PRM adapter), for the seed's identity fields.</summary>
public sealed record ReseedOrigin(string TenantId, string SiteId, string SourceId, int ScanIntervalSeconds)
{
    public static readonly ReseedOrigin Default = new("default", "default", "prm", 86400);
}

/// <summary>
/// CHG-307 (loop types H2, H1 hook 4): after a fresh Flink start the engine has lost every device state, the PRM feed only sends
/// changes and the health topic keeps 3 days. cplm-api keeps the last state (cpm.instrument_state), so the reseed re-sends it to
/// traverse.cpa.instrument.health.v1 in EXACTLY the PRM adapter's record shape (ingestion-service Health/Prm/PrmHealthTranslator:
/// a contract-v1 STATE_SNAPSHOT + gateway + gateway.prm), marked with the gateway flag SEED and gateway.prm.seed = true so the
/// health mirror stores nothing for it. A device with the "No comm" mark gets the adapter's comm-loss record after it
/// (an incomplete snapshot: the engine keeps the real state's flags). Pure: the endpoint reads the rows and sends the records.
/// </summary>
public static class EngineReseed
{
    public const string SeedFlag = "SEED";
    public const string ProducerId = "cpa-prm-adapter";   // the adapter's producer: the engine keeps one sequence per producer
    public const string MappingVersion = "prm-1";
    public const string Topic = "cplm-api/reseed-engine";

    /// <summary>The records for one device (key = tag key): none unless it has a live PRM state; the real state, then the
    /// comm-loss record when the mark is set. Sequences are above every arrival-based sequence the adapter sent before now.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Records(string tagKey, DeviceState s, ReseedOrigin origin, DateTimeOffset now)
    {
        if (s.StateSource != PrmStateRule.SourcePrm || s.LastRealAt is null || s.State is null) return Array.Empty<KeyValuePair<string, string>>();
        var observed = Utc(s.StateSince ?? s.LastRealAt.Value);
        var idPart = string.IsNullOrWhiteSpace(s.LastEventId) ? observed.UtcTicks.ToString(CultureInfo.InvariantCulture) : s.LastEventId!;
        var id = Cap($"seed-{tagKey}-{idPart}", 128);
        var nowMs = now.ToUnixTimeMilliseconds();
        var list = new List<KeyValuePair<string, string>>
        {
            new(tagKey, Record(tagKey, s, origin, id, observed, Utc(s.LastRealAt.Value), nowMs * 10 + 1, commLoss: false, now)),
        };
        if (s.NoComm)
        {
            var since = Utc(s.NoCommSince ?? s.LastReceivedAt ?? s.LastRealAt.Value);
            list.Add(new(tagKey, Record(tagKey, s, origin, Cap(id + "-nocomm", 128), since, since, (nowMs + 1) * 10, commLoss: true, now)));
        }
        return list;
    }

    private static string Record(string tagKey, DeviceState s, ReseedOrigin origin, string observationId, DateTimeOffset observed,
        DateTimeOffset verified, long sequence, bool commLoss, DateTimeOffset now)
    {
        var state = commLoss ? null : s.State;
        var description = commLoss ? "" : s.FaultDescription ?? "";
        var impact = state switch { null => "UNKNOWN", "F" => "INVALID", "C" or "S" => "DEGRADED", _ => "VALID" };
        var faultCode = commLoss ? "" : s.FaultCode ?? "";
        var diagnostics = new JsonArray();
        if (state is not null && state != "OK")
            diagnostics.Add(new JsonObject
            {
                ["diagnostic_id"] = observationId,
                ["native_code"] = Cap(faultCode.Length == 0 ? "unknown" : faultCode, 64),
                ["native_category"] = state,
                ["message"] = Cap(description, 1024),
                ["flags"] = new JsonArray(state),
                ["affected_variable_ids"] = new JsonArray(),
                ["measurement_impact"] = impact,
                ["first_observed_at"] = Iso(observed),
                ["cause"] = Cap(s.FaultCause ?? "", 1024),
                ["remedy"] = Cap(s.FaultRemedy ?? "", 1024),
                ["source_record_ref"] = Cap($"prm:{s.Relay}:{s.LastEventId}", 512),
            });
        var observation = new JsonObject
        {
            ["schema_version"] = "1.0", ["message_kind"] = "STATE_SNAPSHOT", ["observation_id"] = observationId,
            ["tenant_id"] = origin.TenantId, ["site_id"] = origin.SiteId, ["producer_id"] = ProducerId, ["producer_epoch"] = 1,
            ["sequence"] = sequence, ["source_id"] = origin.SourceId, ["device_id"] = tagKey,
            ["observed_at"] = Iso(observed), ["verified_at"] = Iso(verified), ["published_at"] = Iso(now),
            ["state_revision"] = 0, ["state_complete"] = !commLoss, ["verification_kind"] = "UPSTREAM_DATABASE_POLL",
            ["scan_interval_s"] = origin.ScanIntervalSeconds, ["mapping_version"] = MappingVersion,
            ["state"] = new JsonObject
            {
                ["active_flags"] = state is null or "OK" ? new JsonArray() : new JsonArray(state),
                ["native_status"] = Cap(commLoss ? "No communication (restored by CPA after an engine restart)" : $"{state}: {description}", 256),
                ["collection_state"] = commLoss ? "OFFLINE" : "VERIFIED",
                ["measurement_impact"] = impact,
                ["diagnostics"] = diagnostics,
            },
        };
        var prm = new JsonObject
        {
            ["relay"] = s.Relay, ["tag_name"] = s.PrmTagName ?? tagKey, ["tag_key"] = tagKey, ["event_id"] = observationId,
            ["prm_device_id"] = null, ["fault_code"] = faultCode,
            ["fault_description"] = commLoss ? null : s.FaultDescription, ["fault_cause"] = commLoss ? null : s.FaultCause,
            ["fault_remedy"] = commLoss ? null : s.FaultRemedy, ["fault_category"] = null,
            ["ne107_category"] = state, ["severity"] = null, ["event_type"] = "CPA seed",
            ["device_type_code"] = s.PrmDeviceType, ["model"] = null, ["manufacturer_name"] = null, ["ts_start_raw"] = null,
            ["ts_start_utc"] = Iso(observed), ["export_timestamp"] = null,
            ["comm_loss"] = commLoss, ["state"] = state, ["seed"] = true,
        };
        var gateway = new JsonObject
        {
            ["received_at"] = Iso(now), ["topic"] = Topic, ["kind"] = "STATE", ["mqtt_retained"] = false,
            ["authenticated_producer"] = "cplm-api", ["config_id"] = Guid.Empty.ToString(),
            ["flags"] = new JsonArray(SeedFlag),
            ["prm"] = prm,
        };
        return new JsonObject { ["gateway"] = gateway, ["observation"] = observation }.ToJsonString();
    }

    /// <summary>The adapter's time format: UTC with milliseconds and a Z.</summary>
    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset Utc(DateTime t) => new(HealthModeRules.Utc(t));
    private static string Cap(string v, int max) => v.Length <= max ? v : v[..max];
}
