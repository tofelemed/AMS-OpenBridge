namespace Traverse.CplmApi.Data;

/// <summary>
/// SME review #7 (CHG-045) — the Overview priority queue: which loops need action first, and why.
///
/// The queue used to be <c>ORDER BY confidence DESC</c>; 162 lab loops share confidence 1.00, so its
/// top rows were alphabetical. Priority now follows ISA-18.2 / EEMUA 191 practice — consequence
/// severity × urgency, at most 3–4 levels (we use 3), High kept rare:
///  - consequence = the loop's registered criticality (critical / high / medium / low; unset = medium);
///  - urgency     = the finding's severity (HIGH / MEDIUM / LOW; unset = LOW, never inflated).
///
///   criticality \ severity   HIGH     MEDIUM   LOW
///   critical                 1 High   1 High   2 Medium
///   high                     1 High   2 Medium 3 Low
///   medium                   2 Medium 3 Low    3 Low
///   low                      3 Low    3 Low    3 Low
///
/// Inside a level: worst control impact first (least time in the good-error band), then the longest
/// persistence (oldest open episode), then the evidence score. Only CURRENT findings are queued: a
/// CONFIRMED/SUSPECTED/DETECTED/CLASSIFIED verdict at most @staleSeconds old, which is the age the KPI cards use
/// (KpiThresholds.FreshSeconds, 60 minutes; CHG-456 - it was one window length, so the list named findings of up to 12 h
/// ago that no card counted). A window without enough data does not take a loop off the list: the finding stays until it is
/// 60 minutes old, while the cards already count the loop as not assessable. An actively shelved episode leaves the queue (ISA-18.2: shelved alarms are
/// removed from the active list and listed separately); an expired shelf brings the loop back;
/// acknowledged loops stay, marked. Change the matrix here and in prod_decision.md together.
/// CHG-226: while the engine refills after a Flink restart (Data/RefillSql) a verdict in reach is current as long as the
/// newest (refill) row is - the queue keeps the finding instead of dropping it as stale; the row says so (last_stored).
/// CHG-455: when data stops the queue is the one of the last complete picture (asOf: verdicts as of @asOf, judged stale from
/// there). Episodes, acknowledgements and shelves stay as of now: missing data never closes an episode, and a shelf set today counts.
/// </summary>
public static class FleetPrioritySql
{
    private static string Current(bool asOf) => $"""
        FROM cpm.loop_registry r
        JOIN LATERAL (
            SELECT g.window_end, g.diagnosis, g.severity, g.confidence,
                   g.effort_ratio, g.triangularity, g.horch_oddness, g.acf_period_s,
                   g.good_error_pct, g.mae,
                   (g.payload->'observability_flags')::text AS flags,
                   g.payload->>'leading_hypothesis' AS leading_hypothesis, g.source
            FROM analytics.cplm_gate_results g
            WHERE lower(g.loop_id) = lower(r.loop_id) AND g.window_kind = @windowKind
              AND g.diagnosis IS NOT NULL AND g.diagnosis <> 'INSUFFICIENT_DATA'
              AND g.purpose = 'LIVE'{(asOf ? " AND g.window_end <= @asOf" : "")}
            ORDER BY g.window_end DESC NULLS LAST, g.created_at DESC
            LIMIT 1
        ) v ON TRUE
        {(asOf ? RefillSql.NewestProbeAsOf : RefillSql.NewestProbe)}
        LEFT JOIN LATERAL (
            SELECT f.opened_at, f.window_count, f.ack_state, f.shelf_state, f.shelve_until
            FROM analytics.cplm_event_frames f
            WHERE lower(f.loop_id) = lower(r.loop_id) AND f.window_kind = @windowKind AND f.closed_at IS NULL
            ORDER BY f.opened_at DESC
            LIMIT 1
        ) e ON TRUE
        WHERE (@site::text IS NULL OR r.site = @site)
          AND (@area::text IS NULL OR r.area = @area)
          AND (@unit::text IS NULL OR r.unit = @unit)
          AND COALESCE((r.monitoring->>'enabled')::boolean, FALSE)
          AND (CASE WHEN {RefillSql.LastStored("v")} THEN rf.newest_end ELSE v.window_end END) >= {(asOf ? "@asOf" : "now()")} - make_interval(secs => @staleSeconds)
          AND v.diagnosis ~ '^(CONFIRMED|SUSPECTED|DETECTED|CLASSIFIED)_'
        """;

    /// <summary>
    /// Loop types B8: the shelf lives in shelf_state since CHG-032 (ack_state SHELVED is only a row the conversion has not
    /// reached), so the old ack_state test never matched: shelved loops stayed in the queue and the shelved count was 0.
    /// Same rule as the events page (EventPageSql.ShelfActive) and EventShelvingRules.IsActiveShelf: SHELVED with an
    /// expiry still ahead. CHG-456: FALSE, never NULL, for a finding without an open episode - NOT (NULL) dropped it from the
    /// queue without counting it as shelved.
    /// </summary>
    private const string ActivelyShelved =
        "COALESCE((e.shelf_state = 'SHELVED' OR (e.shelf_state = 'NONE' AND e.ack_state = 'SHELVED')) AND e.shelve_until > now(), FALSE)";

    /// <summary>1 High, 2 Medium, 3 Low — the matrix above.</summary>
    private const string Priority = """
        CASE
            WHEN lower(COALESCE(r.criticality, 'medium')) = 'critical'
                 AND upper(COALESCE(v.severity, 'LOW')) IN ('HIGH', 'MEDIUM', 'MED') THEN 1
            WHEN lower(COALESCE(r.criticality, 'medium')) = 'high'
                 AND upper(COALESCE(v.severity, 'LOW')) = 'HIGH' THEN 1
            WHEN lower(COALESCE(r.criticality, 'medium')) = 'critical' THEN 2
            WHEN lower(COALESCE(r.criticality, 'medium')) = 'high'
                 AND upper(COALESCE(v.severity, 'LOW')) IN ('MEDIUM', 'MED') THEN 2
            WHEN lower(COALESCE(r.criticality, 'medium')) = 'medium'
                 AND upper(COALESCE(v.severity, 'LOW')) = 'HIGH' THEN 2
            ELSE 3
        END
        """;

    public static string Queue(string healthWhere = "", bool asOf = false) => $"""
        SELECT r.loop_id, r.display_name, r.site, r.area, r.unit, r.loop_type, r.criticality,
               v.window_end, v.diagnosis, v.severity, v.confidence,
               v.effort_ratio, v.triangularity, v.horch_oddness, v.acf_period_s,
               v.good_error_pct, v.mae, v.flags, v.leading_hypothesis,
               {Priority} AS priority,
               e.opened_at AS episode_opened_at, e.window_count AS episode_window_count, e.ack_state,
               {RefillSql.LastStored("v")} AS last_stored, {RefillSql.UpdatingSince()} AS updating_since
        {Current(asOf)}
          AND NOT {ActivelyShelved}
        {healthWhere}
        ORDER BY priority ASC,
                 v.good_error_pct ASC NULLS LAST,
                 e.opened_at ASC NULLS LAST,
                 v.confidence DESC NULLS LAST,
                 r.loop_id
        LIMIT @limit
        """;

    /// <summary>Current findings left out of the queue because their episode is actively shelved.</summary>
    public static string ShelvedCount(string healthWhere = "", bool asOf = false) => $"""
        SELECT COUNT(*)::int
        {Current(asOf)}
          AND {ActivelyShelved}
        {healthWhere}
        """;

    public static string? PriorityLabel(int? priority) => priority switch
    {
        1 => "HIGH",
        2 => "MEDIUM",
        3 => "LOW",
        _ => null,
    };
}
