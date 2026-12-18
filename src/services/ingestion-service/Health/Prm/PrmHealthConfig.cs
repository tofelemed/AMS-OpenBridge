using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Traverse.IngestionService.Health.Prm;

/// <summary>
/// CHG-284 (loop types H1.5, PRM adapter): profile_config.prm - the settings of one MQTT_PRM data source. Every field is
/// optional; a missing block means the defaults. The fault codes are settings, not written into the program: code 30
/// (communication loss) keeps the device's last real state and adds a "No comm" mark, code 50 (device failure) is F.
/// The PRM ts_start is Asia/Tehran wall clock wrongly labelled Z; the offset is subtracted to get true UTC.
/// </summary>
public sealed class PrmHealthConfig
{
    public const string DefaultTenant = "default";
    public const string DefaultSite = "default";
    public const string DefaultSource = "prm";
    public const string DefaultOffset = "+03:30";
    public const int DefaultScanIntervalSeconds = 86_400;   // the contract's maximum; see the H2 hook in the design doc
    public const int DefaultMaxMessageBytes = 65_536;

    [JsonPropertyName("tenant_id")] public string? TenantId { get; set; }
    [JsonPropertyName("site_id")] public string? SiteId { get; set; }
    [JsonPropertyName("source_id")] public string? SourceId { get; set; }
    [JsonPropertyName("comm_loss_codes")] public List<string>? CommLossCodes { get; set; }
    [JsonPropertyName("failure_codes")] public List<string>? FailureCodes { get; set; }
    [JsonPropertyName("ts_start_offset")] public string? TsStartOffset { get; set; }
    [JsonPropertyName("scan_interval_s")] public int? ScanIntervalSeconds { get; set; }
    [JsonPropertyName("max_message_bytes")] public int? MaxMessageBytes { get; set; }

    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.Compiled);
    private static readonly Regex OffsetPattern = new(@"^[+-]\d{2}:\d{2}$", RegexOptions.Compiled);

    /// <summary>The effective settings; a null block gives the defaults.</summary>
    public static PrmHealthSettings Resolve(PrmHealthConfig? c) => new(
        Pick(c?.TenantId, DefaultTenant),
        Pick(c?.SiteId, DefaultSite),
        Pick(c?.SourceId, DefaultSource),
        Codes(c?.CommLossCodes, "30"),
        Codes(c?.FailureCodes, "50"),
        ParseOffset(Pick(c?.TsStartOffset, DefaultOffset)) ?? TimeSpan.FromMinutes(210),
        c?.ScanIntervalSeconds is > 0 and <= 86_400 ? c.ScanIntervalSeconds.Value : DefaultScanIntervalSeconds,
        c?.MaxMessageBytes is > 0 ? c.MaxMessageBytes.Value : DefaultMaxMessageBytes);

    private static string Pick(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();

    private static IReadOnlySet<string> Codes(List<string>? codes, string fallback)
    {
        var set = (codes ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return codes is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fallback } : set;
    }

    /// <summary>"+03:30" → 3 h 30 min; "-01:00" → -1 h; null when not [+-]HH:MM.</summary>
    public static TimeSpan? ParseOffset(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !OffsetPattern.IsMatch(text.Trim())) return null;
        var t = text.Trim();
        var h = int.Parse(t.Substring(1, 2), CultureInfo.InvariantCulture);
        var m = int.Parse(t.Substring(4, 2), CultureInfo.InvariantCulture);
        if (h > 14 || m > 59) return null;
        var span = new TimeSpan(h, m, 0);
        return t[0] == '-' ? -span : span;
    }

    /// <summary>Save-time validation (DataSourceValidation); null block = defaults, valid.</summary>
    public static (string Error, string Field)? Validate(PrmHealthConfig? c)
    {
        if (c is null) return null;
        foreach (var (value, field) in new[] { (c.TenantId, "tenant_id"), (c.SiteId, "site_id"), (c.SourceId, "source_id") })
            if (value is not null && (value.Trim().Length == 0 || !IdPattern.IsMatch(value.Trim())))
                return ($"{field} must be an identifier (letters, digits, . _ : -)", $"prm.{field}");
        if (c.CommLossCodes is not null && (c.CommLossCodes.Count == 0 || c.CommLossCodes.Any(string.IsNullOrWhiteSpace)))
            return ("comm_loss_codes must list at least one code, none blank", "prm.comm_loss_codes");
        if (c.FailureCodes is not null && (c.FailureCodes.Count == 0 || c.FailureCodes.Any(string.IsNullOrWhiteSpace)))
            return ("failure_codes must list at least one code, none blank", "prm.failure_codes");
        if (c.CommLossCodes is not null && c.FailureCodes is not null
            && c.CommLossCodes.Select(s => s.Trim()).Intersect(c.FailureCodes.Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase).Any())
            return ("a code cannot be both a communication-loss code and a failure code", "prm.failure_codes");
        if (c.TsStartOffset is not null && ParseOffset(c.TsStartOffset) is null)
            return ("ts_start_offset must look like +03:30", "prm.ts_start_offset");
        if (c.ScanIntervalSeconds is not null and (<= 0 or > 86_400))
            return ("scan_interval_s must be between 1 and 86400", "prm.scan_interval_s");
        if (c.MaxMessageBytes is <= 0) return ("max_message_bytes must be greater than 0", "prm.max_message_bytes");
        return null;
    }
}

public sealed record PrmHealthSettings(
    string TenantId, string SiteId, string SourceId, IReadOnlySet<string> CommLossCodes, IReadOnlySet<string> FailureCodes,
    TimeSpan TsStartOffset, int ScanIntervalSeconds, int MaxMessageBytes);

/// <summary>CHG-284: the device key PRM messages and the catalogue meet on - the tag with spaces removed, upper case.
/// cplm-api keeps an identical copy; keep both trivially simple.</summary>
public static class PrmTagKey
{
    public const int MaxLength = 64;
    private static readonly Regex Pattern = new("^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.Compiled);

    public static string Normalize(string? tag) =>
        new string((tag ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();

    public static bool IsValid(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxLength && Pattern.IsMatch(key);
}
