using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228: replays OT history through the live <see cref="LoopJoiner"/> so a backfilled sample is the one live
/// ingestion would have produced. The live Tick jumps to the newest boundary and never catches up
/// (LoopJoiner.Tick), so it is stepped once per grid boundary here.
/// </summary>
public static class BackfillJoiner
{
    /// <summary>Points before <paramref name="fromMs"/> are seeds (held values of any age, never emitted); the
    /// caller reads them with <see cref="IOtHistorySource.ReadSeedAsync"/>. The caller must also supply every point
    /// up to <c>toMs + grid</c>: the tuple on the first boundary at or after <paramref name="toMs"/> is built from
    /// them, exactly as live builds it. Only tuples with fromMs &lt;= EventTsMs &lt; toMs are returned, so
    /// Join[a,b) + Join[b,c) equals Join[a,c). Points are ascending by time, seeds first.</summary>
    public static IEnumerable<LoopTuple> Join(RegistryLoop loop, string sourceFcs,
        IEnumerable<OtParameterPoint> pointsAscending, long fromMs, long toMs, LoopIngestSettings cfg, string backfillId)
    {
        var grid = cfg.GridSeconds * 1000L;
        var joiner = new LoopJoiner();
        using var it = pointsAscending.GetEnumerator();
        var more = it.MoveNext();
        var lastTs = 0L;

        void Feed(OtParameterPoint p, long nowMs)
        {
            lastTs = p.TsMs;
            // Live drops non-finite values at the parser (v2.5 R04); so do we.
            if (OtPayloadParser.IsNonFinite(p.NumericValue)) return;
            var payload = new OtLoopPayload(p.NumericValue, p.RawValue, null, p.Quality, p.TsMs,
                null, 0, null, null, null, null, null, null, null);
            // Unmapped parameters / non-numeric values are dropped exactly as the live path drops them.
            if (LoopParameterMapper.TryMap(p.Parameter, payload, cfg, out var mapped, out _))
                joiner.Accept(loop, sourceFcs, mapped!, payload, cfg, nowMs);
        }

        // Seeds of any age go in at once, so no boundary before the window is ever stepped. Seeds at or before the
        // boundary preceding the window are ticked once and the output discarded: that sets the "last emitted"
        // watermark a continuous run would hold, so the first tuple's held flags match live.
        var prior = LoopJoiner.NextGridBoundary(fromMs - 1, cfg.GridSeconds) - grid;
        while (more && it.Current.TsMs < fromMs && it.Current.TsMs <= prior) { Feed(it.Current, prior - 1); more = it.MoveNext(); }
        joiner.Tick(prior, cfg);
        while (more && it.Current.TsMs < fromMs) { Feed(it.Current, it.Current.TsMs); more = it.MoveNext(); }

        var boundary = LoopJoiner.NextGridBoundary(fromMs - 1, cfg.GridSeconds);   // first boundary >= fromMs
        var endBoundary = LoopJoiner.NextGridBoundary(toMs - 1, cfg.GridSeconds);  // first boundary >= toMs
        while (boundary <= endBoundary)
        {
            while (more && it.Current.TsMs <= boundary) { Feed(it.Current, it.Current.TsMs); more = it.MoveNext(); }
            foreach (var t in joiner.Tick(boundary, cfg))
                if (t.EventTsMs >= fromMs && t.EventTsMs < toMs)
                    yield return t with { Historical = true, BackfillId = backfillId };
            // Past the last point nothing can advance any more: stop instead of walking empty boundaries.
            if (!more && boundary >= LoopJoiner.NextGridBoundary(lastTs, cfg.GridSeconds)) yield break;
            boundary += grid;
        }
    }
}
