"""CHG-230 - closed-loop process simulation for the synthetic OT seeder (LAB ONLY, never shipped).

One UTC day per call, deterministic from (seed, loop, day): a PI controller on a first-order process with dead time
(flow, pressure, temperature, generic) or an integrating process (level). Everything runs in % of span and is converted
to engineering units at the end. Output is what the plant stores: PV on every sample (about 1.5 s, jittered, with the
odd 4 s / 6 s gap), SP, OP and MODE on change only.
"""
from __future__ import annotations

import math
import random
from collections import deque

from plant_layout import DEFAULT_MODE_CODES, LoopSpec, stable_int

DAY_MS = 86_400_000
STEP_MS = 1500
JITTER_MS = 250                     # uniform +-, so a normal interval is 1250..1750 ms
GAP_4S, GAP_6S = 0.003, 0.001       # probability of a ~4 s / ~6 s interval
GAP_JITTER_MS = 200
OP_QUANT = 0.05                     # OP resolution (%): holds and saturation give repeated values -> on-change drops them

# Dynamics per type. kind "fo" = first order + dead time (gain 1), "int" = integrating (k in %/s per %).
TYPES = {
    "flow":        dict(kind="fo",  tau=4.0,   dead=1.5, kp=0.6, ti=8.0,    lo=0.0, hi=1000.0, unit="m3/h"),
    "pressure":    dict(kind="fo",  tau=30.0,  dead=5.0, kp=1.0, ti=40.0,   lo=0.0, hi=10.0,   unit="bar"),
    "temperature": dict(kind="fo",  tau=240.0, dead=60.0, kp=1.5, ti=300.0, lo=0.0, hi=300.0,  unit="degC"),
    "level":       dict(kind="int", k=0.004,   dead=3.0, kp=2.0, ti=600.0,  lo=0.0, hi=100.0,  unit="%"),
    "generic":     dict(kind="fo",  tau=20.0,  dead=5.0, kp=0.8, ti=25.0,   lo=0.0, hi=100.0,  unit="%"),
}
# Behaviour -> (Kp factor, Ti factor)
TUNING = {"healthy": (1.0, 1.0), "oscillating": (4.5, 0.6), "sluggish": (0.12, 4.0), "stiction": (1.0, 1.0),
          "frozen": (1.0, 1.0)}
STICTION_BAND = 2.5      # valve moves only when the demanded OP differs by more than this (%)
STICTION_SLIP = 0.5


def dynamics(loop_type: str) -> dict:
    return TYPES.get(loop_type, TYPES["generic"])


def loop_baseline(spec: LoopSpec, seed: int) -> dict:
    """Per-loop constants that must not change from day to day: nominal SP, load, noise, frozen value, tuning."""
    r = random.Random(stable_int(seed, "base", spec.loop_id))
    d = dynamics(spec.loop_type)
    kpf, tif = TUNING[spec.behaviour]
    return dict(sp=r.uniform(40.0, 65.0), load=r.uniform(-20.0, 20.0), noise=r.uniform(0.2, 1.0),
                frozen=r.uniform(35.0, 70.0), kp=d["kp"] * kpf, ti=d["ti"] * tif,
                has_pid=r.random() < 0.7, gw=round(r.uniform(0.0, 2.0), 1))


def _events(r: random.Random, day_ms: int) -> tuple[list, list]:
    """Operator events of one day: SP steps (time, delta %) and mode episodes (start, end, code text)."""
    sp_steps = sorted((day_ms + r.randrange(DAY_MS), r.choice((-1, 1)) * r.uniform(3.0, 8.0)) for _ in range(r.randint(2, 5)))
    modes = []
    if r.random() < 0.4:
        s = day_ms + r.randrange(DAY_MS - 3_600_000)
        modes.append((s, s + r.randint(10, 40) * 60_000, "MAN"))
    if r.random() < 0.3:
        s = day_ms + r.randrange(DAY_MS - 3_600_000)
        if not any(a < s + 5_400_000 and s < b for a, b, _ in modes):
            modes.append((s, s + r.randint(15, 90) * 60_000, "CAS"))
    return sp_steps, sorted(modes)


def _timestamps(r: random.Random, day_ms: int) -> list[int]:
    t, out, end = day_ms + r.randrange(JITTER_MS), [], day_ms + DAY_MS
    while t < end:
        out.append(t)
        u = r.random()
        if u < GAP_6S:
            t += 6000 + r.randint(-GAP_JITTER_MS, GAP_JITTER_MS)
        elif u < GAP_6S + GAP_4S:
            t += 4000 + r.randint(-GAP_JITTER_MS, GAP_JITTER_MS)
        else:
            t += STEP_MS + r.randint(-JITTER_MS, JITTER_MS)
    return out


def _clamp(v: float, lo: float = 0.0, hi: float = 100.0) -> float:
    return lo if v < lo else hi if v > hi else v


def simulate_day(spec: LoopSpec, day_ms: int, seed: int, mode_codes: dict | None = None, on_change: bool = True) -> dict:
    """{'PV': (ts, vals), 'SP': ..., 'OP': ..., 'MODE': ..., ['P','I','D','GW': ...]} for the UTC day starting at day_ms."""
    codes = {k.upper(): v for k, v in (mode_codes or DEFAULT_MODE_CODES).items()}
    base, dyn = loop_baseline(spec, seed), dynamics(spec.loop_type)
    r = random.Random(stable_int(seed, "day", spec.loop_id, day_ms))
    ts = _timestamps(r, day_ms)
    sp_steps, episodes = _events(r, day_ms)
    kp, ti, noise = base["kp"], base["ti"], base["noise"]
    integrating = dyn["kind"] == "int"
    nd = max(1, round(dyn["dead"] / (STEP_MS / 1000)))
    d_day = base["load"] + r.gauss(0.0, 4.0) * (0.3 if integrating else 1.0)
    d = d_day
    sp = tgt = base["sp"]
    pv = _clamp(sp)
    u = _clamp((50.0 - d * 0.3) if integrating else sp - d)       # steady-state OP for the start
    pos = u
    integ = u / kp - (sp - pv)
    buf = deque([pos] * nd)
    mode, ep_i, step_i, next_cas = "AUT", 0, 0, 0
    pv_o, sp_o, op_o, mo_o = ([], []), ([], []), ([], []), ([], [])
    last = {}
    stick = spec.behaviour == "stiction"
    frozen = spec.behaviour == "frozen"
    span = dyn["hi"] - dyn["lo"]
    prev_t = ts[0]
    for t in ts:
        dt = max(0.1, (t - prev_t) / 1000.0) if t != prev_t else STEP_MS / 1000.0
        prev_t = t
        while step_i < len(sp_steps) and sp_steps[step_i][0] <= t:
            tgt = _clamp(tgt + sp_steps[step_i][1], 25.0, 75.0)
            step_i += 1
        while ep_i < len(episodes) and episodes[ep_i][1] <= t:
            ep_i += 1
        new = episodes[ep_i][2] if ep_i < len(episodes) and episodes[ep_i][0] <= t else "AUT"
        if new != mode:
            mode = new
            integ = u / kp - (sp - pv)                                  # bumpless transfer
        if mode == "CAS" and t >= next_cas:                             # outer loop nudges the SP once a minute
            tgt = _clamp(tgt + r.uniform(-0.5, 0.5), 25.0, 75.0)
            next_cas = t + 60_000
        sp = tgt
        err = sp - pv
        if mode == "MAN":
            integ = u / kp - err                                        # OP holds, the controller only tracks
        else:
            integ += err * dt / ti
            raw = kp * (err + integ)
            u = _clamp(raw)
            if u != raw:
                integ = u / kp - err                                    # anti-windup: saturated OP
        # valve
        if stick:
            if abs(u - pos) > STICTION_BAND:
                pos = u - math.copysign(STICTION_SLIP, u - pos)
        else:
            pos = u
        buf.append(pos)
        ud = buf.popleft()
        # load disturbance: slow mean-reverting walk (3x livelier in MAN), the odd step pushes OP into saturation
        d += (d_day - d) * dt / 1800.0 + r.gauss(0.0, 0.04 if mode != "MAN" else 0.12) * math.sqrt(dt)
        if r.random() < 1 / 40000:
            d += r.uniform(-15.0, 15.0)
        if integrating:
            pv = _clamp(pv + dyn["k"] * dt * (ud - 50.0 + d * 0.3))
        else:
            pv = _clamp(pv + (1.0 - math.exp(-dt / dyn["tau"])) * (ud + d - pv))
        meas = base["frozen"] if frozen else _clamp(pv + r.gauss(0.0, noise))
        pv_o[0].append(t)
        pv_o[1].append(round(dyn["lo"] + meas / 100.0 * span, 6))
        for key, series, val in (("sp", sp_o, round(dyn["lo"] + sp / 100.0 * span, 6)),
                                 ("op", op_o, round(round(u / OP_QUANT) * OP_QUANT, 3)),
                                 ("mode", mo_o, codes.get(mode, DEFAULT_MODE_CODES.get(mode, 0.0)))):
            if not on_change or last.get(key) != val:
                last[key] = val
                series[0].append(t)
                series[1].append(val)
    out = {"PV": pv_o, "SP": sp_o, "OP": op_o, "MODE": mo_o}
    if base["has_pid"]:                                                 # tuning constants, stored once per day
        t0 = ts[0]
        for name, val in (("P", base["kp"]), ("I", base["ti"]), ("D", 0.0), ("GW", base["gw"])):
            out[name] = ([t0], [float(val)])
    return out
