"""CHG-230 / CHG-237 - the signal generator API (LAB ONLY, never shipped). One simulator for history AND live.

A value at time t is a pure function of (seed, loop, t): the process runs in UTC-day segments whose inputs are functions
of t and whose warm-up starts before midnight (process_models.py), so any range, cut into any chunks, gives exactly the
values a real-time run produces at the same instants, with no jump at 00:00 (history written now equals what the OT
twin, started later, sends live).

- `generate` is stateless: each call simulates the UTC days it touches (0.5-1 s per loop-day).
- `DayCache` keeps each loop's simulated days, so the twin's one-second slices cost microseconds (review 6.1b minor 2).
"""
from __future__ import annotations

import heapq
from bisect import bisect_left, bisect_right
from collections.abc import Iterator

from plant_layout import DEFAULT_MODE_CODES, LoopSpec
from process_models import DAY_MS, simulate_day

PARAM_ORDER = ("PV", "SP", "OP", "MODE", "P", "I", "D", "GW")
RANK = {p: i for i, p in enumerate(PARAM_ORDER)}


def _stream(param: str, ts: list, vals: list):
    rank = RANK[param]
    return ((t, rank, param, v) for t, v in zip(ts, vals))


def generate(spec: LoopSpec, seed: int, t0_ms: int, t1_ms: int, mode_codes: dict | None = None,
             on_change: bool = True) -> Iterator[tuple[int, str, float]]:
    """Yield (t_ms, param, value) for t in [t0_ms, t1_ms), time ascending (ties in PARAM_ORDER).

    PV is every sample; SP, OP and MODE only when they change (on_change=False: every sample). The first sample of each
    UTC day carries SP, OP and MODE (each day is its own segment); P I D GW are one constant point per day."""
    codes = mode_codes or DEFAULT_MODE_CODES
    for day in range(t0_ms - t0_ms % DAY_MS, t1_ms, DAY_MS):
        out = simulate_day(spec, day, seed, codes, on_change)
        streams = [_stream(p, *out[p]) for p in PARAM_ORDER if p in out]
        for t, _, p, v in heapq.merge(*streams):
            if t0_ms <= t < t1_ms:
                yield t, p, v


class DayCache:
    """Simulated days per loop for a real-time publisher. Same values as `generate` (it calls the same simulate_day).

    keep = days held per loop (oldest dropped first); 3 covers yesterday (late slices), today and tomorrow (prefetch).
    `simulate` is injectable for tests."""

    def __init__(self, seed: int, mode_codes: dict | None = None, on_change: bool = True, keep: int = 3,
                 simulate=simulate_day):
        self.seed, self.codes, self.on_change, self.keep = seed, mode_codes or DEFAULT_MODE_CODES, on_change, keep
        self._sim = simulate
        self._days: dict[str, dict[int, dict]] = {}
        self.simulated = 0

    def has(self, spec: LoopSpec, day_ms: int) -> bool:
        return day_ms in self._days.get(spec.loop_id, {})

    def day(self, spec: LoopSpec, day_ms: int) -> dict:
        days = self._days.setdefault(spec.loop_id, {})
        out = days.get(day_ms)
        if out is None:
            out = days[day_ms] = self._sim(spec, day_ms, self.seed, self.codes, self.on_change)
            self.simulated += 1
            while len(days) > self.keep:
                del days[min(days)]
        return out

    def slice(self, spec: LoopSpec, t0_ms: int, t1_ms: int) -> list[tuple[int, str, float]]:
        """(t_ms, param, value) for t in [t0_ms, t1_ms), time ascending, ties in PARAM_ORDER."""
        rows = []
        for day in range(t0_ms - t0_ms % DAY_MS, t1_ms, DAY_MS):
            out = self.day(spec, day)
            for p in PARAM_ORDER:
                if p not in out:
                    continue
                ts, vals = out[p]
                i, j = bisect_left(ts, t0_ms), bisect_left(ts, t1_ms)
                rows.extend((ts[k], RANK[p], p, vals[k]) for k in range(i, j))
        rows.sort()
        return [(t, p, v) for t, _, p, v in rows]

    def latest(self, spec: LoopSpec, param: str, t_ms: int) -> tuple[int, float] | None:
        """The last stored value of param at or before t_ms (today, else the day before), or None."""
        day = t_ms - t_ms % DAY_MS
        for d in (day, day - DAY_MS):
            ts, vals = self.day(spec, d).get(param, ([], []))
            k = bisect_right(ts, t_ms) - 1
            if k >= 0:
                return ts[k], vals[k]
        return None

    def prefetch(self, specs: list[LoopSpec], day_ms: int, budget: int = 1) -> int:
        """Simulate up to `budget` loops' day_ms that are not cached yet (spreads the midnight cost over many ticks)."""
        done = 0
        for spec in specs:
            if done >= budget:
                break
            if not self.has(spec, day_ms):
                self.day(spec, day_ms)
                done += 1
        return done
