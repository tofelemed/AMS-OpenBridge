#!/usr/bin/env python3
"""Loop-types lab test plant: run scenarios and publish the plant like the OT gateway does (LAB ONLY).

Publishes every LT_ loop on the OT broker stand-in exactly like the plant gateway and ams-sims/sim_ot_gateway_mqtt.py:
  OT/HDPE/<FCS>/<class>/<loop>/PIDParams/<PV|SP|OP|MODE|VP>   {value, unit, quality, ts, ...}
MODE is the gateway's number (1 AUT, 2 MAN, 3 CAS, 4 IMAN). The active MQTT_LOOP_SAMPLES data source turns these into
5 s tuples on traverse.cpa.loop.samples.v1. The loops must be registered first (lt_setup.py), or they are parked.

  python lt_sim.py list                      # scenarios and their expected results
  python lt_sim.py list --markdown           # the same as a markdown table (the doc's table)
  python lt_sim.py run --scenario cascade-closed --dry-run      # offline, fast, prints the loops it changes
  python lt_sim.py run --scenario cascade-closed,cascade-open   # publish, one scenario after the other
  python lt_sim.py run --scenario baseline --minutes 60          # whole plant, normal operation

--extra-signals also publishes the Phase 5 leaves (VPB valve B position, SEL selected flag, FF feedforward part).
Leave it off until the data source maps them (param_roles), otherwise ingestion dead-letters them as unknown parameters.
"""
from __future__ import annotations

import argparse
import sys
import time

from lt_common import MQTT_HOST, MQTT_PORT, mqtt_connect, ot_envelope, ot_topic
from lt_plant import Plant
from lt_scenarios import BY_NAME, PHASES, SCENARIOS, markdown_table

DT = 0.25            # controller scan, seconds


def cmd_list(args):
    if args.markdown:
        print(markdown_table())
        return 0
    for s in SCENARIOS:
        print(f"{s.name:26} {s.minutes:5g} min  {s.title}")
        for p in PHASES:
            if p in s.expected:
                print(f"{'':34}{p}: {s.expected[p]}")
    return 0


def fire_events(plant, scenario, elapsed, fired):
    for i, (at, fn) in enumerate(scenario.events):
        if i not in fired and elapsed >= at:
            fn(plant)
            fired.add(i)
            print(f"  [{elapsed:6.0f}s] event {i + 1}/{len(scenario.events)} applied", flush=True)


def report(plant, scenario, elapsed):
    snap = plant.snapshot()
    tags = scenario.loops or tuple(snap)
    parts = [f"{t[3:]} pv={snap[t]['pv']:.2f} sp={snap[t]['sp']:.2f} op={snap[t]['op']:.1f} {snap[t]['mode']}"
             + (f" vp={snap[t]['vp']:.1f}" if snap[t]['vp'] is not None and plant[t].has_vp else "")
             + (" BAD" if plant[t].tx.failed else "")
             for t in tags]
    print(f"  t={elapsed:6.0f}s  " + " | ".join(parts), flush=True)


def publish(client, plant, extra):
    n = 0
    for lp in plant.loops.values():
        leaves = dict(lp.signals())
        if extra:
            leaves.update(lp.extra)
        for item, (value, unit, quality) in leaves.items():
            client.publish(ot_topic(lp.fcs, lp.cls, lp.tag, item),
                           ot_envelope(lp.fcs, lp.cls, lp.tag, item, value, unit, quality), qos=1)
            n += 1
    return n


def run_one(scenario, args, client):
    minutes = args.minutes if args.minutes else scenario.minutes
    plant = Plant(seed=args.seed)
    plant.settle(900.0, DT)
    print(f"== {scenario.name}: {scenario.title} ({minutes:g} min{', dry run' if client is None else ''})", flush=True)
    for p in PHASES:
        if p in scenario.expected:
            print(f"   expected {p}: {scenario.expected[p]}", flush=True)
    fired: set = set()
    total = minutes * 60.0
    elapsed, next_report, published = 0.0, 0.0, 0
    start = time.monotonic()
    while elapsed < total:
        fire_events(plant, scenario, elapsed, fired)
        for _ in range(max(1, round(args.interval / DT))):
            plant.step(DT)
        elapsed += args.interval
        if client is not None:
            published += publish(client, plant, args.extra_signals)
            sleep = start + elapsed - time.monotonic()
            if sleep > 0:
                time.sleep(sleep)
        if elapsed >= next_report:
            report(plant, scenario, elapsed)
            next_report += args.report_every
    print(f"== {scenario.name} done: {published} messages", flush=True)
    return published


def cmd_run(args):
    names = [n.strip() for n in args.scenario.split(",") if n.strip()]
    unknown = [n for n in names if n not in BY_NAME]
    if unknown:
        print(f"Unknown scenario(s): {', '.join(unknown)}. See: python lt_sim.py list", file=sys.stderr)
        return 2
    client = None
    if not args.dry_run:
        client = mqtt_connect("lt-test-plant", args.host, args.port)
        print(f"Publishing to mqtt://{args.host}:{args.port} every {args.interval:g} s", flush=True)
    total = 0
    try:
        for n in names:
            total += run_one(BY_NAME[n], args, client)
    except KeyboardInterrupt:
        print("Stopped.", flush=True)
    finally:
        if client is not None:
            client.loop_stop()
            client.disconnect()
    print(f"Total: {total} messages", flush=True)
    return 0


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    ls = sub.add_parser("list", help="list scenarios and expected results")
    ls.add_argument("--markdown", action="store_true")
    rn = sub.add_parser("run", help="run one or more scenarios")
    rn.add_argument("--scenario", default="baseline", help="comma list, run one after the other")
    rn.add_argument("--minutes", type=float, default=0.0, help="override every scenario's duration")
    rn.add_argument("--interval", type=float, default=1.0, help="seconds between publishes (default 1)")
    rn.add_argument("--report-every", type=float, default=30.0, help="seconds between console lines")
    rn.add_argument("--extra-signals", action="store_true", help="also publish VPB / SEL / FF (Phase 5 leaves)")
    rn.add_argument("--dry-run", action="store_true", help="simulate offline at full speed, publish nothing")
    rn.add_argument("--seed", type=int, default=260)
    rn.add_argument("--host", default=MQTT_HOST)
    rn.add_argument("--port", type=int, default=MQTT_PORT)
    args = ap.parse_args(argv)
    return cmd_list(args) if args.cmd == "list" else cmd_run(args)


if __name__ == "__main__":
    sys.exit(main())
