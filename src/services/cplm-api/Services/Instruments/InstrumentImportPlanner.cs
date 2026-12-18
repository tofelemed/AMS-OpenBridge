using System.Globalization;

namespace Traverse.CplmApi.Services.Instruments;

public static class ImportOutcomes
{
    public const string New = "NEW";
    public const string Changed = "CHANGED";
    public const string Unchanged = "UNCHANGED";
    public const string Decommissioned = "DECOMMISSIONED";
    public const string Rejected = "REJECTED";
}

public sealed record FieldChange(string? From, string? To);

/// <summary>One file row as the import will treat it. <see cref="Record"/> is what is stored (null when rejected).</summary>
public sealed record PlannedRow(
    int Line, string? TagName, string? TagKey, string Outcome, string? Reason,
    IReadOnlyDictionary<string, FieldChange> Changes, IReadOnlyList<string> Warnings, InstrumentRecord? Record);

public sealed record ImportCounts(int New, int Changed, int Unchanged, int Decommissioned, int Rejected, int NotInFile);

/// <summary>The dry run's answer (and what apply stores): every row with its outcome, the devices the file no longer lists
/// (kept, never deleted), and the file's missing and ignored columns.</summary>
public sealed record ImportPlan(
    ImportCounts Counts, IReadOnlyList<PlannedRow> Rows, IReadOnlyList<string> NotInFile,
    IReadOnlyList<string> MissingColumns, IReadOnlyList<string> IgnoredColumns);

/// <summary>
/// CHG-281 (H1.2): the pure dry run. Each row is NEW, CHANGED, UNCHANGED, DECOMMISSIONED (the row now says DECOMMISSIONED)
/// or REJECTED with a reason. A column the file lacks keeps the stored value; a blank cell clears it. Catalogue devices the
/// file does not list are reported as "not in the file" and kept. Applying the same plan twice changes nothing the second time.
/// </summary>
public static class InstrumentImportPlanner
{
    public static ImportPlan Plan(ImportFile file, IReadOnlyDictionary<string, InstrumentRecord> catalogue)
    {
        var rows = new List<PlannedRow>();
        var firstLine = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in file.Rows)
        {
            var tag = Get(row, InstrumentCsv.TagName);
            if (tag is null) { rows.Add(Reject(row, null, null, "No tag name.")); continue; }
            var key = TagKey.Normalize(tag);
            if (!TagKey.IsValid(key))
            {
                rows.Add(Reject(row, tag, null,
                    $"The tag may use letters, digits, '.', '_', ':' and '-' only, at most {TagKey.MaxLength} characters."));
                continue;
            }
            if (firstLine.TryGetValue(key, out var earlier)) { rows.Add(Reject(row, tag, key, $"Same tag as line {earlier}.")); continue; }
            firstLine[key] = row.Line;
            catalogue.TryGetValue(key, out var existing);
            rows.Add(Classify(row, tag, key, existing));
        }
        var inFile = firstLine.Keys.ToHashSet(StringComparer.Ordinal);
        var notInFile = catalogue.Keys.Where(k => !inFile.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        int C(string o) => rows.Count(r => r.Outcome == o);
        var counts = new ImportCounts(C(ImportOutcomes.New), C(ImportOutcomes.Changed), C(ImportOutcomes.Unchanged),
            C(ImportOutcomes.Decommissioned), C(ImportOutcomes.Rejected), notInFile.Count);
        return new ImportPlan(counts, rows, notInFile, file.MissingColumns, file.IgnoredColumns);
    }

    private static PlannedRow Classify(ImportRow row, string tag, string key, InstrumentRecord? existing)
    {
        var warnings = new List<string>();
        string? Field(string column, string? stored) => row.Values.ContainsKey(column) ? Get(row, column) : stored;

        var health = existing?.ImportedHealth;
        if (row.Values.ContainsKey(InstrumentCsv.CurrentDeviceHealth))
        {
            var word = Get(row, InstrumentCsv.CurrentDeviceHealth);
            health = Ne107.FromWord(word);
            if (word is not null && health is null) warnings.Add($"Health '{word}' is not understood; the device has no starting state.");
        }
        var healthAt = existing?.ImportedHealthAt;
        if (row.Values.ContainsKey(InstrumentCsv.LastHealthUpdate))
        {
            var text = Get(row, InstrumentCsv.LastHealthUpdate);
            healthAt = ParseTime(text);
            if (text is not null && healthAt is null) warnings.Add($"Date '{text}' is not understood; the starting state has no time.");
        }
        var record = new InstrumentRecord(key, tag,
            Field(InstrumentCsv.DeviceId, existing?.DeviceId), Field(InstrumentCsv.DeviceTypeCode, existing?.DeviceTypeCode),
            Field(InstrumentCsv.ManufacturerName, existing?.ManufacturerName), Field(InstrumentCsv.ModelNumber, existing?.ModelNumber),
            Field(InstrumentCsv.Protocol, existing?.Protocol), Field(InstrumentCsv.AreaId, existing?.AreaId),
            Field(InstrumentCsv.UnitId, existing?.UnitId), Field(InstrumentCsv.LifecycleStatus, existing?.LifecycleStatus),
            health, healthAt);

        var changes = existing is null ? new Dictionary<string, FieldChange>() : Diff(existing, record);
        string outcome;
        if (record.IsDecommissioned && (existing is null || !existing.IsDecommissioned)) outcome = ImportOutcomes.Decommissioned;
        else if (existing is null) outcome = ImportOutcomes.New;
        else outcome = changes.Count > 0 ? ImportOutcomes.Changed : ImportOutcomes.Unchanged;
        return new PlannedRow(row.Line, tag, key, outcome, null, changes, warnings, record);
    }

    /// <summary>The fields that differ, by column name (from → to).</summary>
    public static Dictionary<string, FieldChange> Diff(InstrumentRecord a, InstrumentRecord b)
    {
        var d = new Dictionary<string, FieldChange>(StringComparer.Ordinal);
        void Cmp(string name, string? x, string? y) { if (!string.Equals(x, y, StringComparison.Ordinal)) d[name] = new FieldChange(x, y); }
        Cmp(InstrumentCsv.TagName, a.TagName, b.TagName);
        Cmp(InstrumentCsv.DeviceId, a.DeviceId, b.DeviceId);
        Cmp(InstrumentCsv.DeviceTypeCode, a.DeviceTypeCode, b.DeviceTypeCode);
        Cmp(InstrumentCsv.ManufacturerName, a.ManufacturerName, b.ManufacturerName);
        Cmp(InstrumentCsv.ModelNumber, a.ModelNumber, b.ModelNumber);
        Cmp(InstrumentCsv.Protocol, a.Protocol, b.Protocol);
        Cmp(InstrumentCsv.AreaId, a.AreaId, b.AreaId);
        Cmp(InstrumentCsv.UnitId, a.UnitId, b.UnitId);
        Cmp(InstrumentCsv.LifecycleStatus, a.LifecycleStatus, b.LifecycleStatus);
        Cmp(InstrumentCsv.CurrentDeviceHealth, a.ImportedHealth, b.ImportedHealth);
        Cmp(InstrumentCsv.LastHealthUpdate, Iso(a.ImportedHealthAt), Iso(b.ImportedHealthAt));
        return d;
    }

    /// <summary>A date with an offset is used as written; one without is taken as UTC (the export's own clock, open question O-3).</summary>
    public static DateTime? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var t) ? t.UtcDateTime : null;

    private static string? Iso(DateTime? t) => t is null ? null
        : (t.Value.Kind == DateTimeKind.Local ? t.Value.ToUniversalTime() : t.Value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? Get(ImportRow row, string column) => row.Values.TryGetValue(column, out var v) ? v : null;

    private static PlannedRow Reject(ImportRow row, string? tag, string? key, string reason) =>
        new(row.Line, tag, key, ImportOutcomes.Rejected, reason, new Dictionary<string, FieldChange>(), Array.Empty<string>(), null);
}
