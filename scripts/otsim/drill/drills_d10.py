"""CHG-237 (task 6.1i) - drill D10, plant-scale backfill and recalculation (LAB ONLY, never shipped). Plant timings only.

Marun's commonest case is a plant-wide MQTT outage: one automatic run for every loop of the source (about 161), and with no
bundles one recalculation job holds every loop. D1 gave 3.6 min for 1 loop and 7-13 min for 6 (72.5 h read per job), so 161
loops in one job could take 80 min to 5.4 h against Cplm:Backfill:JobTimeoutMinutes = 180. D10 measures it:
  1. refusals + preconditions (the fast profile, device nodes that differ, a range over the drill loops' days, a historian
     that already holds the range) - INCOMPLETE, nothing written;
  2. the OT history of the scale loops over --range, per loop-day with the twin's history writer, the IoTDB old gen read
     between batches (pause above 2.0 GB, stop above 2.5 GB), a positive control on 10 loops;
  3. the preview, then ONE manual run (RECALCULATE_ALL) of every scale loop;
  4. a sample a minute into a CSV, the projection every 5 minutes (a warning past the job timeout, nothing is cancelled);
  5. the checks and one row with the timings, the per-loop slope and the 161-loop extrapolation.
"""
from __future__ import annotations

import os
import tempfile

import checks as ck
import d10_lab as dl
import d10_math as dm
from d10_monitor import Monitor
from ctx import END_STATES, iso, parse_iso
from drills import MIN, hour_ceil, hour_floor
from lab import LabError

SAMPLE_MS, POLL_S = 60_000, 15.0
MAX_PAUSE_MIN = 60
SCALE_ARGS_HELP = "--scale-loops-csv FILE --range FROM TO"


def inputs(ctx):
    """(scale loops, (from, to), note). A dry run without inputs plans with 160 placeholder loops and the last 4 days."""
    cfg = ctx.cfg
    path, window = getattr(cfg, "scale_loops_csv", None), getattr(cfg, "d10_range", None)
    loops = dm.read_loops_csv(open(path, encoding="utf-8-sig").read()) if path and os.path.exists(path) else []
    note = ""
    if ctx.lab.dry and not loops:
        loops, note = [f"SCALE{n:03d}" for n in range(1, 161)], "placeholder loops (no --scale-loops-csv in a dry run)"
    if ctx.lab.dry and not window:
        now = ctx.lab.now_ms()
        window, note = (now - 4 * dm.DAY, now - dm.DAY), note + "; placeholder range (no --range)"
    return loops, window, note


def drill_ranges(ctx, drill_loops) -> list:
    out = [tuple(ctx.cfg.downtime)] if getattr(ctx.cfg, "downtime", None) else []
    _, rows = ctx.lab.api("GET", "/api/ingestion/backfills", dry_value=[])
    for r in rows or []:
        if set(r.get("loopIds") or []) & set(drill_loops) and r.get("fromUtc") and r.get("toUtc"):
            out.append((parse_iso(r["fromUtc"]), parse_iso(r["toUtc"])))
    return out


def held_counts(ctx, loops, f, t) -> dict:
    """Points our historian holds per scale loop in [from, to); a loop never written holds none."""
    out = {}
    for lp in loops:
        try:
            out[lp] = ctx.ours_between(lp, f, t)
        except LabError as e:
            if "not exist" not in str(e).lower():
                raise
            out[lp] = 0
    return out


def open_gap_rows(ctx, loops, f, t) -> list:
    """I3: CLOSED / WAITING / LOADING register rows that overlap [from, to) and belong to a scale loop or to the whole source
    (the scheduler would start its own AUTO run for them once D10 puts OT data there)."""
    _, rows = ctx.lab.api("GET", "/api/ingestion/gaps?state=CLOSED,WAITING,LOADING", dry_value=[])
    mine, out = set(loops), []
    for g in rows or []:
        end = parse_iso(g["endUtc"]) if g.get("endUtc") else t
        if (g.get("loopId") in mine or g.get("loopId") is None) and parse_iso(g["startUtc"]) < t and end > f:
            out.append(f"{g.get('state')} {g.get('gapId')} {g.get('loopId') or 'source-wide'} {g.get('startUtc')}")
    return out


def scale_args(ctx) -> list:
    """The twin's own history arguments, with the scale loops' CSV (its specs hold the scale loops)."""
    a = ctx.twin_args()
    a[a.index("--loops-csv") + 1] = ctx.cfg.scale_loops_csv or "<scale-loops.csv>"
    return a


def write_history(ctx, loops, f, t, metrics_url) -> str | None:
    """OT history per loop-day; None when written, else the reason it stopped (INCOMPLETE)."""
    batches = dm.history_batches(loops, f, t)
    per_loop = max(1, len(batches) // max(1, len(loops)))
    args, paused, unknown = scale_args(ctx), 0.0, 0
    for i, (loop, a, b) in enumerate(batches):
        while not ctx.lab.dry or i < 3:                     # a dry run shows the first three batches only
            gb, stop = dl.old_gen_gb(ctx.lab, metrics_url), dm.disk_stop(ctx.lab.disk_free_gb(), ctx.cfg.min_free_gb)
            state = dm.oldgen_state(gb)
            unknown = unknown + 1 if state == "unknown" and not ctx.lab.dry else 0
            if stop:
                return f"{stop} after {i} of {len(batches)} batches"
            if state == "stop" or unknown >= 3:
                return (f"IoTDB old gen {gb:.2f} GB is above {dm.OLD_GEN_STOP_GB} GB" if state == "stop" else
                        "the IoTDB old-gen probe is unreadable") + f" after {i} of {len(batches)} batches"
            if state != "pause":
                break
            if paused > MAX_PAUSE_MIN:
                return f"IoTDB old gen stayed above {dm.OLD_GEN_PAUSE_GB} GB for {MAX_PAUSE_MIN} min ({gb:.2f} GB)"
            ctx.log(f"IoTDB old gen {gb:.2f} GB above {dm.OLD_GEN_PAUSE_GB} GB: pausing the history write 30 s")
            ctx.lab.sleep(30)
            paused += 0.5
        if not ctx.lab.dry or i < 3:                       # a dry run shows the first three calls, then counts
            ctx.lab.twin("history", *args, "--loops", loop, "--from", iso(a), "--to", iso(b), "--i-am-on-the-lab")
        if (i + 1) % per_loop == 0 and ((i + 1) // per_loop) % 10 == 0:
            ctx.log(f"OT history: {(i + 1) // per_loop} of {len(loops)} loops written")
    if ctx.lab.dry:
        ctx.log(f"[dry-run] {len(batches) - 3} more history call(s) not shown")
    ctx._ot_devices = None                                  # the devices were created just now
    return None


def ot_control(ctx, sample, f, t) -> ck.Check:
    h0, h1 = hour_ceil(f), hour_floor(t)
    hours = list(range(h0, h1, dm.HOUR))
    bad = []
    for lp in sample:
        counts = ctx._counts(f"SELECT count(PV) FROM {ctx.ot_device(lp)} GROUP BY ([{h0}, {h1}), 1h)", missing_ok=False)
        bad += [f"{lp} {p}" for p in dm.ot_hour_problems(counts, hours)]
    return ck.Check("OT history written: every sampled hour holds 95 % of the expected PV", bool(sample) and bool(hours)
                    and not bad, f"{len(sample)} loops spread over the list, {len(hours)} full hours each",
                    "; ".join(bad[:5]) or ("" if sample and hours else "no loop or no full hour to check"))


def preview_totals(ctx, loops, f, t) -> tuple:
    body = {"dataSourceId": ctx.ds_id, "loopIds": list(loops), "fromUtc": iso(f), "toUtc": iso(t)}
    try:
        st, data = ctx.lab.api("POST", "/api/ingestion/backfills/preview", body, dry_value={"loops": [], "skipped": []},
                               timeout=900)
    except LabError as e:                                   # M2: a gateway or read timeout: the written history stays
        return None, str(e), 0, []
    hours = [h for lp in (data or {}).get("loops") or [] for h in lp.get("hours") or []]
    return st, sum(h.get("onOt", 0) for h in hours), sum(h.get("toLoad", 0) for h in hours), (data or {}).get("skipped") or []


def watch(ctx, mon: Monitor, bid: str, limit_min: float) -> tuple:
    """Polls the run every 15 s, samples every minute. (run, parts, {state: first seen ms}, stop reason or None)."""
    seen, last, deadline = {}, 0, ctx.lab.now_ms() + limit_min * MIN
    parts: list = []
    while True:
        now = ctx.lab.now_ms()
        run = ctx.run(bid) or {}
        seen.setdefault(run.get("state"), now)
        if now - last >= SAMPLE_MS or run.get("state") in END_STATES or ctx.lab.dry:
            last, parts = now, dl.part_rows(ctx, bid)
            row = mon.sample(run, parts)
            old = dm.oldgen_state(row.get("iotdb_old_gen_gb"))
            if old == "stop":                                # I1: the same 2.5 GB rule as the history write
                return run, parts, seen, (f"IoTDB old gen {row['iotdb_old_gen_gb']:.2f} GB is above {dm.OLD_GEN_STOP_GB} GB: "
                                          "the run is still going; the harness cancels nothing")
            stop = dm.disk_stop(ctx.lab.disk_free_gb(), ctx.cfg.min_free_gb)
            if stop:
                return run, parts, seen, f"{stop}: the run is still going; the harness cancels nothing"
            mon.project(parts, now, force=ctx.lab.dry)
        if run.get("state") in END_STATES or ctx.lab.dry:
            return run, parts, seen, None
        if now > deadline:
            return run, parts, seen, f"the run is still {run.get('state')} after {limit_min:g} min (watch stopped; the run goes on)"
        ctx.lab.sleep(POLL_S)


def run_checks(ctx, res, bid, run, parts, loops, f, t, mon: Monitor, timeout_min: float) -> None:
    res.checks.append(ck.run_state(run, min_published=1))
    if (run or {}).get("state") == "FAILED":
        mins = sum(p["minutes"] or 0 for p in parts)
        res.checks[-1].detail += f" (FAILED; recalculation parts ran {mins:.1f} min before it)"
    cancelled = [p for p in parts if dm.cancelled_by_timeout(p)]
    res.checks.append(ck.Check("no recalculation part cancelled by the job timeout", bool(parts) and not cancelled,
                               dm.parts_text(parts), "; ".join(f"seg {p['segment']}/chunk {p['chunk']} cancelled after "
                               f"{p['minutes']} min (limit {timeout_min:g} min): {p['error']}" for p in cancelled)
                               or ("" if parts else "no recalculation part was written")))
    sample = dm.spread(loops, 10)
    res.checks += [ctx.hour_check(lp, hour_floor(f), hour_ceil(t)) for lp in sample]
    totals = held_counts(ctx, loops, f, t)
    grid, got = max(1, (t - f) // 5000) * len(loops), sum(totals.values())
    res.checks.append(ck.Check("historian totals, all loops: at least 99 % of the grid", bool(loops) and got >= dm.HISTORIAN_SHARE * grid,
                               f"{got} points of {grid} ({got / grid:.2%}) over {len(loops)} loops; run published "
                               f"{(run or {}).get('publishedCount')}", f"under {dm.HISTORIAN_SHARE:.0%} of the grid"))
    chk, subs, ids, stamped, revs = ctx.recalc_check(bid, loops)
    res.checks.append(chk)
    res.checks.append(dm.stamped_summary(stamped, parts, f, t))
    lines = dl.jobmanager_lines(ctx.lab, mon.started_ms) if mon.events else []
    res.checks.append(ck.Check("no live-job restart, no SUSPENDED state during the run", bool(mon.baseline) and not mon.events,
                               f"{len(mon.baseline)} live jobs watched over {mon.samples} samples",
                               "; ".join(mon.events[:5]) + (" | JobManager: " + " // ".join(lines) if lines else "")
                               if mon.events else "no live Flink job was RUNNING before the run: nothing to watch"))
    low = dm.disk_stop(mon.disk_min, ctx.cfg.min_free_gb)
    res.checks.append(ck.Check("free disk above the limit throughout", bool(mon.disk_min) and not low,
                               ", ".join(f"{d} lowest {g:.1f} GB" for d, g in mon.disk_min.items()), low or "no drive read"))


def times_text(seen: dict, parts: list, done_ms: int) -> str:
    def gap(a, b):
        return "?" if a is None or b is None else f"{(b - a) / dm.MIN:.1f} min"
    rec = [p for p in parts if p["finished"]]
    first = min((p["created"] for p in parts), default=None)
    last = max((p["finished"] for p in rec), default=None)
    load = gap(seen.get("LOADING"), seen.get("VERIFYING"))
    verify = gap(seen.get("VERIFYING"), seen.get("RECALCULATING") or first)
    return (f"load {load}, verify {verify} (read from state changes seen every {POLL_S:g} s), recalculation {gap(first, last)} "
            f"in {len(parts)} part(s), total {gap(min(seen.values(), default=None), done_ms)}")


def d10(ctx, res):
    cfg = ctx.cfg
    loops, window, note = inputs(ctx)
    drill = ctx.twin_loops()
    from plant_layout import safe_node
    rate = (getattr(cfg, "timing", None) or {}).get("Backfill:MaxSamplesPerSecond")
    no = dm.refusals(cfg.profile, rate, loops, drill, ctx.extras, window, ctx.lab.now_ms(), drill_ranges(ctx, drill), safe_node)
    if no:
        res.checks.append(ck.skipped("precondition: D10 inputs", " | ".join(no) + f". Usage: {SCALE_ARGS_HELP}"))
        return
    f, t = window
    ctx.ot_source()
    ctx.loops = loops
    held = dm.held_problems(held_counts(ctx, loops, f, t), f, t)
    if held:
        res.checks.append(ck.skipped("precondition: our historian holds under 1 % of the grid for every scale loop",
                                     f"{len(held)} loop(s): {'; '.join(held[:4])}. Use another range or other loops; the "
                                     "live extras' data starts at the twin restart, so the range must end before it"))
        return
    batches = dm.history_batches(loops, f, t)
    est_marks = (t - f) // dm.MARK_MS
    plan = (f"{len(loops)} loops, {iso(f)} .. {iso(t)} ({(t - f) / dm.HOUR:.1f} h), {len(batches)} history batches (loop-days), "
            f"about {dm.expected_points(len(loops), f, t)} OT points, about {dm.expected_gate_rows(len(loops), est_marks)} "
            f"gate rows ({len(loops)} x ~{est_marks} marks x 2 kinds, plus the marks after the range up to the live grace)")
    ctx.log("D10 plan: " + plan + (f" [{note}]" if note else ""))
    res.evidence.append(f"loops {len(loops)}, range {iso(f)} .. {iso(t)}; plan: {plan}")
    taken = open_gap_rows(ctx, loops, f, t)   # task 6.3 fix round 1: the API precondition before the metrics-page probe
    if taken:
        res.checks.append(ck.skipped("precondition: no waiting gap row of a scale loop overlaps the range",
                                     f"{len(taken)} row(s): {'; '.join(taken[:4])}. The automatic scheduler could start its own "
                                     "run for them while D10 runs; dismiss them (POST /api/ingestion/gaps/{id}/dismiss) or "
                                     "use a range older than Gaps:AutoMaxAgeHours. Nothing was written"))
        return
    metrics = getattr(cfg, "iotdb_metrics", "http://127.0.0.1:9091/metrics")
    if not ctx.lab.dry and dl.old_gen_gb(ctx.lab, metrics) is None:
        res.checks.append(ck.skipped("precondition: the IoTDB old-gen probe", f"{metrics} gives no old-generation series; "
                                     "nothing was written (--iotdb-metrics)"))
        return
    t_hist = ctx.lab.now_ms()
    stopped = write_history(ctx, loops, f, t, metrics)
    if stopped:
        res.checks.append(ck.skipped("OT history write", f"stopped: {stopped}. Written history stays (an idempotent rewrite "
                                     "of the same timestamps); run D10 again to continue"))
        return
    res.checks.append(ot_control(ctx, dm.spread(loops, 10), f, t))
    st, on_ot, to_load, skipped = preview_totals(ctx, loops, f, t)
    if st is None:
        res.checks.append(ck.skipped("preview", f"the preview did not answer ({on_ot}); nothing was started. The OT history "
                                     "stays: run D10 again"))
        return
    res.checks.append(ck.Check("preview reads the OT side for every scale loop", st == 200 and on_ot > 0 and not skipped,
                               f"onOt {on_ot}, toLoad {to_load}, skipped {len(skipped)}",
                               f"status {st}; skipped {skipped[:3]}" if skipped or st != 200 else "onOt is 0"))
    load_ms = ctx.lab.now_ms() - t_hist
    timeout_min, tnote = dl.job_timeout_min(ctx.lab)
    ctx.log(f"Cplm:Backfill:JobTimeoutMinutes = {timeout_min:g} ({tnote})")
    out_dir = getattr(cfg, "d10_out_dir", None) or tempfile.gettempdir()
    stamp = iso(ctx.lab.now_ms())[:19].replace(":", "")
    mon = Monitor(ctx, "", os.path.join(out_dir, f"d10-{stamp}.csv"), metrics, timeout_min)
    bid = ctx.start_backfill(f, t, loops)
    mon.bid = bid
    run, parts, seen, stop = watch(ctx, mon, bid, getattr(cfg, "d10_run_timeout_min", 480))
    done = ctx.lab.now_ms()
    if stop:
        res.checks.append(ck.skipped("D10 watch", stop))
        res.evidence.append(f"run {bid} not judged; CSV {mon.csv_path}")
        return
    run_checks(ctx, res, bid, run, parts, loops, f, t, mon, timeout_min)
    mon.sample(run or {}, parts)
    sl = dm.slope(parts)
    res.evidence += [
        f"run {bid} MANUAL {(run or {}).get('mode')}: OT history write + preview {load_ms / dm.MIN:.1f} min; preview onOt "
        f"{on_ot} toLoad {to_load}",
        times_text(seen, parts, done), f"parts: {dm.parts_text(parts)}",
        f"loop batches: {len(parts)} part(s) of {dm.batch_sizes(parts)} loops, Cplm:Backfill:MaxLoopsPerJob {dm.limit_text(parts)} "
        "(MANUAL run: every loop is announced)", mon.summary(),
        f"per-loop job cost: {sl['per_loop']} min per loop ({sl['method']}, each part over its own loop count); one job of 161 loops: about {sl['at_161']} min "
        f"against the job timeout {timeout_min:g} min",
        f"disk free after: {', '.join(f'{d} {g:.1f} GB' for d, g in ctx.lab.disk_free_gb().items())}"]
