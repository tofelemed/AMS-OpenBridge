"""CHG-237 (task 6.1c) - checks added with the fast profile (LAB ONLY): the per-minute historian check derived from the
OT timestamps (fast fix F4) and the Flink check outside D6's planned restart (fast fix F1). Pure functions."""
from __future__ import annotations

from bisect import bisect_right

from checks import Check, flink_unaffected, iso_ms
from checks_session import unplanned_times

MINUTE = 60_000


def grid_join(ot_ts: list, from_ms: int, to_ms: int, grid_ms: int = 5000) -> list:
    """The historian timestamps ingestion's joiner makes from OT samples at ot_ts (sorted) for [from, to): at every grid
    boundary it publishes the newest member time at or before it, and skips a boundary that saw nothing new
    (LoopJoiner.Tick: sourceTs <= LastEmittedTsMs -> skip; BackfillJoiner steps every boundary). The twin stores SP,
    OP and MODE only at PV instants, so the PV times are the member times."""
    if not ot_ts:
        return []
    first = -(-from_ms // grid_ms) * grid_ms                       # the first boundary >= from
    k = bisect_right(ot_ts, first - grid_ms) - 1                   # the prior boundary seeds "last emitted"
    last = ot_ts[k] if k >= 0 else -1
    out, b = [], first
    end = -(-to_ms // grid_ms) * grid_ms
    while b <= end:
        k = bisect_right(ot_ts, b) - 1
        if k >= 0 and ot_ts[k] > last:
            last = ot_ts[k]
            if from_ms <= last < to_ms:
                out.append(last)
        b += grid_ms
    return out


def per_minute(ts: list) -> dict:
    out: dict = {}
    for t in ts:
        out[t - t % MINUTE] = out.get(t - t % MINUTE, 0) + 1
    return out


def minute_counts(ours: dict, ot_ts: list, buckets: list, edges=(), expect_ot_empty=(), min_hole_buckets: int = 0,
                  grid_s: int = 5, name: str = "historian per minute", info_buckets=()) -> Check:
    """ours: {minute: our PV count}. ot_ts: the OT PV timestamps (sorted) from a little before the first bucket.
    Each minute must hold exactly the points the joiner makes from the OT samples stored for it (grid_join), no tolerance
    inside the range; one point either way only on an `edges` minute, where live and backfilled points meet and the live
    joiner stamps by its own clock. Minutes wholly inside an intended OT hole hold no OT point and no point of ours, and
    there must be at least min_hole_buckets of them (the hole is real). info_buckets are only reported (a boundary
    minute whose later samples took the live path, N1 / N4). FAILS on no bucket or no OT data at all."""
    if not buckets:
        return Check(name, False, "", "no minute checked")
    lo, hi = buckets[0], buckets[-1] + MINUTE
    want = per_minute(grid_join(ot_ts, lo, hi, grid_s * 1000))
    ot = per_minute([t for t in ot_ts if lo <= t < hi])
    problems = [] if any(ot.values()) else ["the OT side has no data at all in the range"]
    holes = [b for b in buckets if b in expect_ot_empty]
    if len(holes) < min_hole_buckets:
        problems.append(f"only {len(holes)} minute(s) inside the OT hole, want >= {min_hole_buckets}")
    info = [f"{b}: ours {ours.get(b, 0)} / joined {want.get(b, 0)}" for b in buckets if b in info_buckets]
    for b in buckets:
        got, w, o = ours.get(b, 0), want.get(b, 0), ot.get(b, 0)
        if b in info_buckets:
            continue
        if b in expect_ot_empty:
            if o or got:
                problems.append(f"{b}: inside the OT hole, OT {o} / ours {got} (want 0 / 0)")
            continue
        if not o:
            problems.append(f"{b}: the OT side is empty")
            continue
        slack = 1 if b in edges else 0
        if not (w - slack <= got <= w + slack):
            problems.append(f"{b}: {got} points, the OT samples give {w}")
    ev = (f"{len(buckets)} minutes on a {grid_s} s grid, ours {sum(ours.get(b, 0) for b in buckets)} / joined from OT "
          f"{sum(want.values())} pts, {len(holes)} hole minute(s)" + (f"; INFO boundary minute(s) {info}" if info else ""))
    return Check(name, not problems, ev, "; ".join(problems[:6]))


def live_unchanged(before: dict, after: dict, ot_ts: list, buckets: list, name: str) -> Check:
    """N2: minutes a loop got only LIVE are judged by staying unchanged: the same historian count per minute right after
    the cut and after the backfill (the backfill must not touch them), every minute holding live points and OT samples.
    No model of the live joiner's arrival-time cutoff is needed, and there is no tolerance."""
    ot = per_minute(ot_ts)
    problems = [] if buckets else ["no minute checked"]
    for b in buckets:
        if not ot.get(b):
            problems.append(f"{b}: the OT side is empty")
        elif not before.get(b):
            problems.append(f"{b}: no live point")
        elif before.get(b) != after.get(b):
            problems.append(f"{b}: {before.get(b)} -> {after.get(b)} points")
    return Check(name, not problems, f"{len(buckets)} live minutes, {sum(before.get(b, 0) for b in buckets)} points before / "
                 f"{sum(after.get(b, 0) for b in buckets)} after the backfill", "; ".join(problems[:6]))


def loop_grid_seconds(loop: str, state_rows: list, sources: list, ot_source_id: str | None) -> int:
    """N3: the grid ingestion joins a loop on (Task 1.2e, per loop): loop_ingest.grid_seconds of the active MQTT source
    that maps the loop (ingestion.loop_state config_id), else the OT source's own loop_ingest, else the first active MQTT
    source's (oldest created), else 5. A loop_ingest without grid_seconds resolves to 5 (LoopIngestConfig.Resolve)."""
    def grid(src):
        li = ((src or {}).get("profileConfig") or {}).get("loop_ingest")
        if li is None:
            return None
        g = li.get("grid_seconds")
        return int(g) if isinstance(g, (int, float)) and g > 0 else 5
    mqtt = sorted((s for s in sources if s.get("profileType") == "MQTT_LOOP_SAMPLES" and s.get("isActive")),
                  key=lambda s: str(s.get("createdAt") or ""))
    by_id = {s.get("configId"): s for s in mqtt}
    for lp, cid in state_rows:
        if lp == loop and cid in by_id and grid(by_id[cid]):
            return grid(by_id[cid])
    ot = next((s for s in sources if s.get("configId") == ot_source_id), None)
    if grid(ot):
        return grid(ot)
    return next((grid(s) for s in mqtt if grid(s)), 5)


def flink_outside_window(start: dict, start_at: int, window: dict | None, final: dict) -> Check:
    """Every row of a session with a planned TaskManager restart (D2+: D2, D7 and D6; D6 alone; task 6.3 fix 5): no
    Short or Response restart outside the planned window. window = {pre, pre_at, post, post_at}: the job states at the
    restart command and 2 min after the jobs were RUNNING again (drills_more.settle_flink). Without a window (the
    restart never happened) any restart since the start FAILS. A failure lists the unplanned restart times."""
    name = "Short and Response jobs unaffected (outside D6's planned restart)"
    if not window:
        c = flink_unaffected(start, final, start_at, allow_restart=False)
        times = [] if c.ok else unplanned_times((final,), start_at, None)
        return Check(name, c.ok, c.evidence, c.detail + (f"; restart time(s) {', '.join(times[:8])}" if times else ""))
    pre = flink_unaffected(start, window["pre"], start_at, allow_restart=False)
    post = flink_unaffected(window["post"], final, window["post_at"], allow_restart=False)
    ok = pre.ok and post.ok
    times = [] if ok else unplanned_times((window["pre"], window["post"], final), start_at, window)
    span = f"planned window {iso_ms(window['pre_at'])} .. {iso_ms(window['post_at'])}"
    return Check(name, ok, f"{span}; before it: {pre.evidence}; after it: {post.evidence}",
                 "; ".join(f"{w}: {c.detail}" for w, c in (("before", pre), ("after", post)) if c.detail)
                 + (f"; unplanned restart time(s) {', '.join(times[:8])}" if times else ""))
