"""CHG-237 (task 6.1c) - the drill checks as pure functions on data already read (LAB ONLY). Unit-tested on canned data.

Rule above all: never a false PASS. Every check needs a non-empty positive control (something was read, compared or
found); an empty input FAILS. A case that could not run is SKIPPED, which makes the drill INCOMPLETE, never PASS.
"""
from __future__ import annotations

import datetime as dt
import json
from dataclasses import dataclass

INCOMPLETE = "INSUFFICIENT_DATA"             # cplm-api BackfillGateRule.Incomplete ("Not enough data")
COMPLETE_SHARE = 0.95                        # a window is complete at 95 % coverage (plan, drill doc)
HOUR_MS = 3_600_000
JUNCTION_MERGE_MS = 15_000                   # task 6.3: one live/backfill meeting point, seen by the twin, ingestion, the run
FUSED_KINDS = ("12h", "24h")                 # Cplm:Backfill:WindowKinds (BackfillRecalcPlanner)
WATCHED_JOBS = ("AMS - CPLM Short Feature Engine", "AMS - CPLM Response Engine")   # infra/docker/flink-submit-cplm.sh


@dataclass
class Check:
    name: str
    ok: bool
    evidence: str = ""
    detail: str = ""
    skipped: bool = False
    info: bool = False                           # an observation: shown as INFO, never fails and never blocks PASS


def skipped(name: str, why: str) -> Check:
    return Check(name, True, f"SKIPPED: {why}", why, skipped=True)


def info(name: str, text: str) -> Check:
    """Task 6.1h: a case that does not apply or a fact worth recording; verdict() ignores it."""
    return Check(name, True, f"INFO: {text}", info=True)


def copy_of(c: Check, dry: bool = False) -> Check:
    return Check(c.name, True, "dry run") if dry else Check(c.name, c.ok, c.evidence, c.detail, c.skipped, c.info)


def window_ms(kind: str) -> int:
    k = (kind or "").strip().lower()
    if k.endswith("h"):
        return int(float(k[:-1]) * HOUR_MS)
    if k.endswith("m"):
        return int(float(k[:-1]) * 60_000)
    raise ValueError(f"unknown window kind {kind!r}")


def iso_ms(ms: int) -> str:
    return dt.datetime.fromtimestamp(ms / 1000, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def merge_junctions(events, within_ms: int = JUNCTION_MERGE_MS) -> list:
    """Task 6.3 fix 1: [(ms, label)] of the session (cuts, restores, run range edges) -> [(first_ms, last_ms, labels)].
    An event within within_ms of the previous one is the same meeting point of backfilled and live points (the twin's
    cut, ingestion's gap start and the run's from lie seconds apart), so it is one junction, not two."""
    out: list = []
    for t, label in sorted(events):
        if out and t - out[-1][1] <= within_ms:
            lo, _, labels = out[-1]
            out[-1] = (lo, t, labels if label in labels.split(", ") else f"{labels}, {label}")
        else:
            out.append((t, t, label))
    return out


def bucket_counts(ours: dict, ot: dict, buckets: list, bucket_ms: int, grid_s: int = 5, tol: float = 0.03,
                  expect_ot_empty=(), name: str = "historian per bucket", junctions=()) -> Check:
    """ours / ot: {bucket_start: PV count} for the bucket starts `buckets` (1 h or 1 min). Our historian holds one
    sample per grid step (720/h, 12/min at 5 s), the OT side about 2400/h, 40/min. A bucket where the OT side is full
    (>= 80 % of its median) must hold every grid step; a partial OT bucket a proportional share. FAILS when: no bucket
    was checked; the OT side is empty in the range or in a bucket that is not an intended OT hole (no positive control:
    the twin's OT writes or the OT path are broken); a bucket is short; a bucket holds more than the grid (duplicates);
    an intended OT-hole bucket holds points (invented) or OT data (the hole is not there). Task 6.3 fix 1: a bucket may
    hold one point more per junction inside it (merge_junctions), where backfilled points (exact grid) meet live points
    (arrival jitter, off the grid); anything above still fails and names the junctions it allowed."""
    per = bucket_ms // 1000 // grid_s
    nz = sorted(ot.get(b, 0) for b in buckets if ot.get(b, 0) and b not in expect_ot_empty)
    full = nz[len(nz) // 2] if nz else 0
    problems = []
    if not buckets:
        problems.append("no bucket checked")
    elif not full:
        problems.append("the OT side has no data at all in the range")
    for b in buckets:
        o, got = ot.get(b, 0), ours.get(b, 0)
        if b in expect_ot_empty:
            if o:
                problems.append(f"{b}: the OT side holds {o} points inside the intended hole")
            if got:
                problems.append(f"{b}: {got} points inside the OT hole (invented)")
            continue
        if not o:
            problems.append(f"{b}: the OT side is empty")
            continue
        want = per if o >= 0.8 * full else min(per, round(per * o / full))
        if got < want * (1 - tol):
            problems.append(f"{b}: {got}/{want}")
        mine = [j for j in junctions if j[0] < b + bucket_ms and j[1] >= b]
        if got > per + len(mine):
            problems.append(f"{b}: {got} > {per + len(mine)} (duplicates" + (
                f"; {len(mine)} junction(s) allowed: " + ", ".join(f"{iso_ms(j[0])} {j[2]}" for j in mine) if mine else "")
                + ")")
    used = [j for j in junctions if any(j[0] < b + bucket_ms and j[1] >= b for b in buckets)]
    ev = (f"{len(buckets)} x {bucket_ms // 60_000} min, ours {sum(ours.get(b, 0) for b in buckets)} pts, "
          f"OT {sum(ot.get(b, 0) for b in buckets)} pts, {len(expect_ot_empty)} hole bucket(s)"
          + (f", {len(used)} junction(s) +1 each" if used else ""))
    return Check(name, not problems, ev, "; ".join(problems[:6]))


def hour_counts(ours: dict, ot: dict, hours: list, grid_s: int = 5, tol: float = 0.03, expect_ot_empty=(),
                name: str = "historian per hour", junctions=()) -> Check:
    return bucket_counts(ours, ot, hours, HOUR_MS, grid_s, tol, expect_ot_empty, name, junctions)


def probe_ok(probe: dict | None, name: str, partial: bool = False) -> Check | None:
    """A failing Kafka probe as a FAIL check, else None (C1: never an empty pass). Task 6.3 fix 6: partitions whose read
    timed out twice are no finding: INCOMPLETE naming them; with partial the caller judges the records read first (a hit
    there still fails) and then asks probe_timeouts."""
    if not probe or probe.get("error"):
        return Check(name, False, "", f"Kafka probe failed: {(probe or {}).get('error', 'no probe')}")
    if not probe.get("covered"):
        return Check(name, False, f"{len(probe.get('records') or [])} records", f"probe incomplete: {probe.get('detail')}")
    return None if partial else probe_timeouts(probe, name)


def probe_timeouts(probe: dict, name: str, read_note: str = "") -> Check | None:
    """INCOMPLETE (skipped) when a read timed out twice (lab.kafka_read timed_out: partition numbers, or the topic when
    kafka-get-offsets did), else None."""
    parts = probe.get("timed_out") or []
    if not parts:
        return None
    what = ", ".join(f"partition {p}" if isinstance(p, int) else str(p) for p in parts)
    return skipped(name, f"Kafka probe timed out twice on {what}, not read ({probe.get('timeout_detail') or 'timeout'})"
                         f"{read_note}")


def no_historical(probe: dict, name: str = "live topic carries no historical sample") -> Check:
    """probe: lab.kafka_read() of the live samples topic. A backfill sample carries "historical": true."""
    bad = probe_ok(probe, name, partial=True)
    if bad:
        return bad
    read = hist = 0
    for _, v in probe["records"]:
        read += 1
        try:
            hist += json.loads(v).get("historical") is True
        except (ValueError, AttributeError):
            continue
    late = None if hist else probe_timeouts(probe, name, f"; the other partitions: {read} records, 0 historical")
    return late or Check(name, read > 0 and hist == 0, f"{read} live records read, {hist} historical",
                         "" if read else "no live record read (is the live feed running?)")


def no_flushed_live(probe: dict, loops, cut_from: int, cut_to: int, skew_ms: int) -> tuple[Check, str]:
    """D3: after the restore, no live tuple of a drill loop may carry an event time inside the cut older than
    restore - past_skew_max_seconds (those old messages must take the backfill path). Positive control: live tuples
    of the drill loops after the restore were read. Returns the check and an observation (tuples inside the skew)."""
    name = "no flushed sample on the live topic"
    bad = probe_ok(probe, name, partial=True)
    if bad:
        return bad, ""
    leaked = inside = fresh = 0
    for _, v in probe["records"]:
        try:
            r = json.loads(v)
        except ValueError:
            continue
        if r.get("loop_id") not in loops:
            continue
        t = int(r.get("event_ts_ms") or 0)
        if cut_from + 10_000 <= t < cut_to - skew_ms:
            leaked += 1
        elif cut_to - skew_ms <= t < cut_to:
            inside += 1
        elif t >= cut_to:
            fresh += 1
    ok = fresh > 0 and leaked == 0
    observed = f"{inside} tuples inside the {skew_ms // 1000} s skew went live (by design)"
    late = None if leaked else probe_timeouts(probe, name, f"; the other partitions: {leaked} old, {fresh} fresh tuples")
    return (late or Check(name, ok, f"{leaked} old tuples live, {fresh} fresh tuples after the restore",
                          "" if fresh else "no live tuple of the drill loops after the restore"), observed)


def no_second_live_row(dupes: list, name: str = "no second live row for any window") -> Check:
    return Check(name, not dupes, f"{len(dupes)} windows with two or more LIVE rows",
                 "; ".join(f"{d[0]} {d[1]} {d[2]} x{d[3]}" for d in dupes[:5]))


def _get(d, *path, default=None):
    for p in path:
        if not isinstance(d, dict) or p not in d:
            return default
        d = d[p]
    return d


def grown(after, before):
    """How much a process-lifetime counter grew. A value below the baseline means the service restarted (D6): the
    counter started again from 0, so everything it holds now is new (fix round 2, R2)."""
    return after - before if after >= before else after


def health_counters(cplm_before, cplm_after, ing_before, ing_after) -> Check:
    """cplm-api /health: status Healthy (Degraded also covers a split CPLM consumer group); consumers.results.backfill
    failed / droppedNoRun / historyFailed and backfill.counters.topicGuardDrops unchanged. ingestion /health: Healthy;
    lateRouting.outcomes too_old / buffer_full and backfill.otReaderRetries.exhausted unchanged; no part error."""
    problems, ev = [], []
    if _get(cplm_after, "status") != "Healthy":
        problems.append(f"cplm-api {_get(cplm_after, 'status')}")
    for label, path in (("failed", ("consumers", "results", "backfill", "failed")),
                        ("droppedNoRun", ("consumers", "results", "backfill", "droppedNoRun")),
                        ("historyFailed", ("consumers", "results", "backfill", "historyFailed")),
                        ("topicGuardDrops", ("backfill", "counters", "topicGuardDrops"))):
        a, b = _get(cplm_after, *path), _get(cplm_before, *path, default=0) or 0
        if a is None:
            problems.append(f"cplm-api /health has no {'.'.join(path)}")
        else:
            d = grown(a, b)
            ev.append(f"{label} +{d}")
            if d:
                problems.append(f"cplm-api {label} +{d}")
    if _get(ing_after, "status") != "Healthy":
        problems.append(f"ingestion {_get(ing_after, 'status')}")
    for label, path in (("too_old", ("lateRouting", "outcomes", "too_old")),
                        ("buffer_full", ("lateRouting", "outcomes", "buffer_full")),
                        ("otReadsExhausted", ("backfill", "otReaderRetries", "exhausted"))):
        a, b = _get(ing_after, *path), _get(ing_before, *path, default=0) or 0
        if a is None:
            problems.append(f"ingestion /health has no {'.'.join(path)}")
        else:
            d = grown(a, b)
            ev.append(f"{label} +{d:g}")
            if d:
                problems.append(f"ingestion {label} +{d:g}")
    for part in ("backfill", "lateRouting", "gaps"):
        if _get(ing_after, part, "error"):
            problems.append(f"ingestion {part}.error {_get(ing_after, part, 'error')}")
    return Check("backfill counters on /health", not problems, ", ".join(ev), "; ".join(problems))


def disk_free(free_gb: dict, min_gb: float = 10.0) -> Check:
    low = {d: round(g, 1) for d, g in free_gb.items() if g < min_gb}
    return Check("free disk space", bool(free_gb) and not low, ", ".join(f"{d} {g:.1f} GB" for d, g in free_gb.items()),
                 f"below {min_gb} GB: {low}" if low else ("" if free_gb else "no drive read"))


def flink_unaffected(before: dict, after: dict, since_ms: int, allow_restart: bool = False) -> Check:
    """before/after: {job name: {jid, state, numRestarts, restarting_ts, exceptions: [ts]}} (lab.flink_job_states).
    A failover keeps the job id and start time, so a restart is: a new job id, numRestarts up, RESTARTING entered
    after the drill start, or an exception in the job's history after the drill start."""
    problems, ev = [], []
    for n in WATCHED_JOBS:
        a, b = after.get(n), before.get(n)
        if not a or a.get("state") != "RUNNING":
            problems.append(f"{n} not RUNNING")
            continue
        if a.get("numRestarts") is None:
            problems.append(f"{n}: restart count not readable")
            continue
        why = []
        if not b or a.get("jid") != b.get("jid"):
            why.append("new job id")
        elif a["numRestarts"] > (b.get("numRestarts") or 0):
            why.append(f"{a['numRestarts'] - (b.get('numRestarts') or 0)} restart(s)")
        if (a.get("restarting_ts") or 0) >= since_ms:
            why.append("RESTARTING during the drill")
        errs = [t for t in a.get("exceptions") or [] if t >= since_ms]
        if errs:
            why.append(f"{len(errs)} exception(s)")
        ev.append(f"{n.split(' - ')[-1]}: RUNNING{' (' + ', '.join(why) + ')' if why else ''}")
        if why and not allow_restart:
            problems.append(f"{n}: {', '.join(why)}")
    return Check("Short and Response jobs unaffected", not problems, "; ".join(ev), "; ".join(problems))


def run_state(run: dict | None, want: str = "DONE", note: str | None = None, name: str = "backfill run",
              min_published: int = 0) -> Check:
    if not run:
        return Check(name, False, "", "no run found")
    published = run.get("publishedCount") or 0
    ok = run.get("state") == want and (note is None or (run.get("error") or "") == note) and published >= min_published
    ev = (f"{run.get('backfillId')} {run.get('trigger')} {run.get('mode')} {run.get('state')} read {run.get('readCount')} "
          f"published {published} skipped {run.get('skippedCount')} results {run.get('resultsUpdated')} days "
          f"{run.get('daysUpdated')}")
    return Check(name, ok, ev, "" if ok else f"want {want}{' / ' + note if note else ''}"
                 f"{f' / published >= {min_published}' if min_published else ''}; error: {run.get('error')}")


def recalculated(subs: list, stamped: int, revised: int, name: str = "recalculated") -> Check:
    """subs: (id, state, manifest) of the backfill's submissions, queue markers excluded. At least one FINISHED, none
    left unfinished, and result rows written (stamped with its ids) or revisions kept."""
    finished = [s for s in subs if s[1] == "FINISHED"]
    ok = bool(finished) and all(s[1] == "FINISHED" for s in subs) and stamped + revised > 0
    return Check(name, ok, f"{len(subs)} submission(s) {sorted({s[1] for s in subs})}, {stamped} rows stamped, "
                 f"{revised} revisions", "" if ok else "no finished recalculation with written results")


def canonical_gates(gates) -> str:
    """Mirror of cplm-api BackfillGateRule.CanonicalGates."""
    if isinstance(gates, str):
        try:
            gates = json.loads(gates)
        except ValueError:
            return ""
    if not isinstance(gates, dict):
        return ""
    return ";".join(f"{k}={v if isinstance(v, str) else json.dumps(v, separators=(',', ':'))}"
                    for k, v in sorted(gates.items()))


def gate_equality(recalc: list, live: dict, revised: dict, expected: set) -> Check:
    """D8. recalc: BACKFILL records from the topic; live: {(loop, kind, end): (diagnosis, gates)} stored LIVE rows;
    revised: the revision's OLD values for windows this run replaced; expected: the live windows the run had to
    recalculate (all of them must be in recalc - else the probe or the run missed some)."""
    got = {(r.get("loop_id"), r.get("window_kind"), int(r.get("windowEndMs") or 0)): r for r in recalc}
    missing = expected - set(got)
    diffs = []
    for key in sorted(expected & set(got)):
        ref = revised.get(key) or live.get(key)
        r = got[key]
        a, b = (r.get("diagnosis"), canonical_gates(r.get("gates"))), (ref[0], canonical_gates(ref[1]))
        if a != b:
            diffs.append(f"{key[0]} {key[1]} {key[2]}: live {b[0]} / recalculated {a[0]}" + ("" if a[1] == b[1] else " (gates)"))
    ok = bool(expected) and not missing and not diffs
    return Check("recalculated windows equal the live ones", ok,
                 f"{len(expected)} live windows, {len(expected & set(got))} recalculated read, {len(diffs)} differ",
                 "; ".join(diffs[:8]) + (f" missing {len(missing)}: {sorted(missing)[:3]}" if missing else "")
                 + ("" if expected else "no live window to compare"))


def coverage(window_end_ms: int, kind: str, holes: list) -> float:
    span = window_ms(kind)
    start = window_end_ms - span
    return 1.0 - sum(max(0, min(b, window_end_ms) - max(a, start)) for a, b in holes) / span


def stays_incomplete(rows: list, holes: list, loops, kinds=FUSED_KINDS) -> Check:
    """D4 first run. rows: newest (loop, kind, end, diagnosis) overlapping the OT hole. Below 95 % coverage a window
    must stay INSUFFICIENT_DATA, at or above it must have a result. Positive control: every loop has a window below
    95 % of every fused kind (else the hole was too short to test anything)."""
    wrong, low = [], set()
    for loop, kind, end, diag in rows:
        below = coverage(end, kind, holes) < COMPLETE_SHARE
        if below:
            low.add((loop, kind))
        if below != (diag == INCOMPLETE):
            wrong.append(f"{loop} {kind} {end} cov {coverage(end, kind, holes):.3f} -> {diag}")
    absent = [(lp, k) for lp in loops for k in kinds if (lp, k) not in low]
    n_low = sum(1 for r in rows if coverage(r[2], r[1], holes) < COMPLETE_SHARE)
    return Check("windows under 95 % stay Not enough data", not wrong and not absent,
                 f"{len(rows)} windows over the hole, {n_low} below 95 %",
                 "; ".join(wrong[:5]) + (f" no window below 95 % for {absent[:4]}" if absent else ""))


def all_recalculated(rows: list, ids, loops, holes: list, name: str, kinds=FUSED_KINDS) -> Check:
    """D2 / D4 second run: rows = newest (loop, kind, end, diagnosis, analysis_run_id) of EVERY window covering the
    holes up to the run's last mark. A window below 95 % coverage (it showed "Not enough data") must now have a result
    AND carry one of the run's ids; a window at or above 95 % must have a result. Positive control: every loop has a
    window below 95 % of every fused kind."""
    ids, bad, low = set(ids), [], set()
    for loop, kind, end, diag, rid in rows:
        below = coverage(end, kind, holes) < COMPLETE_SHARE
        if below:
            low.add((loop, kind))
        if diag == INCOMPLETE or (below and rid not in ids):
            bad.append(f"{loop} {kind} {end} {diag} run {rid}")
    absent = [(lp, k) for lp in loops for k in kinds if (lp, k) not in low]
    return Check(name, bool(ids) and not bad and not absent,
                 f"{len(rows)} windows, {sum(1 for r in rows if coverage(r[2], r[1], holes) < COMPLETE_SHARE)} below 95 %, "
                 f"{len(bad)} not recalculated to a result",
                 "; ".join(bad[:5]) + (f" no window below 95 % for {absent[:4]}" if absent else "")
                 + ("" if ids else " no run id"))


def only_loop(subs: list, stamped_loops: set, revision_loops: set, loop: str, all_loops) -> Check:
    """D5: the recalculation ran (a FINISHED submission), touched the cut loop, and no other drill loop."""
    named = set()
    for s in subs:
        named |= set(s[2].get("backfill_loop_ids") or []) | set(s[2].get("loop_ids") or [])
    touched = stamped_loops | revision_loops
    others = (named | touched) & (set(all_loops) - {loop})
    ok = any(s[1] == "FINISHED" for s in subs) and loop in touched and not others
    return Check("only that loop loaded and recalculated", ok,
                 f"submissions name {sorted(named)}, results written for {sorted(touched)}",
                 "" if ok else (f"other loops recalculated: {sorted(others)}" if others else "the cut loop was not recalculated"))


def no_live_marks(live_results: list, stamped: int) -> Check:
    """D7: the recalculation wrote windows for the cut (positive control), and no LIVE row without a run id written
    during the cut carries a result."""
    bad = [r for r in live_results if r[3] != INCOMPLETE]
    return Check("no live marks fire from backfill data", stamped > 0 and not bad,
                 f"{stamped} recalculated rows, {len(live_results)} live rows written during the cut",
                 "; ".join(f"{r[0]} {r[1]} {r[2]} {r[3]}" for r in bad[:5]) or ("" if stamped else "nothing recalculated"))


def kpi_restored(before: dict, after: dict, run_start_ms: int, days_updated, pending: set, want_days: int = 2) -> Check:
    """D1: before/after = {day: computed_at_ms} of KPI days that already existed when the run started (a first-time store
    of a just-ended day is not counted). The run's days_updated >= want_days, at least that many of those days stored
    again after the run start, and no invalidation left for them."""
    restored = sorted(d for d in before if after.get(d, 0) >= run_start_ms)
    left = sorted(set(restored) & pending)
    ok = (days_updated or 0) >= want_days and len(restored) >= (days_updated or 0) and not left
    return Check("2 plant days of KPIs stored again", ok, f"run days_updated {days_updated}, re-stored {restored}",
                 "" if ok else (f"still invalid {left}" if left else "fewer days re-stored than the run updated"))


def at_most_one_revision(counts: list) -> Check:
    """D6. Task 6.3 fix 4: 0 windows revised (the recalculation replaced no earlier row) leaves nothing to compare: no
    positive control, so INCOMPLETE with that reason, never PASS and never FAIL."""
    name = "repeated recalculation gives the same result"
    if not counts:
        return skipped(name, "no revision to compare: 0 windows revised (the recalculation replaced no earlier row)")
    bad = [c for c in counts if c[3] > 1]
    return Check(name, not bad, f"{len(counts)} windows revised, {len(bad)} more than once",
                 "; ".join(str(b) for b in bad[:5]))


def verdict(checks: list, error: str | None = None, info: bool = False) -> tuple[str, str]:
    """('PASS' | 'FAIL' | 'INCOMPLETE' | 'INFO', detail). INFO is an observation-only drill (D3b)."""
    if info:
        return ("INCOMPLETE", error) if error else ("INFO", "")
    failed = [c for c in checks if not c.ok]
    if error or failed or not checks:
        parts = ([error] if error else []) + [f"{c.name}: {c.detail or c.evidence}" for c in failed]
        return "FAIL", " | ".join(parts) or "no check ran"
    skips = [c for c in checks if c.skipped]
    if skips:
        return "INCOMPLETE", " | ".join(f"{c.name}: {c.detail}" for c in skips)
    return "PASS", ""
