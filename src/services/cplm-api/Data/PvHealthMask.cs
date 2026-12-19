using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Data;

/// <summary>One interval of a loop's PV lane in which the measurement was not usable: [From, To), To null = still open.</summary>
public sealed record PvMaskSpan(DateTime From, DateTime? To, string Condition);

/// <summary>One cpm.loop_health_context row of the loop's own PV lane (an H2 record with an interval).</summary>
public sealed record PvLaneRecord(DateTime From, DateTime? To, string Eligibility, string DescriptiveEligibility,
    int Revision, DateTime EmittedAt);

/// <summary>
/// CHG-429 (SME review R02 H4 / 12.4): the time a loop's PV was not usable - device F / invalid measurement, or NE107 C
/// (function check) on the PV - must not count in the per-loop short-feature KPI reads (Data/KpiSql.Short and its
/// callers). The engine already excludes such fused windows (CHG-410/414, health_lanes.window.pv_mask) and the fleet
/// time KPIs skip them (CHG-419, FleetKpiClassifier rule 5); the short rows carried no health until now.
///
/// The mask is the engine's own reading of the PV lane (Flink health/HealthTimeline.mask, mirrored here exactly):
/// <list type="bullet">
///   <li>records: cpm.loop_health_context, signal_role 'PV' (the primary PV lane; other link kinds and partner lanes are
///       not the PV a short calculation uses), H2 records only (health_mode set), never NOT_CONFIGURED;</li>
///   <li>at each instant the record in force = highest revision, then latest start, then latest emission;</li>
///   <li>masked where that record is INELIGIBLE: descriptive LIMITED = C (FUNCTION_CHECK), else F / invalid (INVALID).</li>
/// </list>
/// A short window [window_start, window_end) that overlaps a masked span is left out of the read (the window is
/// aggregated, so its masked part cannot be subtracted; leaving it out is "absent", never a perfect or zero value).
/// A loop with no linked PV device, or no INELIGIBLE PV time, has no spans: the read is the unchanged KpiSql.Short.
/// </summary>
public static class PvHealthMask
{
    public const string Invalid = "INVALID";
    public const string FunctionCheck = "FUNCTION_CHECK";

    /// <summary>The open end of a span inside the SQL arrays (a real timestamptz, later than any window).</summary>
    public static readonly DateTime OpenEnd = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The loop's PV lane rows that can matter, or none when the lane holds no INELIGIBLE time in the range. Uses
    /// ix_lhc_loop_from (lower(loop_id), from_at DESC); a loop without a linked PV device costs one empty index probe.
    /// Bounds: @hi = no window ends after it (from_at &lt; @hi); @lo = no window starts before it (rows ending at or
    /// before @lo cannot touch a window). With @lo NULL and @floor TRUE the bound is the oldest short-feature window the
    /// loop still has in Postgres (reads that never reach the historian) - looked up only when the lane has INELIGIBLE
    /// time. <c>lo</c> is returned so the sweep starts there (rows ended before it are not returned).
    /// </summary>
    public const string LaneSql = """
    WITH lane AS MATERIALIZED (
        SELECT c.from_at, c.to_at, c.eligibility, c.descriptive_eligibility, c.interval_revision, c.emitted_at
        FROM cpm.loop_health_context c
        WHERE lower(c.loop_id) = lower(@loopId) AND c.signal_role = 'PV'
          AND c.health_mode IS NOT NULL AND c.eligibility <> 'NOT_CONFIGURED'
          AND (@hi::timestamptz IS NULL OR c.from_at < @hi::timestamptz)
          AND (@lo::timestamptz IS NULL OR c.to_at IS NULL OR c.to_at > @lo::timestamptz)
    ), b AS (
        SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM lane x WHERE x.eligibility = 'INELIGIBLE') THEN NULL
                    ELSE COALESCE(@lo::timestamptz,
                                  CASE WHEN @floor THEN (SELECT min(COALESCE(s.window_start, s.window_end))
                                                         FROM analytics.cplm_short_feature_results s
                                                         WHERE lower(s.loop_id) = lower(@loopId)) END) END AS lo
    )
    SELECT lane.*, b.lo FROM lane, b
    WHERE EXISTS (SELECT 1 FROM lane x WHERE x.eligibility = 'INELIGIBLE')
      AND (b.lo IS NULL OR lane.to_at IS NULL OR lane.to_at > b.lo)
    """;

    /// <summary>The loop's masked PV spans over [lo, hi) (one indexed query; empty for a loop without unusable PV time).</summary>
    public static async Task<IReadOnlyList<PvMaskSpan>> LoadAsync(NpgsqlConnection conn, string loopId,
        DateTime? lo, DateTime? hi, bool floorAtStoredRows, CancellationToken ct = default)
    {
        var rows = (await conn.QueryAsync(new CommandDefinition(LaneSql,
            new { loopId, lo, hi, floor = floorAtStoredRows }, cancellationToken: ct))).ToList();
        if (rows.Count == 0) return Array.Empty<PvMaskSpan>();
        var records = rows.Select(r => new PvLaneRecord((DateTime)r.from_at, (DateTime?)r.to_at, (string)r.eligibility,
            (string)r.descriptive_eligibility, (int)r.interval_revision, (DateTime)r.emitted_at)).ToList();
        return Spans(records, (DateTime?)rows[0].lo);
    }

    /// <summary>INVALID for F / an invalid measurement, FUNCTION_CHECK for C; null for any usable state.</summary>
    public static string? Condition(PvLaneRecord r) =>
        r.Eligibility != "INELIGIBLE" ? null : r.DescriptiveEligibility == "LIMITED" ? FunctionCheck : Invalid;

    /// <summary>
    /// The masked spans of the lane from <paramref name="sweepFrom"/> on (null = from the first record), oldest first,
    /// adjacent spans of the same condition merged. A sweep over the cut points with the records in force kept in a
    /// priority set: O(n log n), so a long lane history stays cheap.
    /// </summary>
    public static IReadOnlyList<PvMaskSpan> Spans(IReadOnlyList<PvLaneRecord> records, DateTime? sweepFrom = null)
    {
        var recs = records.Where(r => r.To is null || r.To > r.From).ToList();
        if (!recs.Any(r => Condition(r) is not null)) return Array.Empty<PvMaskSpan>();
        var cuts = new SortedSet<DateTime>();
        foreach (var r in recs)
        {
            cuts.Add(r.From);
            if (r.To is DateTime t) cuts.Add(t);
        }
        if (sweepFrom is DateTime sf)
        {
            cuts.RemoveWhere(c => c < sf);
            cuts.Add(sf);
        }
        var byStart = Enumerable.Range(0, recs.Count).OrderBy(i => recs[i].From).ToList();
        var active = new SortedSet<int>(Comparer<int>.Create((a, b) => Wins(recs[a], recs[b], a, b)));
        var ends = new PriorityQueue<int, DateTime>();
        var spans = new List<PvMaskSpan>();
        var next = 0;
        var cutList = cuts.ToList();
        for (var k = 0; k < cutList.Count; k++)
        {
            var t = cutList[k];
            while (next < byStart.Count && recs[byStart[next]].From <= t)
            {
                var i = byStart[next++];
                active.Add(i);
                if (recs[i].To is DateTime e) ends.Enqueue(i, e);
            }
            while (ends.TryPeek(out var i, out var e) && e <= t) { ends.Dequeue(); active.Remove(i); }
            if (active.Count == 0) continue;
            var condition = Condition(recs[active.Max]);
            if (condition is null) continue;
            DateTime? to = k + 1 < cutList.Count ? cutList[k + 1] : null;
            if (spans.Count > 0 && spans[^1].To == t && spans[^1].Condition == condition)
                spans[^1] = spans[^1] with { To = to };
            else
                spans.Add(new PvMaskSpan(t, to, condition));
        }
        return spans;
    }

    /// <summary>The record order "in force": highest revision, then latest start, then latest emission (index = stable tie).</summary>
    private static int Wins(PvLaneRecord a, PvLaneRecord b, int ia, int ib)
    {
        var c = a.Revision.CompareTo(b.Revision);
        if (c == 0) c = a.From.CompareTo(b.From);
        if (c == 0) c = a.EmittedAt.CompareTo(b.EmittedAt);
        return c != 0 ? c : ia.CompareTo(ib);
    }

    /// <summary>
    /// Whether the window [start, end) overlaps a masked span. No end = never masked (the row is served as before); no
    /// start, or start not before end, = the instant <paramref name="end"/>. Same rule as <see cref="KpiSql.ShortMaskFilter"/>.
    /// </summary>
    public static bool Covers(IReadOnlyList<PvMaskSpan> spans, DateTime? start, DateTime? end)
    {
        if (end is not DateTime e || spans.Count == 0) return false;
        var s = start ?? e;
        foreach (var m in spans)
        {
            var to = m.To ?? OpenEnd;
            if (s < e ? m.From < e && to > s : m.From <= e && to > e) return true;
        }
        return false;
    }

    /// <summary>The window kind's length (WindowCatalog), or null for an unknown kind.</summary>
    public static TimeSpan? WindowLength(string windowKind)
    {
        var spec = Services.WindowCatalog.Specs.FirstOrDefault(w => w.Kind == windowKind);
        return spec is null ? null : TimeSpan.FromMilliseconds(spec.SizeMs);
    }

    /// <summary>The span starts for the SQL array parameter @maskFrom.</summary>
    public static DateTime[] Froms(IReadOnlyList<PvMaskSpan> spans) => spans.Select(s => Utc(s.From)).ToArray();

    /// <summary>The span ends for @maskTo (an open span ends at <see cref="OpenEnd"/>).</summary>
    public static DateTime[] Tos(IReadOnlyList<PvMaskSpan> spans) => spans.Select(s => Utc(s.To ?? OpenEnd)).ToArray();

    private static DateTime Utc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Unspecified => DateTime.SpecifyKind(t, DateTimeKind.Utc),
        _ => t.ToUniversalTime(),
    };
}
