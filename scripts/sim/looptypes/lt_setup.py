#!/usr/bin/env python3
"""Loop-types lab test plant: register the LT_ loops, their normal modes and structures in CPA, or remove them (LAB ONLY).

Everything goes through the API gateway (cplm-api /api/v1/cpm/*), logged in as admin (AUTH_BOOTSTRAP_PASSWORD from the
lab env file, never printed). Loops come from lt_plant.Plant, so the simulator and the registry can never disagree.

  python lt_setup.py --dry-run        # print what would be sent, call nothing
  python lt_setup.py                  # register (idempotent: re-running updates loops, skips existing structures)
  python lt_setup.py --teardown       # retire the LT_ structures and retire (bulk-delete) the LT_ loops

Structures: every structure is CONFIRMED at once when it is ready (admin decides alone). A cascade is always ready. Ratio,
split range, override and feedforward (Phase 5, CHG-357) are ready once their member signals and settings are there; this
script declares the Phase 5 extra signals in the Loop Registry (VP_B on LT_PIC30320, SEL on LT_FIC10601 / LT_PIC10601, FF on
LT_TIC10501). They only carry values when lt_sim.py runs with --extra-signals AND the lab data source maps the leaves in
param_roles: {"VPB": "vp_b", "SEL": "sel", "FF": "ff"}. A structure that is not ready stays PROPOSED with a plain sentence.
"""
from __future__ import annotations

import argparse
import json
import sys

from lt_common import GATEWAY, Api
from lt_plant import LOCATION, Plant

TOPOLOGY = {("CASCADE", "MASTER"): "CASCADE_MASTER", ("CASCADE", "SLAVE"): "CASCADE_SLAVE",
            "RATIO": "RATIO", "SPLIT_RANGE": "SPLIT_RANGE", "OVERRIDE": "OVERRIDE", "FEEDFORWARD": "FEEDFORWARD"}

# Phase 5 extra signals (CHG-356/357): DCS leaf published by lt_sim --extra-signals -> Loop Registry role
MEMBER_SIGNALS = {"LT_PIC30320": [("VPB", "VP_B")], "LT_FIC10601": [("SEL", "SEL")], "LT_PIC10601": [("SEL", "SEL")],
                  "LT_TIC10501": [("FF", "FF")]}

STRUCTURES = [
    {"kind": "CASCADE", "name": "LT cascade: reactor 1 temperature -> cooling water",
     "note": "Lab test plant (plan item 0.8)",
     "members": [{"loopId": "LT_TIC10101", "role": "MASTER", "outputDrives": "SLAVE_SP"},
                 {"loopId": "LT_FIC10102", "role": "SLAVE", "outputDrives": "VALVE"}]},
    {"kind": "RATIO", "name": "LT ratio: butene / ethylene",
     # R02 B (D07): without a declared basis and bias the engine makes no ratio claim ("basis not declared")
     "parameters": {"ratio": 0.08, "ratioBasis": "MASS", "ratioBias": 0},
     "note": "Lab test plant (plan item 0.8)",
     "members": [{"loopId": "LT_FIC10403", "role": "RATIO_SLAVE", "outputDrives": "VALVE"},
                 {"loopId": "LT_FIC10401", "role": "WILD_FLOW", "outputDrives": "VALVE"}]},
    {"kind": "SPLIT_RANGE", "name": "LT split range: degasser pressure", "note": "Lab test plant (plan item 0.8)",
     # controller output % where each valve is closed / fully open (lt_plant._split_range): A opens 50 -> 100, B opens 50 -> 0
     "parameters": {"aClosedAt": 50, "aOpenAt": 100, "bClosedAt": 50, "bOpenAt": 0, "splitDeadBand": 2},
     "members": [{"loopId": "LT_PIC30320", "role": "MASTER"},
                 {"loopId": "LT_PV30320A", "role": "VALVE_A", "outputDrives": "VALVE",
                  "parameters": {"splitLow": 50, "splitHigh": 100}},
                 {"loopId": "LT_PV30320B", "role": "VALVE_B", "outputDrives": "VALVE",
                  "parameters": {"splitLow": 0, "splitHigh": 50}}]},
    {"kind": "OVERRIDE", "name": "LT override: recycle gas flow / suction pressure", "parameters": {"selector": "LOW"},
     "note": "Lab test plant (plan item 0.8)",
     "members": [{"loopId": "LT_FIC10601", "role": "CANDIDATE", "outputDrives": "VALVE"},
                 {"loopId": "LT_PIC10601", "role": "CANDIDATE", "outputDrives": "VALVE"}]},
    {"kind": "FEEDFORWARD", "name": "LT feedforward: slurry feed -> heater temperature", "note": "Lab test plant (plan item 0.8)",
     "members": [{"loopId": "LT_FIC10501", "role": "FF_INPUT"},
                 {"loopId": "LT_TIC10501", "role": "SLAVE", "outputDrives": "VALVE"}]},
]


def loop_requests(plant: Plant) -> list:
    prefix = "/".join(LOCATION[k] for k in ("site", "area", "unit"))
    out = []
    for lp in plant.loops.values():
        roles = ["PV", "SP", "OP", "MODE"] + (["VP"] if lp.has_vp else [])
        tags = [{"signalRole": r, "unsPath": f"{prefix}/{lp.tag.lower()}.{r.lower()}", "sourceSystem": "ot-gateway",
                 "sourceTag": f"{lp.fcs}.{lp.tag}.{r}"} for r in roles]
        tags += [{"signalRole": role, "unsPath": f"{prefix}/{lp.tag.lower()}.{leaf.lower()}", "sourceSystem": "ot-gateway",
                  "sourceTag": f"{lp.fcs}.{lp.tag}.{leaf}"} for leaf, role in MEMBER_SIGNALS.get(lp.tag, [])]
        topology = TOPOLOGY.get((lp.structure, lp.role)) or TOPOLOGY.get(lp.structure) or "SINGLE"
        out.append({
            "loopId": lp.tag, "displayName": f"LT test: {lp.desc}", "site": LOCATION["site"], "area": LOCATION["area"],
            "unit": LOCATION["unit"], "loopType": lp.loop_type, "criticality": "low", "tags": tags,
            "enableMonitoring": lp.monitored,
            "engineering": {"opMin": 0, "opMax": 100, "pvMin": lp.lo, "pvMax": lp.hi, "pvUnit": lp.unit},
            "model": {"topology": topology,
                      "commandPath": "OP_TO_SLAVE_SP" if topology == "CASCADE_MASTER" else "OP_TO_VALVE"},
        })
    return out


def normal_modes(plant: Plant) -> dict:
    return {tag: lp.normal_mode for tag, lp in plant.loops.items()}


def fail(msg):
    print(f"FAILED: {msg}", file=sys.stderr)
    sys.exit(1)


def require_structures_api(api: Api):
    status, body = api.call("GET", "/api/v1/cpm/structures?kind=CASCADE")
    if status != 200:
        fail(f"GET /api/v1/cpm/structures answered {status} ({json.dumps(body)[:200]}). Is cplm-api (Phase 1 build) healthy?")


def existing_structures(api: Api, loop_ids) -> list:
    seen, out = set(), []
    for lid in loop_ids:
        status, body = api.call("GET", f"/api/v1/cpm/structures?loopId={lid}")
        if status != 200:
            fail(f"list structures for {lid}: HTTP {status} {json.dumps(body)[:200]}")
        for s in body.get("structures", []):
            if s["structureId"] not in seen:
                seen.add(s["structureId"])
                out.append(s)
    return out


def setup(api: Api, plant: Plant):
    loops = loop_requests(plant)
    status, body = api.call("POST", "/api/v1/cpm/loops/bulk-activate", {"loops": loops}, timeout=180)
    if status != 200:
        fail(f"bulk-activate HTTP {status}: {json.dumps(body)[:400]}")
    bad = [r for r in body.get("results", []) if not r.get("ok")]
    print(f"Loops: {body.get('activated')} activated / {body.get('requested', len(loops))} requested")
    for r in bad:
        print(f"  {r.get('loopId')}: [{r.get('code')}] {r.get('error')}")
    if body.get("warning"):
        print(f"  warning: {body['warning']}")
    if bad:
        fail("some loops were not activated")

    for tag, word in normal_modes(plant).items():
        status, resp = api.call("PUT", f"/api/v1/cpm/loops/{tag}/normal-mode", {"normalMode": word})
        if status != 200:
            fail(f"normal mode {tag}={word}: HTTP {status} {json.dumps(resp)[:200]}")
    print(f"Normal modes set on {len(plant.loops)} loops")

    live = [s for s in existing_structures(api, plant.loops) if s["status"] != "RETIRED"]
    for req in STRUCTURES:
        dup = next((s for s in live if s["kind"] == req["kind"] and s["name"] == req["name"]), None)
        if dup:
            print(f"Structure {req['kind']:12} already {dup['status']:9} {dup['structureId']}  ({req['name']})")
            continue
        status, resp = api.call("POST", "/api/v1/cpm/structures", req)
        if status != 201:
            fail(f"create {req['kind']}: HTTP {status} {json.dumps(resp)[:300]}")
        s = resp["structure"]
        note = f"  - {resp['message']}" if resp.get("message") else ""
        print(f"Structure {s['kind']:12} {s['status']:9} {s['structureId']}  ({s['name']}){note}")


def teardown(api: Api, plant: Plant):
    for s in existing_structures(api, plant.loops):
        if s["status"] == "RETIRED":
            continue
        status, resp = api.call("POST", f"/api/v1/cpm/structures/{s['structureId']}/retire",
                                {"note": "Lab test plant teardown"})
        print(f"Retire {s['kind']:12} {s['structureId']}: HTTP {status}"
              + ("" if status == 200 else f" {json.dumps(resp)[:200]}"))
    status, body = api.call("POST", "/api/v1/cpm/loops/bulk-delete", {"loopIds": list(plant.loops)}, timeout=180)
    if status != 200:
        fail(f"bulk-delete HTTP {status}: {json.dumps(body)[:300]}")
    print(f"Loops retired: {body.get('deleted')} / {body.get('requested')}; assets released: {body.get('assetsReleased')};"
          f" not found: {len(body.get('notFound') or [])}")


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--teardown", action="store_true", help="retire the LT_ structures and loops")
    ap.add_argument("--dry-run", action="store_true", help="print the requests, call nothing")
    ap.add_argument("--gateway", default=GATEWAY)
    args = ap.parse_args(argv)
    plant = Plant()
    if args.dry_run:
        print(json.dumps({"bulkActivate": {"loops": loop_requests(plant)}, "normalModes": normal_modes(plant),
                          "structures": STRUCTURES}, indent=1))
        return 0
    api = Api(args.gateway)
    user = api.login()
    print(f"Logged in to {args.gateway} as {user}")
    require_structures_api(api)
    (teardown if args.teardown else setup)(api, plant)
    return 0


if __name__ == "__main__":
    sys.exit(main())
