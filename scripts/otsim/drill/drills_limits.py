"""CHG-237 (task 6.1c) - drill D9, the limits (LAB ONLY, never shipped). Mostly POST /backfills/preview, which reads and
stores nothing (ingestion-service BackfillApi.PreviewAsync); two cases start a real run.

Rules from BackfillRequest.cs (BackfillRules.Validate): at most Backfill:MaxSpanDays (7) per run -> 400 field toUtc;
From at most Backfill:MaxAgeDays (90) ago -> 400 field fromUtc. cplm-api BackfillRecalcPlanner.TooOld: a first mark
older than now - 13 days ends DONE with "results too old to recalculate" and no recalculation. A case that cannot run
is SKIPPED: the drill is then INCOMPLETE, never PASS.
"""
from __future__ import annotations

import checks as ck
from ctx import iso, sql_list

DAY, HOUR, MIN = 86_400_000, 3_600_000, 60_000
TOO_OLD = "results too old to recalculate"
OLD_CANDIDATE_DAYS = (14, 16, 18, 21, 25, 28)            # older than 13 days, inside the OT DB's 30-day TTL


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


def too_old_case(ctx, res, loop, now):
    name = "older than 13 days: historian only, too old to recalculate"
    f = empty_hour(ctx, loop, now) if not ctx.lab.dry else (now - 14 * DAY) // HOUR * HOUR
    if f is None:
        res.checks.append(ck.skipped(name, f"our historian holds every candidate hour {OLD_CANDIDATE_DAYS} days back"))
        return
    ctx.ot_history(f, f + HOUR, [loop])                  # the OT side must have the hour, or nothing would load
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
    st, body = preview(ctx, now - 3 * HOUR - HOUR // 4, now - HOUR // 4, loops)
    hours = [h for lp in (body or {}).get("loops") or [] for h in lp.get("hours") or []]
    to_load, on_ot = sum(h.get("toLoad", 0) for h in hours), sum(h.get("onOt", 0) for h in hours)
    expected = sum(h.get("expected", 0) for h in hours)
    res.checks.append(ck.Check("overlap with held data loads only missing points",
                               st == 200 and bool(hours) and on_ot > 0 and to_load <= 0.02 * expected,
                               f"{len(hours)} loop-hours, onOt {on_ot}, toLoad {to_load} of expected {expected}",
                               "" if on_ot else "the OT side has no data in the range: nothing proven"))

    too_old_case(ctx, res, one[0] if one else "", now)

    if ctx.cfg.ns_source:
        st, body = preview(ctx, now - 3 * HOUR, now - HOUR, one, ctx.cfg.ns_source)
        on = [h for lp in (body or {}).get("loops") or [] for h in lp.get("hours") or [] if h.get("onOt")]
        res.checks.append(ck.Check("nanosecond OT timestamps land in the right hours", st == 200 and len(on) >= 2,
                                   f"{len(on)} hours with OT data ({st})"))
    else:
        res.checks.append(ck.skipped("nanosecond OT timestamps land in the right hours",
                                     "no ns-precision OT source (pass --ns-source <id>)"))
    deployment_case(ctx, res, loops)
