using System.Text.RegularExpressions;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.5b: re-aggregates our 1-minute rollup ({KpiDb}.m1.&lt;loop&gt;) over a backfilled range. The plant's
/// continuous query cq_cpm_raw_1m (infra/docker/iotdb-layout-v2.sh) looks back only 5 minutes, so backfilled
/// hours never reach the 1-minute tree on their own. This runs the same select with an explicit range
/// (GROUP BY ([from, to), 1m), widened to whole minutes) through the query endpoint of OUR IoTDB (a SELECT ... INTO is a query statement: /nonQuery refuses it with 301).
/// Runs only when Backfill:Rollup1m is true AND Backfill:IotDbLayout is "v2": the m1 tree and its continuous query
/// exist only on layout v2 (IOTDB_LAYOUT, default v1), so on v1 the rebuild is skipped, logged once.
/// </summary>
public sealed class RollupRebuilder : IRollupRebuilder
{
    public const string DefaultKpiDb = "root.hdpe.kpi";   // iotdb-layout-v2.sh KPI_DB default
    private const long Minute = 60_000;
    private static readonly Regex DbShape = new(@"^root(\.[A-Za-z0-9_]+)+$");

    private readonly IotDbRestQueryClient _client;
    private readonly string _loopPrefix;
    private readonly string _kpiDb;
    private readonly bool _enabled;
    private readonly bool _rollup1m;
    private readonly string? _layout;
    private readonly ILogger? _log;
    private int _skipLogged;

    public RollupRebuilder(IotDbRestQueryClient client, string? loopRootPrefix, string? kpiDb, bool rollup1m, string? layout = "v2",
        ILogger? log = null)
    {
        _client = client;
        _loopPrefix = HistorianPresence.NormalizePrefix(loopRootPrefix);
        var db = string.IsNullOrWhiteSpace(kpiDb) ? DefaultKpiDb : kpiDb.Trim().TrimEnd('.');
        if (!DbShape.IsMatch(db)) // spliced into SQL
            throw new ArgumentException($"Backfill:KpiDb '{db}' is not an IoTDB path", nameof(kpiDb));
        _kpiDb = db;
        _enabled = rollup1m && string.Equals(layout?.Trim(), "v2", StringComparison.OrdinalIgnoreCase);
        _rollup1m = rollup1m;
        _layout = layout;
        _log = log;
    }

    public static bool EnabledIn(IConfiguration c) =>
        bool.TryParse(c["Backfill:Rollup1m"], out var on) && on;

    public static string LayoutIn(IConfiguration c) =>
        string.IsNullOrWhiteSpace(c["Backfill:IotDbLayout"]) ? "v1" : c["Backfill:IotDbLayout"]!.Trim();

    public static RollupRebuilder FromConfig(IConfiguration c, HttpClient http, ILogger? log = null) => new(
        new IotDbRestQueryClient(http, HistorianPresence.EndpointFrom(c)),
        c["IotDb:LoopRootPrefix"], c["Backfill:KpiDb"], EnabledIn(c), LayoutIn(c), log);

    public async Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        if (!_enabled)
        {
            if (Interlocked.Exchange(ref _skipLogged, 1) == 0)
                _log?.LogInformation(
                    "1-minute rollup rebuild skipped (Backfill:Rollup1m={Rollup1m}, Backfill:IotDbLayout={Layout}; needs true and v2)",
                    _rollup1m, _layout ?? "");
            return;
        }
        var from = fromMs - Mod(fromMs, Minute);
        var to = Mod(toMs, Minute) == 0 ? toMs : toMs - Mod(toMs, Minute) + Minute;
        var node = HistorianPresence.SafeNode(loopId);
        await _client.SelectIntoAsync(
            "SELECT min_value(pv), max_value(pv), min_value(op), max_value(op), avg(pv), avg(op), avg(sp), avg(vp) " +
            $"INTO {_kpiDb}.m1.{node}(pv_min, pv_max, op_min, op_max, pv_avg, op_avg, sp_avg, vp_avg) " +
            $"FROM {_loopPrefix}.{node} GROUP BY ([{from}, {to}), 1m)", ct);
    }

    private static long Mod(long v, long m) => ((v % m) + m) % m;
}
