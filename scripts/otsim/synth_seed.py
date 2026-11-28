"""CHG-230 - synthetic near-industrial OT data (--layout synthetic of seed_otsim.py). LAB ONLY, never shipped.

Needs no source historian: every loop is simulated (process_models.py) and written in the plant layout through
writer.py. Same arguments -> same data (seeded per loop and UTC day), so a later run can add the second half of a gap.
"""
from __future__ import annotations

import datetime as dt

from plant_layout import (DEFAULT_MODE_CODES, DEFAULT_PREFIX, build_specs, check_prefix, device_path, load_loops,
                          parse_pairs, stable_int)
from process_models import DAY_MS, simulate_day
from writer import TabletWriter

HOLE_BLOCK_MS = 600_000        # percentage holes are made of 10-minute blocks, spread evenly


def add_args(p) -> None:
    g = p.add_argument_group("synthetic layout (--layout synthetic)")
    g.add_argument("--loops-csv", help="CSV loop_id[,unit][,type] (export: scripts/otsim/export-loops.sql)")
    g.add_argument("--fcs-csv", help="optional CSV loop_id,fcs merged over the loops CSV (export-fcs.sql)")
    g.add_argument("--seed", type=int, default=42, help="same arguments and seed give the same data")
    g.add_argument("--direct-percent", type=float, default=3.0, help="%% of loops placed directly under the prefix")
    g.add_argument("--behavior-map", default="", help="force behaviours, e.g. FIC101=frozen,LIC7=stiction "
                   "(healthy oscillating sluggish stiction frozen)")
    g.add_argument("--hole-percent", type=float, default=0.0, help="drop this %% of the range as 10-minute blocks")
    g.add_argument("--hole", nargs=2, action="append", metavar=("FROM", "TO"), default=[],
                   help="drop [FROM, TO) UTC for every loop (repeatable; scenarios S9, S10)")
    g.add_argument("--only-range", nargs=2, action="append", metavar=("FROM", "TO"), default=[],
                   help="write only [FROM, TO) UTC (repeatable), e.g. the second half of a gap (S9)")
    g.add_argument("--tablet-rows", type=int, default=20000)
    g.add_argument("--http-threads", type=int, default=4)
    g.add_argument("--dry-run-loops", type=int, default=2, help="dry run simulates only this many loops, then extrapolates")


def parse_ms(v: str) -> int:
    d = dt.datetime.fromisoformat(v.replace("Z", "+00:00"))
    if d.tzinfo is None:
        d = d.replace(tzinfo=dt.timezone.utc)
    return int(d.timestamp() * 1000)


def _ranges(pairs) -> list[tuple[int, int]]:
    out = [(parse_ms(a), parse_ms(b)) for a, b in pairs]
    if any(b <= a for a, b in out):
        raise ValueError("a range must end after it starts")
    return out


def hole_keeper(spec_id: str, seed: int, percent: float, holes, only):
    """Return keep(ts_ms) -> bool combining percentage holes, explicit holes and write-only ranges."""
    off = (stable_int(seed, "hole", spec_id) % 1000) / 1000.0
    frac = percent / 100.0

    def keep(t: int) -> bool:
        if only and not any(a <= t < b for a, b in only):
            return False
        if any(a <= t < b for a, b in holes):
            return False
        return not (frac and ((t // HOLE_BLOCK_MS) * 0.6180339887 + off) % 1.0 < frac)
    return keep


def select(specs, spec: str):
    if spec.strip().lower() == "all":
        return list(specs)
    want = [x.strip() for x in spec.split(",") if x.strip()]
    by = {s.loop_id: s for s in specs}
    missing = [w for w in want if w not in by]
    if missing:
        raise ValueError(f"loops not in the CSV: {', '.join(missing)}")
    return [by[w] for w in want]


def run(a, transport, out=print) -> int:
    """Simulate and write. Returns the number of points written (or that a dry run would write)."""
    if not check_prefix(a.plant_prefix):
        raise ValueError("--plant-prefix must be at or below root.traverse.ua or root.otsim")
    if not a.loops_csv:
        raise ValueError("--loops-csv is required for --layout synthetic")
    a_ms, b_ms = parse_ms(a.from_), parse_ms(a.to)
    if b_ms <= a_ms:
        raise ValueError("--to must be after --from")
    from seed_otsim import load_csv_map
    execute = a.execute and not a.dry_run
    rows = load_loops(a.loops_csv)
    if a.fcs_csv:
        fm = load_csv_map(a.fcs_csv)
        rows = [(r[0], r[1], r[2], fm.get(r[0], r[3]), r[4]) for r in rows]
    specs = build_specs(rows, a.seed, a.direct_percent, parse_pairs(a.behavior_map))
    chosen = select(specs, a.loops)
    if not execute:
        chosen = chosen[:a.dry_run_loops]
    mm = None
    if a.mode_map:
        mm = {k.upper(): v for k, v in load_csv_map(a.mode_map, float).items()}
    holes, only = _ranges(a.hole), _ranges(a.only_range)
    w = TabletWriter(transport, execute, ns=a.ns, tablet_rows=a.tablet_rows, threads=a.http_threads, out=out)
    out(f"{'writing' if execute else 'dry run, simulating'} {len(chosen)} of {len(specs)} loops, "
        f"{a.from_} .. {a.to}, prefix {a.plant_prefix}, {'ns' if a.ns else 'ms'} timestamps")
    try:
        for i, spec in enumerate(chosen, 1):
            dev = device_path(a.plant_prefix, spec)
            keep = hole_keeper(spec.loop_id, a.seed, a.hole_percent, holes, only)
            n0 = w.points
            for day in range(a_ms - a_ms % DAY_MS, b_ms, DAY_MS):
                if only and not any(x < day + DAY_MS and day < y for x, y in only):
                    continue
                for param, (ts, vals) in simulate_day(spec, day, a.seed, mm or DEFAULT_MODE_CODES).items():
                    sel = [j for j, t in enumerate(ts) if a_ms <= t < b_ms and keep(t)]
                    if sel:
                        w.write(dev, param, [ts[j] for j in sel], [vals[j] for j in sel])
            out(f"[{i}/{len(chosen)}] {dev} {spec.loop_type}/{spec.behaviour}: {w.points - n0} points, "
                f"{w.rate():,.0f} points/s overall")
    finally:
        w.close()
    total = w.points
    if not execute:
        est = total * len(specs) // max(len(chosen), 1) if chosen else 0
        out(f"would write {total} points for {len(chosen)} loops (about {est} for all {len(specs)} loops); nothing sent")
    else:
        out(f"wrote {total} points in {w.tablets} tablets, {w.rate():,.0f} points/s")
    return total
