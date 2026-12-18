using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Traverse.IngestionService.Health.Prm;

/// <summary>CHG-284: why a PRM message was refused (health DLQ reason). Shared names come from HealthDlqReasons.</summary>
public static class PrmDlqReasons
{
    public const string TopicShape = HealthDlqReasons.TopicShape;
    public const string TooLarge = HealthDlqReasons.TooLarge;
    public const string NotJson = HealthDlqReasons.NotJson;
    public const string SchemaInvalid = HealthDlqReasons.SchemaInvalid;
    public const string TagInvalid = "TAG_INVALID";
}

/// <summary>One PRM row after the decision: comm loss, or a real NE107 state.</summary>
public sealed record PrmRow(
    string Relay, string TagName, string TagKey, string EventId, string FaultCode, bool CommLoss, string? State,
    DateTimeOffset TsStartUtc, DateTimeOffset? ExportTimestamp, IReadOnlyList<string> Flags);

/// <summary>Translation result: the Kafka record (key + JSON) or a refusal.</summary>
public sealed record PrmTranslation(bool Ok, string? Key, string? Json, PrmRow? Row, string? Reason, string? Detail)
{
    public static PrmTranslation Refuse(string reason, string detail) => new(false, null, null, null, reason, detail);
}

/// <summary>
/// CHG-284 (loop types H1.5): the pure PRM adapter. Reads one prm/data/&lt;relay&gt;/device_diagnostics message (the same
/// feed Instrumental reads), corrects ts_start (Tehran wall clock labelled Z) to UTC, decides comm loss / failure / the
/// exporter's NE107 category from settings, and writes CPA's internal health format: a contract-v1 STATE_SNAPSHOT
/// (contracts/instrumental-health/v1/state.schema.json) wrapped with the gateway facts plus a "prm" block with the raw
/// PRM fields (cplm-api keeps the device state and fault text from it). A comm-loss row is an INCOMPLETE snapshot with
/// no flags and collection OFFLINE: the engine keeps the last real flags on an incomplete state, so "No comm" never
/// counts as F. No broker, no Kafka here.
/// </summary>
public static class PrmHealthTranslator
{
    public const string ProducerId = "cpa-prm-adapter";
    public const string MappingVersion = "prm-1";
    public const string FlagTsStartMissing = "TS_START_MISSING";
    private static readonly HashSet<string> Categories = new(StringComparer.Ordinal) { "OK", "F", "C", "S", "M" };
    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.Compiled);
    private static readonly Regex OffsetSuffix = new(@"(Z|z|[+-]\d{2}:?\d{2})$", RegexOptions.Compiled);

    /// <summary>prm/data/&lt;relay&gt;/device_diagnostics → the relay; null for any other shape.</summary>
    public static string? RelayOf(string topic)
    {
        var p = (topic ?? "").Split('/');
        return p.Length == 4 && p[0] == "prm" && p[1] == "data" && p[2].Length > 0 && p[3] == "device_diagnostics" ? p[2] : null;
    }

    /// <summary>The wall-clock digits of <paramref name="raw"/> (any Z / offset ignored) minus <paramref name="offset"/>.</summary>
    public static DateTimeOffset? CorrectTsStart(string? raw, TimeSpan offset)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var wall = OffsetSuffix.Replace(raw.Trim(), "");
        if (!DateTime.TryParse(wall, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero) - offset;
    }

    /// <summary>The decision for one row: comm loss (state null), failure code (F), else the exporter's NE107 category.</summary>
    public static (bool CommLoss, string? State) Decide(string faultCode, string? category, PrmHealthSettings s)
    {
        if (s.CommLossCodes.Contains(faultCode)) return (true, null);
        if (s.FailureCodes.Contains(faultCode)) return (false, "F");
        var c = (category ?? "").Trim().ToUpperInvariant();
        return (false, Categories.Contains(c) ? c : null);
    }

    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static PrmTranslation Translate(string topic, byte[] body, bool retained, DateTimeOffset receivedAt,
        PrmHealthSettings s, string authenticatedProducer, Guid configId)
    {
        var relay = RelayOf(topic);
        if (relay is null) return PrmTranslation.Refuse(PrmDlqReasons.TopicShape, "expected prm/data/<relay>/device_diagnostics");
        if (body.Length > s.MaxMessageBytes) return PrmTranslation.Refuse(PrmDlqReasons.TooLarge, $"{body.Length} bytes > {s.MaxMessageBytes}");
        JsonObject root;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject o) return PrmTranslation.Refuse(PrmDlqReasons.NotJson, "root is not an object");
            root = o;
        }
        catch (JsonException ex) { return PrmTranslation.Refuse(PrmDlqReasons.NotJson, ex.Message); }
        if (root["data"] is not JsonObject data) return PrmTranslation.Refuse(PrmDlqReasons.SchemaInvalid, "no data object");

        var tagName = Text(data, "tag_name");
        var eventId = Text(data, "event_id")?.Trim();
        if (string.IsNullOrWhiteSpace(tagName)) return PrmTranslation.Refuse(PrmDlqReasons.SchemaInvalid, "tag_name is missing");
        if (string.IsNullOrWhiteSpace(eventId)) return PrmTranslation.Refuse(PrmDlqReasons.SchemaInvalid, "event_id is missing");
        if (eventId.Length > 128 || !IdPattern.IsMatch(eventId)) return PrmTranslation.Refuse(PrmDlqReasons.SchemaInvalid, $"event_id '{eventId}' is not an identifier");
        var key = PrmTagKey.Normalize(tagName);
        if (!PrmTagKey.IsValid(key))
            return PrmTranslation.Refuse(PrmDlqReasons.TagInvalid, $"tag '{tagName}' must be letters, digits, . _ : - (max {PrmTagKey.MaxLength})");

        var faultCode = (Text(data, "fault_code") ?? "").Trim();
        var category = Text(data, "ne107_category");
        var (commLoss, state) = Decide(faultCode, category, s);
        if (!commLoss && state is null)
            return PrmTranslation.Refuse(PrmDlqReasons.SchemaInvalid, $"ne107_category '{category}' is not OK, F, C, S or M");

        var flags = new List<string>();
        DateTimeOffset? export = DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var ex2) ? ex2.ToUniversalTime() : null;
        var tsRaw = Text(data, "ts_start");
        var ts = CorrectTsStart(tsRaw, s.TsStartOffset);
        if (ts is null) { flags.Add(FlagTsStartMissing); ts = export ?? receivedAt; }

        var row = new PrmRow(relay, tagName, key, eventId, faultCode, commLoss, state, ts.Value, export, flags);
        var observation = Observation(row, data, receivedAt, s);
        var prm = new JsonObject
        {
            ["relay"] = relay, ["tag_name"] = tagName, ["tag_key"] = key, ["event_id"] = eventId,
            ["prm_device_id"] = Text(data, "device_id"), ["fault_code"] = faultCode,
            ["fault_description"] = Text(data, "fault_description"), ["fault_cause"] = Text(data, "fault_cause"),
            ["fault_remedy"] = Text(data, "fault_remedy"), ["fault_category"] = Text(data, "fault_category"),
            ["ne107_category"] = category, ["severity"] = Text(data, "severity"), ["event_type"] = Text(data, "event_type"),
            ["device_type_code"] = Text(data, "device_type_code"), ["model"] = Text(data, "model"),
            ["manufacturer_name"] = Text(data, "manufacturer_name"), ["ts_start_raw"] = tsRaw,
            ["ts_start_utc"] = Iso(row.TsStartUtc), ["export_timestamp"] = export is null ? null : Iso(export.Value),
            ["comm_loss"] = commLoss, ["state"] = state,
        };
        var gateway = new JsonObject
        {
            ["received_at"] = Iso(receivedAt), ["topic"] = topic, ["kind"] = "STATE", ["mqtt_retained"] = retained,
            ["authenticated_producer"] = authenticatedProducer, ["config_id"] = configId.ToString(),
            ["flags"] = new JsonArray(flags.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["prm"] = prm,
        };
        var record = new JsonObject { ["gateway"] = gateway, ["observation"] = observation };
        return new PrmTranslation(true, key, record.ToJsonString(), row, null, null);
    }

    /// <summary>The contract-v1 STATE_SNAPSHOT for a row (validated against the embedded schema in the tests).</summary>
    public static JsonObject Observation(PrmRow row, JsonObject data, DateTimeOffset receivedAt, PrmHealthSettings s)
    {
        var description = Text(data, "fault_description") ?? "";
        var impact = row.State switch { null => "UNKNOWN", "F" => "INVALID", "C" or "S" => "DEGRADED", _ => "VALID" };
        var diagnostics = new JsonArray();
        if (row.State is not null && row.State != "OK")
            diagnostics.Add(new JsonObject
            {
                ["diagnostic_id"] = row.EventId,
                ["native_code"] = Cap(row.FaultCode.Length == 0 ? "unknown" : row.FaultCode, 64),
                ["native_category"] = Cap(Text(data, "ne107_category") ?? "", 128),
                ["message"] = Cap(description, 1024),
                ["flags"] = new JsonArray(row.State),
                ["affected_variable_ids"] = new JsonArray(),
                ["measurement_impact"] = impact,
                ["first_observed_at"] = Iso(row.TsStartUtc),
                ["cause"] = Cap(Text(data, "fault_cause") ?? "", 1024),
                ["remedy"] = Cap(Text(data, "fault_remedy") ?? "", 1024),
                ["source_record_ref"] = Cap($"prm:{row.Relay}:{row.EventId}", 512),
            });
        var state = new JsonObject
        {
            ["active_flags"] = row.State is null or "OK" ? new JsonArray() : new JsonArray(row.State),
            ["native_status"] = Cap(row.CommLoss ? $"No communication (code {row.FaultCode}): {description}" : $"{row.State}: {description}", 256),
            ["collection_state"] = row.CommLoss ? "OFFLINE" : "VERIFIED",
            ["measurement_impact"] = impact,
            ["diagnostics"] = diagnostics,
        };
        return new JsonObject
        {
            ["schema_version"] = "1.0", ["message_kind"] = "STATE_SNAPSHOT", ["observation_id"] = row.EventId,
            ["tenant_id"] = s.TenantId, ["site_id"] = s.SiteId, ["producer_id"] = ProducerId, ["producer_epoch"] = 1,
            // arrival order: a real F right after a code-30 row always has the larger sequence, so the engine never drops it
            ["sequence"] = receivedAt.ToUnixTimeMilliseconds() * 10 + (row.CommLoss ? 0 : 1),
            ["source_id"] = s.SourceId, ["device_id"] = row.TagKey,
            ["observed_at"] = Iso(row.TsStartUtc),
            ["verified_at"] = Iso(row.ExportTimestamp ?? row.TsStartUtc),
            ["published_at"] = Iso(row.ExportTimestamp ?? receivedAt),
            ["state_revision"] = 0, ["state_complete"] = !row.CommLoss, ["verification_kind"] = "UPSTREAM_DATABASE_POLL",
            ["scan_interval_s"] = s.ScanIntervalSeconds, ["mapping_version"] = MappingVersion,
            ["state"] = state,
        };
    }

    private static string Cap(string v, int max) => v.Length <= max ? v : v[..max];

    /// <summary>A string or number field as text (fault_code arrives as either); null when absent.</summary>
    public static string? Text(JsonObject o, string name)
    {
        if (!o.TryGetPropertyValue(name, out var v) || v is not JsonValue jv) return null;
        if (jv.TryGetValue<string>(out var s)) return s;
        return jv.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? jv.ToJsonString() : null;
    }
}
