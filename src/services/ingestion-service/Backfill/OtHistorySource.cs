using System.Globalization;
using System.Runtime.CompilerServices;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>One OT historian sample of one parameter, timestamp already in epoch ms.</summary>
public sealed record OtParameterPoint(string Parameter, long TsMs, double? NumericValue, string? RawValue, string? Quality);

/// <summary>OT PV samples in the hour starting at HourStartMs (CHG-236 ruling: PV only, see
/// <see cref="OtHistorySource.CountParameter"/>).</summary>
public sealed record HourCount(long HourStartMs, int Count);

/// <summary>CHG-228: first and last OT time (epoch ms) of PV, SP or OP inside a range; null when there is none.</summary>
public sealed record OtDataRange(long? FirstMs, long? LastMs);

public interface IOtHistorySource
{
    Task<IReadOnlyList<HourCount>> CountPerHourAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct);
    /// <summary>CHG-228 (Task 1.5 preview): shows a precision or time-zone mistake before anything is loaded.</summary>
    Task<OtDataRange> FirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct);
    IAsyncEnumerable<OtParameterPoint> ReadAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct);
    /// <summary>CHG-228: per parameter, its last point before <paramref name="fromMs"/> whatever its age (live holds
    /// values without ageing). Ascending by time; a parameter never written yields nothing.</summary>
    IAsyncEnumerable<OtParameterPoint> ReadSeedAsync(RegistryLoop loop, long fromMs, CancellationToken ct);
    /// <summary>CHG-228 Task 1.2b: why this loop cannot be read on the OT side (its device is missing or found twice), or
    /// null when it can. The preview and the runner skip it with this reason.</summary>
    Task<string?> SkipReasonAsync(RegistryLoop loop, CancellationToken ct) => Task.FromResult<string?>(null);
    /// <summary>CHG-241: the grid slots meeting [from, to) (<see cref="BackfillSlots"/>) that hold at least one OT PV point
    /// (CHG-236 ruling: PV only). The preview's "to load" is the slots empty on our side that are in this set.</summary>
    Task<IReadOnlySet<long>> PvSlotsAsync(RegistryLoop loop, long fromMs, long toMs, int gridSeconds, CancellationToken ct);
    /// <summary>CHG-245 (F1): the same reader with every statement cut off after <paramref name="timeout"/> (the
    /// preview's 10 s). A stand-in without statements returns itself.</summary>
    IOtHistorySource WithStatementTimeout(TimeSpan timeout) => this;
}

/// <summary>
/// CHG-228 — reads one loop's history from the OT IoTDB. Paging is by time (<c>time &gt; last</c>), never by
/// OFFSET, so a page costs the same at hour 1 as at hour 168. With a {param} pattern the parameters are read one
/// series each and merged in ascending time; a series IoTDB has never seen (a loop without VP) is simply empty.
/// Without {param} each parameter is a measurement of the loop's device (OtHistorySource.Device.cs).
/// </summary>
public sealed partial class OtHistorySource : IOtHistorySource
{
    /// <summary>Signals the OT IoTDB holds per loop (plan assumption, 28 Nov).</summary>
    public static readonly string[] ReadParameters = { "PV", "SP", "OP", "MODE", "VP" };
    /// <summary>CHG-236 controller ruling (corrects the Task 1.2 minimum of PV, SP and OP): the hourly count is PV's. A
    /// sample is emitted whenever a member updates; PV is the periodic signal, while SP, OP and MODE are held values the
    /// OT side may store only on change (as MQTT may send them), so they must not limit the count.</summary>
    public const string CountParameter = "PV";
    /// <summary>The signals whose first and last time the preview shows (<see cref="FirstLastAsync"/>).</summary>
    public static readonly string[] RangeParameters = { "PV", "SP", "OP" };

    private IotDbRestQueryClient _client;   // replaced only on a fresh copy (WithStatementTimeout)
    private readonly OtIotDbLayout _layout;
    private readonly string _value;
    private readonly string _quality;
    /// <summary>CHG-228 final review C1: the native quality token every point carries when there is no quality series.</summary>
    private readonly string? _assumedQuality;
    private readonly int _pageRows;

    /// <param name="paramRoles">The source's effective param_roles (OT name to role). Used by the device layout only, to
    /// name the measurements to read (every mapped role, extras included); null = the built-in map.</param>
    /// <param name="devices">The shared device cache of a <c>**</c> pattern (one per service); null = a private one.</param>
    /// <param name="deviceScope">The cache key of this data source (its id and address).</param>
    /// <param name="qualityWhenAbsent">CHG-228 final review C1 (ruling a): with no quality series (quality_measurement
    /// empty, or the device layout), the source's iotdb_history.quality_when_absent. GOOD (also blank) stamps the token
    /// "GOOD" on every point, which the joiner decodes under STRING_ENUM exactly as a live "GOOD"; UNKNOWN leaves it absent,
    /// which decodes to UNKNOWN as a live message without quality does. Null: no assumption (points carry no quality).</param>
    public OtHistorySource(IotDbRestQueryClient client, OtIotDbLayout layout,
        string valueMeasurement = "value", string? qualityMeasurement = "quality", int pageRows = IotDbRestQueryClient.DefaultPageRows,
        IReadOnlyDictionary<string, string>? paramRoles = null, OtDeviceDirectory? devices = null, string deviceScope = "",
        string? qualityWhenAbsent = null)
    {
        _layout = layout;
        _client = client.WithTimePrecision(layout.Precision);
        _value = string.IsNullOrWhiteSpace(valueMeasurement) ? "value" : valueMeasurement.Trim();
        _quality = layout.ParameterIsMeasurement ? "" : qualityMeasurement?.Trim() ?? "";
        _assumedQuality = _quality.Length == 0 && qualityWhenAbsent is not null
                          && AbsentQuality.Normalize(qualityWhenAbsent) == AbsentQuality.Good ? AbsentQuality.Good : null;
        // Spliced into SQL: refuse anything that is not a plain identifier, even if save-time validation was bypassed.
        // The device layout splices neither (each parameter is a measurement, and there is no quality series).
        if (!layout.ParameterIsMeasurement && !OtIotDbLayout.IsIdentifier(_value))
            throw new ArgumentException("value_measurement must be a plain identifier", nameof(valueMeasurement));
        if (_quality.Length > 0 && !OtIotDbLayout.IsIdentifier(_quality))
            throw new ArgumentException("quality_measurement must be a plain identifier", nameof(qualityMeasurement));
        _pageRows = pageRows > 0 ? Math.Min(pageRows, IotDbRestQueryClient.DefaultPageRows) : IotDbRestQueryClient.DefaultPageRows;   // never a bigger page than the cap
        _roles = paramRoles ?? LoopIngestConfig.DefaultParamRoles;
        _devices = devices ?? new OtDeviceDirectory();
        _deviceScope = deviceScope;
        _measurements = MeasurementsFor(_roles, null);   // every mapped role: tuple members and extras, as live
        _pvMeasurements = MeasurementsFor(_roles, "pv");
        _rangeMeasurements = MeasurementsFor(_roles, "pv", "sp", "op");
    }

    public Task<IReadOnlyList<HourCount>> CountPerHourAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
        _layout.ParameterIsMeasurement ? DeviceCountPerHourAsync(loop, fromMs, toMs, ct) : SeriesCountPerHourAsync(loop, fromMs, toMs, ct);

    public Task<OtDataRange> FirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
        _layout.ParameterIsMeasurement ? DeviceFirstLastAsync(loop, fromMs, toMs, ct) : SeriesFirstLastAsync(loop, fromMs, toMs, ct);

    public IAsyncEnumerable<OtParameterPoint> ReadAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
        _layout.ParameterIsMeasurement ? DeviceReadAsync(loop, fromMs, toMs, ct) : SeriesReadAsync(loop, fromMs, toMs, ct);

    public IAsyncEnumerable<OtParameterPoint> ReadSeedAsync(RegistryLoop loop, long fromMs, CancellationToken ct) =>
        _layout.ParameterIsMeasurement ? DeviceReadSeedAsync(loop, fromMs, ct) : SeriesReadSeedAsync(loop, fromMs, ct);

    public async Task<string?> SkipReasonAsync(RegistryLoop loop, CancellationToken ct) =>
        _layout.SearchesDevices ? (await DeviceAsync(loop, ct)).Skip : null;

    private async Task<IReadOnlyList<HourCount>> SeriesCountPerHourAsync(
        RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        var sql = $"SELECT count({_value}) FROM {_layout.SeriesFor(loop, CountParameter)} " +
                  $"GROUP BY ([{_layout.FromEpochMs(fromMs)}, {_layout.FromEpochMs(toMs)}), 1h)";
        var byHour = new SortedDictionary<long, int>();
        try
        {
            var rows = await _client.QueryAsync(sql, ct, IotDbRestQueryClient.HourlyRowLimit);
            for (var i = 0; i < rows.Timestamps.Count; i++)
                byHour[_layout.ToEpochMs(rows.Timestamps[i])] = rows.Values[i].Count > 0 ? ToInt(rows.Values[i][0]) : 0;
        }
        catch (IotDbException ex) when (ex.IsMissingPath) { /* PV never written: nothing on the OT side */ }
        return byHour.Select(kv => new HourCount(kv.Key, kv.Value)).ToList();
    }

    private async Task<OtDataRange> SeriesFirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        long? first = null, last = null;
        foreach (var p in RangeParameters)
        {
            var sql = $"SELECT {_value} FROM {_layout.SeriesFor(loop, p)} WHERE time >= {_layout.FromEpochMs(fromMs)} " +
                      $"AND time < {_layout.FromEpochMs(toMs)} ORDER BY time ";
            try
            {
                var asc = await _client.QueryAsync(sql + "ASC LIMIT 1", ct);
                if (asc.Timestamps.Count > 0) first = Math.Min(first ?? long.MaxValue, _layout.ToEpochMs(asc.Timestamps[0]));
                var desc = await _client.QueryAsync(sql + "DESC LIMIT 1", ct);
                if (desc.Timestamps.Count > 0) last = Math.Max(last ?? long.MinValue, _layout.ToEpochMs(desc.Timestamps[0]));
            }
            catch (IotDbException ex) when (ex.IsMissingPath) { /* series never written */ }
        }
        return new OtDataRange(first, last);
    }

    private async IAsyncEnumerable<OtParameterPoint> SeriesReadAsync(
        RegistryLoop loop, long fromMs, long toMs, [EnumeratorCancellation] CancellationToken ct)
    {
        var streams = ReadParameters
            .Select(p => ReadParameterAsync(loop, p, fromMs, toMs, ct).GetAsyncEnumerator(ct))
            .ToList();
        try
        {
            var heads = new OtParameterPoint?[streams.Count];
            for (var i = 0; i < streams.Count; i++)
                heads[i] = await streams[i].MoveNextAsync() ? streams[i].Current : null;
            while (true)
            {
                var best = -1;
                for (var i = 0; i < heads.Length; i++)
                    if (heads[i] is { } h && (best < 0 || h.TsMs < heads[best]!.TsMs)) best = i;
                if (best < 0) yield break;
                yield return heads[best]!;
                heads[best] = await streams[best].MoveNextAsync() ? streams[best].Current : null;
            }
        }
        finally
        {
            foreach (var s in streams) await s.DisposeAsync();
        }
    }

    private async IAsyncEnumerable<OtParameterPoint> SeriesReadSeedAsync(
        RegistryLoop loop, long fromMs, [EnumeratorCancellation] CancellationToken ct)
    {
        var seeds = new List<OtParameterPoint>();
        foreach (var parameter in ReadParameters)
        {
            var sql = $"SELECT {Columns} FROM {_layout.SeriesFor(loop, parameter)} " +
                      $"WHERE time >= {_client.LookbackFloorRaw} AND time < {_layout.FromEpochMs(fromMs)} ORDER BY time DESC LIMIT {SeedRows}";
            try
            {
                // Newest usable row: live dropped a NaN / non-numeric sample at the parser and kept the value before it.
                var seed = PointsOf(await _client.QueryAsync(sql, keepValueText: true, ct), parameter)
                    .FirstOrDefault(p => !OtPayloadParser.IsNonFinite(p.NumericValue)
                                         && (p.NumericValue is not null || parameter == "MODE"));
                if (seed is not null) seeds.Add(seed);
            }
            catch (IotDbException ex) when (ex.IsMissingPath) { /* series never written */ }
        }
        foreach (var p in seeds.OrderBy(p => p.TsMs)) yield return p;
    }

    private const int SeedRows = 10;
    private string Columns => _quality.Length > 0 ? $"{_value}, {_quality}" : _value;

    private IEnumerable<OtParameterPoint> PointsOf(IotDbRows page, string parameter)
    {
        var vi = IndexOf(page, _value);
        var qi = _quality.Length > 0 ? IndexOf(page, _quality) : -1;
        for (var i = 0; i < page.Timestamps.Count; i++)
        {
            var raw = vi >= 0 && vi < page.Values[i].Count ? page.Values[i][vi] : null;
            if (raw is null) continue;
            var q = qi >= 0 ? (qi < page.Values[i].Count ? page.Values[i][qi] : null) : _assumedQuality;
            yield return ToPoint(parameter, _layout.ToEpochMs(page.Timestamps[i]), raw, q, TextOf(page, i, vi));
        }
    }

    private async IAsyncEnumerable<OtParameterPoint> ReadParameterAsync(
        RegistryLoop loop, string parameter, long fromMs, long toMs, [EnumeratorCancellation] CancellationToken ct)
    {
        var device = _layout.SeriesFor(loop, parameter);
        var upper = _layout.FromEpochMs(toMs);
        var lower = $"time >= {_layout.FromEpochMs(fromMs)}";
        while (true)
        {
            var sql = $"SELECT {Columns} FROM {device} WHERE {lower} AND time < {upper} " +
                      $"ORDER BY time ASC LIMIT {_pageRows}";
            IotDbRows page;
            try { page = await _client.QueryAsync(sql, keepValueText: true, ct, _pageRows + 1); }
            catch (IotDbException ex) when (ex.IsMissingPath) { yield break; }

            foreach (var point in PointsOf(page, parameter)) yield return point;
            if (page.Timestamps.Count < _pageRows) yield break;
            lower = $"time > {page.Timestamps[^1]}";   // raw server units: the next page starts after the last row
        }
    }

    private static int IndexOf(IotDbRows page, string measurement)
    {
        for (var i = 0; i < page.Columns.Count; i++)
            if (page.Columns[i].EndsWith("." + measurement, StringComparison.Ordinal)) return i;
        return page.Columns.Count == 1 && measurement.Length > 0 ? 0 : -1;
    }

    /// <summary>The cell's own JSON text (null when the page was read without it).</summary>
    private static string? TextOf(IotDbRows page, int row, int column) =>
        page.Texts is { } t && column < t[row].Count ? t[row][column] : null;

    /// <summary>A number or boolean keeps its JSON text as RawValue, exactly as the live parser does
    /// (OtPayloadParser: GetRawText), so a DOUBLE mode 1.0 gives mode_native "1.0" as live (Task 1.2b).</summary>
    private static OtParameterPoint ToPoint(string parameter, long tsMs, object raw, object? quality, string? rawText)
    {
        double? numeric = null;
        string? text = null;
        switch (raw)
        {
            case double d: numeric = d; text = rawText; break;
            case long l: numeric = l; text = rawText; break;
            case bool b: numeric = b ? 1 : 0; text = rawText; break;
            default:
                text = Convert.ToString(raw, CultureInfo.InvariantCulture);
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) numeric = parsed;
                break;
        }
        return new OtParameterPoint(parameter, tsMs, numeric, text, quality is null ? null : Convert.ToString(quality, CultureInfo.InvariantCulture));
    }

    /// <summary>count() is a long; a missing value counts as 0; clamped to int range.</summary>
    private static int ToInt(object? v) => v switch
    {
        long l => (int)Math.Min(l, int.MaxValue),
        double d => (int)Math.Min(d, int.MaxValue),
        _ => 0,
    };
}
