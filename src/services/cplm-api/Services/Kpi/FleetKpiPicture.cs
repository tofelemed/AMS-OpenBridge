// CHG-455 (docs/next-release/dashboard-last-result-analysis.md, owner decisions of 31 Dec 2026): when data stops, the
// performance KPIs keep the last complete picture of the plant instead of counting nothing (seven cards at 0).
//
// The ONE rule, over the loops as classified now:
//   current    = the loop's last complete result (any diagnosis except INSUFFICIENT_DATA; manual and other exclusions are
//                results) is at most FreshSeconds old, or CHG-226 keeps it while the engine refills after a restart;
//   delivering = its last complete result is within two window lengths of the newest one in the scope. Two, because a window
//                needs one full length to be complete again after a gap: with one, the first loop to recover would leave the
//                others behind and empty the page. A loop that stopped before that no longer holds the picture back;
//   at least half of the delivering loops current -> the present, as before;
//   fewer -> the picture as of the last time at which half of them had a complete result.
// The picture is ONE classification at ONE time (FleetKpiSnapshot, the same rules), never a mix of each loop's own last result.
// Read-time only: Classify, RuleVersion and the daily KPI table are untouched - a day without data is stored as such.
namespace Traverse.CplmApi.Services.Kpi;

public static class FleetKpiPicture
{
    /// <summary>A loop delivers while its last complete result is within this many window lengths of the newest in the scope.</summary>
    public const int DeliveringWindows = 2;

    /// <summary>PictureAt: the window end the performance figures stand for (null = no complete result in the scope).
    /// LastPicture: it is a past picture, to be classified as of PictureAt.</summary>
    public readonly record struct Choice(DateTimeOffset? PictureAt, bool LastPicture);

    public static Choice Choose(IEnumerable<KpiLoop> loops, KpiThresholds t, DateTimeOffset now)
    {
        var results = loops.Where(l => l.Row.LastVerdictWindowEnd is not null)
            .Select(l => (At: l.Row.LastVerdictWindowEnd!.Value, Kept: l.Row.LastStored && l.Fresh))
            .OrderByDescending(r => r.At).ToList();
        if (results.Count == 0) return new Choice(null, false);
        var newest = results[0].At;
        var delivering = results.Where(r => r.At >= newest - DeliveringWindows * WindowLength(t)).ToList();
        var current = delivering.Count(r => r.Kept || r.At >= now.AddSeconds(-t.FreshSeconds));
        if (2 * current >= delivering.Count) return new Choice(newest, false);
        return new Choice(delivering[(delivering.Count + 1) / 2 - 1].At, true);
    }

    /// <summary>The lists that are never taken from a past picture: the three that say data has stopped, and the registry's own.</summary>
    public static bool AlwaysNow(string key) =>
        key is "not-assessable" or "stale" or "never-evaluated" or "all" or "capability";

    private static TimeSpan WindowLength(KpiThresholds t) =>
        Traverse.CplmApi.Data.RefillSql.WindowSpan(t.WindowKind) ?? TimeSpan.FromHours(24);
}
