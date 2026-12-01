using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-241: which grid slots hold OT PV data, for the preview's "to load". One <c>count(PV) GROUP BY ([a, b), {g}s)</c>
/// per span of at most 12 h (<see cref="BackfillSlots.QuerySpans"/>: 8,640 rows on the 5 s grid, under IoTDB's 10,001-row
/// limit), with a and b on slot boundaries so the server's windows are exactly our slots. The preview never reads raw OT
/// points (58,700 PV points per loop-day at the plant). Both ends are literal bounds (IotDbTimeGuard) and every statement
/// states its row_limit.
/// </summary>
public sealed partial class OtHistorySource
{
    public async Task<IReadOnlySet<long>> PvSlotsAsync(RegistryLoop loop, long fromMs, long toMs, int gridSeconds,
        CancellationToken ct)
    {
        var slots = new HashSet<long>();
        if (toMs <= fromMs) return slots;
        var (columns, path) = await PvCountTargetAsync(loop, ct);
        if (path is null) return slots;
        var g = BackfillSlots.GridMs(gridSeconds);
        foreach (var (a, b) in BackfillSlots.QuerySpans(fromMs, toMs, gridSeconds))
        {
            var sql = $"SELECT {columns} FROM {path} " +
                      $"GROUP BY ([{_layout.FromEpochMs(a)}, {_layout.FromEpochMs(b)}), {g / 1000}s)";
            IotDbRows rows;
            try { rows = await _client.QueryAsync(sql, ct, (int)((b - a) / g) + 1); }
            catch (IotDbException ex) when (ex.IsMissingPath) { return slots; }   // PV never written: no OT data
            for (var i = 0; i < rows.Timestamps.Count; i++)
                if (rows.Values[i].Any(v => ToInt(v) > 0))
                    slots.Add(BackfillSlots.SlotOf(_layout.ToEpochMs(rows.Timestamps[i]), gridSeconds));
        }
        // Review M-11: a slot the range cuts (gap ranges only) counts only when the run can fill it.
        foreach (var cut in BackfillSlots.CutSlots(fromMs, toMs, gridSeconds))
        {
            if (!slots.Contains(cut.Slot)) continue;
            var inside = await PvInAsync(columns, path, _layout.FromEpochMs(cut.InsideFromMs), _layout.FromEpochMs(cut.InsideToMs), ct);
            var after = cut.AfterFromMs is { } a2
                        && await PvInAsync(columns, path, _layout.FromEpochMs(a2), _layout.FromEpochMs(cut.AfterToMs!.Value) + 1, ct);
            if (!BackfillSlots.Fillable(inside, after)) slots.Remove(cut.Slot);
        }
        return slots;
    }

    /// <summary>Whether PV has a point in [rawFrom, rawTo) (server units): one count window, so the answer has timestamps
    /// like every other grouped count.</summary>
    private async Task<bool> PvInAsync(string columns, string path, long rawFrom, long rawTo, CancellationToken ct)
    {
        if (rawTo <= rawFrom) return false;
        var rows = await _client.QueryAsync(
            $"SELECT {columns} FROM {path} GROUP BY ([{rawFrom}, {rawTo}), {rawTo - rawFrom}{_layout.Precision})", ct, 2);
        return rows.Values.Any(r => r.Any(v => ToInt(v) > 0));
    }

    /// <summary>CHG-245 (F1): a copy whose client cuts every statement off after <paramref name="timeout"/> (the device
    /// cache stays shared).</summary>
    public IOtHistorySource WithStatementTimeout(TimeSpan timeout)
    {
        var copy = (OtHistorySource)MemberwiseClone();
        copy._client = _client.WithStatementTimeout(timeout);
        return copy;
    }

    /// <summary>What to count and where: the PV series (series layout) or every PV-mapped measurement of the loop's device
    /// (device layout; a slot has PV when any of them has a point). Path null: nothing to read (no device, or no
    /// measurement mapped to pv).</summary>
    private async Task<(string Columns, string? Path)> PvCountTargetAsync(RegistryLoop loop, CancellationToken ct)
    {
        if (!_layout.ParameterIsMeasurement) return ($"count({_value})", _layout.SeriesFor(loop, CountParameter));
        var (device, _) = await DeviceAsync(loop, ct);
        if (device is null || _pvMeasurements.Count == 0) return ("", null);
        return (string.Join(", ", _pvMeasurements.Select(m => $"count({m})")), device);
    }
}
