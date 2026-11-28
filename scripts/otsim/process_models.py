"""CHG-230 / CHG-237 - closed-loop process simulation for the synthetic OT seeder and the OT twin (LAB ONLY, never shipped).

One UTC day per call, deterministic from (seed, loop, day): a PI controller on a first-order process with dead time
(flow, pressure, temperature, generic) or an integrating process (level). Everything runs in % of span and is converted
to engineering units at the end. Output is what the plant stores: PV on every sample (about 1.5 s, jittered, with the
odd 4 s / 6 s gap), SP, OP and MODE on change only.

No reset at midnight (task 6.1c Part 1): every input is a function of t (schedule.py), so a day segment starts its
simulation a warm-up before 00:00 from the steady state of the inputs at that instant and discards the warm-up. The
closed loop forgets its start in that time, so the value just after 00:00 continues the previous day's last value.
Sluggish loops get a longer warm-up (warmup_ms). A stiction loop's stick-slip cycle is autonomous: its phase at 00:00
can differ by up to one slip (see the 6.1c report).
"""
from __future__ import annotations

import math
import random
from collections import deque

from plant_layout import DEFAULT_MODE_CODES, LoopSpec, stable_int
from schedule import Schedule

DAY_MS = 86_400_000
HOUR_MS = 3_600_000
STEP_MS = 1500
JITTER_MS = 250                     # uniform +-, so a normal interval is 1250..1750 ms
GAP_4S, GAP_6S = 0.003, 0.001       # probability of a ~4 s / ~6 s interval
GAP_JITTER_MS = 200
OP_QUANT = 0.05                     # OP resolution (%): holds and saturation give repeated values -> on-change drops them
WARMUP_MS = 2 * HOUR_MS             # discarded simulation before each UTC day (Part 1)
# sluggish tuning is the slowest closed loop (temperature: about a 2 h time constant); measured to forget a 25 % start error
SLOW_WARMUP_MS = {"sluggish": 10 * HOUR_MS, ("sluggish", "temperature"): 16 * HOUR_MS}

# Dynamics per type. kind "fo" = first order + dead time (gain 1), "int" = integrating (k in %/s per %).
TYPES = {
    "flow":        dict(kind="fo",  tau=4.0,   dead=1.5, kp=0.6, ti=8.0,    lo=0.0, hi=1000.0, unit="m3/h"),
    "pressure":    dict(kind="fo",  tau=30.0,  dead=5.0, kp=1.0, ti=40.0,   lo=0.0, hi=10.0,   unit="bar"),
    "temperature": dict(kind="fo",  tau=240.0, dead=60.0, kp=1.5, ti=300.0, lo=0.0, hi=300.0,  unit="degC"),
    "level":       dict(kind="int", k=0.004,   dead=3.0, kp=2.0, ti=600.0,  lo=0.0, hi=100.0,  unit="%"),
    "generic":     dict(kind="fo",  tau=20.0,  dead=5.0, kp=0.8, ti=25.0,   lo=0.0, hi=100.0,  unit="%"),
}
# Behaviour -> (Kp factor, Ti factor). Oscillating loops are lightly damped per type (OSC_TUNING) and excited at their
# resonance by schedule.OSC_TONE, so the cycle is clear on every type and phase-locked to t.
TUNING = {"healthy": (1.0, 1.0), "sluggish": (0.12, 4.0), "stiction": (1.0, 1.0), "frozen": (1.0, 1.0)}
OSC_TUNING = {"flow": (2.2, 0.6), "pressure": (3.0, 0.5), "temperature": (2.6, 0.45), "level": (0.6, 0.03),
              "generic": (2.6, 0.5)}
STICTION_BAND = 2.5      # valve moves only when the demanded OP differs by more than this (%)
STICTION_SLIP = 0.5
KICK_MS = 15 * 60_000    # stiction: the valve is freed at each quarter hour, so its stuck position forgets its past


class DeadTime:
    """Transport delay by TIME, not by sample count: the value pushed at the latest instant <= t - dead_ms comes out, so
    a 4 s or 6 s sampling gap keeps the real dead time (review 6.1b minor 3)."""

    def __init__(self, dead_ms: int, t0: int, value: float):
        self.dead_ms = dead_ms
        self.hist = deque([(t0 - dead_ms - 1, value)])

    def push(self, t: int, value: float) -> float:
        self.hist.append((t, value))
        cutoff = t - self.dead_ms
        while len(self.hist) > 1 and self.hist[1][0] <= cutoff:
            self.hist.popleft()
        return self.hist[0][1]


def dynamics(loop_type: str) -> dict:
    return TYPES.get(loop_type, TYPES["generic"])


def tuning(spec: LoopSpec) -> tuple[float, float]:
    if spec.behaviour == "oscillating":
        return OSC_TUNING.get(spec.loop_type, OSC_TUNING["generic"])
    return TUNING[spec.behaviour]


def warmup_ms(spec: LoopSpec) -> int:
    return SLOW_WARMUP_MS.get((spec.behaviour, spec.loop_type), SLOW_WARMUP_MS.get(spec.behaviour, WARMUP_MS))


def loop_baseline(spec: LoopSpec, seed: int) -> dict:
    """Per-loop constants that must not change from day to day: nominal SP, load, noise, frozen value, tuning."""
    r = random.Random(stable_int(seed, "base", spec.loop_id))
    d = dynamics(spec.loop_type)
    kpf, tif = tuning(spec)
    return dict(sp=r.uniform(40.0, 65.0), load=r.uniform(-20.0, 20.0), noise=r.uniform(0.2, 1.0),
                frozen=r.uniform(35.0, 70.0), kp=d["kp"] * kpf, ti=d["ti"] * tif,
                has_pid=r.random() < 0.7, gw=round(r.uniform(0.0, 2.0), 1))


def _grid(seed: int, loop_id: str, day_ms: int, warm: int) -> list[int]:
    """Sample instants of one day segment, warm-up included. Own RNG, so it is cheap to rebuild for the previous day."""
    r = random.Random(stable_int(seed, "grid", loop_id, day_ms))
    t, out, end = day_ms - warm + r.randrange(JITTER_MS), [], day_ms + DAY_MS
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


def first_output_ms(seed: int, loop_id: str, day_ms: int, warm: int) -> int:
    """The first instant a day outputs: at or after 00:00 and a normal interval after the previous day's last sample,
    so the sample spacing stays plant-like across midnight."""
    prev = _grid(seed, loop_id, day_ms - DAY_MS, warm)
    last = max((t for t in prev if t < day_ms), default=day_ms - STEP_MS)
    return max(day_ms, last + STEP_MS - JITTER_MS)


def _clamp(v: float, lo: float = 0.0, hi: float = 100.0) -> float:
    return lo if v < lo else hi if v > hi else v


def simulate_day(spec: LoopSpec, day_ms: int, seed: int, mode_codes: dict | None = None, on_change: bool = True,
                 trace: bool = False) -> dict:
    """{'PV': (ts, vals), 'SP': ..., 'OP': ..., 'MODE': ..., ['P','I','D','GW': ...]} for the UTC day starting at day_ms.
    trace=True adds '_VALVE' (valve position %) and '_PVTRUE' (noise-free PV %) at every output sample (tests only)."""
    codes = {k.upper(): v for k, v in (mode_codes or DEFAULT_MODE_CODES).items()}
    base, dyn = loop_baseline(spec, seed), dynamics(spec.loop_type)
    integrating = dyn["kind"] == "int"
    warm = warmup_ms(spec)
    sched = Schedule(spec, seed, base, integrating)
    r = random.Random(stable_int(seed, "day", spec.loop_id, day_ms))
    ts = _grid(seed, spec.loop_id, day_ms, warm)
    out_from = first_output_ms(seed, spec.loop_id, day_ms, warm)
    kp, ti, noise = base["kp"], base["ti"], base["noise"]
    dead_ms = int(dyn["dead"] * 1000)
    span = dyn["hi"] - dyn["lo"]
    stick, frozen = spec.behaviour == "stiction", spec.behaviour == "frozen"

    # steady state of the inputs at the first warm-up instant
    t_first = ts[0]
    mode = sched.mode(t_first)
    sp = sched.sp(t_first, mode)
    d = sched.load(t_first, mode)
    if integrating:
        u = _clamp(50.0 - d * 0.3)
        pv = sp
    else:
        u = _clamp(sp - d)
        pv = _clamp(u + d)
    pos = u
    integ = u / kp - (sp - pv)
    delay = DeadTime(dead_ms, t_first, pos)
    pv_o, sp_o, op_o, mo_o, va_o, pt_o = ([], []), ([], []), ([], []), ([], []), ([], []), ([], [])
    last: dict = {}
    prev_t, prev_kick = t_first, t_first // KICK_MS
    for t in ts:
        dt = (t - prev_t) / 1000.0 if t != prev_t else STEP_MS / 1000.0
        prev_t = t
        new = sched.mode(t)
        if new != mode:
            mode = new
            integ = u / kp - (sp - pv)                                  # bumpless transfer
        sp = sched.sp(t, mode)
        err = sp - pv
        if mode == "MAN":
            integ = u / kp - err                                        # OP holds, the controller only tracks
        else:
            integ += err * dt / ti
            raw = kp * (err + integ)
            u = _clamp(raw)
            if u != raw:
                integ = u / kp - err                                    # anti-windup: saturated OP
        if stick:
            if abs(u - pos) > STICTION_BAND:
                pos = u - math.copysign(STICTION_SLIP, u - pos)
            elif t // KICK_MS != prev_kick:                                # a positioner kick frees the valve
                pos = u
            prev_kick = t // KICK_MS
        else:
            pos = u
        ud = delay.push(t, pos)
        d = sched.load(t, mode)
        if integrating:
            pv = _clamp(pv + dyn["k"] * dt * (ud - 50.0 + d * 0.3))
        else:
            pv = _clamp(pv + (1.0 - math.exp(-dt / dyn["tau"])) * (ud + d - pv))
        meas = base["frozen"] if frozen else _clamp(pv + r.gauss(0.0, noise))
        if t < out_from:
            continue                                                    # warm-up: simulated, never output
        pv_o[0].append(t)
        pv_o[1].append(round(dyn["lo"] + meas / 100.0 * span, 6))
        if trace:
            va_o[0].append(t)
            va_o[1].append(pos)
            pt_o[0].append(t)
            pt_o[1].append(pv)
        for key, series, val in (("sp", sp_o, round(dyn["lo"] + sp / 100.0 * span, 6)),
                                 ("op", op_o, round(round(u / OP_QUANT) * OP_QUANT, 3)),
                                 ("mode", mo_o, codes.get(mode, DEFAULT_MODE_CODES.get(mode, 0.0)))):
            if not on_change or last.get(key) != val:
                last[key] = val
                series[0].append(t)
                series[1].append(val)
    out = {"PV": pv_o, "SP": sp_o, "OP": op_o, "MODE": mo_o}
    if base["has_pid"]:                                                 # tuning constants, stored once per day
        t0 = pv_o[0][0]
        for name, val in (("P", base["kp"]), ("I", base["ti"]), ("D", 0.0), ("GW", base["gw"])):
            out[name] = ([t0], [float(val)])
    if trace:
        out["_VALVE"], out["_PVTRUE"] = va_o, pt_o
    return out
