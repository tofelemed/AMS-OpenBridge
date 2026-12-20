#!/usr/bin/env python3
"""Loop-types lab test plant: check that the LT_ loops reach the pipeline (LAB ONLY, read-only).

  samples    reads the last --minutes of traverse.cpa.loop.samples.v1 and lists, per LT_ loop: tuples seen, the mode
             sequence, the last PV / SP / OP / VP and quality (confluent-kafka on the host, no group).
  metadata   reads the compacted traverse.cpa.ams.metadata.updates from the start and shows each LT_ loop's
             cplm.loop.structure value (normal mode + confirmed memberships) as cplm-api last published it.
  iotdb      `select last *` per LT_ device under the lab loop root (root.hdpev2.cpm) via the IoTDB REST port 8181.
  registry   the LT_ loops, normal modes and structures as the API returns them.
  prm        subscribes to prm/data/+/device_diagnostics on the OT broker stand-in for --seconds and lists the rows.
  results    the newest Long record and fused gate result per LT loop (and lt_batch copies LTA_.., --prefix) from the last
             --minutes: the cascade pair record, the Phase 5 structure object, the diagnosis, flags and NOT_EVALUATED gates.

  python lt_verify.py samples --minutes 10     # after (or during) a run
  python lt_verify.py all --minutes 10
  python lt_verify.py prm --seconds 60         # start it, then run prm_sim.py
  python lt_verify.py results --minutes 45 --prefix LT_,LTA_,LTB_ [--window 12h] [--full]
"""
from __future__ import annotations

import argparse
import base64
import json
import sys
import urllib.request
from collections import OrderedDict

from lt_common import Api, lookup

SAMPLES = "traverse.cpa.loop.samples.v1"
METADATA = "traverse.cpa.ams.metadata.updates"
IOTDB_ROOT = "root.hdpev2.cpm"
PREFIX = "LT_"


KAFKA = "127.0.0.1:9093"     # host listener of ams-kafka (127.0.0.1, not localhost; see ams-sims/_host_kafka_check.py)


def consume(topic, since_minutes=0.0):
    """LT_ records of `topic` from `since_minutes` ago (0 = from the beginning) up to the end offsets seen at start.
    confluent-kafka in ASSIGN mode (no consumer group: on a busy lab a group join alone can take minutes)."""
    import time
    from confluent_kafka import Consumer, TopicPartition
    c = Consumer({"bootstrap.servers": KAFKA, "group.id": "lt-verify-unused", "enable.auto.commit": False})
    try:
        meta = c.list_topics(topic, timeout=20).topics[topic]
        parts = [TopicPartition(topic, p) for p in sorted(meta.partitions)]
        since_ms = int((time.time() - since_minutes * 60) * 1000) if since_minutes > 0 else 0
        starts = c.offsets_for_times([TopicPartition(topic, p.partition, since_ms) for p in parts], timeout=30) \
            if since_ms else [TopicPartition(topic, p.partition, -2) for p in parts]          # -2 = beginning
        ends = {p.partition: c.get_watermark_offsets(p, timeout=20)[1] for p in parts}
        assign = [tp for tp in starts if tp.offset >= 0 or tp.offset == -2]
        todo = {tp.partition for tp in assign if tp.offset == -2 or tp.offset < ends[tp.partition]}
        todo = {p for p in todo if ends[p] > 0}
        c.assign(assign)
        idle = 0
        while todo and idle < 10:
            m = c.poll(2.0)
            if m is None:
                idle += 1
                continue
            idle = 0
            if m.error():
                continue
            key = (m.key() or b"").decode("utf-8", "replace")
            if key.upper().startswith(PREFIX):
                yield key, (m.value() or b"").decode("utf-8", "replace")
            if m.offset() >= ends[m.partition()] - 1:
                todo.discard(m.partition())
    finally:
        c.close()


def cmd_samples(args):
    print(f"Reading {SAMPLES}: the last {args.minutes:g} min ...", flush=True)
    stats: dict = OrderedDict()
    for key, value in consume(SAMPLES, args.minutes):
        try:
            s = json.loads(value)
        except ValueError:
            continue
        st = stats.setdefault(s.get("loop_id", key), {"n": 0, "modes": [], "quality": set(), "last": None})
        st["n"] += 1
        mode = s.get("mode")
        if not st["modes"] or st["modes"][-1] != mode:
            st["modes"].append(mode)
        st["quality"].add(s.get("quality"))
        st["last"] = s
    if not stats:
        print("No LT_ tuples seen. Is the simulator running, the loops registered and the data source active?")
        return 1
    for loop in sorted(stats):
        st = stats[loop]
        last = st["last"]
        vals = " ".join(f"{k}={last[k]:.2f}" for k in ("pv", "sp", "op", "vp") if isinstance(last.get(k), (int, float)))
        print(f"  {loop:13} {st['n']:4} tuples  modes {' -> '.join(map(str, st['modes'])):18} "
              f"quality {','.join(sorted(map(str, st['quality']))):12} last {vals}")
    print(f"{len(stats)} LT_ loop(s) seen")
    return 0


def cmd_metadata(args):
    print(f"Reading {METADATA} from the start ...", flush=True)
    last = {}
    for key, value in consume(METADATA):
        last[key] = value
    if not last:
        print("No LT_ evidence envelopes found.")
        return 1
    for key in sorted(last):
        try:
            env = json.loads(last[key])
        except ValueError:
            print(f"  {key}: not JSON")
            continue
        print(f"  {key:13} {json.dumps(find_structure(env))[:220]}")
    return 0


def find_structure(node):
    """The cplm.loop.structure value wherever the envelope keeps it (parameters list or map)."""
    if isinstance(node, dict):
        for k, v in node.items():
            if k == "cplm.loop.structure":
                return json.loads(v) if isinstance(v, str) else v
            if v == "cplm.loop.structure":
                val = node.get("value")
                return json.loads(val) if isinstance(val, str) else val
            found = find_structure(v)
            if found is not None:
                return found
    elif isinstance(node, list):
        for item in node:
            found = find_structure(item)
            if found is not None:
                return found
    return None


def iotdb_query(sql):
    user, _ = lookup("IOTDB_USER", "root")
    password, _ = lookup("IOTDB_PASSWORD", "root")
    req = urllib.request.Request("http://localhost:8181/rest/v2/query", data=json.dumps({"sql": sql}).encode(),
                                 method="POST")
    req.add_header("Content-Type", "application/json")
    req.add_header("Authorization", "Basic " + base64.b64encode(f"{user}:{password}".encode()).decode())
    with urllib.request.urlopen(req, timeout=30) as resp:
        return json.loads(resp.read())


def cmd_iotdb(args):
    from lt_plant import Plant
    for tag in Plant().loops:
        try:
            r = iotdb_query(f"select last * from {IOTDB_ROOT}.{tag}")
        except Exception as e:      # noqa: BLE001 - report and go on
            print(f"  {tag:13} query failed: {str(e)[:120]}")
            continue
        vals = r.get("values") or []
        ts = r.get("timestamps") or []
        if not ts:
            print(f"  {tag:13} no rows")
            continue
        series = {p.rsplit(".", 1)[-1]: v for p, v in zip(vals[0], vals[1])} if len(vals) >= 2 else {}
        print(f"  {tag:13} last {max(ts)} ms  " + " ".join(f"{k}={v}" for k, v in sorted(series.items())))
    return 0


def cmd_registry(args):
    api = Api()
    api.login()
    status, body = api.call("GET", "/api/v1/cpm/loops")
    loops = [l for l in (body or {}).get("loops", []) if str(l.get("loopId", "")).upper().startswith(PREFIX)]
    print(f"Registry: {len(loops)} LT_ loop(s) (HTTP {status})")
    for l in sorted(loops, key=lambda x: x["loopId"]):
        _, nm = api.call("GET", f"/api/v1/cpm/loops/{l['loopId']}/normal-mode")
        print(f"  {l['loopId']:13} {l.get('loopType', ''):4} normal mode {json.dumps((nm or {}).get('normalMode'))}")
    seen = set()
    for l in loops:
        _, body = api.call("GET", f"/api/v1/cpm/structures?loopId={l['loopId']}")
        for s in (body or {}).get("structures", []):
            if s["structureId"] in seen:
                continue
            seen.add(s["structureId"])
            members = ", ".join(f"{m['loopId']} {m['role']}" for m in s["members"])
            print(f"  structure {s['kind']:12} {s['status']:9} {members}")
    return 0


LONG = "traverse.cpa.clpm.feature.long.v1"
GATES = "traverse.cpa.clpm.gate.results.v1"
DROP = ("state_segments", "samples_detail")      # long arrays, not needed to read the verdict


def _compact(obj, full):
    if not isinstance(obj, dict):
        return json.dumps(obj)
    obj = {k: v for k, v in obj.items() if k not in DROP and v not in (None, [], {})}
    text = json.dumps(obj, separators=(",", ":"))
    return text if full or len(text) <= 1400 else text[:1400] + " ..."


def _newest(topic, minutes, prefixes, window):
    newest = {}
    for key, value in consume_prefixes(topic, minutes, prefixes):
        try:
            v = json.loads(value)
        except ValueError:
            continue
        kind = v.get("window_kind") or v.get("windowKind")
        if window and kind != window:
            continue
        end = v.get("window_end_ms") or v.get("windowEndMs") or 0
        k = (key, kind)
        if k not in newest or end >= newest[k][0]:
            newest[k] = (end, v)
    return newest


def cmd_results(args):
    import datetime as dt
    prefixes = tuple(p.strip().upper() for p in args.prefix.split(",") if p.strip())
    for title, topic in (("Long records", LONG), ("Fused gate results", GATES)):
        print(f"== {title} ({topic}), last {args.minutes:g} min", flush=True)
        for (key, kind), (end, v) in sorted(_newest(topic, args.minutes, prefixes, args.window).items()):
            when = dt.datetime.fromtimestamp(end / 1000, dt.timezone.utc).strftime("%H:%M") if end else "?"
            head = (f"{key:14} {kind} end {when}Z n={v.get('sample_count', v.get('sampleCount', ''))}"
                    f" diag={v.get('diagnosis') or v.get('primary_diagnosis') or ''} flags={v.get('flags') or ''}")
            print(head)
            elig = v.get("eligibility")
            if isinstance(elig, dict) and elig:
                print("    eligibility " + _compact(elig, args.full))
            for part in ("cascade", "structure", "normal_mode_detail"):
                if v.get(part):
                    print(f"    {part} " + _compact(v[part], args.full))
    return 0


def consume_prefixes(topic, minutes, prefixes):
    """consume() for several loop-id prefixes in one pass (str.startswith takes a tuple)."""
    global PREFIX
    old = PREFIX
    PREFIX = tuple(prefixes)
    try:
        yield from consume(topic, minutes)
    finally:
        PREFIX = old


def cmd_prm(args):
    import time
    from lt_common import mqtt_connect
    rows = []
    client = mqtt_connect("lt-verify-prm")
    client.on_message = lambda c, u, m: rows.append((m.topic, m.payload))
    client.subscribe("prm/data/+/device_diagnostics", qos=1)
    print(f"Subscribed to prm/data/+/device_diagnostics for {args.seconds} s ...", flush=True)
    time.sleep(args.seconds)
    client.loop_stop()
    client.disconnect()
    ids = set()
    for topic, payload in rows:
        d = json.loads(payload)["data"]
        dup = " DUPLICATE event_id" if d["event_id"] in ids else ""
        ids.add(d["event_id"])
        print(f"  {topic}  {d['tag_name']:12} code {d['fault_code']} {d['ne107_category']:2} ts_start {d['ts_start']}{dup}")
    print(f"{len(rows)} PRM row(s) received")
    return 0 if rows else 1


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("what", choices=("samples", "metadata", "iotdb", "registry", "prm", "results", "all"))
    ap.add_argument("--minutes", type=float, default=10.0, help="samples: how far back to read")
    ap.add_argument("--seconds", type=int, default=60, help="prm: how long to listen")
    ap.add_argument("--prefix", default="LT_", help="results: comma list of loop-id prefixes")
    ap.add_argument("--window", default="", help="results: only this window kind (12h / 24h)")
    ap.add_argument("--full", action="store_true", help="results: do not shorten the objects")
    args = ap.parse_args(argv)
    steps = {"samples": cmd_samples, "metadata": cmd_metadata, "iotdb": cmd_iotdb, "registry": cmd_registry}
    if args.what == "prm":
        return cmd_prm(args)
    if args.what == "results":
        return cmd_results(args)
    order = list(steps) if args.what == "all" else [args.what]
    rc = 0
    for name in order:
        print(f"== {name}")
        rc |= steps[name](args) or 0
    return rc


if __name__ == "__main__":
    sys.exit(main())
