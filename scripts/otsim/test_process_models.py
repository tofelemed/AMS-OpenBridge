"""CHG-237 (task 6.1c) - process model tests: no reset at midnight, OP saturation, clear oscillation, stick-slip,
dead time by time, prefix whitespace, the --mode-map CLI and the day cache. No socket is opened."""
import functools
import os
import statistics
import sys
import time

import pytest

sys.path.insert(0, os.path.dirname(__file__))
import plant_layout as pl  # noqa: E402
import process_models as pm  # noqa: E402
import schedule as sc  # noqa: E402
import seed_otsim as s  # noqa: E402
from signal_api import DayCache, generate  # noqa: E402

DAY0 = 1_700_000_000_000 // pm.DAY_MS * pm.DAY_MS      # a UTC midnight
TYPES = ("flow", "pressure", "temperature", "level", "generic")


@functools.lru_cache(maxsize=None)
def sim(typ, behaviour, day, seed=5, loop=None):
    spec = pl.LoopSpec(loop or "L" + typ[:3], "U", typ, behaviour)
    return pm.simulate_day(spec, DAY0 + day * pm.DAY_MS, seed, on_change=False, trace=True)


def midnight(typ, behaviour, key):
    """(jump across 00:00, p99 and max of the step-to-step motion in the hour on each side, midnight step left out)."""
    a, b = sim(typ, behaviour, 0)[key][1][-2400:], sim(typ, behaviour, 1)[key][1][:2400]
    steps = sorted([abs(y - x) for x, y in zip(a, a[1:])] + [abs(y - x) for x, y in zip(b, b[1:])])
    return abs(b[0] - a[-1]), steps[int(len(steps) * 0.99)], steps[-1]


@pytest.mark.parametrize("behaviour", ["healthy", "sluggish", "oscillating", "frozen"])
@pytest.mark.parametrize("typ", TYPES)
def test_no_jump_at_midnight(typ, behaviour):
    for key in ("PV", "_PVTRUE", "OP"):
        jump, p99, biggest = midnight(typ, behaviour, key)
        assert jump <= biggest + 1e-9, (key, jump, biggest)
        if behaviour in ("healthy", "sluggish", "frozen"):
            assert jump <= max(p99, pm.OP_QUANT) + 1e-9, (key, jump, p99)
    sp0, sp1 = sim(typ, behaviour, 0)["SP"][1][-1], sim(typ, behaviour, 1)["SP"][1][0]
    assert abs(sp1 - sp0) <= 0.1 * (pm.TYPES[typ]["hi"] - pm.TYPES[typ]["lo"]) / 100   # SP is a function of t


@pytest.mark.parametrize("typ,behaviour", [(t, "healthy") for t in TYPES] + [("temperature", "sluggish")])
def test_day_segment_forgets_its_start(typ, behaviour, monkeypatch):
    """A 25 % error in the warm-up's starting load is gone by 00:00: the day's output does not depend on its start."""
    ref = sim(typ, behaviour, 0)

    class Kicked(sc.Schedule):
        first = True

        def load(self, t, mode):
            v = super().load(t, mode)
            if Kicked.first:
                Kicked.first = False
                return v + 25.0 * self.dscale
            return v
    monkeypatch.setattr(pm, "Schedule", Kicked)
    kicked = pm.simulate_day(pl.LoopSpec("L" + typ[:3], "U", typ, behaviour), DAY0, 5, on_change=False, trace=True)
    assert max(abs(a - b) for a, b in zip(ref["_PVTRUE"][1][:200], kicked["_PVTRUE"][1][:200])) < 0.02
    assert max(abs(a - b) for a, b in zip(ref["OP"][1][:200], kicked["OP"][1][:200])) <= pm.OP_QUANT + 1e-9


@pytest.mark.parametrize("typ", TYPES)
def test_stiction_midnight_is_at_most_one_slip(typ):
    """Stick-slip is a self-sustained cycle: its phase at 00:00 can differ (6.1c report). The difference stays within
    one dead band, the size of that loop's own valve jumps."""
    for key in ("_PVTRUE", "OP"):
        jump, _, _ = midnight(typ, "stiction", key)
        assert jump <= pm.STICTION_BAND + 2 * pm.OP_QUANT, (key, jump)


def test_chunking_still_independent_across_midnight():
    spec = pl.LoopSpec("TIC7", "U", "temperature", "sluggish")
    a, b = DAY0 + 22 * 3_600_000, DAY0 + 26 * 3_600_000
    whole = list(generate(spec, 3, a, b))
    parts = [x for lo, hi in ((a, DAY0 + pm.DAY_MS - 1), (DAY0 + pm.DAY_MS - 1, DAY0 + pm.DAY_MS + 7), (DAY0 + pm.DAY_MS + 7, b))
             for x in generate(spec, 3, lo, hi)]
    assert parts == whole and whole


def test_sample_spacing_across_midnight():
    for typ in TYPES:
        a, b = sim(typ, "healthy", 0)["PV"][0][-1], sim(typ, "healthy", 1)["PV"][0][0]
        assert b >= DAY0 + pm.DAY_MS > a
        assert pm.STEP_MS - pm.JITTER_MS <= b - a <= 2 * (pm.STEP_MS + pm.JITTER_MS)


def test_healthy_loops_saturate_at_times():
    """Review 6.1b minor 1: healthy loops drive OP to 0 or 100 % now and then, but rarely."""
    saturated = 0
    for typ in TYPES:
        for loop in (f"{typ[:3].upper()}101", f"{typ[:3].upper()}102"):
            ops = [v for d in range(3) for v in sim(typ, "healthy", d, 42, loop)["OP"][1]]
            share = sum(1 for v in ops if v <= 0.0 or v >= 100.0) / len(ops)
            assert share < 0.03, (loop, share)
            saturated += share > 0
    assert saturated >= 7                                        # most healthy loops saturate in 3 days


def _acf(x, lag):
    m = sum(x) / len(x)
    v = sum((a - m) ** 2 for a in x)
    return sum((x[i] - m) * (x[i + lag] - m) for i in range(len(x) - lag)) / v


def _cycle(typ, behaviour, seed):
    o = sim(typ, behaviour, 0, seed)
    lo, hi = pm.TYPES[typ]["lo"], pm.TYPES[typ]["hi"]
    err = [p - (s_ - lo) / (hi - lo) * 100 for p, s_ in zip(o["_PVTRUE"][1], o["SP"][1])][:24000]
    lag = int(sc.OSC_TONE[typ][0] / 1.5)
    w, out, acc = 2 * lag, [], 0.0
    for i, v in enumerate(err):                                  # remove the slow part (moving mean over 2 periods)
        acc += v - (err[i - w] if i >= w else 0.0)
        if i >= w:
            out.append(v - acc / w)
    return _acf(out, lag), _acf(out, lag // 2), statistics.pstdev(out)


@pytest.mark.parametrize("typ", TYPES)
def test_oscillating_loops_clearly_oscillate(typ):
    """Review 6.1b minor 5: every type shows a clear cycle (in phase one period on, in antiphase half a period on)."""
    best = max((_cycle(typ, "oscillating", seed) for seed in (2, 4)), key=lambda c: c[0])
    a_p, a_half, amp = best
    assert a_p > 0.6 and a_half < -0.3, best
    h_p, h_half, h_amp = _cycle(typ, "healthy", 2)
    assert amp > h_amp


def test_stiction_valve_sticks_and_slips():
    """Review 6.1b minor 6: the valve holds while OP moves, then jumps by about the dead band."""
    o = sim("flow", "stiction", 0)
    v, op = o["_VALVE"][1], o["OP"][1]
    moves = [abs(b - a) for a, b in zip(v, v[1:]) if a != b]
    holds, run = [], 0
    for a, b in zip(v, v[1:]):
        if a == b:
            run += 1
        else:
            holds.append(run)
            run = 0
    assert len(moves) < 0.15 * len(v)
    assert sum(1 for m in moves if m >= pm.STICTION_BAND - pm.STICTION_SLIP - 0.1) >= 0.9 * len(moves)
    assert sum(1 for h in holds if h >= 3) >= 0.95 * len(holds)
    assert sum(1 for a, b in zip(op, op[1:]) if a != b) > 0.5 * len(op)       # OP keeps moving meanwhile
    hv = sim("flow", "healthy", 0)["_VALVE"][1]
    assert sum(1 for a, b in zip(hv, hv[1:]) if a != b) > 0.5 * len(hv)      # a healthy valve follows OP


def test_dead_time_uses_the_actual_interval():
    """Review 6.1b minor 3: after a 6 s gap the delayed value is the one from dead time ago, not one sample ago."""
    d = pm.DeadTime(5000, 0, 1.0)
    assert d.push(0, 1.0) == 1.0
    assert d.push(1500, 2.0) == 1.0
    assert d.push(3000, 3.0) == 1.0
    assert d.push(9000, 4.0) == 3.0          # 9000 - 5000 = 4000: the value pushed at 3000
    assert d.push(10500, 5.0) == 3.0
    assert d.push(14500, 6.0) == 4.0         # 9500: the value pushed at 9000


def test_prefix_with_whitespace_refused(tmp_path):
    for bad in (" root.otsim.cpa", "root.otsim.cpa ", "root.otsim. cpa", "root.otsim.cpa\t"):
        assert not pl.check_prefix(bad), repr(bad)
    csv = tmp_path / "l.csv"
    csv.write_text("loop_id,unit,type\nFIC1,U1,FIC\n")
    assert s.main(["--layout", "synthetic", "--loops-csv", str(csv), "--from", "2026-01-01T00:00:00Z",
                   "--to", "2026-01-01T01:00:00Z", "--plant-prefix", " root.otsim.cpa"]) == 2


def test_mode_map_cli_writes_the_mapped_codes(tmp_path):
    """Review 6.1b minor 6: --mode-map reaches the written MODE values through the CLI."""
    csv = tmp_path / "l.csv"
    csv.write_text("loop_id,unit,type\nFIC1,U1,FIC\n")
    mm = tmp_path / "modes.csv"
    mm.write_text("mode_text,code\nAUT,11\nMAN,12\nCAS,13\n")
    calls = []

    def fake(endpoint, body):
        calls.append(body)
        return {"code": 200}
    assert s.main(["--layout", "synthetic", "--loops-csv", str(csv), "--from", s.iso(DAY0), "--to",
                   s.iso(DAY0 + 6 * 3_600_000), "--mode-map", str(mm), "--execute", "--i-am-on-the-lab",
                   "--http-threads", "1"], transport=fake) == 0
    modes = [v for b in calls if b["measurements"] == ["MODE"] for v in b["values"][0]]
    assert modes and set(modes) <= {11.0, 12.0, 13.0} and 11.0 in modes


def test_day_cache_matches_generate_and_is_fast():
    spec = pl.LoopSpec("LIC9", "U", "level", "healthy")
    cache = DayCache(seed=7)
    a, b = DAY0 + pm.DAY_MS - 90_000, DAY0 + pm.DAY_MS + 90_000          # across midnight
    assert cache.slice(spec, a, b) == list(generate(spec, 7, a, b))
    t0 = time.perf_counter()
    rows = sum(len(cache.slice(spec, DAY0 + pm.DAY_MS + k * 1000, DAY0 + pm.DAY_MS + (k + 1) * 1000)) for k in range(1000))
    per_slice = (time.perf_counter() - t0) / 1000
    assert per_slice < 0.001 and rows > 500 and cache.simulated == 2
    last = cache.latest(spec, "SP", DAY0 + pm.DAY_MS + 5000)
    assert last and last[0] <= DAY0 + pm.DAY_MS + 5000


def test_day_cache_keeps_a_few_days_and_prefetches():
    calls = []

    def fake(spec, day, seed, codes, on_change):
        calls.append(day)
        return {"PV": ([day + 1, day + 2], [1.0, 2.0])}
    cache = DayCache(seed=1, keep=2, simulate=fake)
    specs = [pl.LoopSpec(f"F{i}", "U", "flow") for i in range(3)]
    assert cache.prefetch(specs, DAY0, budget=2) == 2 and cache.prefetch(specs, DAY0, budget=2) == 1
    assert cache.prefetch(specs, DAY0, budget=2) == 0
    for k in range(3):
        cache.day(specs[0], DAY0 + k * pm.DAY_MS)
    assert not cache.has(specs[0], DAY0) and cache.has(specs[0], DAY0 + 2 * pm.DAY_MS)
    assert cache.slice(specs[1], DAY0, DAY0 + 2) == [(DAY0 + 1, "PV", 1.0)]
