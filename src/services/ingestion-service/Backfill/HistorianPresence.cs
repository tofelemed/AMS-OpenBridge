using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Traverse.IngestionService.Backfill;

/// <summary>What our historian already holds of a loop (measurement pv, which every sample carries).</summary>
public interface IHistorianPresence
{
    /// <summary>count(pv) per hour bucket of GROUP BY ([from, to), 1h): keys are from + k h. A loop never written
    /// yields an empty map.</summary>
    Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(string loopId, long fromMs, long toMs, CancellationToken ct);

    /// <summary>The pv timestamps in [from, to).</summary>
    Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct);

    /// <summary>CHG-228 Task 1.7: our newest row before <paramref name="beforeMs"/> as seed points named PV, SP, OP,
    /// VP and MODE (a null measurement is left out), each carrying the row's time and quality. Empty when there is
    /// no older row.</summary>
    Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct);
}

/// <summary>
/// CHG-228: reads OUR IoTDB (not the OT one) through a second <see cref="IotDbRestQueryClient"/>, configured by
/// IotDb:RestUrl, IotDb:Username, IotDb:Password and IotDb:LoopRootPrefix (env IotDb__*). The device is the one the
/// historian writer (ams-api RawLoopIotDbConsumer) uses: {LoopRootPrefix}.{SafeNode(loopId)}. Timestamps are ms.
/// </summary>
public sealed class HistorianPresence : IHistorianPresence
{
    public const string DefaultLoopRootPrefix = "root.site1.cpm";
    private const string Measurement = "pv";
    private static readonly Regex PrefixShape = new(@"^root(\.[A-Za-z0-9_]+)+$");

    private readonly IotDbRestQueryClient _client;
    private readonly int _pageRows;

    public string LoopRootPrefix { get; }

    public HistorianPresence(IotDbRestQueryClient client, string? loopRootPrefix, int pageRows = IotDbRestQueryClient.DefaultPageRows)
    {
        _client = client;
        _pageRows = pageRows > 0 ? Math.Min(pageRows, IotDbRestQueryClient.DefaultPageRows) : IotDbRestQueryClient.DefaultPageRows;   // never a bigger page than the cap
        var prefix = NormalizePrefix(loopRootPrefix);
        LoopRootPrefix = prefix;
    }

    /// <summary>Same normalisation as cplm-api's CplmRecomputeOptions.HistorianDevice (blank = default, no trailing
    /// dot). The prefix is spliced into SQL, so anything that is not a plain IoTDB path is refused.</summary>
    internal static string NormalizePrefix(string? loopRootPrefix)
    {
        var prefix = string.IsNullOrWhiteSpace(loopRootPrefix) ? DefaultLoopRootPrefix : loopRootPrefix.Trim().TrimEnd('.');
        if (!PrefixShape.IsMatch(prefix))
            throw new ArgumentException($"IotDb:LoopRootPrefix '{prefix}' is not an IoTDB path", nameof(loopRootPrefix));
        return prefix;
    }

    internal static IotDbEndpoint EndpointFrom(IConfiguration config) => new(
        Value(config["IotDb:RestUrl"], "http://iotdb:8181"),
        Value(config["IotDb:Username"], "root"),
        config["IotDb:Password"] ?? "root");   // the writer's own code defaults (IotDbWriteOptions)

    public static HistorianPresence FromConfig(IConfiguration config, HttpClient http) =>
        new(new IotDbRestQueryClient(http, EndpointFrom(config)), config["IotDb:LoopRootPrefix"]);

    private static string Value(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();

    public string DeviceOf(string loopId) => $"{LoopRootPrefix}.{SafeNode(loopId)}";

    /// <summary>Sanitize a loop id into an IoTDB-safe node name (alphanumeric + underscore). Exact port of
    /// src/backend/AMS.Api/Services/IotDbWriteClient.cs SafeNode: it must name the device the writer wrote.</summary>
    public static string SafeNode(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "unknown";
        var sb = new StringBuilder(id.Length);
        foreach (var ch in id)
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        var s = sb.ToString();
        return char.IsDigit(s[0]) ? "_" + s : s;
    }

    public async Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(
        string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        var counts = new Dictionary<long, int>();
        IotDbRows rows;
        try
        {
            rows = await _client.QueryAsync(
                $"SELECT count({Measurement}) FROM {DeviceOf(loopId)} GROUP BY ([{fromMs}, {toMs}), 1h)", ct, IotDbRestQueryClient.HourlyRowLimit);
        }
        catch (IotDbException ex) when (ex.IsMissingPath) { return counts; }
        for (var i = 0; i < rows.Timestamps.Count; i++)
            counts[rows.Timestamps[i]] = rows.Values[i].Count > 0 ? ToInt(rows.Values[i][0]) : 0;
        return counts;
    }

    public async Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        var stamps = new HashSet<long>();
        var lower = $"time >= {fromMs}";
        while (true)
        {
            IotDbRows page;
            try
            {
                page = await _client.QueryAsync($"SELECT {Measurement} FROM {DeviceOf(loopId)} WHERE {lower} " +
                                                $"AND time < {toMs} ORDER BY time ASC LIMIT {_pageRows}", ct, _pageRows + 1);
            }
            catch (IotDbException ex) when (ex.IsMissingPath) { return stamps; }
            foreach (var t in page.Timestamps) stamps.Add(t);
            if (page.Timestamps.Count < _pageRows) return stamps;
            lower = $"time > {page.Timestamps[^1]}";   // paged by time, never OFFSET
        }
    }

    /// <summary>Our measurements and the seed parameter each becomes (the historian writer's names).</summary>
    private static readonly (string Measurement, string Parameter)[] SeedColumns =
        { ("pv", "PV"), ("sp", "SP"), ("op", "OP"), ("vp", "VP"), ("mode", "MODE") };

    public async Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct)
    {
        IotDbRows rows;
        try
        {
            rows = await _client.QueryAsync($"SELECT pv, sp, op, vp, mode, quality FROM {DeviceOf(loopId)} " +
                                            $"WHERE time >= {_client.LookbackFloorRaw} AND time < {beforeMs} ORDER BY time DESC LIMIT 1", ct);
        }
        catch (IotDbException ex) when (ex.IsMissingPath) { return Array.Empty<OtParameterPoint>(); }
        if (rows.Timestamps.Count == 0) return Array.Empty<OtParameterPoint>();

        var ts = rows.Timestamps[0];
        var quality = Column(rows, "quality") is { } q ? Convert.ToString(q, CultureInfo.InvariantCulture) : null;
        var seeds = new List<OtParameterPoint>(SeedColumns.Length);
        foreach (var (measurement, parameter) in SeedColumns)
        {
            var v = Column(rows, measurement);
            if (v is null) continue;
            if (parameter == "MODE")
                seeds.Add(new OtParameterPoint(parameter, ts, null, Convert.ToString(v, CultureInfo.InvariantCulture), quality));
            else if (v is long or double)
            {
                var d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsFinite(d))
                    seeds.Add(new OtParameterPoint(parameter, ts, d, d.ToString("R", CultureInfo.InvariantCulture), quality));
            }
        }
        return seeds;
    }

    /// <summary>The first row's value of a measurement, matched on the column's last path level.</summary>
    private static object? Column(IotDbRows rows, string measurement)
    {
        for (var i = 0; i < rows.Columns.Count; i++)
            if (rows.Columns[i].EndsWith("." + measurement, StringComparison.Ordinal))
                return i < rows.Values[0].Count ? rows.Values[0][i] : null;
        return null;
    }

    private static int ToInt(object? v) => v switch
    {
        long l => (int)Math.Min(l, int.MaxValue),
        double d => (int)Math.Min(d, int.MaxValue),
        _ => 0,
    };
}
