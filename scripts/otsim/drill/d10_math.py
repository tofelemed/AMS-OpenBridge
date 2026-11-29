"""CHG-237 (task 6.1i) - drill D10, plant-scale backfill and recalculation: the pure parts (LAB ONLY, never shipped).

Everything here works on data already read, so it is unit-tested with canned data (test_drill_d10.py): the refusals, the
OT history plan, the part table and its slope, the early projection of a running recalculation job, the stop rules and the
gate-row counts. The steps that touch the lab are in drills_d10.py and d10_lab.py.
"""
from __future__ import annotations

import re

import checks as ck

MIN, HOUR, DAY = 60_000, 3_600_000, 86_400_000
MARK_MS = 15 * MIN                         # the gate marks (Flink Fusion job)
KINDS = 2                                  # 12h and 24h rows per mark (Cplm:Backfill:WindowKinds)
PLANT_LOOPS = 161                          # the loops of one plant-wide outage run
OLD_GEN_PAUSE_GB, OLD_GEN_STOP_GB = 2.0, 2.5
OT_PER_HOUR = 2400                         # OT PV points per hour at the plant's ~1.5 s (D0 uses 90 % of 3600 / 1.5)
POSITIVE_CONTROL_SHARE = 0.90              # the OT side holds at least this share of 2400 PV per hour (measured 2370-2393; D0 uses 90 %)
HISTORIAN_SHARE = 0.99                     # published tuples / the grid
HELD_MAX_SHARE = 0.01                      # the precondition: our historian holds under 1 % of the grid
TIMEOUT_MARK = "ran past Cplm:Backfill:JobTimeoutMinutes"          # BackfillRecalcMonitor.JobTimedOut
DEFAULT_JOB_TIMEOUT_MIN = 180.0


# ---- inputs ------------------------------------------------------------------------------------------------------
def read_loops_csv(text: str) -> list:
    """The first column of a CSV, header (loop_id) optional, blank lines and duplicates dropped, order kept."""
    out, seen = [], set()
    for line in text.splitlines():
        cell = line.split(",")[0].strip().strip('"').lstrip("﻿")
        if not cell or cell.lower() == "loop_id" or cell in seen:
            continue
        seen.add(cell)
        out.append(cell)
    return out


def spread(items: list, n: int = 10) -> list:
    """n items spread evenly over the list (all of them when it is shorter)."""
    if len(items) <= n:
        return list(items)
    return [items[(i * len(items)) // n] for i in range(n)]


def refusals(profile: str, rate: str | None, loops: list, drill_loops, extras, window, now_ms: int, drill_ranges,
             safe) -> list:
    """The reasons D10 does not start (an empty list = start). window = (from, to) or None; drill_ranges = [(from, to)] the
    drill loops were backfilled for (D1's downtime, earlier runs); safe(loop) = the OT device node of a loop."""
    out = []
    if profile == "fast" or (rate is not None and rate != "5000"):
        out.append("D10 runs on the plant timings only: the fast profile loads at 50 samples/s, so 160 loops x 3 days would "
                   "take days. Remove drill-fast.override.yml first")
    if not loops:
        out.append("--scale-loops-csv holds no loop")
    bad = [lp for lp in loops if safe(lp) != lp]
    if bad:
        out.append(f"{len(bad)} scale loop(s) whose OT device node differs from the loop id (ingestion cannot find them on "
                   f"the OT side): {', '.join(bad[:5])}")
    mine = sorted(set(loops) & set(drill_loops))
    if mine:
        out.append(f"{len(mine)} scale loop(s) are drill loops: {', '.join(mine[:5])} (the scale loops are the live extras "
                   "or other loops, never drill loops)")
    if not window:
        out.append("--range FROM TO is required")
        return out
    f, t = window
    if t <= f:
        out.append("--range: TO must be after FROM")
    if t > now_ms - 10 * MIN:
        out.append("--range must end at least 10 minutes ago (a backfill's minimum end age)")
    over = [(a, b) for a, b in drill_ranges if a < t and b > f]
    if over:
        out.append("--range overlaps days already backfilled for the drill loops; use another range")
    return out


def held_problems(counts: dict, f: int, t: int, grid_s: int = 5) -> list:
    """The loops whose historian already holds 1 % of the grid or more in [from, to): then the range is no downtime for them.
    counts = {loop: points in the range}."""
    grid = max(1, (t - f) // (grid_s * 1000))
    return [f"{lp}: {n} points ({n / grid:.1%} of the grid)" for lp, n in sorted(counts.items()) if n >= HELD_MAX_SHARE * grid]


# ---- OT history plan ---------------------------------------------------------------------------------------------
def history_batches(loops: list, f: int, t: int) -> list:
    """One batch per loop and UTC day: (loop, day_from, day_to), the writer's own unit. A batch never crosses a UTC day."""
    out = []
    for lp in loops:
        d = f
        while d < t:
            nxt = min(t, d - d % DAY + DAY)
            out.append((lp, d, nxt))
            d = nxt
    return out


def expected_points(n_loops: int, f: int, t: int) -> int:
    """OT PV points the history writer is expected to write (the OT hold about 2400 per hour for the loop)."""
    return int(n_loops * (t - f) / HOUR * OT_PER_HOUR)


def ot_hour_problems(counts: dict, hours: list) -> list:
    """The positive control of the OT history: every full hour holds at least 95 % of the expected PV points."""
    need = POSITIVE_CONTROL_SHARE * OT_PER_HOUR
    return [f"hour {h}: {counts.get(h, 0)} < {need:.0f}" for h in hours if counts.get(h, 0) < need]


def expected_gate_rows(n_loops: int, marks: int) -> int:
    return n_loops * marks * KINDS


def oldgen_state(gb: float | None) -> str:
    """ok / pause (above 2.0 GB: wait between batches) / stop (above 2.5 GB: D10 gives INCOMPLETE) / unknown."""
    if gb is None:
        return "unknown"
    return "stop" if gb > OLD_GEN_STOP_GB else "pause" if gb > OLD_GEN_PAUSE_GB else "ok"


def disk_stop(free_gb: dict, min_gb: float) -> str | None:
    low = {d: round(g, 1) for d, g in free_gb.items() if g < min_gb}
    return f"free disk below {min_gb:g} GB: {low}" if low else None


# ---- IoTDB metrics -----------------------------------------------------------------------------------------------
_METRIC = re.compile(r"^([A-Za-z_:][\w:]*)(\{[^}]*\})?\s+([-+0-9.eE]+|NaN)\s*$")


def parse_old_gen(text: str) -> float | None:
    """The IoTDB JVM old generation in GB from a Prometheus text page (a jvm_memory* *used* series of the Old Gen /
    Tenured pool, summed over duplicates); None when the page has no such series."""
    total, hit = 0.0, False
    for line in (text or "").splitlines():
        m = _METRIC.match(line.strip())
        if not m:
            continue
        name, labels, value = m.group(1), m.group(2) or "", m.group(3)
        low = labels.lower()
        if name.startswith("jvm_memory") and "used" in name and ("old gen" in low or "tenured" in low or "old_gen" in low) \
                and value != "NaN":
            total += float(value)
            hit = True
    return total / 1e9 if hit else None


def parse_mem(text: str) -> float | None:
    """'1.234GiB / 7.7GiB' (docker stats MemUsage) -> the used part in GB (1e9), None when unreadable."""
    m = re.match(r"\s*([0-9.]+)\s*([KMGT]?i?B)", text or "")
    if not m:
        return None
    unit = {"B": 1, "KB": 1e3, "MB": 1e6, "GB": 1e9, "TB": 1e12, "KIB": 1024, "MIB": 1024 ** 2, "GIB": 1024 ** 3,
            "TIB": 1024 ** 4}[m.group(2).upper()]
    return float(m.group(1)) * unit / 1e9


# ---- recalculation parts -----------------------------------------------------------------------------------------
def part_from_row(row: tuple) -> dict:
    """row = (analysis_run_id, state, manifest dict, created_ms, finished_ms or None, flink_job_id, error)."""
    rid, state, man, created, finished, job, err = row
    # the part's OWN loops and marks (CplmRecomputeService.BackfillManifest): backfill_loop_ids / first_mark_ms are the whole plan's
    loops = man.get("loop_ids") or man.get("backfill_loop_ids") or []
    first = int(man.get("segment_first_mark_ms") or man.get("first_mark_ms") or 0)
    last = int(man.get("segment_last_mark_ms") or man.get("last_mark_ms") or 0)
    marks = (last - first) // MARK_MS + 1 if last >= first and last else 0
    return {"id": rid, "state": state, "segment": int(man.get("segment") or 0), "chunk": int(man.get("chunk") or 0),
            "loops": len(loops), "max_loops_per_job": int(man.get("max_loops_per_job") or 0), "marks": marks, "created": created, "finished": finished, "job": job, "error": err or "",
            "every_mark": man.get("targets", "every mark") == "every mark",       # else a target count: other modes
            "expected_rows": expected_gate_rows(len(loops), marks) if man.get("targets", "every mark") == "every mark" else 0,
            "minutes": None if finished is None else round((finished - created) / MIN, 2)}


def cancelled_by_timeout(part: dict) -> bool:
    return TIMEOUT_MARK in (part.get("error") or "") or part.get("state") in ("CANCELED", "CANCELLED")


def slope(parts: list) -> dict:
    """Minutes of a recalculation job against its loop count over the finished parts. With two or more distinct loop counts a
    least-squares line (slope per loop, intercept, the 161-loop value); with one loop count (the usual case: no bundles, one
    job holds every loop) the mean of minutes / loops per part, labelled so. Chunks differ in marks: the per-loop cost is
    per part of its own marks, not normalised."""
    done = [p for p in parts if p.get("minutes") is not None and p.get("loops")]
    if not done:
        return {"method": "none", "per_loop": None, "at_161": None}
    xs, ys = [p["loops"] for p in done], [p["minutes"] for p in done]
    if len(set(xs)) >= 2:
        n, sx, sy = len(xs), sum(xs), sum(ys)
        den = n * sum(x * x for x in xs) - sx * sx
        b = (n * sum(x * y for x, y in zip(xs, ys)) - sx * sy) / den
        a = (sy - b * sx) / n
        return {"method": "least squares", "per_loop": round(b, 4), "intercept": round(a, 2),
                "at_161": round(a + b * PLANT_LOOPS, 1)}
    per = sum(y / x for x, y in zip(xs, ys)) / len(xs)
    return {"method": f"mean of minutes / loops (all parts hold {xs[0]} loops)", "per_loop": round(per, 4),
            "at_161": round(per * PLANT_LOOPS, 1)}


def part_number(health: dict | None) -> tuple:
    """(part, of parts) from cplm-api's /health backfill entry: part/ofParts (6.2d) when present, else chunk/ofChunks."""
    h = health or {}
    if h.get("part") is not None:
        return h.get("part"), h.get("ofParts")
    return h.get("chunk"), h.get("ofChunks")


def recalc_active(health: dict | None, bid: str | None = None) -> dict | None:
    """The active recalculation of cplm-api's /health (backfill.recalculation.active: part, ofParts, chunk, ofChunks, ...), for
    this backfill when bid is given; None when there is none or the shape is not that."""
    rec = (((health or {}).get("backfill") or {}).get("recalculation") or {}) if isinstance(health, dict) else {}
    act = rec.get("active") if isinstance(rec, dict) else None
    if not isinstance(act, dict) or (bid and act.get("backfillId") not in (None, bid)):
        return None
    return act


def batch_sizes(parts: list) -> str:
    """The loop counts of the parts, largest first and grouped: '8 x 18, 17' (6.2d splits a chunk into loop batches)."""
    counts: dict = {}
    for p in parts:
        counts[p["loops"]] = counts.get(p["loops"], 0) + 1
    return ", ".join(f"{n} x {k}" if n > 1 else str(k) for k, n in sorted(counts.items(), reverse=True)) or "none"


def limit_text(parts: list) -> str:
    """Cplm:Backfill:MaxLoopsPerJob as recorded on the parts' manifests ('none recorded' for an older cplm-api)."""
    lim = {p.get("max_loops_per_job") or 0 for p in parts} - {0}
    return "none recorded" if not lim else ", ".join(str(x) for x in sorted(lim))


def parts_text(parts: list) -> str:
    return "; ".join(f"seg {p['segment']}/chunk {p['chunk']}: {p['loops']} loops, {p['marks']} marks, "
                     f"{'running' if p['minutes'] is None else str(p['minutes']) + ' min'}"
                     f"{' CANCELLED by the job timeout' if cancelled_by_timeout(p) else ''}" for p in
                     sorted(parts, key=lambda p: (p["segment"], p["chunk"])))


def total_expected_rows(parts: list) -> int:
    return sum(p["expected_rows"] for p in parts)


# ---- early projection --------------------------------------------------------------------------------------------
def projection(sink_records: float | None, source_records: float | None, expected: int, elapsed_min: float,
               timeout_min: float, min_fraction: float = 0.02) -> dict:
    """Projects a running recalculation job's total minutes from its progress: the sink's records against the part's expected
    records (loops x marks x 2 kinds of gate rows). Below min_fraction of the expected records there is no projection yet.
    warn is True when the projection passes the job timeout (the monitor would cancel the job then)."""
    out = {"fraction": None, "projected_min": None, "warn": False, "sink": sink_records, "source": source_records,
           "expected": expected, "elapsed_min": round(elapsed_min, 1)}
    if not expected or sink_records is None:
        return out
    frac = min(1.0, float(sink_records) / expected)
    out["fraction"] = round(frac, 4)
    if frac >= min_fraction and elapsed_min > 0:
        out["projected_min"] = round(elapsed_min / frac, 1)
        out["warn"] = out["projected_min"] > timeout_min
    return out


def elapsed_line(part: dict, elapsed_min: float, timeout_min: float) -> str:
    """M4: printed every 5 min whatever the projection says: a job that emits its rows only at the end still shows a number."""
    text = f"elapsed seg {part['segment']}/chunk {part['chunk']}: {elapsed_min:.0f} of {timeout_min:g} min of the job timeout "            f"({elapsed_min / timeout_min:.0%})" if timeout_min else "no job timeout known"
    if timeout_min and elapsed_min >= 0.8 * timeout_min:
        text += f" -- WARNING: {'past' if elapsed_min >= timeout_min else 'within 20 % of'} Cplm:Backfill:JobTimeoutMinutes"
    return text


def projection_line(part: dict, p: dict, timeout_min: float) -> str:
    head = f"projection seg {part['segment']}/chunk {part['chunk']} ({part['loops']} loops): "
    if p["projected_min"] is None:
        return head + (f"not enough progress yet (sink {p['sink']}, source {p['source']}, expected {p['expected']}, "
                       f"{p['elapsed_min']} min in)")
    text = (f"{p['fraction']:.1%} of {p['expected']} expected rows after {p['elapsed_min']} min, projected "
            f"{p['projected_min']} min (job timeout {timeout_min:g} min)")
    if p["warn"]:
        text += (f" -- WARNING: the projected {p['projected_min']} min passes Cplm:Backfill:JobTimeoutMinutes "
                 f"({timeout_min:g}): the monitor will cancel this job; the harness cancels nothing")
    return head + text


# ---- Flink -------------------------------------------------------------------------------------------------------
def restart_events(baseline: dict, jobs: list) -> list:
    """baseline = {jid: (name, start-time)} of the live jobs RUNNING before the run; jobs = the Flink /jobs/overview list
    now. A baseline job that is gone, not RUNNING, or has another start time, and any job SUSPENDED / RESTARTING."""
    now = {j.get("jid"): j for j in jobs}
    out = []
    for jid, (name, start) in baseline.items():
        j = now.get(jid)
        if j is None:
            out.append(f"{name} ({jid[:8]}): not in the job list any more")
        elif j.get("state") != "RUNNING":
            out.append(f"{name}: state {j.get('state')}")
        elif j.get("start-time") != start:
            out.append(f"{name}: start time changed {start} -> {j.get('start-time')}")
    for j in jobs:
        if j.get("state") in ("SUSPENDED", "RESTARTING"):
            out.append(f"{j.get('name')}: state {j.get('state')}")
    return out


def stamped_summary(stamped: dict, parts: list, f: int, t: int) -> tuple:
    """(Check on the gate rows, evidence) of the rows stamped by the run: their number equals loops x marks x 2 kinds, and
    INSUFFICIENT_DATA appears only where the window holds under 95 % of its span inside [from, to) (the first 11.25 h /
    22.75 h). stamped = {(loop, kind, end_ms): diagnosis}."""
    want = total_expected_rows(parts)
    got = len(stamped)
    if parts and not all(p.get("every_mark", True) for p in parts):
        return ck.info("gate rows stamped by the run", f"{got} rows stamped; a part holds a target count (mode other than "
                       "RECALCULATE_ALL), so loops x marks x 2 is not its total: equality not judged")
    wrong, seen_inc, seen_ok = [], 0, 0
    for (loop, kind, end), diag in stamped.items():
        cov = ck.coverage(end, kind, [(-10 ** 15, f), (t, 10 ** 15)])
        if diag == ck.INCOMPLETE:
            seen_inc += 1
            if cov >= ck.COMPLETE_SHARE:
                wrong.append(f"{loop} {kind} {end}: INSUFFICIENT_DATA at {cov:.0%} coverage")
        else:
            seen_ok += 1
    problems = []
    if not want:
        problems.append("the parts name no marks: nothing to compare")
    elif got != want:
        problems.append(f"{got} rows stamped, want loops x marks x 2 kinds = {want}")
    if not seen_ok:
        problems.append("no stamped row holds a result")
    problems += wrong[:4]
    return ck.Check("gate rows stamped by the run = loops x marks x 2 kinds", not problems,
                    f"{got} rows stamped, want {want}; {seen_ok} with a result, {seen_inc} INSUFFICIENT_DATA at the start",
                    "; ".join(problems))


def latest_d10_cost(results_text: str) -> tuple | None:
    """(minutes per loop per part, parts) from the newest D10 row of the results file, None when there is none."""
    for line in reversed((results_text or "").splitlines()):
        if line.startswith("| D10 |"):
            m = re.search(r"per-loop job cost: ([0-9.]+) min per loop", line)
            n = re.search(r"recalculation [0-9.?]+ min in (\d+) part", line)
            if m:
                return float(m.group(1)), int(n.group(1)) if n else 1
    return None


def run_ceiling_minutes(cost: tuple | None, n_loops: int, default: float = 240.0) -> float:
    """D11's wait for its run: the D10 per-loop cost x loops x parts x 1.5 + 30 min of load / verify, else a 4 h ceiling."""
    if not cost:
        return default
    per_loop, parts = cost
    return round(per_loop * n_loops * max(1, parts) * 1.5 + 30, 0)
