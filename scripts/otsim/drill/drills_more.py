"""CHG-237 (task 6.1c) - drills D6, D7, D8 (LAB ONLY, never shipped)."""
from __future__ import annotations

import json

import checks as ck
from ctx import END_STATES, GATE_TOPIC, iso, sql_list
from ctx_data import EPOCH
from drills import HOUR, MIN, backfill_or_auto, cut_and_restore, hour_ceil, hour_floor, hours_filled


def d6(ctx, res):
    """Restarts: ingestion-service during the load, the Flink TaskManager during the recalculation."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    if ctx.cfg.d6_range:                                     # a longer load (more loop-hours) is easier to catch mid-way
        t0, t1 = ctx.cfg.d6_range
        bid = ctx.start_backfill(t0, t1, loops)
    else:
        t0, t1 = cut_and_restore(ctx, "all", ctx.cfg.cut_min)
        bid = backfill_or_auto(ctx, res, t1 - MIN, t0, t1, loops, bool(ctx.auto_enabled()))
    for stage, container, label in (("LOADING", ctx.cfg.ingestion_container, "ingestion-service"),
                                    ("RECALCULATING", ctx.cfg.taskmanager_container, "Flink TaskManager")):
        r = ctx.wait_run(bid, ctx.cfg.run_timeout_min, until=(stage,) + END_STATES, poll_s=1)
        hit = (r or {}).get("state") == stage
        if hit or ctx.lab.dry:
            ctx.lab.restart(container)
            ctx.log(f"restarted {label} while the run was {stage}")
            if stage == "LOADING":                           # the joiner restarts empty: send it every current value
                ctx.ingestion_subscribed()
                ctx.republish()
        res.checks.append(ck.Check(f"{label} restarted while {stage}", hit, f"run was {(r or {}).get('state')}",
                                   "" if hit else "the run left that state before the restart (use --d6-range)"))
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, min_published=1))
    hours_filled(ctx, res, loops, t0, t1)
    total = ctx.lab.sql("traverse_ingestion", f"SELECT coalesce(sum(published), 0), count(*) FROM ingestion.backfill_run_hour "
                                              f"WHERE backfill_id = {sql_list([bid])}")
    hours, n = (int(total[0][0]), int(total[0][1])) if total else (0, 0)
    res.checks.append(ck.Check("resumed after its cursor, no duplicates", n > 0 and hours == ((run or {}).get("publishedCount") or 0),
                               f"run published {(run or {}).get('publishedCount')}, {n} loop-hours summing {hours}"))
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    counts = [(r[0], r[1], r[2], int(r[3])) for r in ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, window_end, count(*) FROM analytics.cplm_gate_result_revision
        WHERE analysis_run_id IN ({sql_list(ids)}) GROUP BY 1, 2, 3""")]
    res.checks.append(ck.at_most_one_revision(counts))


def d7(ctx, res):
    """Link still down: a backfill of an older range runs while the cut is active."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    t0 = ctx.lab.now_ms()
    ctx.cut("all")
    ctx.wait_until(t0 + (ctx.cfg.cut_min - 10) * MIN, "the link stays down")
    b0 = ctx.lab.now_ms()
    bid = ctx.start_backfill(t0, t0 + 60 * MIN, loops)
    while ctx.lab.now_ms() < t0 + ctx.cfg.cut_min * MIN and not ctx.lab.dry:
        if (ctx.run(bid) or {}).get("state") in END_STATES:
            break
        ctx.lab.sleep(30)
    ctx.wait_until(t0 + ctx.cfg.cut_min * MIN, "the end of the cut")
    t1 = ctx.lab.now_ms()
    ctx.restore()
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, min_published=1))
    res.checks += [ctx.hour_check(loop, t0, t0 + 60 * MIN) for loop in loops]
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops, "historian and recalculation fill")
    res.checks.append(chk)
    in_cut = [k for k in stamped if t0 < k[2] <= t1 + 86_400_000]
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, diagnosis FROM analytics.cplm_gate_results
        WHERE purpose = 'LIVE' AND source = 'flink' AND analysis_run_id IS NULL AND loop_id IN ({sql_list(loops)})
          AND window_end > to_timestamp({t0 + 15 * MIN} / 1000.0) AND window_end < to_timestamp({t1} / 1000.0)
          AND created_at >= to_timestamp({b0} / 1000.0) AND created_at < to_timestamp({t1} / 1000.0)""")
    res.checks.append(ck.no_live_marks([(r[0], r[1], int(r[2]), r[3]) for r in rows], len(in_cut)))


def d8(ctx, res):
    """Equality: RECALCULATE_ALL over a period live processed completely; every recalculated window equals the live
    one (read from the gate-results topic); a second run changes nothing."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    now, clean = ctx.lab.now_ms(), ctx.cfg.clean_since
    if ctx.cfg.d8_range:
        f, t = ctx.cfg.d8_range
    elif clean:
        f, t = hour_ceil(clean + 24 * HOUR), hour_floor(now - HOUR)   # a 24 h window needs 24 h of clean data first
    else:
        res.checks.append(ck.skipped("recalculated windows equal the live ones",
                                     "give --clean-since (the twin ran with no cut since then) or --d8-range"))
        return
    if t - f < HOUR:
        res.checks.append(ck.skipped("recalculated windows equal the live ones",
                                     f"not enough clean live time yet (needs 25 h after {iso(clean or f)})"))
        return
    b0 = ctx.lab.now_ms()
    bid = ctx.start_backfill(f, t, loops)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run))
    res.checks.append(ck.Check("the run recalculates everything (RECALCULATE_ALL)", (run or {}).get("mode") == "RECALCULATE_ALL",
                               f"mode {(run or {}).get('mode')} (Backfill:RecalcMode)"))
    subs = ctx.analysis_runs(bid)
    ids = {s[0] for s in subs}
    first = min([int(s[2].get("first_mark_ms") or 0) for s in subs] or [0])
    last = ctx.last_mark(subs)
    probe = ctx.lab.kafka_read(GATE_TOPIC, b0, ctx.lab.now_ms(), ctx.cfg.gate_probe_records)
    bad = ck.probe_ok(probe, "gate-results probe")
    if bad:
        res.checks.append(bad)
        return
    clean_from = clean or 0
    recs = [r for r in (_json(v) for _, v in probe["records"]) if r and str(r.get("purpose", "")).upper() == "BACKFILL"
            and r.get("analysis_run_id") in ids]
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT DISTINCT ON (loop_id, window_kind, window_end) loop_id, window_kind, {EPOCH.format(c='window_end')},
               diagnosis, (payload->'gates')::text
        FROM analytics.cplm_gate_results WHERE purpose = 'LIVE' AND source = 'flink' AND loop_id IN ({sql_list(loops)})
          AND window_kind IN ('12h', '24h')
          AND window_end BETWEEN to_timestamp({first} / 1000.0) AND to_timestamp({last} / 1000.0)
        ORDER BY loop_id, window_kind, window_end, created_at DESC""")
    live = {(r[0], r[1], int(r[2])): (r[3], r[4]) for r in rows if int(r[2]) - ck.window_ms(r[1]) >= clean_from}
    revised = {(r[0], r[1], int(r[2])): (r[3], r[4]) for r in ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, old_diagnosis, (old_payload->'gates')::text
        FROM analytics.cplm_gate_result_revision WHERE analysis_run_id IN ({sql_list(ids)})""")}
    res.checks.append(ck.gate_equality(recs, live, revised, set(live)))
    bid2 = ctx.start_backfill(f, t, loops)
    run2 = ctx.wait_run(bid2, ctx.cfg.run_timeout_min)
    subs2 = ctx.analysis_runs(bid2)
    n2 = len(ctx.revisions([s[0] for s in subs2]))
    ok2 = ((run2 or {}).get("state") == "DONE" and any(s[1] == "FINISHED" for s in subs2) and n2 == 0
           and not (run2 or {}).get("resultsUpdated"))
    res.checks.append(ck.Check("a second run changes nothing", ok2,
                               f"second run {bid2}: {(run2 or {}).get('state')}, {len(subs2)} submissions, results "
                               f"{(run2 or {}).get('resultsUpdated')}, revisions {n2}"))
    res.evidence.append(f"range {iso(f)} .. {iso(t)}; clean since {iso(clean) if clean else 'not given'}")


def _json(v):
    try:
        return json.loads(v)
    except ValueError:
        return None
