"""CHG-237 (task 6.1c) - drills D6, D7, D8 (LAB ONLY, never shipped)."""
from __future__ import annotations

import json

import checks as ck
import checks_session as cs
from ctx import END_STATES, GATE_TOPIC, iso, sql_list
from ctx_data import EPOCH
from drills import HOUR, MIN, backfill_or_auto, cut_and_restore, hours_filled
from drill_profile import D8_CLEAN_HOURS, d8_earliest


def restart_during(ctx, res, bid):
    """D6: restart ingestion-service while the run is LOADING (then wait for its subscriber and republish), and the
    Flink TaskManager while it is RECALCULATING. Each restart is a check: it must hit that state."""
    for stage, container, label in (("LOADING", ctx.cfg.ingestion_container, "ingestion-service"),
                                    ("RECALCULATING", ctx.cfg.taskmanager_container, "Flink TaskManager")):
        r = ctx.wait_run(bid, ctx.cfg.run_timeout_min, until=(stage,) + END_STATES, poll_s=1)
        hit = (r or {}).get("state") == stage
        if stage == "RECALCULATING":
            pre, pre_at = ctx.lab.flink_job_states(ck.WATCHED_JOBS), ctx.lab.now_ms()
        if hit or ctx.lab.dry:
            ctx.lab.restart(container)
            ctx.log(f"restarted {label} while the run was {stage}")
            if stage == "LOADING":                           # the joiner restarts empty: send it every current value
                ctx.ingestion_subscribed()
                ctx.republish()
            else:                                            # task 6.3 fix 5: the planned restart's window
                ctx.flink_window = dict(settle_flink(ctx, pre, pre_at), pre=pre, pre_at=pre_at)
        res.checks.append(ck.Check(f"{label} restarted while {stage}", hit, f"run was {(r or {}).get('state')}",
                                   "" if hit else "the run left that state before the restart (use --d6-range)"))


def settle_flink(ctx, pre: dict, pre_at: int, timeout_min: float = 10, seen_min: float = 5) -> dict:
    """Task 6.3 fix 5: the planned TaskManager restart's window runs from the command (pre_at) until the watched jobs
    are RUNNING again, plus 2 min. First wait (up to seen_min) until every watched job shows the restart: the JobManager
    notices a lost TaskManager only after its heartbeat, and a baseline read before that (6.1o: RESTARTING 15 s after
    the command) counted D6's own restarts against D2 and D7. Then wait until every job is RUNNING, then 2 min. The job
    states then are the new baseline {post, post_at, running_at}; a fallback is said in the evidence (ctx.notes)."""
    if ctx.lab.dry:
        return {"post": {}, "post_at": ctx.lab.now_ms(), "running_at": ctx.lab.now_ms()}
    deadline, seen = pre_at + timeout_min * MIN, False
    while True:
        states, now = ctx.lab.flink_job_states(ck.WATCHED_JOBS), ctx.lab.now_ms()
        if not seen and (cs.restart_seen(pre, states, pre_at) or now - pre_at >= seen_min * MIN):
            seen = True
            if not cs.restart_seen(pre, states, pre_at):
                ctx.notes.append(f"the planned TaskManager restart did not show on every watched job within {seen_min:g} "
                                 "min; the window ends 2 min after that")
        if seen and cs.all_running(states):
            break
        if now > deadline:
            ctx.notes.append(f"the watched jobs were not RUNNING again {timeout_min:g} min after the planned restart")
            break
        ctx.lab.sleep(5)
    running_at = now
    ctx.wait_until(running_at + cs.PLANNED_GRACE_MS, "2 min after the planned restart, before the new Flink baseline")
    return {"post": ctx.lab.flink_job_states(ck.WATCHED_JOBS), "post_at": ctx.lab.now_ms(), "running_at": running_at}


def clean_problems(ctx, loops, clean: int) -> list:
    """Fast fix F2: what makes --clean-since untrue: a backfill run created since then (run store), a gap of the drill
    loops since then (any state, DISMISSED too), a cut / restore / OT hole / twin start in the twin's control history
    since then, or no history to check."""
    if ctx.lab.dry:
        return []
    out = [f"backfill run {r.get('backfillId')} ({r.get('trigger')}) at {r.get('createdAt')}"
           for r in ctx.runs_since(clean)]
    _, gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?from={iso(clean)}", dry_value=[])
    out += [f"gap {g.get('gapId')} ({g.get('loopId') or 'whole source'}, {g.get('state')}) from {g.get('startUtc')}"
            for g in gaps or [] if g.get("loopId") in loops or g.get("loopId") is None]
    history = ctx.twin_history()
    if history is None:
        out.append("the twin's control history cannot be read")
    else:
        out += [f"twin {h.get('event')} at {iso(h.get('at_ms', 0))}" for h in history if h.get("at_ms", 0) >= clean
                and (h.get("event") in ("cut", "restore", "start") or (h.get("event") == "ot-hole" and h.get("hole")))]
    st = ctx.twin_status()
    if st.get("cut") or st.get("ot_hole"):
        out.append(f"the twin is cut or holed now (cut {st.get('cut')}, ot-hole {st.get('ot_hole')})")
    return out


def resumed_without_duplicates(ctx, res, bid, run, loops):
    """D6: the loop-hours the run saved sum to what it published; no window revised twice by its recalculation."""
    total = ctx.lab.sql("traverse_ingestion", f"SELECT coalesce(sum(published), 0), count(*) FROM ingestion.backfill_run_hour "
                                              f"WHERE backfill_id = {sql_list([bid])}")
    hours, n = (int(total[0][0]), int(total[0][1])) if total else (0, 0)
    res.checks.append(ck.Check("resumed after its cursor, no duplicates", n > 0 and hours == ((run or {}).get("publishedCount") or 0),
                               f"run published {(run or {}).get('publishedCount')}, {n} loop-hours summing {hours}"))
    ids = [a[0] for a in ctx.analysis_runs(bid)]
    counts = [(r[0], r[1], r[2], int(r[3])) for r in ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, window_end, count(*) FROM analytics.cplm_gate_result_revision
        WHERE analysis_run_id IN ({sql_list(ids)}) GROUP BY 1, 2, 3""")]
    res.checks.append(ck.at_most_one_revision(counts))


def live_rows_written(ctx, loops, created_from, created_to, end_from=0, end_to=None):
    """LIVE rows without a run id written in [created_from, created_to): (loop, kind, end_ms, diagnosis)."""
    end_to = end_to or created_to + 86_400_000
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, diagnosis FROM analytics.cplm_gate_results
        WHERE purpose = 'LIVE' AND source = 'flink' AND analysis_run_id IS NULL AND loop_id IN ({sql_list(loops)})
          AND window_end > to_timestamp({end_from} / 1000.0) AND window_end < to_timestamp({end_to} / 1000.0)
          AND created_at >= to_timestamp({created_from} / 1000.0) AND created_at < to_timestamp({created_to} / 1000.0)""")
    return [(r[0], r[1], int(r[2]), r[3]) for r in rows]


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
    restart_during(ctx, res, bid)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, min_published=1))
    hours_filled(ctx, res, loops, t0, t1)
    chk, *_ = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    resumed_without_duplicates(ctx, res, bid, run, loops)


def d7(ctx, res):
    """Link still down: a backfill of an older range runs while the cut is active."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    t0 = ctx.cut("all")
    ctx.wait_until(t0 + (ctx.cfg.cut_min - 10) * MIN, "the link stays down")
    b0 = ctx.lab.now_ms()
    bid = ctx.start_backfill(t0, t0 + 60 * MIN, loops)
    while ctx.lab.now_ms() < t0 + ctx.cfg.cut_min * MIN and not ctx.lab.dry:
        if (ctx.run(bid) or {}).get("state") in END_STATES:
            break
        ctx.lab.sleep(30)
    ctx.wait_until(t0 + ctx.cfg.cut_min * MIN, "the end of the cut")
    t1 = ctx.restore()
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, min_published=1))
    res.checks += [ctx.hour_check(loop, t0, t0 + 60 * MIN) for loop in loops]
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops, "historian and recalculation fill")
    res.checks.append(chk)
    in_cut = [k for k in stamped if t0 < k[2] <= t1 + 86_400_000]
    # task 6.3 fix 3: every row written in the cut is read; judged when its window ends at or after the cut start t0,
    # an older one is INFO (a refinement of an older mark: created_at is bumped by the upsert)
    rows = live_rows_written(ctx, loops, b0, t1, end_to=t1)
    res.checks += cs.live_marks(rows, len(in_cut), t0)


def d8(ctx, res):
    """Equality: RECALCULATE_ALL over a period live processed completely; every recalculated window equals the live
    one (read from the gate-results topic); a second run changes nothing."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    now, clean = ctx.lab.now_ms(), ctx.cfg.clean_since
    q = 15 * MIN
    if ctx.cfg.d8_range:
        f, t = ctx.cfg.d8_range
    elif clean:
        # 12 h of clean live first (the drill doc); only windows that lie wholly inside the clean period are compared
        f, t = -(-(clean + D8_CLEAN_HOURS * HOUR) // q) * q, (now - q) // q * q
    else:
        res.checks.append(ck.skipped("recalculated windows equal the live ones",
                                     "give --clean-since (the twin ran with no cut since then) or --d8-range"))
        return
    if t - f < HOUR:
        res.checks.append(ck.skipped("recalculated windows equal the live ones",
                                     f"not enough clean live time yet: earliest start {iso(d8_earliest(clean or f))}"))
        return
    if clean and not ctx.cfg.d8_range:
        problems = clean_problems(ctx, loops, clean)
        if problems:
            res.checks.append(ck.skipped("recalculated windows equal the live ones",
                                         f"--clean-since {iso(clean)} is not clean: {'; '.join(problems[:5])}"))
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
          AND window_kind IN ('12h', '24h') AND analysis_run_id IS NULL
          AND window_end BETWEEN to_timestamp({first} / 1000.0) AND to_timestamp({last} / 1000.0)
        ORDER BY loop_id, window_kind, window_end, created_at DESC""")
    live = {(r[0], r[1], int(r[2])): (r[3], r[4]) for r in rows if int(r[2]) - ck.window_ms(r[1]) >= clean_from}
    # fast fix F2: only windows live wrote and no earlier backfill replaced (a revision whose old row had no run id)
    revised = {(r[0], r[1], int(r[2])): (r[3], r[4]) for r in ctx.lab.sql("traverse_cplm", f"""
        SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, old_diagnosis, (old_payload->'gates')::text,
               COALESCE(old_payload->>'analysis_run_id', '')
        FROM analytics.cplm_gate_result_revision WHERE analysis_run_id IN ({sql_list(ids)})""")
               if not r[5] and first <= int(r[2]) <= last and int(r[2]) - ck.window_ms(r[1]) >= clean_from}
    res.checks.append(ck.gate_equality(recs, live, revised, set(live) | set(revised)))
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
