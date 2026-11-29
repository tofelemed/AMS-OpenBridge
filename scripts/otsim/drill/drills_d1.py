"""CHG-237 (task 6.1h fixes 1 and 8) - drill D1, past gap: a manual backfill of the lab's downtime (LAB ONLY, never shipped).

d1 starts the run and judges it; d1_recheck (--recheck <backfill-id>) judges an existing run the same way without
starting one. The KPI check is on the plant clock: kpi_days.py.
"""
from __future__ import annotations

import checks as ck
import kpi_days
from ctx import END_STATES, iso, parse_iso
from drills import MIN, hours_filled


def d1_checks(ctx, res, bid, run, f, t, loops, done_ms, clock=None):
    """The checks of D1 over a run that ended (run = its DTO)."""
    res.checks.append(ck.run_state(run, min_published=1))
    hours_filled(ctx, res, loops, f, t)
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    kinds = {k for (_, k, _) in stamped}
    res.checks.append(ck.Check("12 h / 24 h windows of those days recalculated", {"12h", "24h"} <= kinds,
                               f"rows stamped by the run: {len(stamped)} of kinds {sorted(kinds)}"))
    res.checks.append(kpi_days.wait_for_kpi(ctx, f, done_ms, (run or {}).get("daysUpdated"), clock))


def d1(ctx, res):
    """Past gap: manual backfill of the 2-day downtime."""
    loops = ctx.twin_loops()
    ctx.ot_source()
    if not ctx.cfg.downtime:
        raise RuntimeError("--downtime FROM TO is required for D1")
    f, t = ctx.cfg.downtime
    clock, unknown = kpi_days.try_clock(ctx.lab)                # before the run: an unknown clock starts nothing
    if unknown:
        res.checks.append(unknown)
        return
    bid = ctx.start_backfill(f, t, loops)
    run = ctx.wait_run(bid, ctx.cfg.run_timeout_min)
    done = parse_iso(run["finishedAt"]) if (run or {}).get("finishedAt") else ctx.lab.now_ms()
    d1_checks(ctx, res, bid, run, f, t, loops, done, clock)


def d1_recheck(ctx, res, bid: str):
    """Re-evaluates D1's checks against the finished run `bid`; starts nothing."""
    ctx.ot_source(create=False)                                 # nothing is created for a re-check
    clock, unknown = kpi_days.try_clock(ctx.lab)
    if unknown:
        res.checks.append(unknown)
        return
    run = ctx.run(bid)
    if not run:
        raise RuntimeError(f"backfill {bid} not found")
    res.evidence.append(f"re-check of run {bid} (run started {run.get('createdAt', '?')})")
    if run.get("state") not in END_STATES:
        raise RuntimeError(f"backfill {bid} is still {run.get('state')}: re-check a finished run")
    now = ctx.lab.now_ms()                                      # a dry run has no stored run: placeholders
    f, t = parse_iso(run.get("fromUtc") or iso(now - 2 * 86_400_000)), parse_iso(run.get("toUtc") or iso(now))
    done = parse_iso(run["finishedAt"]) if run.get("finishedAt") else now
    loops = list(run.get("loopIds") or ctx.cfg.dry_loops)
    ctx.loops = loops
    res.evidence.append(f"range {iso(f)} .. {iso(t)}, DONE {iso(done)}; the common live checks of the original drill are "
                        "not repeated")
    d1_checks(ctx, res, bid, run, f, t, loops, done, clock)
