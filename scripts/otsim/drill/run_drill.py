#!/usr/bin/env python3
"""CHG-237 (task 6.1c) - run the data-gap backfill lab drills D0-D9 (LAB ONLY, never shipped).

  python scripts/otsim/drill/run_drill.py --drill D2 --loops-csv loops.csv --downtime FROM TO
  python scripts/otsim/drill/run_drill.py --drill all ...          (D0..D9 in order; D8 needs --clean-since, 25 h clean)
  python scripts/otsim/drill/run_drill.py --drill D9 --dry-run      (prints every action, touches nothing)

The OT twin must be running (scripts/otsim/ot_twin.py run ...). Each drill appends one row to
docs/next-release/data-gap-backfill-test-results.md (not in a dry run). Credentials (never printed) come from the
environment or the lab env file: AUTH_BOOTSTRAP_PASSWORD (user admin) or, with --superadmin, LAB_SUPERADMIN_USERNAME /
LAB_SUPERADMIN_PASSWORD; IOTDB_USER / IOTDB_PASSWORD (read-only queries); OTSIM_READER_PASSWORD (only to create the OT
data source); OTSIM_WRITER_PASSWORD (D4's OT fill, through the twin).
"""
from __future__ import annotations

import argparse
import os
import sys
from types import SimpleNamespace

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(1, os.path.dirname(HERE))
import checks as ck  # noqa: E402
import labenv  # noqa: E402
import results  # noqa: E402
from ctx import Ctx, iso, parse_iso  # noqa: E402
from drills import DRILL_NAMES, run_one  # noqa: E402
from lab import Lab, LabError  # noqa: E402
from twin_control import default_state_dir  # noqa: E402

REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
RESULTS = os.path.join(REPO, "docs", "next-release", "data-gap-backfill-test-results.md")
ORDER = list(DRILL_NAMES)


def parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--drill", default="all", help="D0..D9, a comma list, or all")
    p.add_argument("--dry-run", action="store_true", help="print what would be done; touch nothing")
    p.add_argument("--loops-csv", help="the twin's loops CSV (D4 writes the missing OT part through the twin)")
    p.add_argument("--fcs-csv")
    p.add_argument("--seed", type=int, default=42)
    p.add_argument("--direct-percent", type=float, default=3.0)
    p.add_argument("--downtime", nargs=2, metavar=("FROM", "TO"), help="the lab's own downtime (D0 history, D1)")
    p.add_argument("--d5-loop", help="the loop D5 cuts (default: the first drill loop)")
    p.add_argument("--d6-range", nargs=2, metavar=("FROM", "TO"),
                   help="D6: back-fill this range instead of a new 90-min cut (a longer load is easier to restart mid-way)")
    p.add_argument("--d8-range", nargs=2, metavar=("FROM", "TO"), help="D8 range (default: now-13h .. now-1h)")
    p.add_argument("--ns-source", help="D9: id of an OT data source with ns timestamps (else that case is skipped)")
    p.add_argument("--cut-min", type=float, default=90)
    p.add_argument("--d3-cut-min", type=float, default=60, help="D3 and D3b")
    p.add_argument("--d4-cut-min", type=float, default=150)
    p.add_argument("--d4-hole-min", type=float, default=90, help="the OT hole in the middle of the D4 cut")
    p.add_argument("--clean-since", help="D8: the twin ran with no cut since this time (ISO UTC)")
    p.add_argument("--past-skew-s", type=int, default=300, help="fallback for loop_ingest.past_skew_max_seconds")
    p.add_argument("--hole-min", type=float, default=30)
    p.add_argument("--flush-rate", type=int, default=500)
    p.add_argument("--run-timeout-min", type=float, default=180)
    p.add_argument("--auto-wait-min", type=float, default=120)
    p.add_argument("--kpi-timeout-min", type=float, default=90)
    p.add_argument("--gateway", default="http://localhost:8081")
    p.add_argument("--flink", default="http://127.0.0.1:8082")
    p.add_argument("--iotdb", default="http://127.0.0.1:8181", help="lab IoTDB REST from the host")
    p.add_argument("--ds-rest-url", default="http://iotdb:8181",
                   help="the OT data source's REST address as ingestion-service reaches it in the compose network")
    p.add_argument("--ot-prefix", default="root.otsim.cpa")
    p.add_argument("--loop-prefix", help="our historian tree (default: LOOP_ROOT_PREFIX of the lab env file)")
    p.add_argument("--env-file", default=labenv.DEFAULT_ENV_FILE)
    p.add_argument("--superadmin", action="store_true", help="log in as the lab superadmin instead of admin")
    p.add_argument("--twin-state", default=default_state_dir())
    p.add_argument("--results", default=RESULTS)
    p.add_argument("--probe-records", type=int, default=60000, help="live-topic records read per partition")
    p.add_argument("--gate-probe-records", type=int, default=50000, help="gate-result records read per partition (D8)")
    p.add_argument("--min-free-gb", type=float, default=10.0)
    return p


def config(a) -> SimpleNamespace:
    prefix = a.loop_prefix or labenv.lookup("LOOP_ROOT_PREFIX", a.env_file, "root.site1.cpm")[0]
    return SimpleNamespace(
        gateway=a.gateway.rstrip("/"), flink=a.flink.rstrip("/"), iotdb=a.iotdb.rstrip("/"), ds_rest_url=a.ds_rest_url,
        env_file=a.env_file, superadmin=a.superadmin, pg_container="ams-postgres", pg_user="ams_user",
        kafka_container="ams-kafka", kafka_bootstrap="kafka:9092", ingestion_container="traverse-ingestion-service",
        taskmanager_container="ams-flink-taskmanager", twin_state=a.twin_state, loops_csv=a.loops_csv, fcs_csv=a.fcs_csv,
        seed=a.seed, direct_percent=a.direct_percent, ot_prefix=a.ot_prefix, loop_prefix=prefix,
        live_topic=labenv.lookup("INGESTION_LOOP_SAMPLES_TOPIC", a.env_file, "traverse.cpa.loop.samples.v1")[0],
        downtime=tuple(parse_iso(x) for x in a.downtime) if a.downtime else None, d5_loop=a.d5_loop,
        d6_range=tuple(parse_iso(x) for x in a.d6_range) if a.d6_range else None,
        d4_cut_min=a.d4_cut_min, d4_hole_min=a.d4_hole_min, past_skew_s=a.past_skew_s,
        clean_since=parse_iso(a.clean_since) if a.clean_since else None,
        d8_range=tuple(parse_iso(x) for x in a.d8_range) if a.d8_range else None, ns_source=a.ns_source,
        cut_min=a.cut_min, d3_cut_min=a.d3_cut_min, hole_min=a.hole_min, flush_rate=a.flush_rate,
        run_timeout_min=a.run_timeout_min, auto_wait_min=a.auto_wait_min, kpi_timeout_min=a.kpi_timeout_min,
        probe_records=a.probe_records, gate_probe_records=a.gate_probe_records, min_free_gb=a.min_free_gb,
        drives=["C:\\", "D:\\"] if os.name == "nt" else ["/"],
        dry_loops=["FIC10401", "PIC20101", "TIC20201", "LIC20301", "AIC30101"])


def chosen(text: str) -> list:
    if text.strip().lower() == "all":
        return list(ORDER)
    by = {n.upper(): n for n in ORDER}
    names = [x.strip().upper() for x in text.split(",") if x.strip()]
    bad = [n for n in names if n not in by]
    if bad:
        raise ValueError(f"unknown drill(s) {bad}; use {', '.join(ORDER)} or all")
    return [by[n] for n in names]


def main(argv=None, lab_factory=Lab) -> int:
    a = parser().parse_args(argv)
    try:
        names = chosen(a.drill)
    except ValueError as e:
        print(f"error: {e}", file=sys.stderr)
        return 2
    cfg = config(a)
    lab = lab_factory(cfg, a.dry_run)
    ctx = Ctx(lab, cfg)
    print(f"drills {','.join(names)} | gateway {cfg.gateway} | historian {cfg.loop_prefix} | OT {cfg.ot_prefix} | "
          f"results {a.results if not a.dry_run else '(dry run: not written)'}")
    try:
        lab.login()
    except LabError as e:
        print(f"error: {e}", file=sys.stderr)
        return 2
    failed = 0
    for name in names:
        res = run_one(name, ctx)
        line = results.row(res, iso)
        verdict, _ = ck.verdict(res.checks, res.error, res.info)
        failed += verdict not in ("PASS", "INFO")
        print(f"{name}: {'DRY RUN (nothing checked)' if a.dry_run else verdict}")
        for c in res.checks:
            print(f"  [{'SKIP' if c.skipped else 'ok' if c.ok else 'FAIL'}] {c.name}: {c.evidence}{' -- ' + c.detail if c.detail and not c.ok else ''}")
        if a.dry_run:
            print(f"[dry-run] results row: {line}")
        else:
            results.append(a.results, line)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
