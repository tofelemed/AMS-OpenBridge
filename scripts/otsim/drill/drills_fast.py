"""CHG-237 (task 6.1c) - the fast profile's drills (LAB ONLY, never shipped): D2+ and the per-minute D4, plus the gap
dismissal the short drills need.

D2+ = D2, D7 and D6 in one 75-min cut (three result rows):
  1. a 10-min pre-cut makes D7's older range; its gaps are DISMISSED at once (POST /gaps/{id}/dismiss), so no AUTO run
     can ever take that range: the scheduler groups only READY gaps (CLOSED / WAITING) of one source that overlap or lie
     at most 1 h apart (AutoBackfillRules.Group, JoinWithinMs) - a dismissed gap is never ready, whatever its distance;
  2. the D2 cut (80 min: 12 h and 24 h windows both fall below 95 % from 72 min, 8 min of margin) opens a new gap;
  3. 40 min into it (every 12 h window over the cut is below 95 % by then), D7 backfills the pre-cut range by hand while the link is still down, and D6 restarts
     ingestion-service while that run is LOADING and the TaskManager while it is RECALCULATING;
  4. D7 and D6 are checked before the restore; then D2's AUTO run must start at or after D7's range end.
"""
from __future__ import annotations

import checks as ck
from ctx import END_STATES, iso, parse_iso
from drills import AUTO_HINT, MIN, backfill_or_auto, every_window, hours_filled
from drills_more import live_rows_written, restart_during, resumed_without_duplicates

TAKEN = ("DISMISSED", "RECALCULATED")


def gaps_since(ctx, since_ms, states=None) -> list:
    q = f"/api/ingestion/gaps?from={iso(since_ms)}" + (f"&state={states}" if states else "")
    return ctx.lab.api("GET", q, dry_value=[])[1] or []


def of_drill(g, loops, since_ms) -> bool:
    return (g.get("loopId") in loops or g.get("loopId") is None) and parse_iso(g["startUtc"]) >= since_ms


def dismiss_new_gaps(ctx, loops, since_ms) -> list:
    """Dismisses every not-yet-dismissed gap of the drill loops (or the whole source) that started at or after since_ms:
    that range must be loaded by another path (D3: the late path; D7: its own manual run), never by an AUTO run."""
    done = []
    for g in gaps_since(ctx, since_ms - MIN):
        if of_drill(g, loops, since_ms - MIN) and g.get("state") not in TAKEN:
            st, body = ctx.lab.api("POST", f"/api/ingestion/gaps/{g['gapId']}/dismiss", dry_value=None)
            if st not in (200, 204) and not ctx.lab.dry:
                raise RuntimeError(f"could not dismiss gap {g['gapId']} ({st}): {body}")
            done.append(g["gapId"])
    return done


def cut_wait(ctx, loops, minutes, buffer=False, replay="first", dismiss=False):
    """Cut for `minutes`; with dismiss, every gap the cut opens is dismissed as it appears (and once after the
    restore). Returns (t0, t1, dismissed gap ids)."""
    t0, dismissed = ctx.lab.now_ms(), []
    ctx.cut(loops, buffer)
    ctx.log(f"cut for {minutes:g} min{' (gaps dismissed as they open)' if dismiss else ''}")
    while ctx.lab.now_ms() < t0 + minutes * MIN:
        ctx.lab.sleep(min(30.0, (t0 + minutes * MIN - ctx.lab.now_ms()) / 1000))
        if dismiss:
            dismissed += dismiss_new_gaps(ctx, loops if loops != "all" else ctx.loops, t0)
        if ctx.lab.dry:
            break
    t1 = ctx.lab.now_ms()
    ctx.restore(replay, ctx.cfg.flush_rate)
    if dismiss:
        dismissed += dismiss_new_gaps(ctx, loops if loops != "all" else ctx.loops, t0)
    return t0, t1, sorted(set(dismissed))


def d2plus(ctx, rows):
    r2, r7, r6 = rows
    loops = ctx.twin_loops()
    ctx.ot_source()
    if not ctx.auto_enabled() and not ctx.lab.dry:
        raise RuntimeError(AUTO_HINT)
    now = ctx.lab.now_ms()
    pending = [g for g in gaps_since(ctx, now - 3 * 3_600_000, "CLOSED,WAITING,LOADING")
               if g.get("loopId") in loops or g.get("loopId") is None]
    r2.checks.append(ck.Check("no pending gap the merge rule could join to D2's run", not pending,
                              f"{len(pending)} pending gap(s) of the drill loops: {[g.get('gapId') for g in pending][:3]}"))
    precut = max(ctx.cfg.d7_precut_min, ctx.cfg.gap_open_min + 3)      # long enough to open a gap to dismiss
    ta, tb, dismissed = cut_wait(ctx, "all", precut, dismiss=True)
    left = [g for g in gaps_since(ctx, ta - MIN) if of_drill(g, loops, ta - MIN) and parse_iso(g["startUtc"]) < tb
            and g.get("state") != "DISMISSED"]
    r7.checks.append(ck.Check("D7's range is no live gap (dismissed: no automatic run can take it)",
                              bool(dismissed) and not left, f"dismissed {dismissed}, other gaps {[g.get('gapId') for g in left]}"))
    ctx.wait_until(ctx.lab.now_ms() + MIN, "the loops send again, so the next cut opens a new gap")
    t0 = ctx.lab.now_ms()
    ctx.cut("all")
    ctx.wait_until(t0 + (ctx.cfg.gap_open_min + 3) * MIN, "the gap opens")
    seen = [g for g in gaps_since(ctx, t0 - MIN) if of_drill(g, loops, t0 - MIN) and g.get("state") != "DISMISSED"]
    r2.checks.append(ck.Check("the gap appears on Pipeline Health", bool(seen),
                              f"{len(seen)} gap(s): {[(g.get('loopId'), g.get('state')) for g in seen][:5]}"))
    ctx.wait_until(t0 + 40 * MIN, "the link stays down before D7 starts (12 h windows are below 95 % by now)")
    b0 = ctx.lab.now_ms()
    bid7 = ctx.start_backfill(ta, tb, loops)
    r7.evidence.append(f"D7 run {bid7} of {iso(ta)} .. {iso(tb)}, started while the link was down")
    restart_during(ctx, r6, bid7)
    run7 = ctx.wait_run(bid7, ctx.cfg.run_timeout_min)
    done_at = ctx.lab.now_ms()
    r7.checks.append(ck.run_state(run7, min_published=1))
    r7.checks += [ctx.minute_check(loop, ta, tb) for loop in loops]
    chk, subs, ids7, stamped, revs = ctx.recalc_check(bid7, loops, "historian and recalculation fill")
    r7.checks.append(chk)
    r7.checks.append(ck.no_live_marks(live_rows_written(ctx, loops, b0, done_at), len(stamped)))
    r6.checks.append(ck.run_state(run7, name="the run survived both restarts", min_published=1))
    resumed_without_duplicates(ctx, r6, bid7, run7, loops)
    ctx.wait_until(t0 + ctx.cfg.d2_cut_min * MIN, f"the {ctx.cfg.d2_cut_min:g}-min cut")
    t1 = ctx.lab.now_ms()
    ctx.restore()
    r7.checks.append(ck.Check("D7 finished while the link was still down", (run7 or {}).get("state") in END_STATES
                              and done_at <= t1, f"D7 done at {iso(done_at)}, restore at {iso(t1)}"))
    bid2 = backfill_or_auto(ctx, r2, t1 - MIN, t0, t1, loops, auto=True)
    run2 = ctx.wait_run(bid2, ctx.cfg.run_timeout_min)
    r2.checks.append(ck.run_state(run2, min_published=1))
    start2 = parse_iso((run2 or {}).get("fromUtc") or iso(0))
    r2.checks.append(ck.Check("D7's range not folded into D2's automatic run", start2 >= tb,
                              f"AUTO run from {iso(start2)}, D7 range ends {iso(tb)}"))
    hours_filled(ctx, r2, loops, t0, t1)
    mine = [g for g in gaps_since(ctx, t0 - 5 * MIN) if g.get("backfillId") == bid2]
    r2.checks.append(ck.Check("the gap is RECALCULATED by that run", bool(mine) and all(
        g.get("state") == "RECALCULATED" for g in mine), f"{[(g.get('gapId'), g.get('state')) for g in mine]}"))
    _, _, revs2 = every_window(ctx, r2, bid2, loops, [(t0, t1)], "every window over the gap: Not enough data -> result")
    kept = [r for r in revs2 if r[3] == ck.INCOMPLETE]
    r2.checks.append(ck.Check("a revision kept for the replaced windows", bool(kept), f"{len(kept)} revisions"))


def d4_fast(ctx, res):
    """OT side incomplete, short: 20-min cut with a 10-min OT hole in the middle. Proven from historian PER-MINUTE
    counts: after the first run the hole minutes hold nothing (and the OT side nothing there either: the hole is real),
    the rest is filled; after the OT fill and the second run every minute is complete."""
    loops = ctx.twin_loops()
    ctx.ot_source()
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
    hole = [(h0 + 5000, h1 - 5000)]                        # margins: the twin applies a switch at its next tick
    bid = backfill_or_auto(ctx, res, t1 - MIN, t0, t1, loops, bool(ctx.auto_enabled()))
    res.checks.append(ck.run_state(ctx.wait_run(bid, ctx.cfg.run_timeout_min), name="first run", min_published=1))
    res.checks += [ctx.minute_check(loop, t0, t1, f"{loop} first run per minute: nothing invented in the OT hole", hole,
                                    min_hole_buckets=max(1, int(hole_min) - 2)) for loop in loops]
    ctx.ot_history(h0, h1, loops)
    bid2 = ctx.start_backfill(t0, t1, loops)
    res.checks.append(ck.run_state(ctx.wait_run(bid2, ctx.cfg.run_timeout_min), name="second run", min_published=1))
    res.checks += [ctx.minute_check(loop, t0, t1, f"{loop} second run per minute: complete") for loop in loops]
    chk, *_ = ctx.recalc_check(bid2, loops, "the second run recalculated")
    res.checks.append(chk)
    res.evidence.append(f"hole {iso(h0)} .. {iso(h1)} inside the cut {iso(t0)} .. {iso(t1)}")
