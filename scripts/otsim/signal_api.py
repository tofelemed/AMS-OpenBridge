"""CHG-230 - the signal generator API (LAB ONLY, never shipped). One simulator for history AND live.

A value at time t is a pure function of (seed, loop, t): the process runs in UTC-day segments that start from a fixed,
seed-derived steady state and a seed-derived timestamp grid, so any range, cut into any chunks, gives exactly the values a
real-time run produces at the same instants (history written now equals what a publisher started later would send).
Import `generate` from a publisher; process_models.simulate_day is the engine underneath.
"""
from __future__ import annotations

import heapq
from collections.abc import Iterator

from plant_layout import DEFAULT_MODE_CODES, LoopSpec
from process_models import DAY_MS, simulate_day

PARAM_ORDER = ("PV", "SP", "OP", "MODE", "P", "I", "D", "GW")


def _stream(param: str, ts: list, vals: list):
    rank = PARAM_ORDER.index(param)
    return ((t, rank, param, v) for t, v in zip(ts, vals))


def generate(spec: LoopSpec, seed: int, t0_ms: int, t1_ms: int, mode_codes: dict | None = None,
             on_change: bool = True) -> Iterator[tuple[int, str, float]]:
    """Yield (t_ms, param, value) for t in [t0_ms, t1_ms), time ascending (ties in PARAM_ORDER).

    PV is every sample; SP, OP and MODE only when they change (on_change=False: every sample). The first sample of each
    UTC day is always present (each day starts a fresh segment); P I D GW are one constant point per day."""
    codes = mode_codes or DEFAULT_MODE_CODES
    for day in range(t0_ms - t0_ms % DAY_MS, t1_ms, DAY_MS):
        out = simulate_day(spec, day, seed, codes, on_change)
        streams = [_stream(p, *out[p]) for p in PARAM_ORDER if p in out]
        for t, _, p, v in heapq.merge(*streams):
            if t0_ms <= t < t1_ms:
                yield t, p, v
