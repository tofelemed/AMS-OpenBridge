using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-241 (F5a, v2.10.2): the seeds of a loop's next hour in a run, carried from the hour just read, so the OT side's
/// last value before the window is read once per loop per run instead of once per loop-hour. Each seed statement reaches
/// back up to IotDb:MaxLookbackDays, and on a sparse on-change series (SP, OP, MODE) that is a reverse scan of every
/// file: a 59-loop x 24 h run made about 15,576 of them.
/// <list type="bullet">
/// <item>The carry holds, per parameter, the newest usable point at or before the next hour's prior boundary, taken from
/// this hour's seeds and points: the value a continuous replay would hold there (BackfillJoiner's seed contract).</item>
/// <item>"Usable" is the seed readers' rule: a NaN or infinite value never replaces the value before it, and a value that
/// is not a number counts only for MODE.</item>
/// <item>It is valid only for the hour that starts where this one ended. After an hour that was not read (every slot
/// held, a resume, a skipped loop) the runner reads the seeds afresh.</item>
/// </list>
/// </summary>
public sealed class SeedCarry
{
    private SeedCarry(long nextFromMs, IReadOnlyList<OtParameterPoint> seeds)
    {
        NextFromMs = nextFromMs;
        Seeds = seeds;
    }

    /// <summary>The start of the hour these seeds are for.</summary>
    public long NextFromMs { get; }

    /// <summary>Ascending by time, at most one per parameter.</summary>
    public IReadOnlyList<OtParameterPoint> Seeds { get; }

    /// <summary>The carry after the hour ending at <paramref name="toMs"/> was read: <paramref name="seedsAndPoints"/> are
    /// that hour's seeds followed by its points.</summary>
    public static SeedCarry After(IEnumerable<OtParameterPoint> seedsAndPoints, long toMs, LoopIngestSettings settings)
    {
        var nextPrior = LoopJoiner.NextGridBoundary(toMs - 1, settings.GridSeconds) - settings.GridSeconds * 1000L;
        var last = new Dictionary<string, OtParameterPoint>(StringComparer.Ordinal);
        foreach (var p in seedsAndPoints)
            if (p.TsMs <= nextPrior && Usable(p, settings) && (!last.TryGetValue(p.Parameter, out var had) || p.TsMs >= had.TsMs))
                last[p.Parameter] = p;
        return new SeedCarry(toMs, last.Values.OrderBy(p => p.TsMs).ToList());
    }

    /// <summary>The seed readers' rule (OtHistorySource): finite, and numeric unless the parameter is the mode.</summary>
    public static bool Usable(OtParameterPoint p, LoopIngestSettings settings) =>
        !OtPayloadParser.IsNonFinite(p.NumericValue) && (p.NumericValue is not null || IsMode(p.Parameter, settings));

    private static bool IsMode(string parameter, LoopIngestSettings settings) =>
        string.Equals(parameter, "MODE", StringComparison.OrdinalIgnoreCase)
        || settings.ParamRoles.Any(kv => string.Equals(kv.Key, parameter, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(kv.Value?.Trim(), "mode", StringComparison.OrdinalIgnoreCase));
}
