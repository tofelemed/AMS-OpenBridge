"""CHG-230 / CHG-237 - plant and operator inputs as pure functions of time (LAB ONLY, never shipped).

Everything that drives a simulated loop from outside - the setpoint schedule, AUTO/MAN/CAS episodes, load excursions and
the load disturbance - is a function of (seed, loop, t) only. A day segment that starts its warm-up two hours before
midnight therefore sees exactly the inputs the previous day saw, and the closed loop forgets its starting state before
00:00 (Part 1 of task 6.1c: no reset at midnight).

Inputs live in 6-hour blocks aligned to UTC (00, 06, 12, 18). A block draws its own SP change points (at least one),
mode episodes and load excursions from a block seed; episodes and excursions never cross a block boundary, so a value at
t needs only its own block (and the previous block for the SP level in force).
"""
from __future__ import annotations

import math
import random

from plant_layout import LoopSpec, stable_int

BLOCK_MS = 6 * 3_600_000
MINUTE_MS = 60_000
TWO_PI = 2.0 * math.pi
SP_LO, SP_HI = 25.0, 75.0
# Pseudo-noise load: N_WAVES sinusoids per loop, periods log-uniform in WAVE_RANGE_S, own phase and amplitude. Many
# incommensurate components give a broadband load, so a healthy loop shows no dominant cycle.
N_WAVES, WAVE_RANGE_S = 12, (30.0, 4 * 3600.0)
MAN_LIVELIER = 3.0              # the load moves 3x more while the loop is in manual
# Per block: chance of a MAN episode, a CAS episode and a load excursion. A big excursion drives OP to 0 or 100 % for a
# few minutes even on a healthy loop (review 6.1b minor 1: "saturating at times").
P_MAN, P_CAS, P_EXCURSION = 0.12, 0.09, 0.35
EXC_MIN, EXC_MAX = 35.0, 65.0   # excursion size in % of OP demand
P_BIG_SP = 0.12                 # share of SP moves that are large (15-25 %)
# Oscillating loops: a lightly damped loop excited at its resonance, as a pure function of t, so the limit cycle has the
# same phase in every day segment (review 6.1b minor 5: a clear cycle on every type). (period s, amplitude % of OP)
OSC_TONE = {"flow": (24.0, 9.0), "pressure": (95.0, 9.0), "temperature": (280.0, 10.0), "level": (420.0, 7.0),
            "generic": (80.0, 9.0)}
# Stiction loops: a slow load swing a little larger than the dead band paces the stick-slip cycle, so its phase is set
# by t as well. (period s, amplitude % of OP)
STICTION_TONE = {"flow": (100.0, 3.2), "pressure": (240.0, 3.2), "temperature": (1000.0, 3.2), "level": (540.0, 3.2),
                 "generic": (200.0, 3.2)}


class Schedule:
    """The inputs of one loop. `integrating` scales a load in OP terms to the level model's load term."""

    def __init__(self, spec: LoopSpec, seed: int, base: dict, integrating: bool):
        self.spec, self.seed, self.base = spec, seed, base
        self.dscale = (1.0 / 0.3) if integrating else 1.0
        r = random.Random(stable_int(seed, "inputs", spec.loop_id))
        lo, hi = math.log(WAVE_RANGE_S[0]), math.log(WAVE_RANGE_S[1])
        self.waves = [(r.uniform(0.25, 0.55), TWO_PI / (math.exp(r.uniform(lo, hi)) * 1000.0), r.uniform(0.0, TWO_PI))
                      for _ in range(N_WAVES)]
        self.slow = (r.uniform(2.0, 5.0), TWO_PI / (r.uniform(9.0, 16.0) * 3_600_000.0), r.uniform(0.0, TWO_PI))
        self.cas = (r.uniform(0.0, TWO_PI), r.uniform(0.0, TWO_PI))
        tones = {"oscillating": OSC_TONE, "stiction": STICTION_TONE}.get(spec.behaviour)
        tone = tones.get(spec.loop_type, tones["generic"]) if tones else None
        self.osc = (tone[1], TWO_PI / (tone[0] * 1000.0), r.uniform(0.0, TWO_PI)) if tone else None
        self._blocks: dict[int, dict] = {}

    # ---- blocks ------------------------------------------------------------------------------------------------
    def block(self, b: int) -> dict:
        blk = self._blocks.get(b)
        if blk is None:
            blk = self._blocks[b] = self._draw(b)
        return blk

    def _draw(self, b: int) -> dict:
        r = random.Random(stable_int(self.seed, "block", self.spec.loop_id, b))
        b0, b1 = b * BLOCK_MS, (b + 1) * BLOCK_MS
        base_sp = self.base["sp"]
        sp = []
        for _ in range(r.randint(1, 2)):
            if r.random() < P_BIG_SP:
                level = base_sp + r.choice((-1, 1)) * r.uniform(15.0, 25.0)
            else:
                level = base_sp + r.uniform(-10.0, 10.0)
            sp.append((b0 + r.randrange(BLOCK_MS), min(SP_HI, max(SP_LO, level))))
        modes = []
        if r.random() < P_MAN:
            dur = r.randint(10, 40) * MINUTE_MS
            s = b0 + r.randrange(BLOCK_MS - dur)
            modes.append((s, s + dur, "MAN"))
        if r.random() < P_CAS:
            dur = r.randint(15, 90) * MINUTE_MS
            s = b0 + r.randrange(BLOCK_MS - dur)
            if not any(a < s + dur and s < e for a, e, _ in modes):
                modes.append((s, s + dur, "CAS"))
        exc = []
        if r.random() < P_EXCURSION:
            dur = r.randint(4, 20) * MINUTE_MS
            ramp = r.randint(30, 90) * 1000
            s = b0 + r.randrange(BLOCK_MS - dur - 2 * ramp)
            exc.append((s, s + dur + 2 * ramp, ramp, r.choice((-1, 1)) * r.uniform(EXC_MIN, EXC_MAX)))
        return {"sp": sorted(sp), "modes": sorted(modes), "exc": exc, "b0": b0, "b1": b1}

    # ---- values at t -------------------------------------------------------------------------------------------
    def mode(self, t: int) -> str:
        for s, e, m in self.block(t // BLOCK_MS)["modes"]:
            if s <= t < e:
                return m
        return "AUT"

    def sp_level(self, t: int) -> float:
        b = t // BLOCK_MS
        level = None
        for when, lv in self.block(b)["sp"]:
            if when <= t:
                level = lv
        if level is None:
            level = self.block(b - 1)["sp"][-1][1]      # every block has at least one change point
        return level

    def sp(self, t: int, mode: str) -> float:
        """The SP the controller follows: the operator's level, plus the outer loop's minute-by-minute moves in CAS."""
        level = self.sp_level(t)
        if mode != "CAS":
            return level
        m = t // MINUTE_MS
        offset = 1.2 * math.sin(TWO_PI * m / 11.0 + self.cas[0]) + 0.6 * math.sin(TWO_PI * m / 4.3 + self.cas[1])
        return min(SP_HI, max(SP_LO, level + offset))

    def excursion(self, t: int) -> float:
        total = 0.0
        for s, e, ramp, amp in self.block(t // BLOCK_MS)["exc"]:
            if s <= t < e:
                k = min(1.0, (t - s) / ramp, (e - t) / ramp)
                total += amp * k
        return total

    def load(self, t: int, mode: str) -> float:
        """The load disturbance d at t, in the process model's units (OP demand % for first order; scaled for level)."""
        fast = sum(a * math.sin(w * t + ph) for a, w, ph in self.waves)
        if mode == "MAN":
            fast *= MAN_LIVELIER
        a, w, ph = self.slow
        d = self.base["load"] + a * math.sin(w * t + ph) + fast + self.excursion(t)
        if self.osc:
            a, w, ph = self.osc
            d += a * math.sin(w * t + ph)
        return d * self.dscale
