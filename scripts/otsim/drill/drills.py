"""CHG-237 (task 6.1c) - drills of docs/next-release/data-gap-backfill-lab-drill.md (LAB ONLY, never shipped).

This module: the runner, shared steps, D0-D2. D3, D3b, D4, D5 in drills_cut.py; D6-D8 in drills_more.py; D9 in
drills_limits.py. Each drill acts through the real interfaces, waits with timeouts and appends its checks; the common
checks follow (ctx_data.common_checks). Rule above all: never a false PASS (every check has a positive control).
"""
from __future__ import annotations

from dataclasses import dataclass, field

import checks as ck
import checks_session as cs
import preconditions as pre
from ctx import iso, parse_iso
from plant_layout import safe_node

MIN, HOUR = 60_000, 3_600_000
INFO_DRILLS = {"D3B"}
DRILL_NAMES = ["D0", "D1", "D2", "D2+", "D3", "D3b", "D4", "D5", "D6", "D7", "D8", "D9", "D10", "D11"]
COMBINED = {"D2+": ("D2", "D7", "D6")}                  # one run, one results row per drill
AUTO_HINT = ("Gaps:AutoEnabled is off. For D2 (lab only) add an override file with\n"
             "  services:\n    traverse-ingestion-service:\n      environment:\n        Gaps__AutoEnabled: \"true\"\n"
             "and run: docker compose -p <project> --env-file D:/HMI_Project_Usama/AMS-open/infra/docker/.env "
             "-f infra/docker/docker-compose.yml -f <override.yml> up -d traverse-ingestion-service")


@dataclass
class DrillResult:
    drill: str
    start_ms: int
    end_ms: int = 0
    checks: list = field(default_factory=list)
    evidence: list = field(default_factory=list)
    error: str | None = None
    info: bool = False


def hour_floor(ms: int) -> int:
    return ms - ms % HOUR


def hour_ceil(ms: int) -> int:
    return hour_floor(ms + HOUR - 1)


def cut_and_restore(ctx, loops, minutes, buffer=False, replay="first"):
    t0 = ctx.cut(loops, buffer)                         # the times the twin applied them (fix 9)
    ctx.wait_until(t0 + minutes * MIN, f"live cut of {minutes:g} min")
    t1 = ctx.restore(replay, ctx.cfg.flush_rate)
    return t0, t1


def backfill_or_auto(ctx, res, since_ms, from_ms, to_ms, loops, auto):
    """The run that loads [from, to): the automatic one when Gaps:AutoEnabled is on, else a manual start."""
    if auto:
        run = ctx.wait_new_run(since_ms, "AUTO", ctx.cfg.auto_wait_min, loops)
        if not run:
            raise RuntimeError(f"no automatic backfill within {ctx.cfg.auto_wait_min} min")
        bid = run["backfillId"]
    else:
        ctx.wait_until(to_ms + 11 * MIN, "a range must end at least 10 minutes ago")
        bid = ctx.start_backfill(from_ms, to_ms, loops)
    res.evidence.append(f"{'AUTO' if auto else 'MANUAL'} run {bid}")
    return bid


def hours_filled(ctx, res, loops, t0, t1, ot_holes=()):
    res.checks.extend(ctx.hour_check(loop, hour_floor(t0), hour_ceil(t1), ot_holes=ot_holes) for loop in loops)


def filled(ctx, res, loops, t0, t1, ot_holes=(), end_info=False):
    """The historian over a cut: per minute when the cut is shorter than 60 min (fast fix F3: an hourly 3 % tolerance
    would let a 10-min cut miss 17 %), else per hour."""
    if t1 - t0 < 60 * MIN:
        res.checks.extend(ctx.minute_check(loop, t0, t1, ot_holes=ot_holes, end_info=end_info) for loop in loops)
    else:
        hours_filled(ctx, res, loops, t0, t1, ot_holes)


def every_window(ctx, res, bid, loops, holes, name):
    """Every window covering the holes, up to the run's last mark: now a result, recalculated by this run when it was
    below 95 % (fix round ruling 8). Also the run's recalculation itself."""
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    rows = ctx.windows_over(loops, min(a for a, _ in holes), max(b for _, b in holes), ctx.last_mark(subs) + 1)
    res.checks.append(ck.all_recalculated(rows, ids, loops, holes, name))
    return subs, ids, revs


def gaps_recalculated(ctx, bid, since_ms, done_ms, poll_s: float = 10):
    """Task 6.3 fix 2: the gap rows of run `bid` (gaps from since_ms) go RECALCULATED on ingestion's next scheduler pass
    after the run is DONE (AutoBackfillScheduler.FollowRunsAsync), not at DONE: poll until every row is RECALCULATED or
    4 passes (at least 120 s) went by, then judge. done_ms: when the run was seen DONE (the time printed is from it)."""
    timeout_s = cs.follow_timeout_s(getattr(ctx.cfg, "timing", None))
    start = ctx.lab.now_ms()
    while True:
        _, gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?from={iso(since_ms)}", dry_value=[])
        mine = [g for g in gaps or [] if g.get("backfillId") == bid]
        done = bool(mine) and all(g.get("state") == cs.RECALCULATED for g in mine)
        if done or ctx.lab.dry or ctx.lab.now_ms() - start >= timeout_s * 1000:
            break
        ctx.lab.sleep(min(poll_s, max(1.0, (start + timeout_s * 1000 - ctx.lab.now_ms()) / 1000)))
    waited = (ctx.lab.now_ms() - done_ms) / 1000
    ctx.log(f"gap rows of run {bid}: {'all RECALCULATED' if done else 'not all RECALCULATED'} {waited:.0f} s after the "
            f"run ended (limit {timeout_s:.0f} s)")
    return cs.gaps_recalculated(mine, waited, timeout_s)


# ---- D0-D2 -------------------------------------------------------------------------------------------------------
def d0(ctx, res):
    """Twin live for the drill loops; OT history of the lab's 2-day downtime written (runbook step 2)."""
    loops = ctx.twin_loops()
    res.evidence.append(f"loops {','.join(loops)}; OT source {ctx.ot_source()}; Gaps:AutoEnabled={ctx.auto_enabled()}")
    now = ctx.lab.now_ms()
    stale = []
    for loop in loops:
        data = ctx.lab.iotdb(f"SELECT max_time(pv) FROM {ctx.cfg.loop_prefix}.{safe_node(loop)} WHERE time >= {now - HOUR}")
        last = ((data.get("values") or [[None]])[0] or [None])[0]
        if not last or now - int(last) > 180_000:
            stale.append(f"{loop}:{last}")
    res.checks.append(ck.Check("live values flow to our historian", bool(loops) and not stale,
                               f"{len(loops) - len(stale)}/{len(loops)} loops written in the last 3 min", f"stale {stale}"))
    if not ctx.cfg.downtime:
        res.checks.append(ck.skipped("the OT DB holds the downtime", "--downtime FROM TO not given"))
        return
    f, t = ctx.cfg.downtime
    short = []
    for loop in loops:
        counts = ctx._counts(f"SELECT count(PV) FROM {ctx.ot_device(loop)} GROUP BY ([{f}, {t}), 1h)", missing_ok=False)
        full = [h for h in range(f, t, HOUR) if counts.get(h, 0) >= 0.9 * 3600 / 1.5]
        if len(full) < len(range(f, t, HOUR)):
            short.append(f"{loop}:{len(full)}/{len(range(f, t, HOUR))}h")
    res.checks.append(ck.Check("the OT DB holds the downtime", bool(loops) and t > f and not short,
                               f"{iso(f)} .. {iso(t)}, {len(loops)} loops", f"incomplete {short[:6]}"))


def d2(ctx, res):
    """Live cut 90 min, restore; the automatic backfill loads it (lab only: Gaps:AutoEnabled)."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    if not ctx.auto_enabled() and not ctx.lab.dry:
        raise RuntimeError(AUTO_HINT)
    t0 = ctx.cut("all")
    ctx.wait_until(t0 + (ctx.cfg.gap_open_min + 5) * MIN, "the gap opens after Gaps:OpenAfterMinutes of silence")
    _, gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?from={iso(t0 - 5 * MIN)}", dry_value=[])
    seen = [g for g in gaps or [] if (g.get("loopId") in loops or g.get("loopId") is None)
            and parse_iso(g["startUtc"]) >= t0 - 5 * MIN]
    res.checks.append(ck.Check("the gap appears on Pipeline Health", bool(seen),
                               f"{len(seen)} gap(s): {[(g.get('loopId'), g.get('state')) for g in seen][:5]}"))
    ctx.wait_until(t0 + ctx.cfg.d2_cut_min * MIN, "the live cut")
    t1 = ctx.restore()
    bid = backfill_or_auto(ctx, res, t1 - MIN, t0, t1, loops, auto=True)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    done_at = ctx.lab.now_ms()
    res.checks.append(ck.run_state(run, min_published=1))
    hours_filled(ctx, res, loops, t0, t1)
    res.checks.append(gaps_recalculated(ctx, bid, t0 - 5 * MIN, done_at))
    _, _, revs = every_window(ctx, res, bid, loops, [(t0, t1)], "every window over the gap: Not enough data -> result")
    kept = [r for r in revs if r[3] == ck.INCOMPLETE]
    res.checks.append(ck.Check("a revision kept for the replaced windows", bool(kept),
                               f"{len(kept)} revisions of Not enough data rows"))


def profile_text(ctx) -> str:
    return (f"profile {ctx.cfg.profile} (services {getattr(ctx.cfg, 'services_profile', '?')}: "
            f"{getattr(ctx.cfg, 'timing_summary', '?')})")


def run_one(name: str, ctx) -> list:
    """Runs one drill (D2+: three) and returns its result rows, each with the profile and the common checks."""
    from drills_cut import d3, d3b, d4, d5
    from drills_d1 import d1
    from drills_d10 import d10
    from drills_d11 import d11
    from drills_fast import d2plus
    from drills_limits import limits
    from drills_more import d6, d7, d8
    drills = {"D0": d0, "D1": d1, "D2": d2, "D2+": d2plus, "D3": d3, "D3B": d3b, "D4": d4, "D5": d5, "D6": d6,
              "D7": d7, "D8": d8, "D9": limits, "D10": d10, "D11": d11}
    key = name.upper()
    start = ctx.lab.now_ms()
    rows = [DrillResult(n, start, info=n.upper() in INFO_DRILLS) for n in COMBINED.get(key, (name,))]
    ctx.marks, ctx.flink_window, ctx._grids, ctx.notes = [], None, None, []   # the loop grids are read again per drill
    ctx.junctions = []                                       # task 6.3 fix 1: the junctions of this session's drills
    ctx.log(f"===== {name} start ({ctx.cfg.profile} profile) =====")
    before = ctx.snapshot()
    try:
        # an ingestion restart since the last drill (the override up / down) loses the joiner's on-change values:
        # wait for the subscriber, then send every loop's current values (fix round 2)
        if not ctx.ingestion_subscribed():
            raise RuntimeError("ingestion's MQTT subscriber is not connected")
        ctx.republish()
        blocked = pre.gap_register_check(ctx, ctx.twin_loops()) if key in pre.CUTTING else None
        cuts = key in pre.CUTTING and not (key == "D6" and getattr(ctx.cfg, "d6_range", None))   # D6 --d6-range cuts nothing
        blocked = blocked or (pre.population_check(ctx, key) if cuts else None)   # task 6.1i
        if blocked:                                          # task 6.1h fix 7: INCOMPLETE, nothing started, no common checks
            for r in rows:
                r.checks, r.end_ms = [blocked], ctx.lab.now_ms()
                r.evidence.insert(0, profile_text(ctx))
            ctx.log(f"{name} not started: {blocked.detail}")
            return rows
        drills[key](ctx, rows if key in COMBINED else rows[0])
    except Exception as e:                                   # noqa: BLE001 - a drill failure is a result, not a crash
        for r in rows:
            r.error = f"{type(e).__name__}: {e}"
        ctx.log(f"{name} stopped: {rows[0].error}")
        try:                                                 # never leave the twin cut or holed for the next drill
            ctx.lab.twin("restore", "--replay", "concurrent", check=False)
            ctx.lab.twin("ot-hole", "--loops", "all", "--off", check=False)
        except Exception:                                    # noqa: BLE001
            pass
    try:
        common = ctx.common_checks(before, allow_flink_restart=key in ("D6", "D2+"))
    except Exception as e:                                   # noqa: BLE001
        common = [ck.Check("common checks", False, "", f"{type(e).__name__}: {e}")]
    profile = profile_text(ctx)
    for r in rows:
        if ctx.lab.dry:                                      # nothing was read: a dry run shows the steps, proves nothing
            r.checks = [ck.copy_of(c, dry=True) for c in r.checks]
        mine = [ck.copy_of(c) for c in common]
        if key in ("D2+", "D6"):                             # task 6.3 fix 5: one rule for every row of the session:
            import checks_fast as cf                         # restarts inside the planned window only, D6's row too
            outside = cf.flink_outside_window(before["jobs"], before["at"], ctx.flink_window,
                                              getattr(ctx, "flink_final", {}))
            if ctx.lab.dry:
                outside = ck.Check(outside.name, True, "dry run")
            mine = [outside if c.name == "Short and Response jobs unaffected" else c for c in mine]
        r.checks += mine
        r.evidence = [profile] + ctx.notes + r.evidence
        r.end_ms = ctx.lab.now_ms()
    return rows
