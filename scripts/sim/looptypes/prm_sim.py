#!/usr/bin/env python3
"""Yokogawa PRM device-diagnostics simulator for the loop-types test plant (plan section 4.3, item 0.8; LAB ONLY).

Publishes what the Instrumental exporter + relay publish: topic prm/data/<relay>/device_diagnostics, one JSON message
per diagnostic row, envelope {timestamp, data:{...}}. The feed sends ONLY CHANGES, at most one row per device per hourly
export; a device that does not change sends nothing. Devices are the LT_ test loops' transmitters and positioners.

Quirks reproduced on purpose (CPA's PRM adapter must handle them, plan 4.3):
  * ts_start is Tehran local time wrongly labelled Z (UTC + 3 h 30 min with a Z suffix)
  * code 30 (no communication) is labelled ne107_category F by the exporter, but is not a device failure
  * ts_end is always "", active_flag always false (fixed placeholders)

Scenarios:
  timeline  (default) five export cycles covering plan section 7's device row: OK / F / C / S / M, code 30 then a real
            F on the same device, a duplicate event_id, an unknown tag (LT_XT99999), a device that never reports
            (LT_LT30199 is in the device list but never published)
  random    change-only random walk: each export, each device changes state with --change-prob
  set       one row per --set TAG=STATE (STATE = OK, F, C, S, M or COMM)

Timing: --mode realistic = one export per hour (the real feed); --mode fast = one export every --cycle-s seconds.

  python prm_sim.py --print                                   # show the timeline rows, publish nothing
  python prm_sim.py --mode fast --cycle-s 10                  # the timeline, one export every 10 s
  python prm_sim.py --scenario set --set LT_FT10102=F         # one row now
Broker: the OT broker stand-in (mosquitto-test, host 1886) by default, where CPA's ingestion data sources connect.
"""
from __future__ import annotations

import argparse
import json
import random
import sys
import time
import uuid
from datetime import datetime, timezone

from lt_common import MQTT_HOST, MQTT_PORT, TEHRAN, mqtt_connect

# tag -> (device_id, device_type_code, model, manufacturer, loop)
DEVICES = {
    "LT_TT10101": (9101, "Temperature Transmitter", "YTA610", "Yokogawa", "LT_TIC10101"),
    "LT_FT10102": (9102, "Flow Transmitter", "EJA110E", "Yokogawa", "LT_FIC10102"),
    "LT_FV10102": (9103, "Valve Positioner", "YVP110", "Yokogawa", "LT_FIC10102"),
    "LT_FT10302": (9104, "Flow Transmitter", "EJA110E", "Yokogawa", "LT_FIC10302"),
    "LT_FV10302": (9105, "Valve Positioner", "DVC6200", "Fisher", "LT_FIC10302"),
    "LT_LT30101": (9106, "Level Transmitter", "EJA210E", "Yokogawa", "LT_LIC30101"),
    "LT_FT10405": (9107, "Flow Transmitter", "ROTAMASS TI", "Yokogawa", "LT_FIC10405"),
    "LT_FT10401": (9108, "Flow Transmitter", "EJA110E", "Yokogawa", "LT_FIC10401"),
    "LT_FT10403": (9109, "Flow Transmitter", "ROTAMASS TI", "Yokogawa", "LT_FIC10403"),
    "LT_PT30320": (9110, "Pressure Transmitter", "EJA530E", "Yokogawa", "LT_PIC30320"),
    "LT_PV30320A": (9111, "Valve Positioner", "YVP110", "Yokogawa", "LT_PV30320A"),
    "LT_PV30320B": (9112, "Valve Positioner", "YVP110", "Yokogawa", "LT_PV30320B"),
    "LT_FT10601": (9113, "Flow Transmitter", "EJA110E", "Yokogawa", "LT_FIC10601"),
    "LT_PT10601": (9114, "Pressure Transmitter", "EJA530E", "Yokogawa", "LT_PIC10601"),
    "LT_FT10501": (9115, "Flow Transmitter", "EJA110E", "Yokogawa", "LT_FIC10501"),
    "LT_TT10501": (9116, "Temperature Transmitter", "YTA610", "Yokogawa", "LT_TIC10501"),
    "LT_TV10501": (9117, "Valve Positioner", "DVC6200", "Fisher", "LT_TIC10501"),
    "LT_LT30199": (9118, "Level Transmitter", "EJA210E", "Yokogawa", None),     # in the list, never reports
}
NEVER_REPORTS = "LT_LT30199"
UNKNOWN_TAG = "LT_XT99999"

# state -> (fault_code, ne107_category, severity, description, cause, remedy, category)
STATES = {
    "OK": (20, "OK", 0, "Normal", "", "", "Normal"),
    "COMM": (30, "F", 3, "Communication error", "No response from the device on the HART / FF segment",
             "Check the cable, barrier and HART modem; check the device power", "Communication"),
    "F": (50, "F", 3, "Sensor failure", "Sensor or amplifier fault detected by the device self-check",
          "Replace the sensor module or the device", "Failure"),
    "C": (40, "C", 2, "Function check: simulation active", "The device output is simulated or in a loop test",
          "End the simulation / loop test from the field communicator", "Function check"),
    "S": (40, "S", 2, "Out of specification: process value out of range", "The process value is outside the sensor range",
          "Check the process conditions and the range setting", "Out of specification"),
    "M": (40, "M", 1, "Maintenance required: travel accumulation limit", "The valve travel counter passed its alarm limit",
          "Plan the valve maintenance at the next opportunity", "Maintenance"),
}
POSITIONER_F = ("Valve travel deviation", "The valve position does not follow the demand (sticking or stuck valve)",
                "Check the valve stem, packing and actuator air supply")

# five export cycles: [(tag, state, "dup" = re-send the row last published for this tag with the SAME event_id)]
TIMELINE = [
    [("LT_TT10101", "OK"), ("LT_FT10102", "OK"), ("LT_FV10102", "OK"), ("LT_FT10302", "OK"), ("LT_FV10302", "M"),
     ("LT_PT30320", "S"), ("LT_FT10401", "C"), ("LT_FT10403", "OK"), ("LT_PV30320B", "OK")],
    [("LT_FT10102", "F"), ("LT_FT10403", "COMM")],
    [("LT_FT10403", "F"), ("LT_FT10401", "OK"), ("LT_FT10102", "dup"), (UNKNOWN_TAG, "F")],
    [("LT_FT10102", "OK"), ("LT_PV30320B", "F"), ("LT_FV10302", "OK")],
    [("LT_FT10403", "OK"), ("LT_PT30320", "OK"), ("LT_PV30320B", "OK")],
]


def row(tag: str, state: str, started: datetime, export: datetime, event_id: str | None = None) -> dict:
    dev = DEVICES.get(tag, (99999, "Flow Transmitter", "EJA110E", "Yokogawa", None))
    code, ne107, severity, desc, cause, remedy, category = STATES[state]
    if state == "F" and dev[1] == "Valve Positioner":
        desc, cause, remedy = POSITIONER_F
    return {
        "timestamp": export.isoformat(),                                   # e.g. 2026-12-18T09:27:58.225439+00:00
        "data": {
            "event_id": event_id or str(uuid.uuid4()),
            "device_id": dev[0], "tag_name": tag,
            "plant": "HDPE", "area": "section_100", "unit": "u1001_polymerization_reactor_1",
            "device_type_code": dev[1], "model": dev[2], "manufacturer_name": dev[3],
            "event_type": "DEVICE_DIAGNOSTIC",
            "fault_code": code, "fault_description": desc, "fault_cause": cause, "fault_remedy": remedy,
            "fault_category": category, "ne107_category": ne107, "severity": severity,
            # the exporter's quirk: Tehran local time with a Z suffix
            "ts_start": (started + TEHRAN).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "ts_end": "", "active_flag": False,
            "source_vendor": "Yokogawa PRM", "source_code": 0,
            "ingestion_timestamp": export.isoformat(),
        },
    }


class Feed:
    """Change-only: a row is emitted only when a device's state differs from the last one it reported."""

    def __init__(self, sink, mode: str, cycle_s: float):
        self.sink, self.mode, self.cycle_s = sink, mode, cycle_s
        self.last: dict = {}            # tag -> (state, row)
        self.sent = 0

    def export(self, changes):
        now = datetime.now(timezone.utc)
        # in realistic mode the change happened some minutes before the hourly export; in fast mode a few seconds
        lag_s = random.uniform(60, 3000) if self.mode == "realistic" else random.uniform(1, self.cycle_s / 2)
        per_device = set()
        for tag, state in changes:
            if tag in per_device:
                continue                 # at most one row per device per export
            if state == "dup":
                if tag not in self.last:
                    continue
                msg = self.last[tag][1]  # identical row, identical event_id
            else:
                if tag == NEVER_REPORTS or (tag in self.last and self.last[tag][0] == state):
                    continue             # never reports / unchanged: nothing is sent
                msg = row(tag, state, datetime.fromtimestamp(now.timestamp() - lag_s, timezone.utc), now)
                self.last[tag] = (state, msg)
            per_device.add(tag)
            self.sink(msg)
            self.sent += 1

    def wait(self):
        if self.mode == "realistic":
            time.sleep(3600 - time.time() % 3600 + random.uniform(5, 60))   # just after the top of the next hour
        else:
            time.sleep(self.cycle_s)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--scenario", choices=("timeline", "random", "set"), default="timeline")
    ap.add_argument("--mode", choices=("realistic", "fast"), default="realistic")
    ap.add_argument("--cycle-s", type=float, default=10.0, help="fast mode: seconds between exports")
    ap.add_argument("--cycles", type=int, default=0, help="exports to run (0 = timeline length, or forever for random)")
    ap.add_argument("--change-prob", type=float, default=0.1, help="random: chance a device changes per export")
    ap.add_argument("--set", action="append", default=[], help="set: TAG=STATE (OK, F, C, S, M, COMM); repeatable")
    ap.add_argument("--relay", default="lt-relay-1", help="topic level: prm/data/<relay>/device_diagnostics")
    ap.add_argument("--print", action="store_true", help="print the rows instead of publishing")
    ap.add_argument("--host", default=MQTT_HOST)
    ap.add_argument("--port", type=int, default=MQTT_PORT)
    args = ap.parse_args(argv)

    topic = f"prm/data/{args.relay}/device_diagnostics"
    client = None
    if args.print:
        def sink(m):
            print(topic, json.dumps(m), flush=True)
    else:
        client = mqtt_connect(f"lt-prm-sim-{uuid.uuid4().hex[:6]}", args.host, args.port)
        print(f"Publishing PRM rows to mqtt://{args.host}:{args.port} topic {topic} ({args.mode})", flush=True)

        def sink(m):
            client.publish(topic, json.dumps(m), qos=1).wait_for_publish(10)
            d = m["data"]
            print(f"  {d['tag_name']:12} code {d['fault_code']} {d['ne107_category']:2} {d['fault_description']}"
                  f"  (event {d['event_id'][:8]})", flush=True)

    feed = Feed(sink, "fast" if args.print else args.mode, args.cycle_s)
    try:
        if args.scenario == "set":
            changes = []
            for item in args.set:
                tag, _, state = item.partition("=")
                if state.upper() not in STATES:
                    raise SystemExit(f"Unknown state in '{item}'. Use one of: {', '.join(STATES)}")
                changes.append((tag.strip(), state.upper()))
            feed.export(changes)
        elif args.scenario == "timeline":
            cycles = TIMELINE[: args.cycles] if args.cycles else TIMELINE
            for i, changes in enumerate(cycles):
                print(f"export {i + 1}/{len(cycles)}", flush=True)
                feed.export(changes)
                if i < len(cycles) - 1 and not args.print:
                    feed.wait()
        else:
            n = 0
            tags = [t for t in DEVICES if t != NEVER_REPORTS]
            while not args.cycles or n < args.cycles:
                changes = [(t, random.choice(("OK", "OK", "OK", "M", "S", "C", "F", "COMM")))
                           for t in tags if n == 0 or random.random() < args.change_prob]
                print(f"export {n + 1}: {len(changes)} candidate change(s)", flush=True)
                feed.export(changes)
                n += 1
                if not args.cycles or n < args.cycles:
                    feed.wait()
    except KeyboardInterrupt:
        pass
    finally:
        if client is not None:
            client.loop_stop()
            client.disconnect()
    print(f"{feed.sent} row(s) {'printed' if args.print else 'published'}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
