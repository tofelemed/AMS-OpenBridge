#!/usr/bin/env python3
"""Loop-types lab test plant: run many scenarios in ONE plant run (LAB ONLY).

A scenario changes only its own structure's loops, so scenarios of different structures can share one plant, and
scenarios of the same structure run side by side on renamed copies of that structure's loops (prefix LTA_, LTB_, ...).
Each copy has its own pair memory in the Long job. One thread per assignment, each with its own Plant; all publish to
the OT broker stand-in exactly like lt_sim.py.

  python lt_batch.py setup  LTA=cascade-open LTB=cascade-slave-man         # register copies, normal modes, structures
  python lt_batch.py setup  LT=ratio-normal+split-normal                   # LT = the main LT_ loops (no rename)
  python lt_batch.py run    LT=ratio-normal+split-normal LTA=cascade-open --minutes 35 --extra-signals
  python lt_batch.py teardown LTA LTB                                       # retire copy structures, bulk-delete copies

setup is idempotent: a live structure of the same kind and name is updated while PROPOSED (settings from lt_setup) and
confirmed when its readiness says ready. The main LT_ loops themselves are registered by lt_setup.py.
"""
from __future__ import annotations

import argparse
import copy
import json
import sys
import threading
import time

import lt_setup
from lt_common import Api, mqtt_connect, ot_envelope, ot_topic
from lt_plant import Plant
from lt_scenarios import BY_NAME
from lt_sim import DT

GROUPS = {
    "standalone": ("LT_FIC10302", "LT_LIC30101"),
    "cascade": ("LT_TIC10101", "LT_FIC10102"),
    "ratio": ("LT_FIC10401", "LT_FIC10403"),
    "split-range": ("LT_PIC30320", "LT_PV30320A", "LT_PV30320B"),
    "override": ("LT_FIC10601", "LT_PIC10601"),
    "feedforward": ("LT_FIC10501", "LT_TIC10501"),
}
KIND = {"cascade": "CASCADE", "ratio": "RATIO", "split-range": "SPLIT_RANGE", "override": "OVERRIDE",
        "feedforward": "FEEDFORWARD"}


def ren(tag: str, prefix: str) -> str:
    return tag if prefix == "LT" else prefix + tag[2:]          # LT_TIC10101 -> LTA_TIC10101


def parse(assignments):
    out = []
    for a in assignments:
        prefix, _, names = a.partition("=")
        scen = [BY_NAME[n] for n in names.split("+") if n]
        groups = [s.group for s in scen]
        if any(g not in GROUPS for g in groups):
            raise SystemExit(f"{a}: only standalone / cascade / ratio / split-range / override / feedforward scenarios batch")
        if len(set(groups)) != len(groups):
            raise SystemExit(f"{a}: two scenarios of one structure need two prefixes")
        out.append((prefix, scen))
    return out


# ── setup / teardown ─────────────────────────────────────────────────────────

def structure_request(group, prefix):
    req = copy.deepcopy(next(s for s in lt_setup.STRUCTURES if s["kind"] == KIND[group]))
    if prefix != "LT":
        req["name"] = f"{prefix} copy: {req['name']}"
    for m in req["members"]:
        m["loopId"] = ren(m["loopId"], prefix)
    return req


def loop_copies(plant, tags, prefix):
    out = []
    for r in lt_setup.loop_requests(plant):
        if r["loopId"] not in tags:
            continue
        r = copy.deepcopy(r)
        old = r["loopId"]
        r["loopId"] = ren(old, prefix)
        r["displayName"] = f"{prefix} copy: " + r["displayName"]
        for t in r["tags"]:
            t["unsPath"] = t["unsPath"].replace(old.lower(), r["loopId"].lower())
            t["sourceTag"] = t["sourceTag"].replace(old, r["loopId"])
        out.append(r)
    return out


def ensure_structure(api, req):
    live = lt_setup.existing_structures(api, [m["loopId"] for m in req["members"]])
    s = next((x for x in live if x["status"] != "RETIRED" and x["kind"] == req["kind"] and x["name"] == req["name"]), None)
    if s is None:
        st, resp = api.call("POST", "/api/v1/cpm/structures", req)
        if st != 201:
            lt_setup.fail(f"create {req['name']}: HTTP {st} {json.dumps(resp)[:300]}")
        s = resp["structure"]
    elif s["status"] == "PROPOSED":
        st, resp = api.call("PUT", f"/api/v1/cpm/structures/{s['structureId']}", req)
        if st != 200:
            lt_setup.fail(f"edit {req['name']}: HTTP {st} {json.dumps(resp)[:300]}")
        s = resp["structure"]
    if s["status"] == "PROPOSED":
        _, rd = api.call("GET", f"/api/v1/cpm/structures/{s['structureId']}/readiness")
        if (rd or {}).get("ready"):
            st, resp = api.call("POST", f"/api/v1/cpm/structures/{s['structureId']}/confirm", {"note": "lab test plant"})
            s = resp.get("structure", s) if st == 200 else s
        else:
            print(f"    not ready: {json.dumps((rd or {}).get('items'))[:300]}")
    print(f"  structure {s['kind']:12} {s['status']:9} {s['structureId']}  {s['name']}")


def setup(api, plan):
    plant = Plant()
    for prefix, scen in plan:
        groups = [s.group for s in scen]
        tags = [t for g in groups for t in GROUPS[g]]
        if prefix != "LT":
            loops = loop_copies(plant, tags, prefix)
            st, body = api.call("POST", "/api/v1/cpm/loops/bulk-activate", {"loops": loops}, timeout=180)
            bad = [r for r in (body or {}).get("results", []) if not r.get("ok")]
            if st != 200 or bad:
                lt_setup.fail(f"{prefix} bulk-activate HTTP {st}: {json.dumps(bad or body)[:300]}")
            for t in tags:
                st, resp = api.call("PUT", f"/api/v1/cpm/loops/{ren(t, prefix)}/normal-mode",
                                    {"normalMode": plant[t].normal_mode})
                if st != 200:
                    lt_setup.fail(f"normal mode {ren(t, prefix)}: HTTP {st} {json.dumps(resp)[:200]}")
        print(f"{prefix}: {len(tags)} loops ({', '.join(ren(t, prefix) for t in tags)})")
        for g in groups:
            if g in KIND:
                ensure_structure(api, structure_request(g, prefix))


def teardown(api, prefixes):
    ids = []
    for prefix in prefixes:
        if prefix == "LT":
            raise SystemExit("teardown of the main LT_ loops: use lt_setup.py --teardown")
        ids += [ren(t, prefix) for tags in GROUPS.values() for t in tags]
    live = lt_setup.existing_structures(api, [] if not ids else [i for i in ids if _registered(api, i)])
    for s in live:
        if s["status"] != "RETIRED":
            st, _ = api.call("POST", f"/api/v1/cpm/structures/{s['structureId']}/retire", {"note": "lab batch teardown"})
            print(f"retire {s['kind']:12} {s['structureId']}: HTTP {st}")
    st, body = api.call("POST", "/api/v1/cpm/loops/bulk-delete", {"loopIds": ids}, timeout=180)
    print(f"bulk-delete HTTP {st}: deleted {(body or {}).get('deleted')} of {len(ids)}")


def _registered(api, loop_id):
    st, _ = api.call("GET", f"/api/v1/cpm/loops/{loop_id}/normal-mode")
    return st == 200


# ── run ──────────────────────────────────────────────────────────────────────

class Merged:
    """Several scenarios of different structures as one (events of all of them, by time)."""

    def __init__(self, scen):
        self.events = sorted((e for s in scen for e in s.events), key=lambda e: e[0])


def run_one(prefix, scen, minutes, extra, log, totals):
    plant = Plant(seed=260)
    plant.settle(900.0, DT)
    tags = [t for s in scen for t in GROUPS[s.group]]
    merged = Merged(scen)
    client = mqtt_connect(f"lt-batch-{prefix}")
    fired: set = set()
    elapsed, n, next_log = 0.0, 0, 0.0
    start = time.monotonic()
    try:
        while elapsed < minutes * 60.0:
            before = len(fired)
            _fire(plant, merged, elapsed, fired)
            if len(fired) != before:
                log(f"{prefix} t={elapsed:.0f}s event(s) applied ({len(fired)}/{len(merged.events)})")
            for _ in range(int(round(1.0 / DT))):
                plant.step(DT)
            elapsed += 1.0
            for tag in tags:
                lp = plant[tag]
                leaves = dict(lp.signals())
                if extra:
                    leaves.update(lp.extra)
                name = ren(tag, prefix)
                for item, (value, unit, quality) in leaves.items():
                    client.publish(ot_topic(lp.fcs, lp.cls, name, item),
                                   ot_envelope(lp.fcs, lp.cls, name, item, value, unit, quality), qos=1)
                    n += 1
            if elapsed >= next_log:
                snap = plant.snapshot()
                log(f"{prefix} t={elapsed:.0f}s " + " | ".join(
                    f"{ren(t, prefix)} pv={snap[t]['pv']:.2f} sp={snap[t]['sp']:.2f} op={snap[t]['op']:.1f} {snap[t]['mode']}"
                    + (f" vp={snap[t]['vp']:.1f}" if plant[t].has_vp else "") + (" BAD" if plant[t].tx.failed else "")
                    for t in tags))
                next_log += 300.0
            sleep = start + elapsed - time.monotonic()
            if sleep > 0:
                time.sleep(sleep)
    finally:
        client.loop_stop()
        client.disconnect()
        totals[prefix] = n
        log(f"{prefix} done: {n} messages")


def _fire(plant, merged, elapsed, fired):
    for i, (at, fn) in enumerate(merged.events):
        if i not in fired and elapsed >= at:
            fn(plant)
            fired.add(i)


def run(plan, minutes, extra):
    lock = threading.Lock()

    def log(msg):
        with lock:
            print(time.strftime("%H:%M:%S"), msg, flush=True)

    totals: dict = {}
    log(f"start {minutes:g} min: " + "  ".join(f"{p}={'+'.join(s.name for s in sc)}" for p, sc in plan))
    threads = [threading.Thread(target=run_one, args=(p, sc, minutes, extra, log, totals), daemon=True) for p, sc in plan]
    for t in threads:
        t.start()
    try:
        for t in threads:
            t.join()
    except KeyboardInterrupt:
        log("stopped")
    log(f"total {sum(totals.values())} messages")


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=("setup", "run", "teardown"))
    ap.add_argument("items", nargs="+", help="PREFIX=scenario[+scenario...] (setup/run) or PREFIX (teardown)")
    ap.add_argument("--minutes", type=float, default=35.0)
    ap.add_argument("--extra-signals", action="store_true", help="also publish VPB / SEL / FF")
    args = ap.parse_args(argv)
    if args.cmd == "run":
        run(parse(args.items), args.minutes, args.extra_signals)
        return 0
    api = Api()
    api.login()
    if args.cmd == "setup":
        setup(api, parse(args.items))
    else:
        teardown(api, [i.partition("=")[0] for i in args.items])
    return 0


if __name__ == "__main__":
    sys.exit(main())
