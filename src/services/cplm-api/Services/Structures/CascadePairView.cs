// Loop types Phase 3, System Response (CHG-293): the answer of GET /api/v1/cpm/structures/{structureId}/response, built from the
// stored records (verbatim) with the record's names in camelCase. Written by hand so a null stays null (the API's default
// options leave nulls out). Pure, no database.
using System.Text;
using System.Text.Json;

namespace Traverse.CplmApi.Services.Structures;

public static class CascadePairView
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;

    /// <summary>?limit: absent = 20, otherwise held to 1..200.</summary>
    public static int ClampLimit(int? limit) => limit is { } l ? Math.Clamp(l, 1, MaxLimit) : DefaultLimit;

    /// <summary>The top-level record fields shown, in order, as (record name, answer name).</summary>
    private static readonly (string From, string To)[] Fields =
    {
        ("pair_record_id", "pairRecordId"), ("structure_id", "structureId"), ("master_loop_id", "masterLoopId"),
        ("slave_loop_id", "slaveLoopId"), ("speed_ratio", "speedRatio"), ("speed_ratio_state", "speedRatioState"),
        ("speed_ratio_reason", "speedRatioReason"), ("speed_ratio_basis", "speedRatioBasis"), ("ratio_lower_bound", "ratioLowerBound"),
        ("inner", "inner"), ("outer", "outer"), ("thresholds", "thresholds"), ("computed_at_ms", "computedAtMs"), ("purpose", "purpose"),
    };

    /// <summary>{ structureId, latest: record | null, history: [records, newest first] } (history includes latest).</summary>
    public static string ResponseJson(Guid structureId, IReadOnlyList<string> recordsNewestFirst)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("structureId", structureId.ToString());
            w.WritePropertyName("latest");
            if (recordsNewestFirst.Count == 0) w.WriteNullValue();
            else WriteRecord(w, recordsNewestFirst[0]);
            w.WriteStartArray("history");
            foreach (var r in recordsNewestFirst) WriteRecord(w, r);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteRecord(Utf8JsonWriter w, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        w.WriteStartObject();
        foreach (var (from, to) in Fields)
        {
            w.WritePropertyName(to);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(from, out var v)) WriteCamel(w, v);
            else w.WriteNullValue();
        }
        w.WriteEndObject();
    }

    /// <summary>A value with every object key turned to camelCase (dead_time_s -> deadTimeS); everything else as it is.</summary>
    private static void WriteCamel(Utf8JsonWriter w, JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in v.EnumerateObject())
                {
                    w.WritePropertyName(Camel(p.Name));
                    WriteCamel(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var e in v.EnumerateArray()) WriteCamel(w, e);
                w.WriteEndArray();
                break;
            default:
                v.WriteTo(w);
                break;
        }
    }

    /// <summary>snake_case to camelCase; a name without an underscore is kept (sourceCommit stays sourceCommit).</summary>
    public static string Camel(string name)
    {
        if (!name.Contains('_')) return name;
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(parts.Length == 0 ? "" : parts[0].ToLowerInvariant());
        foreach (var part in parts.Skip(1)) sb.Append(char.ToUpperInvariant(part[0])).Append(part.AsSpan(1));
        return sb.ToString();
    }
}
