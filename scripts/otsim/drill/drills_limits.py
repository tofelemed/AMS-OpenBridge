"""CHG-237 (task 6.1c) - drill D9, the limits (LAB ONLY, never shipped). Mostly POST /backfills/preview, which reads and
stores nothing (ingestion-service BackfillApi.PreviewAsync); two cases start a real run.

Rules from BackfillRequest.cs (BackfillRules.Validate): at most Backfill:MaxSpanDays (7) per run -> 400 field toUtc;
From at most Backfill:MaxAgeDays (90) ago -> 400 field fromUtc. cplm-api BackfillRecalcPlanner.TooOld: a first mark
older than now - 13 days ends DONE with "results too old to recalculate" and no recalculation. A case that cannot run
is SKIPPED: the drill is then INCOMPLETE, never PASS.

Task 6.1h: the overlap case runs on a window our historian already holds (INCOMPLETE when there is none); the too-old
case writes the OT history from the start of the UTC day so the SP and MODE seeds exist, and proves them first; the ns
case without --ns-source is INFO (not applicable in this lab), which does not block PASS.
"""
from __future__ import annotations

import checks as ck
from ctx import iso, sql_list
from plant_layout import safe_node

DAY, HOUR, MIN = 86_400_000, 3_600_000, 60_000
TOO_OLD = "results too old to recalculate"
OLD_CANDIDATE_DAYS = (14, 16, 18, 21, 25, 28)            # older than 13 days, inside the OT DB's 30-day TTL
HELD_SHARE, HELD_SPAN, HELD_STEP, HELD_DAYS = 0.98, 3 * HOUR, 10 * MIN, 7
NS_INFO = ("not applicable in this lab: IoTDB timestamp precision is per instance and the lab IoTDB is ms; covered by unit "
           "tests OtHistorySourceTests (ns read, bounds, first/last) and IotDbTimeGuardTests (ns guard)")


def preview(ctx, from_ms, to_ms, loops, source=None):
    body = {"dataSourceId": source or ctx.ds_id, "loopIds": list(loops), "fromUtc": iso(from_ms), "toUtc": iso(to_ms)}
    return ctx.lab.api("POST", "/api/ingestion/backfills/preview", body, dry_value={"loops": [], "skipped": []})


def refused(name, status, body, field, note=""):
    ok = status == 400 and (body or {}).get("field") == field
    return ck.Check(name, ok, f"{status} {(body or {}).get('field')}: {(body or {}).get('error')}{note}",
                    "" if ok else f"want 400 on {field}")


def empty_hour(ctx, loop, now):
    """An hour older than 13 days that our historian does not hold for the loop (else the run would load nothing)."""
    for days in OLD_CANDIDATE_DAYS:
        f = (now - days * DAY) // HOUR * HOUR
        if ctx.ours_between(loop, f, f + HOUR) == 0:
            return f
    return None


def held_window(ctx, loops, now):
    """The newest 3-h window ending at least 15 min ago, within HELD_DAYS days, in which our historian holds at least
    98 % of the expected tuples (span / the loop's grid) for EVERY loop; (from, to) or None. One 10-min-bucket count per
    loop over the whole range, then a sliding sum."""
    end = (now - 15 * MIN) // HELD_STEP * HELD_STEP
    first = end - HELD_DAYS * DAY
    n = HELD_SPAN // HELD_STEP
    per_loop = {}
    for loop in loops:
        counts = ctx._counts(f"SELECT count(pv) FROM {ctx.cfg.loop_prefix}.{safe_node(loop)} "
                             f"GROUP BY ([{first}, {end}), 10m)", missing_ok=True)
        buckets = [counts.get(b, 0) for b in range(first, end, HELD_STEP)]
        per_loop[loop] = (buckets, HELD_SPAN / 1000 / ctx.grid_seconds(loop))
    for hi in range(len(per_loop[loops[0]][0]), n - 1, -1):                    # newest window first
        if all(sum(b[hi - n:hi]) >= HELD_SHARE * exp for b, exp in per_loop.values()):
            return first + (hi - n) * HELD_STEP, first + hi * HELD_STEP
    return None


def overlap_case(ctx, res, loops, now):
    name = "overlap with held data loads only missing points"
    win = (now - 3 * HOUR - HOUR // 4, now - HOUR // 4) if ctx.lab.dry else held_window(ctx, loops, now)
    if win is None:
        res.checks.append(ck.skipped("precondition: no held window", f"our historian holds no 3-h window within the last "
                                     f"{HELD_DAYS} days at {HELD_SHARE:.0%} of the expected tuples for every drill loop; "
                                     "run D1 first, or let the twin run live for 3 h 15 min"))
        return
    st, body = preview(ctx, win[0], win[1], loops)
    hours = [h for lp in (body or {}).get("loops") or [] for h in lp.get("hours") or []]
    to_load, on_ot = sum(h.get("toLoad", 0) for h in hours), sum(h.get("onOt", 0) for h in hours)
    expected = sum(h.get("expected", 0) for h in hours)
    res.checks.append(ck.Check(name, st == 200 and bool(hours) and on_ot > 0 and to_load <= 0.02 * expected,
                               f"{iso(win[0])} .. {iso(win[1])}: {len(hours)} loop-hours, onOt {on_ot}, toLoad {to_load} "
                               f"of expected {expected}",
                               "" if on_ot else "the OT side has no data in the range: nothing proven"))


def seeds_exist(ctx, loop, day_start, f) -> bool:
    """The OT SP and MODE seeds (the last point at or before the hour): at least one of each since the day start."""
    data = ctx.lab.iotdb(f"SELECT count(SP), count(MODE) FROM {ctx.ot_device(loop)} WHERE time >= {day_start} AND time <= {f}")
    vals = [(c or [0])[0] if isinstance(c, list) else c for c in (data.get("values") or [[0], [0]])]
    return len(vals) >= 2 and all(int(v or 0) > 0 for v in vals[:2])


def too_old_case(ctx, res, loop, now):
    name = "older than 13 days: historian only, too old to recalculate"
    f = empty_hour(ctx, loop, now) if not ctx.lab.dry else (now - 14 * DAY) // HOUR * HOUR
    if f is None:
        res.checks.append(ck.skipped(name, f"our historian holds every candidate hour {OLD_CANDIDATE_DAYS} days back"))
        return
    day_start = f - f % DAY
    ctx.ot_history(day_start, f + HOUR, [loop])          # the OT day from its start: the hour and the SP / MODE seeds
    if not ctx.lab.dry and not seeds_exist(ctx, loop, day_start, f):
        res.checks.append(ck.skipped(name, f"precondition: no OT SP / MODE seed of {loop} between {iso(day_start)} and "
                                           f"{iso(f)}: the historian could not be judged"))
        return
    bid = ctx.start_backfill(f, f + HOUR, [loop])
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, "DONE", TOO_OLD, name=name, min_published=1))
    res.checks.append(ctx.hour_check(loop, f, f + HOUR, f"{loop} historian filled {iso(f)}"))
    subs = ctx.analysis_runs(bid)
    res.checks.append(ck.Check("no recalculation for a too-old range", not subs, f"{len(subs)} submission(s)"))


def deployment_case(ctx, res, loops):
    """A configuration deployed inside the range gives two segments (BackfillRecalcSql.Deployments: applied states,
    SITE / PROFILE / LOOP bundles of the loops' sites; queue markers - segment -1 - are not segments)."""
    name = "a deployment inside the range gives two segments"
    dep = ctx.lab.sql("traverse_cplm", f"""
        SELECT floor(extract(epoch from COALESCE(d.scheduled_for, d.created_at)) * 1000)::bigint
        FROM cpm.config_deployment d JOIN cpm.gate_config_bundle b ON b.bundle_id = d.bundle_id
        WHERE d.state IN ('PROBING', 'ACTIVE_VERIFIED', 'ROLLED_BACK') AND b.scope_kind IN ('SITE', 'PROFILE', 'LOOP')
          AND (b.scope_kind <> 'LOOP' OR b.scope_ref IN ({sql_list(loops)}))
          AND b.site IN (SELECT DISTINCT COALESCE(site, '') FROM cpm.loop_registry WHERE loop_id IN ({sql_list(loops)}))
          AND COALESCE(d.scheduled_for, d.created_at) BETWEEN now() - interval '12 days' AND now() - interval '3 hours'
        ORDER BY 1 DESC LIMIT 1""")
    if not dep and not ctx.lab.dry:
        res.checks.append(ck.skipped(name, "no deployment governing the drill loops in the last 12 days"))
        return
    eff = int(dep[0][0]) if dep else ctx.lab.now_ms() - 6 * HOUR
    bid = ctx.start_backfill(eff - HOUR, eff + HOUR, loops)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    subs = ctx.analysis_runs(bid)                         # queue markers excluded
    segments = {int(s[2].get("segment", -1)) for s in subs} - {-1}
    res.checks.append(ck.Check(name, (run or {}).get("state") == "DONE" and len(segments) >= 2,
                               f"deployment at {iso(eff)}: segments {sorted(segments)} in {len(subs)} submissions, run {bid}"))


def limits(ctx, res):
    loops = ctx.twin_loops()
    ctx.ot_source()
    now = ctx.lab.now_ms()
    one = loops[:1]

    # over 7 days: the manual API refuses it (the split into queued runs is the AUTOMATIC backfill's rule only)
    st, body = preview(ctx, now - 9 * DAY, now - DAY, one)
    res.checks.append(refused("range over 7 days refused", st, body, "toUtc", " (queued split = automatic gaps only)"))
    st, body = preview(ctx, now - 91 * DAY, now - 91 * DAY + HOUR, one)
    res.checks.append(refused("older than 90 days refused", st, body, "fromUtc"))

    # overlap with data we hold: the OT side has the hours (positive control) and nothing is to load
    overlap_case(ctx, res, loops, now)

    too_old_case(ctx, res, one[0] if one else "", now)

    if ctx.cfg.ns_source:
        st, body = preview(ctx, now - 3 * HOUR, now - HOUR, one, ctx.cfg.ns_source)
        on = [h for lp in (body or {}).get("loops") or [] for h in lp.get("hours") or [] if h.get("onOt")]
        res.checks.append(ck.Check("nanosecond OT timestamps land in the right hours", st == 200 and len(on) >= 2,
                                   f"{len(on)} hours with OT data ({st})"))
    else:
        res.checks.append(ck.info("nanosecond OT timestamps land in the right hours", NS_INFO))
    deployment_case(ctx, res, loops)
