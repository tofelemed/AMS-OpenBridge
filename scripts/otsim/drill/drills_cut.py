"""CHG-237 (task 6.1c) - drills D3, D3b, D4, D5 (LAB ONLY, never shipped).

D3 checks the gateway replay end to end: no flushed sample older than the live door's skew on the live topic
(ingestion LateSampleGuard: older than the signal's held value by more than past_skew_max_seconds -> backfill path),
the LATE_LIVE run loaded them, and it recalculated. D3b only observes an in-order flush (verdict INFO).
"""
from __future__ import annotations

import checks as ck
import checks_fast as cf
from ctx import iso
from drills import MIN, backfill_or_auto, cut_and_restore, every_window, filled, hour_ceil, hour_floor, hours_filled
from drills_fast import cut_wait, d4_fast


def _overlapping_auto(ctx, since, t0, t1) -> list:
    from ctx import parse_iso
    return [r.get("backfillId") for r in ctx.runs_since(since, "AUTO")
            if parse_iso(r["fromUtc"]) < t1 and parse_iso(r["toUtc"]) > t0]


def d3(ctx, res):
    """Gateway replay: cut 60 min buffered; restore with live resuming first and the old messages flushed behind it."""
    loops = ctx.twin_loops()
    skew = ctx.past_skew_ms()
    t0, t1, dismissed = cut_wait(ctx, "all", ctx.cfg.d3_cut_min, True, "concurrent", dismiss=bool(ctx.auto_enabled()))
    res.evidence.append(f"gaps of the cut dismissed (the late path alone loads it): {dismissed}")
    run = ctx.wait_new_run(t1 - MIN, "LATE_LIVE", 30, loops)
    if not run:
        raise RuntimeError("no LATE_LIVE run after the replay: the old messages did not take the late path")
    run = ctx.wait_run(run["backfillId"], ctx.cfg.run_timeout_min)
    probe = ctx.lab.kafka_read(getattr(ctx.cfg, "live_topic", None) or "traverse.cpa.loop.samples.v1", t1,
                               ctx.lab.now_ms(), ctx.cfg.probe_records)
    check, observed = ck.no_flushed_live(probe, set(loops), t0, t1, skew)
    res.checks.append(check)
    res.evidence.append(observed)
    res.checks.append(ck.run_state(run, name="the late run (LATE_LIVE) loaded them", min_published=1))
    res.checks.append(ck.Check("late run covers only drill loops", bool((run or {}).get("loopIds"))
                               and set((run or {}).get("loopIds")) <= set(loops), f"{(run or {}).get('loopIds')}"))
    autos = _overlapping_auto(ctx, t0, t0, t1)
    res.checks.append(ck.Check("no automatic backfill covered the cut (the load came from the late path)", not autos,
                               f"AUTO runs over the cut: {autos}", "switch Gaps:AutoEnabled off for D3" if autos else ""))
    # the part older than the skew must come back through the late path; inside the skew the samples went live by
    # design and the live joiner may stamp a burst once (observed, not judged)
    filled(ctx, res, loops, t0, t1 - skew, end_info=True)      # N1: the minute holding restore - skew is INFO
    if t1 - skew > t0:
        res.evidence.append("inside the skew: " + "; ".join(
            f"{loop} {ctx.minute_check(loop, t1 - skew, t1).evidence}" for loop in loops[:3]))
    chk, *_ = ctx.recalc_check((run or {}).get("backfillId"), loops, "it recalculated")
    res.checks.append(chk)


def d3b(ctx, res):
    """In-order replay, observation only (INFO): restore flushes the old messages first, in time order."""
    loops = ctx.twin_loops()
    before = ctx.lab.health("ingestion-service") or {}
    t0, t1, dismissed = cut_wait(ctx, "all", ctx.cfg.d3_cut_min, True, "first", dismiss=bool(ctx.auto_enabled()))
    deadline = ctx.lab.now_ms() + 30 * MIN
    while ctx.twin_status().get("flushing") and ctx.lab.now_ms() < deadline and not ctx.lab.dry:
        ctx.lab.sleep(10)
    ctx.wait_until(ctx.lab.now_ms() + (ctx.cfg.late_quiet_min + 2) * MIN, "a late run would close after its quiet time")
    after = ctx.lab.health("ingestion-service") or {}
    out_b = ((before.get("lateRouting") or {}).get("outcomes") or {})
    out_a = ((after.get("lateRouting") or {}).get("outcomes") or {})
    res.evidence.append("late-routing outcomes during the replay: " + ", ".join(
        f"{k} +{(out_a.get(k) or 0) - (out_b.get(k) or 0):g}" for k in sorted(set(out_a) | set(out_b))))
    late = ctx.runs_since(t1 - MIN, "LATE_LIVE")
    res.evidence.append(f"LATE_LIVE runs: {[(r.get('backfillId'), r.get('state'), r.get('publishedCount')) for r in late]}")
    probe = ctx.lab.kafka_read(getattr(ctx.cfg, "live_topic", None) or "traverse.cpa.loop.samples.v1", t1,
                               ctx.lab.now_ms(), ctx.cfg.probe_records)
    old = sum(1 for _, v in probe.get("records") or [] if _in_cut(v, loops, t0, t1))
    res.evidence.append(f"live tuples with an event time inside the cut: {old} (probe covered {probe.get('covered')},"
                        f" error {probe.get('error')})")
    for loop in loops[:3]:
        c = ctx.hour_check(loop, hour_floor(t0), hour_ceil(t1))
        res.evidence.append(f"{loop} historian over the cut: {c.evidence} ({'filled' if c.ok else c.detail})")
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT count(*) FILTER (WHERE diagnosis = '{ck.INCOMPLETE}'), count(*) FILTER (WHERE diagnosis <> '{ck.INCOMPLETE}')
        FROM analytics.cplm_gate_results WHERE purpose = 'LIVE' AND source = 'flink' AND analysis_run_id IS NULL
          AND loop_id IN ({",".join("'" + lp + "'" for lp in loops)}) AND created_at >= to_timestamp({t1} / 1000.0)
          AND window_end > to_timestamp({t0} / 1000.0) AND window_end < to_timestamp({t1 + 86_400_000} / 1000.0)""")
    inc, full = (rows[0] if rows else ["?", "?"])
    res.evidence.append(f"Flink live windows over the cut written after the restore: {full} with a result, {inc} Not enough data")


def _in_cut(value, loops, t0, t1) -> bool:
    import json
    try:
        r = json.loads(value)
    except ValueError:
        return False
    return r.get("loop_id") in loops and t0 + 10_000 <= int(r.get("event_ts_ms") or 0) < t1


def d4(ctx, res):
    """OT side incomplete: cut 150 min with a 90-min ot-hole in the middle; backfill; write the missing part; again."""
    if ctx.cfg.profile == "fast":
        return d4_fast(ctx, res)
    loops = ctx.twin_loops()
    ctx.ot_source()
    auto = bool(ctx.auto_enabled())
    cut_min, hole_min = ctx.cfg.d4_cut_min, ctx.cfg.d4_hole_min
    t0 = ctx.lab.now_ms()
    ctx.cut("all")
    ctx.wait_until(t0 + (cut_min - hole_min) / 2 * MIN, "the OT side starts missing data")
    h0 = ctx.lab.now_ms()
    ctx.ot_hole(loops, True)
    ctx.wait_until(h0 + hole_min * MIN, "the OT hole")
    ctx.ot_hole(loops, False)
    h1 = ctx.lab.now_ms()
    ctx.wait_until(t0 + cut_min * MIN, "the live cut")
    t1 = ctx.lab.now_ms()
    ctx.restore()
    holes = [(h0, h1)]
    bid = backfill_or_auto(ctx, res, t1 - MIN, t0, t1, loops, auto)
    res.checks.append(ck.run_state(ctx.wait_run(bid, ctx.cfg.run_timeout_min), name="first run", min_published=1))
    inside = {loop: ctx.ours_between(loop, h0 + 5000, h1 - 5000) for loop in loops}
    res.checks.append(ck.Check("nothing invented inside the OT hole", bool(inside) and not any(inside.values()),
                               f"historian points inside the hole: {inside}"))
    hours_filled(ctx, res, loops, t0, t1, ot_holes=holes)          # the rest of the cut was loaded
    rows = ctx.windows_over(loops, h0, h1, ctx.last_mark(ctx.analysis_runs(bid)) + 1)   # what the first run decided
    res.checks.append(ck.stays_incomplete([r[:4] for r in rows], holes, loops))
    ctx.ot_history(h0, h1, loops)
    bid2 = ctx.start_backfill(t0, t1, loops)
    res.checks.append(ck.run_state(ctx.wait_run(bid2, ctx.cfg.run_timeout_min), name="second run", min_published=1))
    hours_filled(ctx, res, loops, t0, t1)
    every_window(ctx, res, bid2, loops, holes, "second run: every window over the hole complete")
    res.evidence.append(f"hole {iso(h0)} .. {iso(h1)} inside the cut {iso(t0)} .. {iso(t1)}")


def d5(ctx, res):
    """One loop cut 90 min while the others run: only that loop is loaded and recalculated."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    loop = ctx.cfg.d5_loop or loops[0]
    auto = bool(ctx.auto_enabled())
    t0, t1 = cut_and_restore(ctx, [loop], ctx.cfg.d5_cut_min)
    others = [o for o in loops if o != loop][:2]
    lo, hi = t0 - t0 % MIN, t1 - t1 % MIN                          # whole minutes of the cut window, all already past
    ctx.wait_until(t1 + 30_000, "the live minutes of the other loops reach the historian")
    before = {o: ctx.minute_counts_of(o, lo, hi) for o in others}
    bid = backfill_or_auto(ctx, res, t1 - MIN, t0, t1, [loop], auto)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    res.checks.append(ck.run_state(run, min_published=1))
    filled(ctx, res, [loop], t0, t1)
    # N2: the other loops' minutes are LIVE only: judged by staying unchanged through the backfill (no live-joiner model)
    for o in others:
        after, _ = ctx.minute_counts_of(o, lo, hi)
        res.checks.append(cf.live_unchanged(before[o][0], after, before[o][1], list(range(lo, hi, MIN)),
                                            f"{o} (not cut) unaffected"))
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    res.checks.append(ck.only_loop(subs, {k[0] for k in stamped}, {r[0] for r in revs}, loop, loops))
    if not auto:
        res.evidence.append("manual run: 'only that loop loaded' is the request itself; the AUTO path proves it")
