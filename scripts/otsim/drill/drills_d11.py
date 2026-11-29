"""CHG-237 (task 6.1i) - drill D11, the whole live source goes down (LAB ONLY, never shipped). Fast profile, after D5.

The plant's commonest outage: every loop of the source stops, one source-wide gap. The twin cuts ALL its loops (the drill loops and
the live extras) for 20 min; the one other flowing loop keeps going, and 50 of 51 is above Gaps:SourceWideShare (0.9). Expected:
  - one source-wide register row (loop_id NULL) opens about Gaps:OpenAfterMinutes after the cut, in place of per-loop rows;
  - it closes on the restore (the threshold end);
  - after the 10-min end age and the readiness check ONE automatic run covers every member, drill loops and extras;
  - it loads and recalculates: the historian is complete per minute, and the run stamped the gate rows of the marks over the gap.
The twin must run with --extra-live-loops (else D11 only proves a 10-loop source-wide gap, said in the row).
"""
from __future__ import annotations

import checks as ck
import checks_fast as cf
import d10_math as dm
import d11_announced as da
from ctx import END_STATES, iso, parse_iso
from drills import AUTO_HINT, MIN, filled
from drills_fast import gaps_since

OPEN_STATES = ("OPEN",)
MARK_MS = 15 * MIN


def marks_inside(t0: int, t1: int) -> list:
    """The 15-min marks that fall inside the cut, t0 < mark <= t1 (a 20-min cut holds at least one)."""
    first = t0 - t0 % MARK_MS + MARK_MS
    return list(range(first, t1 + 1, MARK_MS))


def extras_minute_problems(ours: dict, ot_ts: dict, f: int, t: int, edges: set, grids: dict) -> tuple:
    """(problems, ours total, expected total): per extra loop and minute of [f, t) our historian holds at least the points the
    joiner makes from the OT samples (checks_fast.grid_join), one fewer on the two edge minutes. ours / ot_ts are by loop;
    a loop whose OT side holds nothing is a problem (no positive control)."""
    problems, got_all, want_all = [], 0, 0
    buckets = list(range(f, t, MIN))
    for loop, ts in sorted(ot_ts.items()):
        want = cf.per_minute(cf.grid_join(sorted(ts), f, t, grids.get(loop, 5) * 1000))
        if not want:
            problems.append(f"{loop}: the OT side holds nothing in the range")
            continue
        for b in buckets:
            w, g = want.get(b, 0), ours.get(loop, {}).get(b, 0)
            got_all, want_all = got_all + g, want_all + w
            if g < w - (1 if b in edges else 0):
                problems.append(f"{loop} {iso(b)[11:16]}: {g} points, the OT samples give {w}")
    if not ot_ts:
        problems.append("no extra loop to check (start the twin with --extra-live-loops)")
    return problems, got_all, want_all


def extras_check(ctx, extras, t0, t1) -> ck.Check:
    f, t = t0 - t0 % MIN, t1 - t1 % MIN + (MIN if t1 % MIN else 0)
    ours, ots = {}, {}
    for lp in extras:
        ours[lp], ots[lp] = ctx.minute_counts_of(lp, f - MIN, t)
    edges = {f, t - MIN}
    grids = {lp: ctx.grid_seconds(lp) for lp in extras}
    problems, got, want = extras_minute_problems(ours, ots, f, t, edges, grids)
    return ck.Check("extras historian per minute: at least the count the OT samples give", not problems,
                    f"{len(extras)} extra loops, {(t - f) // MIN} minutes, ours {got} / expected {want} points",
                    "; ".join(problems[:6]))


def stamped_over_gap(ctx, bid, members, t0, t1) -> ck.Check:
    """Every member has a gate row of each kind for every mark inside the cut, stamped by the run."""
    subs = ctx.analysis_runs(bid)
    stamped = ctx.stamped_rows([s[0] for s in subs], members)
    marks = marks_inside(t0, t1)
    problems = []
    for loop in members:
        for kind in ck.FUSED_KINDS:
            have = {e for (lp, k, e) in stamped if lp == loop and k == kind}
            miss = [m for m in marks if m not in have]
            if miss:
                problems.append(f"{loop} {kind}: no stamped row for {len(miss)} of {len(marks)} marks")
    ok = bool(stamped) and bool(marks) and bool(members) and not problems
    return ck.Check("gate rows stamped by the run for the marks over the gap, every member", ok,
                    f"{len(members)} members x {len(marks)} marks x 2 kinds; {len(stamped)} rows stamped in all",
                    "; ".join(problems[:5]) or ("" if stamped else "the run stamped no row"))


def ot_coverage(preview: dict | None, loops) -> tuple:
    """(loadable, with OT data, skipped) from a preview over the loops: a loop the preview skips has no OT device (the scheduler
    drops it too); of the loadable ones, those whose hours hold any OT PV in the window have data."""
    body = preview or {}
    skipped = {s.get("loopId") for s in body.get("skipped") or []}
    data = {lp.get("loopId") for lp in body.get("loops") or []
            if sum(h.get("onOt", 0) for h in lp.get("hours") or []) > 0}
    loadable = [lp for lp in loops if lp not in skipped]
    return len(loadable), len([lp for lp in loadable if lp in data]), len(skipped & set(loops))


def readiness_precondition(ctx, now_ms) -> tuple:
    """(skipped Check or None, loadable loops). A source-wide run covers every LOADABLE active loop of the source (OT device
    present), but since 87bc0b96 an automatic run recalculates only the loops that loaded data, so a loadable loop without data
    no longer makes the run unrepresentative: the share is an INFO line (ctx.notes) with the counts. Readiness samples loops and
    an all-empty sample never becomes ready, so no loop with OT data in the window (or an unreadable preview) stays INCOMPLETE."""
    rows = ctx.lab.sql("traverse_cplm", "SELECT loop_id FROM cpm.loop_registry WHERE is_active")
    loops = [r[0] for r in rows]
    t = now_ms - 12 * MIN
    f = t - int(ctx.cfg.d11_cut_min * MIN)
    body = {"dataSourceId": ctx.ds_id, "loopIds": loops, "fromUtc": iso(f), "toUtc": iso(t)}
    st, data = ctx.lab.api("POST", "/api/ingestion/backfills/preview", body, dry_value={"loops": [], "skipped": []}, timeout=900)
    if ctx.lab.dry:
        return None, len(loops)
    n, have, skipped = ot_coverage(data if st == 200 else None, loops)
    if st != 200 or n == 0 or have == 0:
        return (ck.skipped("precondition: the source's loadable loops hold OT data in the cut range",
                           f"{have} of {n} loadable active loops ({skipped} without an OT device) hold OT data in {iso(f)} .. "
                           f"{iso(t)} (preview status {st}); with none the readiness sample is empty and the source-wide row "
                           "stays WAITING. Start the twin with --extra-live-loops so loops have live OT data. Nothing was cut"), n)
    ctx.notes.append(f"INFO: {have} of {n} loadable active loops ({skipped} without an OT device) hold OT data in the cut range; "
                     "the run recalculates only the loops that load data, so the rest do not count against the drill")
    return None, n


def snapshot_points(ctx, loops, t0: int, t1: int) -> dict:
    """{loop: our historian's points in [t0, t1)}; None for a loop whose count could not be read (never 0 from an error)."""
    out = {}
    for lp in sorted(loops):
        try:
            out[lp] = ctx.ours_between(lp, t0, t1)
        except Exception as e:                               # noqa: BLE001
            ctx.log(f"historian count of {lp} not readable: {e}")
            out[lp] = None
    return out


def wait_ceiling(ctx, bid: str, ceiling_min: float) -> dict:
    """Waits for the run to end; prints elapsed against the ceiling every 5 min; past the ceiling it raises (a FAIL: the run
    is slower than D10 predicted). Nothing is cancelled."""
    start, last = ctx.lab.now_ms(), 0
    while True:
        r = ctx.run(bid) or {}
        now = ctx.lab.now_ms()
        if r.get("state") in END_STATES or ctx.lab.dry:
            return r
        if now - last >= 5 * MIN:
            last = now
            ctx.log(f"backfill {bid} {r.get('state')}: {(now - start) / MIN:.0f} of {ceiling_min:g} min ceiling")
        if now - start > ceiling_min * MIN:
            raise RuntimeError(f"backfill {bid} still {r.get('state')} after the {ceiling_min:g}-min ceiling")
        ctx.lab.sleep(15)


def d11(ctx, res):
    drill = ctx.twin_loops()
    extras, members = list(ctx.extras), list(drill) + list(ctx.extras)
    ctx.ot_source()
    if not ctx.auto_enabled() and not ctx.lab.dry:
        raise RuntimeError(AUTO_HINT)
    ctx.loops = members                                      # the grids, the duplicate-row query: every member
    blocked, loadable = readiness_precondition(ctx, ctx.lab.now_ms())
    if blocked:
        res.checks.append(blocked)
        return
    results = getattr(ctx.cfg, "results_path", None)
    try:
        text = open(results, encoding="utf-8").read() if results else ""
    except OSError:
        text = ""
    cost = dm.latest_d10_cost(text)
    ceiling = dm.run_ceiling_minutes(cost, len(members))   # only the loops that load data are recalculated
    res.evidence.append(f"run ceiling {ceiling:g} min ("
                        + (f"D10's {cost[0]} min per loop x {cost[1]} part(s)" if cost else "no D10 row yet: the 4 h default") + ")")
    if not extras:
        res.evidence.append("the twin has no live extras: this proves a source-wide gap of the drill loops only")
    t0 = ctx.cut("all", everything=True)
    ctx.wait_until(t0 + (ctx.cfg.gap_open_min + 3) * MIN, "the source-wide gap opens after Gaps:OpenAfterMinutes of silence")
    rows = gaps_since(ctx, t0 - 5 * MIN)
    sw = [g for g in rows if g.get("loopId") is None and parse_iso(g["startUtc"]) >= t0 - 5 * MIN]
    per = [g for g in rows if g.get("loopId") in members and parse_iso(g["startUtc"]) >= t0 - MIN]
    res.checks.append(ck.Check("one source-wide row opens, in place of per-loop rows", len(sw) == 1 and not per,
                               f"{len(sw)} source-wide row(s) {[(g.get('gapId'), g.get('state')) for g in sw]}, {len(per)} "
                               f"per-loop row(s) of the twin loops",
                               "" if len(sw) == 1 and not per else "want exactly one row with loop_id NULL and no row per loop"))
    ctx.wait_until(t0 + ctx.cfg.d11_cut_min * MIN, f"the {ctx.cfg.d11_cut_min:g}-min cut of every twin loop")
    t1 = ctx.restore()
    registry = {r[0] for r in ctx.lab.sql("traverse_cplm", "SELECT loop_id FROM cpm.loop_registry WHERE is_active")}
    before = snapshot_points(ctx, registry | set(members), t0, t1)      # before the run can start (restore + 10 min end age)
    before_done = ctx.lab.now_ms()
    ctx.wait_until(t1 + 3 * MIN, "the source-wide row closes at the threshold end")
    row = next((g for g in gaps_since(ctx, t0 - 5 * MIN) if sw and g.get("gapId") == sw[0].get("gapId")), None)
    end = parse_iso(row["endUtc"]) if row and row.get("endUtc") else None
    closed = bool(row) and row.get("state") not in OPEN_STATES and end is not None and t1 - 2 * MIN <= end <= t1 + 5 * MIN
    res.checks.append(ck.Check("the source-wide row closes on the restore", closed,
                               f"state {(row or {}).get('state')}, end {(row or {}).get('endUtc')}, restore {iso(t1)}",
                               "" if closed else "still OPEN, or ended away from the restore time"))
    first = ctx.wait_new_run(t1 - MIN, "AUTO", ctx.cfg.auto_wait_min, members)
    if not first:
        state = (row or {}).get("state")
        if state == "WAITING":                               # an all-empty readiness sample (count 0 at every check)
            res.checks.append(ck.skipped("automatic run starts", f"readiness sample held no OT data: the source-wide row is "
                                         f"WAITING ({(row or {}).get('reason')}) {ctx.cfg.auto_wait_min:g} min after the restore, "
                                         "no AUTO run"))
            return
        raise RuntimeError(f"no automatic backfill within {ctx.cfg.auto_wait_min} min (row state {state})")
    bid = first["backfillId"]
    res.evidence.append(f"AUTO run {bid}")
    run = wait_ceiling(ctx, bid, ceiling)
    autos = [r for r in ctx.runs_since(t0, "AUTO") if set(r.get("loopIds") or []) & set(members)]
    rl = set((run or {}).get("loopIds") or [])
    res.checks.append(ck.Check("ONE automatic run; the detector's members are a subset of its loops", len(autos) == 1 and set(members) <= rl,
                               f"{len(autos)} automatic run(s) touching the twin loops; the run has {len(rl)} loops "
                               f"({len(members)} members: {len(drill)} drill + {len(extras)} extras; {len(rl - set(members))} more "
                               "loadable loops of the source)",
                               "want one run whose loops include every drill loop and extra"))
    _, all_gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?from={iso(t0 - 5 * MIN)}", dry_value=[])
    mine = [g for g in all_gaps or [] if g.get("backfillId") == bid]
    res.evidence.append(f"run {bid} loops ({len((run or {}).get('loopIds') or [])}): {','.join(sorted((run or {}).get('loopIds') or []))}; "
                        f"gap_ids {[g.get('gapId') for g in mine]} (states {sorted({g.get('state') for g in mine})}); "
                        f"source-wide row(s) {[g.get('gapId') for g in sw]}")
    res.checks.append(ck.Check("the run holds the source-wide row and recalculated it",
                               bool(sw) and sw[0].get("gapId") in {g.get("gapId") for g in mine}
                               and all(g.get("state") == "RECALCULATED" for g in mine),
                               f"{[(g.get('gapId'), g.get('state')) for g in mine]}"))
    res.checks.append(ck.run_state(run, min_published=1))
    filled(ctx, res, drill, t0, t1)
    res.checks.append(extras_check(ctx, extras, t0, t1) if extras else ck.skipped("extras historian per minute",
                      "the twin has no live extras (start it with --extra-live-loops)"))
    chk, *_ = ctx.recalc_check(bid, members)
    res.checks.append(chk)
    manifests = [s[2] for s in ctx.analysis_runs(bid)]
    registry = {r[0] for r in ctx.lab.sql("traverse_cplm", "SELECT loop_id FROM cpm.loop_registry")}
    late = da.snapshot_check(before_done, parse_iso(first["createdAt"]) if first.get("createdAt") else None)
    if late and not ctx.lab.dry:                             # the before snapshot may hold loaded points: no verdict
        res.checks.append(late)
        points = {lp: None for lp in rl}
    else:
        points = da.gained(before, snapshot_points(ctx, rl, t0, t1), rl)
    res.checks += da.announced_checks(manifests, rl, points, members, registry)
    empty = [lp for lp, n in points.items() if n == 0]
    res.evidence.append(f"{len(rl)} loops in the run, {len(da.announced_of(manifests)[0])} announced and recalculated in "
                        f"{len(manifests)} part(s) of at most {da.part_limit(manifests) or 'unlimited'} loops; "
                        f"{len(empty)} loadable loops without data in the range")
    res.checks.append(stamped_over_gap(ctx, bid, members, t0, t1))
