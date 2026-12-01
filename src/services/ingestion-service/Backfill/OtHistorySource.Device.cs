using System.Runtime.CompilerServices;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.2b — the device layout (a path pattern without {param}): each parameter is a measurement of the
/// loop's device, e.g. the plant's <c>root.traverse.ua.cpa.U100_PowderProduction.FIC10401.PV</c>, all DOUBLE, no quality
/// series (each point carries the source's quality_when_absent, final review C1). The measurements read are every OT name the source's param_roles maps:
/// the tuple members pv, sp, op, mode, vp and the extras (p, i, d, gw, ...) that live carries as LoopTuple.Extras, spelled
/// as the OT side spells them; one a device lacks (often VP) simply returns no column. MODE is a numeric code and goes
/// through LoopParameterMapper and mode_value_map in the joiner, as on the live path.
/// </summary>
public sealed partial class OtHistorySource
{
    private readonly IReadOnlyDictionary<string, string> _roles;
    private readonly OtDeviceDirectory _devices;
    private readonly string _deviceScope;
    private readonly IReadOnlyList<string> _measurements;
    private readonly IReadOnlyList<string> _pvMeasurements;
    private readonly IReadOnlyList<string> _rangeMeasurements;

    private static readonly string[] TupleRoles = { "pv", "sp", "op", "mode", "vp" };

    /// <summary>The OT names param_roles maps to the <paramref name="wanted"/> roles, or (null) to every role: the tuple
    /// members, then the extras by role name, as LoopParameterMapper sorts them. The name spelled like its role comes
    /// first; plain identifiers only (they are spliced into SQL). The built-in map gives PV, SP, SV, OP, MV, MODE, VP,
    /// D, GW, I, P.</summary>
    internal static IReadOnlyList<string> MeasurementsFor(IReadOnlyDictionary<string, string> roles, params string[]? wanted)
    {
        var order = wanted ?? TupleRoles;
        int Rank(string role) => Array.IndexOf(order, role) is var i and >= 0 ? i : wanted is null ? order.Length : -1;
        return roles
            .Select(kv => (Name: kv.Key, Role: (kv.Value ?? "").Trim().ToLowerInvariant()))
            .Where(r => r.Role.Length > 0 && Rank(r.Role) >= 0 && OtIotDbLayout.IsIdentifier(r.Name))
            .OrderBy(r => Rank(r.Role))
            .ThenBy(r => r.Role, StringComparer.Ordinal)
            .ThenBy(r => string.Equals(r.Name, r.Role, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => r.Name)
            .ToList();
    }

    /// <summary>The loop's device, or why there is none (a <c>**</c> pattern only).</summary>
    private async Task<(string? Device, string? Skip)> DeviceAsync(RegistryLoop loop, CancellationToken ct)
    {
        if (!_layout.SearchesDevices) return (_layout.DeviceFor(loop), null);
        var found = await _devices.DevicesOfAsync(_deviceScope, _layout.SearchPrefixFor(loop)!, loop.LoopId, _client, ct);
        return found.Count switch
        {
            0 => (null, OtDeviceDirectory.NotFound),
            1 => (found[0], null),
            _ => (null, OtDeviceDirectory.FoundTwice),
        };
    }

    /// <summary>PV only (CHG-236 ruling): SP, OP and MODE are stored on change only on the plant OT side.</summary>
    private async Task<IReadOnlyList<HourCount>> DeviceCountPerHourAsync(
        RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        var (device, _) = await DeviceAsync(loop, ct);
        if (device is null || _pvMeasurements.Count == 0) return Array.Empty<HourCount>();
        var sql = $"SELECT {string.Join(", ", _pvMeasurements.Select(m => $"count({m})"))} FROM {device} " +
                  $"GROUP BY ([{_layout.FromEpochMs(fromMs)}, {_layout.FromEpochMs(toMs)}), 1h)";
        var byHour = new SortedDictionary<long, int>();
        try
        {
            var rows = await _client.QueryAsync(sql, ct, IotDbRestQueryClient.HourlyRowLimit);
            for (var i = 0; i < rows.Timestamps.Count; i++)
                byHour[_layout.ToEpochMs(rows.Timestamps[i])] = rows.Values[i].Select(ToInt).DefaultIfEmpty(0).Max();
        }
        catch (IotDbException ex) when (ex.IsMissingPath) { /* PV never written: nothing on the OT side */ }
        return byHour.Select(kv => new HourCount(kv.Key, kv.Value)).ToList();
    }

    private async Task<OtDataRange> DeviceFirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        var (device, _) = await DeviceAsync(loop, ct);
        if (device is null || _rangeMeasurements.Count == 0) return new OtDataRange(null, null);
        var sql = $"SELECT {string.Join(", ", _rangeMeasurements)} FROM {device} WHERE time >= {_layout.FromEpochMs(fromMs)} " +
                  $"AND time < {_layout.FromEpochMs(toMs)} ORDER BY time ";
        long? At(IotDbRows rows) => rows.Timestamps.Count > 0 ? _layout.ToEpochMs(rows.Timestamps[0]) : null;
        try
        {
            // An aligned row exists wherever PV, SP or OP has a value, so the first and last rows bound all three.
            return new OtDataRange(At(await _client.QueryAsync(sql + "ASC LIMIT 1", ct)),
                At(await _client.QueryAsync(sql + "DESC LIMIT 1", ct)));
        }
        catch (IotDbException ex) when (ex.IsMissingPath) { return new OtDataRange(null, null); }
    }

    /// <summary>One aligned query per page for all the loop's measurements, paged by time as the series layout is.</summary>
    private async IAsyncEnumerable<OtParameterPoint> DeviceReadAsync(
        RegistryLoop loop, long fromMs, long toMs, [EnumeratorCancellation] CancellationToken ct)
    {
        var (device, skip) = await DeviceAsync(loop, ct);
        if (skip is not null) throw new OtDeviceUnresolvedException(loop.LoopId, skip);   // CHG-228 1.2c: never read as empty
        if (device is null || _measurements.Count == 0) yield break;
        var select = $"SELECT {string.Join(", ", _measurements)} FROM {device} WHERE ";
        var upper = _layout.FromEpochMs(toMs);
        var lower = $"time >= {_layout.FromEpochMs(fromMs)}";
        while (true)
        {
            IotDbRows page;
            try { page = await _client.QueryAsync($"{select}{lower} AND time < {upper} ORDER BY time ASC LIMIT {_pageRows}", true, ct, _pageRows + 1); }
            catch (IotDbException ex) when (ex.IsMissingPath) { yield break; }

            foreach (var point in MeasurementPoints(page, _measurements)) yield return point;
            if (page.Timestamps.Count < _pageRows) yield break;
            lower = $"time > {page.Timestamps[^1]}";   // raw server units: the next page starts after the last row
        }
    }

    /// <summary>Per measurement, its newest usable row before fromMs: SP, OP and MODE change rarely, so their last value
    /// can be hours older than PV's and an aligned query would not reach it. CHG-241 (F5b): only the measurements the
    /// device has; each seed statement reaches back up to IotDb:MaxLookbackDays, and an absent one is a wasted call.</summary>
    private async IAsyncEnumerable<OtParameterPoint> DeviceReadSeedAsync(
        RegistryLoop loop, long fromMs, [EnumeratorCancellation] CancellationToken ct)
    {
        var (device, skip) = await DeviceAsync(loop, ct);
        if (skip is not null) throw new OtDeviceUnresolvedException(loop.LoopId, skip);
        if (device is null) yield break;
        var seeds = new List<OtParameterPoint>();
        foreach (var m in await PresentMeasurementsAsync(device, ct))
        {
            var sql = $"SELECT {m} FROM {device} WHERE time >= {_client.LookbackFloorRaw} AND time < {_layout.FromEpochMs(fromMs)} ORDER BY time DESC LIMIT {SeedRows}";
            var isMode = _roles.TryGetValue(m, out var role) && role.Trim().Equals("mode", StringComparison.OrdinalIgnoreCase);
            try
            {
                // Live dropped a NaN / non-numeric sample at the parser and kept the value before it.
                var seed = MeasurementPoints(await _client.QueryAsync(sql, keepValueText: true, ct), new[] { m })
                    .FirstOrDefault(p => !OtPayloadParser.IsNonFinite(p.NumericValue) && (p.NumericValue is not null || isMode));
                if (seed is not null) seeds.Add(seed);
            }
            catch (IotDbException ex) when (ex.IsMissingPath) { /* measurement never written */ }
        }
        foreach (var p in seeds.OrderBy(p => p.TsMs)) yield return p;
    }

    /// <summary>The mapped measurements the device has (<c>SHOW TIMESERIES {device}.*</c>, schema only, no data read). An
    /// answer that names none of them (no schema rights, or a reply without that column) or a refusal falls back to every
    /// mapped measurement, as before: a missing seed would stop the loop's samples, an extra statement only costs time.</summary>
    private async Task<IReadOnlyList<string>> PresentMeasurementsAsync(string device, CancellationToken ct)
    {
        IReadOnlyList<string> series;
        try { series = await _client.ColumnAsync($"SHOW TIMESERIES {device}.*", "Timeseries", ct); }
        catch (IotDbException ex) when (!ex.IsTransient) { return _measurements; }
        var names = series.Select(s => OtDeviceDirectory.Nodes(s) is { Count: > 0 } n ? n[^1] : "").ToHashSet(StringComparer.Ordinal);
        var present = _measurements.Where(names.Contains).ToList();
        return present.Count > 0 ? present : _measurements;
    }

    /// <summary>One point per measurement with a value in each aligned row. A column is matched on its last node,
    /// exactly; a measurement with no column (the device lacks it) yields nothing.</summary>
    private IEnumerable<OtParameterPoint> MeasurementPoints(IotDbRows page, IReadOnlyList<string> measurements)
    {
        var columns = measurements.Select(m => (Name: m, Index: ColumnOf(page, m))).Where(c => c.Index >= 0).ToList();
        for (var i = 0; i < page.Timestamps.Count; i++)
        {
            var ts = _layout.ToEpochMs(page.Timestamps[i]);
            foreach (var (name, index) in columns)
                if (index < page.Values[i].Count && page.Values[i][index] is { } raw)
                    yield return ToPoint(name, ts, raw, _assumedQuality, TextOf(page, i, index));
        }
    }

    private static int ColumnOf(IotDbRows page, string measurement)
    {
        for (var i = 0; i < page.Columns.Count; i++)
            if (page.Columns[i].EndsWith("." + measurement, StringComparison.Ordinal)) return i;
        return -1;
    }
}
