"""CHG-237 task 6.3 - drill checks that need the session's own events (LAB ONLY, never shipped). Pure functions.

D2+ and D9 (29 Nov) failed on correct product behaviour (triage: task-6.1o-core-report.md "Turn 4", D9 "Turn 6"):
- fix 2: a gap row moves to RECALCULATED on ingestion's next scheduler pass after its run is DONE, not at DONE;
- fix 3: a live row's created_at is not write-once (GateUpsertSql sets created_at = NOW() on every refinement,
  CplmResultConsumerService.cs:294) and the live job re-fires old marks after a Flink restore;
- fix 5: a TaskManager restart a drill plans (D6) counts against no drill of the session; the JobManager notices the lost
  TaskManager only after its heartbeat, so jobs read RUNNING right after the command have not restarted yet.
Fix 1 (junctions) is checks.bucket_counts / merge_junctions; fixes 4 and 6 are checks.at_most_one_revision / probe_ok.
"""
from __future__ import annotations

import checks as ck
import drill_profile as dp

RECALCULATED = "RECALCULATED"
PLANNED_GRACE_MS = 120_000                   # fix 5: the planned window ends 2 min after the jobs are RUNNING again


def follow_timeout_s(timing: dict) -> float:
    """Fix 2: how long to wait for the gap rows: 4 scheduler passes (AutoBackfillScheduler.Interval =
    Gaps:CheckEveryMinutes; FollowRunsAsync runs once per pass), at least 120 s. Unreadable: the plant default."""
    return max(120.0, 4 * 60 * dp.number(timing or {}, "Gaps:CheckEveryMinutes"))


def gaps_recalculated(rows: list, waited_s: float, timeout_s: float,
                      name: str = "the gap is RECALCULATED by that run") -> ck.Check:
    """rows: the gap rows carrying the run's id, read last. Every one RECALCULATED, and at least one (positive control)."""
    ok = bool(rows) and all(g.get("state") == RECALCULATED for g in rows)
    ev = (f"{[(g.get('gapId'), g.get('state')) for g in rows]}; read {waited_s:.0f} s after the run ended"
          f" (wait limit {timeout_s:.0f} s = 4 scheduler passes, at least 120 s)")
    if ok:
        return ck.Check(name, True, ev)
    why = ("no gap row carries the run id" if not rows else
           f"still {sorted({str(g.get('state')) for g in rows if g.get('state') != RECALCULATED})} after {timeout_s:.0f} s")
    return ck.Check(name, False, ev, why)


def live_marks(rows: list, stamped: int, cut_start_ms: int) -> list:
    """Fix 3 (D7). rows: (loop, kind, end_ms, diagnosis) of LIVE rows without a run id whose created_at lies in the cut.
    Only a window ending at or after the cut start can hold backfill data: those rows are judged by no_live_marks. A row
    of an older window is a refinement of an older mark (created_at bumped by the upsert): INFO, never FAIL. That backfill
    data never reaches the live jobs stays proven by the "live topic carries no historical sample" check."""
    judged = [r for r in rows if r[2] >= cut_start_ms]
    older = [r for r in rows if r[2] < cut_start_ms]
    out = [ck.no_live_marks(judged, stamped)]
    if older:
        out.append(ck.info("live rows of older marks refreshed during the cut",
                           f"refinement of an older mark: {len(older)} row(s) with a window end before the cut start "
                           f"{ck.iso_ms(cut_start_ms)}: " + "; ".join(f"{r[0]} {r[1]} {ck.iso_ms(r[2])} {r[3]}"
                                                                      for r in older[:6])))
    return out


def restart_seen(pre: dict, states: dict, pre_at: int) -> bool:
    """Fix 5: every watched job shows the planned restart: not RUNNING, a new job id, its restart count up, or a
    RESTARTING time at or after the command."""
    for n in ck.WATCHED_JOBS:
        a, b = states.get(n), pre.get(n) or {}
        if a and a.get("state") == "RUNNING" and a.get("jid") == b.get("jid") \
                and (a.get("numRestarts") or 0) <= (b.get("numRestarts") or 0) and (a.get("restarting_ts") or 0) < pre_at:
            return False
    return True


def all_running(states: dict) -> bool:
    return all((states.get(n) or {}).get("state") == "RUNNING" for n in ck.WATCHED_JOBS)


def unplanned_times(snapshots, start_at: int, window: dict | None) -> list:
    """Fix 5: the restart times (exception history entries, RESTARTING times) of the watched jobs since the drill start
    that lie outside the planned window [pre_at, post_at): '<job> <time>'."""
    seen = set()
    for states in snapshots:
        for n, s in (states or {}).items():
            for t in list(s.get("exceptions") or []) + [s.get("restarting_ts") or 0]:
                if t >= start_at and not (window and window["pre_at"] <= t < window["post_at"]):
                    seen.add((t, n.split(" - ")[-1]))
    return [f"{n} {ck.iso_ms(t)}" for t, n in sorted(seen)]
