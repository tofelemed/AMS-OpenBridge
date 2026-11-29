#!/usr/bin/env python3
"""CHG-237 (task 6.1c) - the OT twin (LAB ONLY, never shipped: the release bundle excludes scripts/otsim/).

A real-time process that plays the plant DCS for a set of loops: every second it generates the slice (last, now] with
the shared generator (signal_api / process_models: the same values the seeder writes as history) and sends it
  live  -> MQTT, lab broker localhost:1886 (ams-mosquitto-test), OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item}, the
           envelope of scripts/sim/loop_step_sim.py with "ts" = the sample time;
  OT    -> the lab OT test DB (IoTDB REST insertTablet), plant layout under root.otsim.cpa.

  python ot_twin.py run --loops-csv loops.csv [--fcs-csv fcs.csv] [--loops drill|all|L1,L2] --i-am-on-the-lab
         [--history-from 2026-11-26T00:00:00Z --history-to 2026-11-28T09:00:00Z]   (write D0 first, then go live)
         [--extra-live-loops [N]]   (N more alnum loops live, default 40; status.json lists them as "extra_loops", "loops" stays
                                     the drill set; a twin restart is a control event)
  python ot_twin.py cut --loops all|L1,L2 [--buffer]   stop the live output (OT continues); --buffer keeps it
  python ot_twin.py restore [--flush-rate 500] [--replay first|concurrent]
  python ot_twin.py ot-hole --loops ... --on|--off     the OT output skips those loops while on
  python ot_twin.py history --loops-csv ... --from A --to B [--loops ...] --i-am-on-the-lab   (OT only, then exit)
  python ot_twin.py clear-retained --loops-csv ... [--dry-run | --i-am-on-the-lab]   one-time, before the drills
  python ot_twin.py republish            an integrity publish of every loop's current values (after an ingestion restart)
  python ot_twin.py status [--json]      |      python ot_twin.py stop

--dry-run prints what would be sent and written, opens no connection. Credentials only from the environment or the lab
env file, never printed: OTSIM_WRITER_PASSWORD (IoTDB user otsim_writer); MQTT user MOSQUITTO_TEST_USER (default
ams_ingest), password MOSQUITTO_TEST_PASSWORD / SIM_OT_MQTT_PASSWORD (else the compose default of ams-mosquitto-test).
"""
from __future__ import annotations

import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import labenv  # noqa: E402
from plant_layout import (DEFAULT_PREFIX, build_specs, check_prefix, device_path, load_loops,  # noqa: E402
                          parse_pairs, safe_node, stable_int)
from process_models import DAY_MS, simulate_day  # noqa: E402
from signal_api import DayCache  # noqa: E402
from twin_control import (CONTROL, REPLAY_MODES, STATUS, command, default_state_dir, empty_control,  # noqa: E402
                          parse_loops, read_json, twin_running, write_json)
from twin_runtime import (DryPublisher, MqttPublisher, OtSink, Twin, clear_retained, iso_ms, run_loop,  # noqa: E402
                          topic)
from writer import TabletWriter  # noqa: E402

DRILL_QUOTA = (("flow", 3), ("pressure", 2), ("temperature", 2), ("level", 2), ("generic", 1))
COMPOSE_MQTT_PASSWORD = "ams-ingest-test"     # docker-compose.yml default of ams-mosquitto-test (no secret: in the repo)


def parse_ms(v: str) -> int:
    from synth_seed import parse_ms as p
    return p(v)


def choose_drill_set(specs, size: int = 10, seed: int = 42):
    """Mixed loop types (3 flow, 2 pressure, 2 temperature, 2 level, 1 other), misbehaving loops first, then by hash."""
    # only loops whose OT device node is the loop id itself: ingestion matches the node exactly (task 6.1h fix 6)
    specs = [s for s in specs if safe_node(s.loop_id) == s.loop_id]
    order = sorted(specs, key=lambda s: (s.behaviour == "healthy", stable_int(seed, "drill", s.loop_id)))
    picked = []
    for typ, n in DRILL_QUOTA:
        picked += [s for s in order if s.loop_type == typ][:n]
    picked += [s for s in order if s not in picked][:max(0, size - len(picked))]
    return sorted(picked[:size], key=lambda s: s.loop_id)


def renamed_loops(specs) -> list:
    """Loops whose OT device node differs from the loop id (IoTDB cannot store the id unchanged, e.g. DEMO-LIC-023)."""
    return [s.loop_id for s in specs if safe_node(s.loop_id) != s.loop_id]


def choose_extra_loops(specs, drill_ids, n: int, seed: int = 42):
    """Task 6.1i: n extra loops the twin publishes live (MQTT and OT) next to the drill set, so the live source has a plant-like
    population: alnum loop ids whose OT device node is the id itself, never a drill loop, ranked by a hash of the seed (the same
    CSV, seed and n always give the same loops)."""
    drill = set(drill_ids)
    pool = [s for s in specs if s.loop_id not in drill and s.loop_id.isalnum() and safe_node(s.loop_id) == s.loop_id]
    pool.sort(key=lambda s: (stable_int(seed, "extra", s.loop_id), s.loop_id))
    return sorted(pool[:max(0, n)], key=lambda s: s.loop_id)


def all_specs(a):
    from seed_otsim import load_csv_map
    rows = load_loops(a.loops_csv)
    if a.fcs_csv:
        fm = load_csv_map(a.fcs_csv)
        rows = [(r[0], r[1], r[2], fm.get(r[0], r[3]), r[4]) for r in rows]
    return build_specs(rows, a.seed, a.direct_percent, parse_pairs(a.behavior_map))


def load_specs(a):
    specs = all_specs(a)
    choice = (a.loops or "drill").strip()
    if choice.lower() == "drill":
        return choose_drill_set(specs, a.drill_size, a.seed)
    if choice.lower() == "all":
        return specs
    by = {s.loop_id: s for s in specs}
    want = [x.strip() for x in choice.split(",") if x.strip()]
    missing = [w for w in want if w not in by]
    if missing:
        raise ValueError(f"loops not in the CSV: {', '.join(missing)}")
    return [by[w] for w in want]


def mode_codes(a):
    if not a.mode_map:
        return None
    from seed_otsim import load_csv_map
    return {k.upper(): v for k, v in load_csv_map(a.mode_map, float).items()}


def ot_writer(a, execute: bool, threads: int, log=print, retries: int = 0):
    """retries: 0 for the live sink (its worker retries at the next hand-over), a few for history writes."""
    if not execute:
        return TabletWriter(None, False, threads=1, out=log)
    from seed_otsim import rest_transport
    password, source = labenv.lookup("OTSIM_WRITER_PASSWORD", a.env_file)
    if not password:
        raise ValueError("OTSIM_WRITER_PASSWORD is not set (environment or lab env file)")
    log(f"OT IoTDB {a.rest_url} as {a.ot_user} (password from {source})")
    return TabletWriter(rest_transport(a.rest_url, a.ot_user, password, retries=retries, timeout=20), True,
                        threads=threads, out=log)


def write_history(specs, seed: int, codes, from_ms: int, to_ms: int, writer, prefix: str, log=print) -> int:
    """OT history for [from, to) with the same generator the live output uses (D0, or a later OT fill for D4)."""
    total = 0
    for i, spec in enumerate(specs, 1):
        dev, n0 = device_path(prefix, spec), total
        for day in range(from_ms - from_ms % DAY_MS, to_ms, DAY_MS):
            for param, (ts, vals) in simulate_day(spec, day, seed, codes).items():
                sel = [j for j, t in enumerate(ts) if from_ms <= t < to_ms]
                if sel:
                    total += writer.write(dev, param, [ts[j] for j in sel], [vals[j] for j in sel])
        log(f"history [{i}/{len(specs)}] {dev}: {total - n0} points")
    writer.close()
    return total


def twin_prefix_ok(prefix: str) -> bool:
    """The twin writes only under root.otsim (the lab OT user's grants; root.traverse.ua is the plant's own tree)."""
    return check_prefix(prefix) and (prefix == "root.otsim" or prefix.startswith("root.otsim."))


def run_config(a) -> dict:
    """What the harness needs to repeat the twin's values (D4's OT fill): reported in status.json."""
    absolute = (lambda p: os.path.abspath(p) if p else None)
    return {"loops_csv": absolute(a.loops_csv), "fcs_csv": absolute(a.fcs_csv), "seed": a.seed,
            "direct_percent": a.direct_percent, "behavior_map": a.behavior_map, "mode_map": absolute(a.mode_map),
            "ot_prefix": a.ot_prefix, "rest_url": a.rest_url, "ot_user": a.ot_user,
            "extra_live_loops": getattr(a, "extra_live_loops", 0)}


def mqtt_credentials(a) -> tuple:
    user, _ = labenv.lookup(("OTSIM_MQTT_USER", "MOSQUITTO_TEST_USER", "SIM_OT_MQTT_USERNAME"), a.env_file, "ams_ingest")
    pw, source = labenv.lookup(("OTSIM_MQTT_PASSWORD", "MOSQUITTO_TEST_PASSWORD", "SIM_OT_MQTT_PASSWORD"),
                               a.env_file, COMPOSE_MQTT_PASSWORD)
    print(f"MQTT user {user} (password from {source})")
    return user, pw


ALL_ITEMS = ("PV", "SP", "OP", "MODE", "VP", "P", "I", "D", "GW")


def cmd_clear_retained(a, client=None) -> int:
    """One-time setup before the drills: delete retained messages on the twin's loops (an empty retained publish).
    --dry-run connects and READS the broker (which topics hold a retained message) and publishes nothing."""
    if not a.dry_run and not a.i_am_on_the_lab:
        print("clearing retained messages writes to the lab broker: add --i-am-on-the-lab (or use --dry-run)",
              file=sys.stderr)
        return 2
    specs = load_specs(a)
    own = [topic(s, item) for s in specs for item in ALL_ITEMS]
    pub = None
    if client is None:
        user, pw = mqtt_credentials(a)
        pub = MqttPublisher(a.host, a.port, user, pw, f"otsim-clear-{os.getpid()}")
        deadline = time.time() + 15
        while not pub.connected and time.time() < deadline:
            time.sleep(0.2)
        if not pub.connected:
            pub.close()
            print(f"error: MQTT {a.host}:{a.port} did not connect", file=sys.stderr)
            return 1
        client = pub.client
    try:
        clear_retained(client, {s.loop_id for s in specs}, own, a.listen_seconds, dry_run=a.dry_run)
    finally:
        if pub:
            pub.close()
    return 0


def cmd_run(a) -> int:
    execute = not a.dry_run
    if execute and not a.i_am_on_the_lab:
        print("a live run writes to the lab: add --i-am-on-the-lab (or use --dry-run)", file=sys.stderr)
        return 2
    if not twin_prefix_ok(a.ot_prefix):
        print("--ot-prefix must be at or below root.otsim", file=sys.stderr)
        return 2
    specs, codes = load_specs(a), mode_codes(a)
    extras = []
    if a.extra_live_loops:
        if (a.loops or "drill").strip().lower() != "drill":
            print("--extra-live-loops adds to the drill set: use it with --loops drill", file=sys.stderr)
            return 2
        extras = choose_extra_loops(all_specs(a), [s.loop_id for s in specs], a.extra_live_loops, a.seed)
        if len(extras) < a.extra_live_loops:
            print(f"warning: the loops CSV holds only {len(extras)} eligible extra loop(s) (alnum, not drill), "
                  f"{a.extra_live_loops} asked", file=sys.stderr)
    for loop in renamed_loops(specs):
        print(f"warning: loop {loop} is written as OT device node {safe_node(loop)}: ingestion cannot find it on the OT side",
              file=sys.stderr)
    start_ms = int(time.time() * 1000)
    print(f"OT twin: {len(specs)} loops ({', '.join(f'{s.loop_id}:{s.loop_type}/{s.behaviour}' for s in specs)}), "
          f"seed {a.seed}, OT prefix {a.ot_prefix}, MQTT {a.host}:{a.port}, state {a.state_dir}"
          f"{' [DRY RUN: nothing is sent or written]' if a.dry_run else ''}")
    if a.history_from:
        h0, h1 = parse_ms(a.history_from), parse_ms(a.history_to) if a.history_to else start_ms
        if not h0 < h1 <= start_ms:
            print("--history-to must be after --history-from and not in the future", file=sys.stderr)
            return 2
        hw = ot_writer(a, execute, threads=4, retries=3)
        n = write_history(specs, a.seed, codes, h0, h1, hw, a.ot_prefix)
        print(f"history {iso_ms(h0)} .. {iso_ms(h1)}: {'wrote' if execute else 'would write'} {n} OT points")
        start_ms = h1 if not a.history_to else int(time.time() * 1000)   # OT continues from the history's end
    drill_count = len(specs)
    specs = specs + extras                               # the extras go live and to OT like the drill loops, no history
    cache = DayCache(a.seed, codes)
    for spec in specs:                                   # simulate today before the first tick (0.5-1 s per loop)
        cache.day(spec, start_ms - start_ms % DAY_MS)
    live_from = int(time.time() * 1000)                  # MQTT carries only what happens from now on
    old = read_json(os.path.join(a.state_dir, CONTROL), {}) or {}
    ctl = dict(empty_control(), seq=old.get("seq", 0) + 1, restore=old.get("restore", 0))   # a run starts uncut
    if execute:
        stop_file = os.path.join(a.state_dir, "stop")
        if os.path.exists(stop_file):
            os.remove(stop_file)
        write_json(os.path.join(a.state_dir, CONTROL), ctl)
        user, pw = mqtt_credentials(a)
        pub = MqttPublisher(a.host, a.port, user, pw, f"otsim-twin-{os.getpid()}")
    else:
        pub = DryPublisher()
    ot = OtSink(ot_writer(a, execute, threads=1), a.ot_prefix)
    twin = Twin(specs, cache, pub, ot, a.state_dir, start_ms, a.ot_every, a.retain, control=ctl,
                live_from_ms=live_from, config=run_config(a), extra_loops=[s.loop_id for s in extras])
    if not execute:
        twin.write_status = lambda *_: None              # a dry run leaves no state behind
        twin.history_enabled = False
    twin.record(start_ms, "start", loops=[s.loop_id for s in specs[:drill_count]], extra_loops=[s.loop_id for s in extras])
    ticks = run_loop(twin, max_ticks=a.dry_run_seconds if a.dry_run else None)
    ot.close()
    pub.close()
    if execute:
        twin.write_status(int(time.time() * 1000), "stopped")
    twin.log_line(int(time.time() * 1000))
    print(f"stopped after {ticks} ticks")
    return 0


def cmd_history(a) -> int:
    if not a.dry_run and not a.i_am_on_the_lab:
        print("history writes to the lab: add --i-am-on-the-lab (or use --dry-run)", file=sys.stderr)
        return 2
    if not twin_prefix_ok(a.ot_prefix):
        print("--ot-prefix must be at or below root.otsim", file=sys.stderr)
        return 2
    f, t = parse_ms(a.from_), parse_ms(a.to)
    if t <= f:
        print("--to must be after --from", file=sys.stderr)
        return 2
    n = write_history(load_specs(a), a.seed, mode_codes(a), f, t, ot_writer(a, not a.dry_run, threads=4, retries=3),
                      a.ot_prefix)
    print(f"{'wrote' if not a.dry_run else 'would write'} {n} OT points for {iso_ms(f)} .. {iso_ms(t)}")
    return 0


def cmd_control(a) -> int:
    path = os.path.join(a.state_dir, CONTROL)
    loops = parse_loops(a.loops) if getattr(a, "loops", None) else None
    ctl = command(read_json(path, None) or empty_control(), a.cmd, loops=loops, buffer=getattr(a, "buffer", False),
                  on=not getattr(a, "off", False), flush_rate=getattr(a, "flush_rate", 500),
                  replay=getattr(a, "replay", "first"), now_ms=int(time.time() * 1000))
    if a.dry_run:
        print(f"[dry-run] would write {path}: {ctl}")
        return 0
    ctl["written_ms"] = int(time.time() * 1000)
    write_json(path, ctl)
    deadline = time.time() + a.wait
    while time.time() < deadline:
        st = read_json(os.path.join(a.state_dir, STATUS)) or {}
        fresh = st.get("tick_ms", 0) >= ctl.get("written_ms", 0) - 1000
        if fresh and st.get("applied_seq", 0) >= ctl["seq"]:           # also a final "stopped" status (stop)
            print(f"{a.cmd}: applied (seq {ctl['seq']})")
            return 0
        if not twin_running(st):
            break
        time.sleep(0.25)
    print(f"{a.cmd}: saved (seq {ctl['seq']}) but the twin did not confirm it - is it running? (status: {a.state_dir})",
          file=sys.stderr)
    return 3


def cmd_status(a) -> int:
    st = read_json(os.path.join(a.state_dir, STATUS))
    running = twin_running(st)
    if a.json:
        import json
        print(json.dumps(dict(st or {}, running=running)))
        return 0 if running else 3
    if not st:
        print(f"no twin status in {a.state_dir}")
        return 3
    cut = st.get("cut")
    print(f"{'RUNNING' if running else 'NOT RUNNING'} pid {st.get('pid')} last tick {iso_ms(st.get('tick_ms', 0))}\n"
          f"  loops ({len(st.get('loops', []))}): {', '.join(st.get('loops', []))}\n"
          f"  cut: {'none' if cut is None else cut}{' buffering' if st.get('buffering') else ''}, buffered "
          f"{st.get('buffered')}, flushing {st.get('flushing')} ({st.get('replay')}), dropped {st.get('dropped')}\n"
          f"  ot-hole: {', '.join(st.get('ot_hole') or []) or 'none'}\n"
          f"  sent {st.get('sent')} msgs (MQTT {'up' if st.get('mqtt_connected') else 'DOWN'}), OT points "
          f"{st.get('ot_points')} (failures {st.get('ot_failures')}, backlog {st.get('ot_backlog')})"
          f"{' last error: ' + st['ot_last_error'] if st.get('ot_last_error') else ''}")
    return 0 if running else 3


def parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--state-dir", default=default_state_dir(), help="control/status files (outside the repo)")
    sub = p.add_subparsers(dest="cmd", required=True)

    def loops_args(q, required_csv=True):
        q.add_argument("--loops-csv", required=required_csv, help="loop_id,fcs,cls,unit,type (export-loops.sql)")
        q.add_argument("--fcs-csv", help="loop_id,fcs (export-fcs.sql)")
        q.add_argument("--loops", default="drill", help="'drill' (10 mixed types), 'all' or a comma list")
        q.add_argument("--drill-size", type=int, default=10)
        q.add_argument("--seed", type=int, default=42, help="must match the seeder and the harness")
        q.add_argument("--direct-percent", type=float, default=3.0)
        q.add_argument("--behavior-map", default="")
        q.add_argument("--mode-map", help="CSV mode_text,code (the data source's mode_value_map)")
        q.add_argument("--ot-prefix", default=DEFAULT_PREFIX)
        q.add_argument("--rest-url", default="http://127.0.0.1:8181", help="lab IoTDB REST from the host")
        q.add_argument("--ot-user", default="otsim_writer")
        q.add_argument("--env-file", default=labenv.DEFAULT_ENV_FILE)
        q.add_argument("--dry-run", action="store_true")
        q.add_argument("--i-am-on-the-lab", action="store_true")

    r = sub.add_parser("run", help="play the DCS: live MQTT + OT historian, every second")
    loops_args(r)
    r.add_argument("--host", default="localhost")
    r.add_argument("--port", type=int, default=1886)
    r.add_argument("--retain", action="store_true",
                   help="retain live messages (default off, as loop_step_sim; flushed messages are never retained)")
    r.add_argument("--ot-every", type=float, default=1.0, help="seconds between OT write batches (10 for --loops all)")
    r.add_argument("--extra-live-loops", nargs="?", type=int, const=40, default=0, metavar="N",
                   help="also publish N more alnum loops of the CSV live (default 40 when given without a number; never drill "
                        "loops): a plant-like live population for the per-loop drills and D11; the OT history stays drill-only")
    r.add_argument("--history-from", help="write the OT history from here before going live (D0)")
    r.add_argument("--history-to", help="... up to here (default: the start of the live run)")
    r.add_argument("--dry-run-seconds", type=int, default=3)
    cr = sub.add_parser("clear-retained", help="one-time setup: delete retained messages on the twin's loops")
    loops_args(cr)
    cr.add_argument("--host", default="localhost")
    cr.add_argument("--port", type=int, default=1886)
    cr.add_argument("--listen-seconds", type=float, default=5.0, help="how long to collect retained messages")
    h = sub.add_parser("history", help="write OT history for a range, then exit")
    loops_args(h)
    h.add_argument("--from", dest="from_", required=True)
    h.add_argument("--to", required=True)
    c = sub.add_parser("cut", help="stop the live output for loops (OT continues)")
    c.add_argument("--loops", required=True)
    c.add_argument("--buffer", action="store_true", help="keep the cut messages; restore flushes them")
    rs = sub.add_parser("restore", help="start the live output again (flush the buffer first)")
    rs.add_argument("--flush-rate", type=int, default=500, help="messages per second")
    rs.add_argument("--replay", choices=REPLAY_MODES, default="first")
    o = sub.add_parser("ot-hole", help="the OT output skips loops while on")
    o.add_argument("--loops", required=True)
    g = o.add_mutually_exclusive_group(required=True)
    g.add_argument("--on", action="store_true")
    g.add_argument("--off", action="store_true")
    sub.add_parser("stop", help="stop the twin cleanly")
    sub.add_parser("republish", help="publish every loop's current values now (e.g. after an ingestion restart)")
    s = sub.add_parser("status", help="print the twin's state")
    s.add_argument("--json", action="store_true")
    for q in (c, rs, o, sub.choices["stop"], sub.choices["republish"]):
        q.add_argument("--wait", type=float, default=15.0, help="seconds to wait for the twin to confirm")
        q.add_argument("--dry-run", action="store_true")
    return p


def main(argv=None) -> int:
    a = parser().parse_args(argv)
    try:
        if a.cmd == "run":
            return cmd_run(a)
        if a.cmd == "clear-retained":
            return cmd_clear_retained(a)
        if a.cmd == "history":
            return cmd_history(a)
        if a.cmd == "status":
            return cmd_status(a)
        return cmd_control(a)
    except ValueError as e:
        print(f"error: {e}", file=sys.stderr)
        return 2
    except RuntimeError as e:                                    # seed_otsim.IoTDBError: the OT IoTDB refused or is down
        print(f"error: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
