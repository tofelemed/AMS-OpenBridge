"""CHG-237 (task 6.1h fix 2) - the common check "twin OT and live output healthy" (LAB ONLY, never shipped).

An OT write failure the twin retried is not a defect when the OT DB has no hole. So the check reads the OT side:
every minute of the drill window must hold at least one OT PV point for every drill loop (the same per-minute IoTDB
read the historian checks use), except the minutes fully inside an OT hole the drill made on purpose (D4: the twin's
control-history.jsonl says when it applied each `ot-hole`). FAIL only on such a minute hole, on the twin not running,
or on MQTT down; failures, drops and a backlog that left no hole are INFO.
"""
from __future__ import annotations

import checks as ck
from ctx_data import iso

MINUTE = 60_000


def hole_intervals(history, loop: str, upto_ms: int) -> list:
    """[(from_ms, to_ms)] the twin held `loop` out of the OT DB on purpose, from its applied `ot-hole` events."""
    out, opened = [], None
    for h in sorted((h for h in history or [] if h.get("event") == "ot-hole"), key=lambda h: h.get("at_ms", 0)):
        hole = h.get("hole") or []
        inside = "all" in hole or loop in hole
        if inside and opened is None:
            opened = h.get("at_ms", 0)
        elif not inside and opened is not None:
            out.append((opened, h.get("at_ms", 0)))
            opened = None
    if opened is not None:
        out.append((opened, upto_ms))
    return out


def window_minutes(since_ms: int, now_ms: int) -> list:
    """Whole minutes of the drill window that are safely written: from the first full minute after the start to the
    minute before the last full one (the OT batch of the newest minute may still be on its way)."""
    first = since_ms - since_ms % MINUTE + (MINUTE if since_ms % MINUTE else 0)
    last = now_ms - now_ms % MINUTE - MINUTE
    return list(range(first, last, MINUTE))


def minute_holes(ctx, loops, since_ms: int, now_ms: int, history) -> tuple[dict, int]:
    """({loop: [minute starts without an OT PV point]}, minutes judged per loop)."""
    minutes = window_minutes(since_ms, now_ms)
    holes = {}
    if not minutes:
        return holes, 0
    f, t = minutes[0], minutes[-1] + MINUTE
    for loop in loops:
        counts = ctx._counts(f"SELECT count(PV) FROM {ctx.ot_device(loop)} GROUP BY ([{f}, {t}), 1m)", missing_ok=False)
        on_purpose = hole_intervals(history, loop, now_ms)
        missing = [m for m in minutes if counts.get(m, 0) <= 0
                   and not any(a <= m and m + MINUTE <= b for a, b in on_purpose)]
        if missing:
            holes[loop] = missing
    return holes, len(minutes)


def check(ctx, before_twin: dict, after: dict, since_ms: int, now_ms: int) -> ck.Check:
    name = "twin OT and live output healthy"
    before_twin = before_twin or {}
    d = lambda k: (after.get(k) or 0) - (before_twin.get(k) or 0)          # noqa: E731
    fails = []
    if not after.get("running"):
        fails.append("not running")
    if not after.get("mqtt_connected"):
        fails.append("MQTT down")
    notes = [f"OT write failures +{d('ot_failures')}"] if d("ot_failures") > 0 else []
    if d("ot_dropped") > 0:
        notes.append(f"OT points dropped +{d('ot_dropped')}")
    if (after.get("ot_backlog") or 0) > 10:
        notes.append(f"OT backlog {after.get('ot_backlog')}")
    judged = ""
    loops = list(ctx.loops)
    if loops and not fails:
        try:
            holes, n = minute_holes(ctx, loops, since_ms, now_ms, ctx.twin_history())
        except Exception as e:                                               # noqa: BLE001 - unreadable OT side: a failure
            fails.append(f"OT side not readable ({type(e).__name__}: {e})")
        else:
            judged = f"{n} min x {len(loops)} loops checked, {sum(len(v) for v in holes.values())} OT minute hole(s)"
            fails += [f"OT minute hole {loop}: {len(m)} min from {iso(m[0])}" for loop, m in sorted(holes.items())[:5]]
    base = f"OT points {after.get('ot_points')}, failures {after.get('ot_failures')}, sent {after.get('sent')}"
    err = f" (last error {after.get('ot_last_error')})" if after.get("ot_last_error") else ""
    if fails:
        return ck.Check(name, False, f"{base}; {judged}", "; ".join(fails + notes) + err)
    info = f"; INFO: {', '.join(notes)} retried, no OT hole{err}" if notes else ""
    return ck.Check(name, True, f"{base}; {judged}{info}", info=bool(notes))
