using System.Text;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>One data row of the export: its line number and the kept columns that the file has (absent column = no key).</summary>
public sealed record ImportRow(int Line, IReadOnlyDictionary<string, string?> Values);

/// <summary>The file read: its kept rows, the kept columns it lacks, and the columns it has that CPA ignores.</summary>
public sealed record ImportFile(IReadOnlyList<ImportRow> Rows, IReadOnlyList<string> MissingColumns, IReadOnlyList<string> IgnoredColumns);

/// <summary>
/// CHG-281 (H1.2): reads the Instrumental device export exactly as Instrumental writes it. Only the 11 kept columns are read
/// (plan 4.2); every other column is ignored, so nobody edits the file. Plain RFC 4180 CSV: quoted fields, doubled quotes,
/// commas and line breaks inside quotes, a UTF-8 byte order mark, CRLF or LF. A semicolon header (a spreadsheet's local
/// export) is read with ';'. Header names are matched without case and spaces.
/// </summary>
public static class InstrumentCsv
{
    public const string TagName = "tag_name";
    public const string DeviceId = "device_id";
    public const string DeviceTypeCode = "device_type_code";
    public const string ManufacturerName = "manufacturer_name";
    public const string ModelNumber = "model_number";
    public const string Protocol = "protocol";
    public const string AreaId = "area_id";
    public const string UnitId = "unit_id";
    public const string LifecycleStatus = "lifecycle_status";
    public const string CurrentDeviceHealth = "current_device_health";
    public const string LastHealthUpdate = "last_health_update";

    public static readonly string[] KeptColumns =
    {
        TagName, DeviceId, DeviceTypeCode, ManufacturerName, ModelNumber, Protocol, AreaId, UnitId, LifecycleStatus,
        CurrentDeviceHealth, LastHealthUpdate,
    };

    public const int MaxRows = 20_000;

    /// <summary>Reads the file. Throws <see cref="InstrumentValidationException"/> with a plain sentence when it cannot be used.</summary>
    public static ImportFile Read(string text)
    {
        var records = Split(text ?? "");
        if (records.Count == 0 || records[0].Fields.All(string.IsNullOrWhiteSpace))
            throw new InstrumentValidationException("The file is empty.");
        var header = records[0].Fields.Select(h => h.Trim().Replace(" ", "").ToLowerInvariant()).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var ignored = new List<string>();
        for (var i = 0; i < header.Count; i++)
        {
            if (KeptColumns.Contains(header[i]) && !index.ContainsKey(header[i])) index[header[i]] = i;
            else if (header[i].Length > 0) ignored.Add(records[0].Fields[i].Trim());
        }
        if (!index.ContainsKey(TagName))
            throw new InstrumentValidationException("The file has no tag_name column. Use the device list exactly as Instrumental exports it.");
        if (records.Count - 1 > MaxRows)
            throw new InstrumentValidationException($"The file has {records.Count - 1} rows; at most {MaxRows} can be read at once.");
        var rows = new List<ImportRow>();
        foreach (var r in records.Skip(1))
        {
            if (r.Fields.All(string.IsNullOrWhiteSpace)) continue;   // blank line
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, i) in index)
            {
                var v = i < r.Fields.Count ? r.Fields[i].Trim() : "";
                values[name] = v.Length == 0 ? null : v;
            }
            rows.Add(new ImportRow(r.Line, values));
        }
        return new ImportFile(rows, KeptColumns.Where(c => !index.ContainsKey(c)).ToList(), ignored);
    }

    private sealed record Record(int Line, List<string> Fields);

    /// <summary>RFC 4180 records with the line each starts on (1-based, the header is line 1).</summary>
    private static List<Record> Split(string text)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var firstLineEnd = text.IndexOfAny(new[] { '\r', '\n' });
        var firstLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var sep = firstLine.Count(c => c == ';') > firstLine.Count(c => c == ',') ? ';' : ',';
        var records = new List<Record>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, any = false;
        int line = 1, start = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else { if (c == '\n') line++; field.Append(c); }
                continue;
            }
            if (c == '"' && field.Length == 0) { quoted = true; any = true; }
            else if (c == sep) { fields.Add(field.ToString()); field.Clear(); any = true; }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                if (any || field.Length > 0) { fields.Add(field.ToString()); records.Add(new Record(start, fields)); }
                fields = new List<string>(); field.Clear(); any = false;
                line++; start = line;
            }
            else { field.Append(c); any = true; }
        }
        if (any || field.Length > 0) { fields.Add(field.ToString()); records.Add(new Record(start, fields)); }
        return records;
    }
}
