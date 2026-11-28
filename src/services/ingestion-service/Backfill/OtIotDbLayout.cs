using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 — the one place that knows how the OT IoTDB is laid out. Placeholders
/// {site} {area} {unit} {loop} {param} come from the CPM registry row (RegistryLoop) and the
/// parameter name. A different OT layout changes the template (or this class) only. Two shapes:
/// <list type="bullet">
/// <item>With {param}: each parameter is its own device holding the value (and quality) measurements, e.g.
/// <c>root.ot.{site}.{area}.{unit}.{loop}.{param}</c> + value_measurement <c>value</c>.</item>
/// <item>Without {param} (Task 1.2b): the pattern names the loop's device and each parameter is a measurement of it.
/// The real plant (owner inventory, 28 Nov) is <c>root.traverse.ua.cpa.&lt;Unit&gt;.&lt;Loop&gt;.&lt;PARAM&gt;</c>, whose unit
/// names are not ours and some devices sit directly under cpa, so it is entered as
/// <c>root.traverse.ua.cpa.**.{loop}</c> (value and quality measurement empty, precision ms): <c>**</c> stands for
/// zero or more levels and the device is found by loop id (<see cref="OtDeviceDirectory"/>).</item>
/// </list>
/// </summary>
public sealed class OtIotDbLayout
{
    /// <summary>The one wildcard node allowed: directly before a final {loop}, in a pattern without {param}.</summary>
    public const string AnyLevels = "**";

    private readonly string _template;
    private readonly string _precision;
    private readonly string? _searchPrefix;

    private static readonly System.Text.RegularExpressions.Regex Token = new(@"\{(\w+)\}");
    private static readonly System.Text.RegularExpressions.Regex NodeShape =
        new(@"^(\{(site|area|unit|loop|param)\}|[A-Za-z0-9_])+$");
    private static readonly System.Text.RegularExpressions.Regex Identifier = new(@"^[A-Za-z_][A-Za-z0-9_]*$");

    public OtIotDbLayout(string pathTemplate, string timestampPrecision = "ms")
    {
        if (ValidateTemplate(pathTemplate) is { } err) throw new ArgumentException(err, nameof(pathTemplate));
        _template = pathTemplate;
        _precision = timestampPrecision;
        ParameterIsMeasurement = ParameterIsMeasurementIn(pathTemplate);
        var star = pathTemplate.IndexOf("." + AnyLevels + ".", StringComparison.Ordinal);
        _searchPrefix = star < 0 ? null : pathTemplate[..star];
    }

    /// <summary>No {param} in the pattern: it names the loop's device and each parameter is a measurement of it.</summary>
    public string Precision => _precision;

    public bool ParameterIsMeasurement { get; }

    /// <summary>The pattern ends in <c>**.{loop}</c>: the device is found by loop id under <see cref="SearchPrefixFor"/>.</summary>
    public bool SearchesDevices => _searchPrefix is not null;

    public static bool ParameterIsMeasurementIn(string template) => !template.Contains("{param}", StringComparison.Ordinal);

    /// <summary>CHG-228 save-time and read-time guard: the template is spliced into SQL, so it must be
    /// root.&lt;nodes&gt; of [A-Za-z0-9_] and the known placeholders only, plus (Task 1.2b) exactly one <c>**</c> node
    /// directly before a final {loop} node in a pattern without {param}. Null when valid.</summary>
    public static string? ValidateTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template) || !template.StartsWith("root.", StringComparison.Ordinal))
            return "path_template must start with 'root.'";
        var nodes = template.Split('.').Skip(1).ToList();
        var star = nodes.IndexOf(AnyLevels);
        if (star >= 0 && (nodes.LastIndexOf(AnyLevels) != star || star != nodes.Count - 2 || nodes[^1] != "{loop}"
                          || !ParameterIsMeasurementIn(template)))
            return "path_template may hold ** only once, directly before a final {loop}, and then no {param}";
        foreach (var node in nodes)
            if (node != AnyLevels && !NodeShape.IsMatch(node))
                return $"path_template node '{node}' may only hold letters, digits, '_' and {{site}} {{area}} {{unit}} {{loop}} {{param}}";
        if (!template.Contains("{loop}", StringComparison.Ordinal))
            return "path_template must contain {loop}";
        return null;
    }

    /// <summary>A measurement name that is safe to splice into SELECT / count().</summary>
    public static bool IsIdentifier(string? name) => name is not null && Identifier.IsMatch(name);

    /// <summary>The device path of one parameter of one loop (measurements are appended by the reader). For a pattern
    /// without {param} the parameter is not used; for a <c>**</c> pattern this is the search pattern, not a device
    /// (the reader resolves the device), but a missing registry field still throws, as the preview needs.</summary>
    public string SeriesFor(RegistryLoop loop, string parameter) => Fill(_template, loop, parameter);

    /// <summary>The loop's device for a pattern without {param} and without <c>**</c>.</summary>
    public string DeviceFor(RegistryLoop loop) => Fill(_template, loop, null);

    /// <summary>The filled nodes before <c>**</c> (e.g. <c>root.traverse.ua.cpa</c>); null for other patterns.</summary>
    public string? SearchPrefixFor(RegistryLoop loop) => _searchPrefix is null ? null : Fill(_searchPrefix, loop, null);

    private static string Fill(string template, RegistryLoop loop, string? parameter) =>
        Token.Replace(template, m => m.Groups[1].Value switch
        {
            "site" => Required(loop.Site, "site"),
            "area" => Required(loop.Area, "area"),
            "unit" => Required(loop.Unit, "unit"),
            "loop" => Required(loop.LoopId, "loop"),
            "param" => Required(parameter, "param"),
            var other => throw new InvalidOperationException($"unknown placeholder {{{other}}}"),
        });   // single pass: a substituted value is never re-expanded

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"OT path template needs {{{name}}} but the registry loop has none")
            : Node(value.Trim());

    /// <summary>IoTDB path nodes outside [A-Za-z0-9_] (e.g. FIC-101) must be back-quoted.</summary>
    internal static string Node(string v) =>
        v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? v : "`" + v.Replace("`", "``") + "`";

    public long ToEpochMs(long raw) => ToEpochMs(raw, _precision);

    public static long ToEpochMs(long raw, string precision) => precision switch
    {
        "us" => raw / 1_000,
        "ns" => raw / 1_000_000,
        _ => raw,
    };

    /// <summary>Epoch ms to the OT IoTDB's own unit (query bounds are written in the server's precision).</summary>
    public long FromEpochMs(long ms) => _precision switch
    {
        "us" => ms * 1_000,
        "ns" => ms * 1_000_000,
        _ => ms,
    };

    public static bool IsValidPrecision(string? p) => p is null or "ms" or "us" or "ns";
}
