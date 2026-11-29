"""CHG-237 (task 6.1c) - the OT twin's runtime (LAB ONLY, never shipped): one tick per second plays the plant DCS.

Each tick takes the slice (last, now] of every loop from the day cache and sends it two ways:
1. live: MQTT in the exact topic and envelope of scripts/sim/loop_step_sim.py (envelope() imported, not copied), with the
   payload's "ts" set to the SAMPLE time - ingestion reads the sample time from "ts" (OtPayloadParser: epoch ms or ISO
   text), so a late replay keeps its original time;
2. OT historian: insertTablet into the lab OT test DB (plant layout under the OT prefix) through writer.py, from a worker
   thread, so a slow IoTDB never delays the live output (failed series are retried at the next hand-over).
The live router (twin_control.py) applies cut / buffer / restore; ot-hole skips loops on the OT side only.
"""
from __future__ import annotations

import datetime as dt
import json
import os
import queue
import sys
import threading
import time

from plant_layout import LoopSpec, device_path
from process_models import DAY_MS, HOUR_MS
from signal_api import RANK
from twin_control import CONTROL, HISTORY, STATUS, LiveRouter, in_hole, read_json, write_json

sys.path.insert(1, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "sim"))
from loop_step_sim import envelope  # noqa: E402  - reused by import (task 6.1c), the one envelope format

TOPIC = "OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item}"
UNITS = {"OP": "%"}                  # as loop_step_sim: OP in %, the other items without a unit
SNAPSHOT_ITEMS = ("PV", "SP", "OP", "MODE", "P", "I", "D", "GW")   # every signal: each gets a fresh value on restore


def iso_ms(t_ms: int) -> str:
    return dt.datetime.fromtimestamp(t_ms / 1000, dt.timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def topic(spec: LoopSpec, item: str) -> str:
    return TOPIC.format(fcs=spec.fcs or spec.loop_id, cls=spec.cls or "Flow", loop=spec.loop_id, item=item)


def payload(spec: LoopSpec, item: str, value: float, t_ms: int) -> str:
    """loop_step_sim.envelope() with "ts" replaced by the sample time (envelope() stamps "now")."""
    doc = json.loads(envelope(spec.fcs or spec.loop_id, spec.cls or "Flow", spec.loop_id, item, value, UNITS.get(item, "")))
    doc["ts"] = iso_ms(t_ms)
    return json.dumps(doc)


class MqttPublisher:
    """paho-mqtt, QoS 1, automatic reconnect; messages published while disconnected are queued by paho."""

    def __init__(self, host: str, port: int, user: str | None, password: str | None, client_id: str, log=print):
        import paho.mqtt.client as mqtt
        try:
            self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=client_id)
        except AttributeError:                                       # paho-mqtt 1.x
            self.client = mqtt.Client(client_id=client_id)
        if user:
            self.client.username_pw_set(user, password)
        self.connected, self.sent, self.log = False, 0, log
        self.client.on_connect = lambda c, u, f, rc, *p: self._state(True, rc)
        self.client.on_disconnect = lambda c, u, *rest: self._state(False, rest[-2] if len(rest) >= 2 else rest)
        self.client.reconnect_delay_set(1, 30)
        self.client.connect_async(host, port, keepalive=30)
        self.client.loop_start()

    def _state(self, up: bool, rc) -> None:
        self.connected = up
        self.log(f"MQTT {'connected' if up else 'disconnected'} ({rc})")

    def publish(self, topic_: str, body: str, retain: bool) -> None:
        self.client.publish(topic_, body, qos=1, retain=retain)
        self.sent += 1

    def close(self) -> None:
        self.client.loop_stop()
        self.client.disconnect()


class DryPublisher:
    """--dry-run: prints the first messages of each tick, sends nothing."""

    def __init__(self, out=print, show: int = 4):
        self.out, self.show, self.sent, self.connected, self._n = out, show, 0, True, 0

    def publish(self, topic_: str, body: str, retain: bool) -> None:
        self.sent += 1
        if self._n < self.show:
            self._n += 1
            self.out(f"[dry-run] MQTT {topic_} retain={retain} {body}")

    def new_tick(self) -> None:
        self._n = 0

    def close(self) -> None:
        pass


class OtSink:
    """Collects OT points per (device, param) and hands them to a worker thread that writes them with writer.py."""

    def __init__(self, writer, prefix: str, log=print, max_retry_points: int = 2_000_000):
        self.writer, self.prefix, self.log, self.max_retry = writer, prefix, log, max_retry_points
        self.pending: dict = {}
        self.points = self.failures = self.dropped = 0
        self.last_error = ""
        self._q: queue.Queue = queue.Queue()
        self._thread = threading.Thread(target=self._work, name="ot-writer", daemon=True)
        self._thread.start()

    def add(self, spec: LoopSpec, rows) -> None:
        dev = device_path(self.prefix, spec)
        for t, p, v in rows:
            ts, vs = self.pending.setdefault((dev, p), ([], []))
            ts.append(t)
            vs.append(v)

    def hand_over(self) -> None:
        if self.pending:
            self._q.put(self.pending)
            self.pending = {}

    def backlog(self) -> int:
        return self._q.qsize()

    def _work(self) -> None:
        retry: dict = {}
        while True:
            batch = self._q.get()
            if batch is None:
                if retry:                                       # one last try for what is still failing
                    self._write({}, retry)
                    if retry:
                        self.dropped += sum(len(v[0]) for v in retry.values())
                        self.log(f"OT writes failed at stop; {self.dropped} points not written ({self.last_error})")
                return
            self._write(batch, retry)
            held = sum(len(v[0]) for v in retry.values())
            if held > self.max_retry:
                self.dropped += held
                retry.clear()
                self.log(f"OT writes keep failing; {held} points dropped ({self.last_error})")

    def _write(self, batch: dict, retry: dict) -> None:
        """Writes the batch and EVERY series still failing (not only those with new points: a slow SP or MODE series may
        get no new point for hours - review minor 3); what fails stays in retry."""
        for key in list(dict.fromkeys(list(retry) + list(batch))):
            old, new = retry.pop(key, ([], [])), batch.get(key, ([], []))
            ts, vs = old[0] + new[0], old[1] + new[1]
            try:
                self.writer.write(key[0], key[1], ts, vs)
                self.points += len(ts)
            except Exception as e:                              # noqa: BLE001 - keep and retry; never kill the twin
                self.failures += 1
                self.last_error = f"{type(e).__name__}: {str(e)[:160]}"
                retry[key] = (ts, vs)

    def close(self, timeout: float = 60.0) -> None:
        self.hand_over()
        self._q.put(None)
        self._thread.join(timeout)


class Twin:
    """One tick = read the control file, slice (last, now], route live, hand OT points over, write the status."""

    def __init__(self, specs, cache, publisher, ot: OtSink, state_dir: str, start_ms: int, ot_every_s: float = 1.0,
                 retain: bool = False, log=print, log_every_s: float = 60.0, control: dict | None = None,
                 live_from_ms: int | None = None, config: dict | None = None, extra_loops=()):
        self.specs, self.by_id = specs, {s.loop_id: s for s in specs}
        self.extra_loops = list(extra_loops)                    # live-only loops next to the drill set (task 6.1i)
        self.cache, self.pub, self.ot, self.state_dir = cache, publisher, ot, state_dir
        self.router = LiveRouter()
        self.ot_hole: list = []
        self.retain, self.log, self.ot_every, self.log_every = retain, log, ot_every_s, log_every_s
        self.start_ms, self.last = start_ms, start_ms - 1
        self.live_from = live_from_ms if live_from_ms is not None else start_ms   # OT may catch up from start_ms first
        ctl = control or {}
        self.applied = {"seq": ctl.get("seq", 0), "restore": ctl.get("restore", 0), "cut_at": None,
                        "republish": ctl.get("republish", 0)}
        self.config = config or {}
        self.history_enabled = True
        self.stopped = False
        self._inject = self.snapshot(self.live_from, None)           # a gateway publishes current values on connect
        self._last_ot = self._last_log = start_ms
        self._sent_at_log = self._ot_at_log = 0

    def record(self, now_ms: int, event: str, **detail) -> None:
        """Appends one applied control event to the history file (D8 checks its --clean-since against it)."""
        if not self.history_enabled:
            return
        os.makedirs(self.state_dir, exist_ok=True)
        with open(os.path.join(self.state_dir, HISTORY), "a", encoding="utf-8") as f:
            f.write(json.dumps(dict(detail, at_ms=now_ms, event=event)) + "\n")

    def snapshot(self, now_ms: int, loops) -> list:
        """Every signal's current value for the loops (None/'all' = every loop): an integrity publish, like a gateway on
        (re)connect. PV keeps its own sample time (seconds old, the same point as in the OT DB); the on-change signals
        are stamped now (their last change can be hours old)."""
        out = []
        for spec in self.specs:
            if loops not in (None, "all") and spec.loop_id not in loops:
                continue
            for item in SNAPSHOT_ITEMS:
                last = self.cache.latest(spec, item, now_ms)
                if last:
                    out.append((last[0] if item == "PV" else now_ms, spec.loop_id, item, last[1]))
        return out

    def apply(self, ctl: dict, now_ms: int) -> None:
        if not ctl or ctl.get("seq", 0) == self.applied["seq"]:
            return
        if ctl.get("restore", 0) != self.applied["restore"]:
            restored = self.router.restore(ctl.get("flush_rate", 500), ctl.get("replay", "first"))
            self.applied["restore"] = ctl.get("restore", 0)
            self.record(now_ms, "restore", replay=ctl.get("replay", "first"))
            if restored is not None:
                self._inject += self.snapshot(now_ms, restored)
                self.log(f"restore: live output back for {restored if restored == 'all' else len(restored)} loop(s)"
                         f"{', flushing ' + str(len(self.router.buffer)) + ' buffered (' + self.router.replay + ')' if self.router.flushing else ''}")
        cut = ctl.get("cut")
        if cut and cut.get("at_ms") != self.applied["cut_at"]:
            self.router.cut(cut["loops"], cut.get("buffer", False))
            self.applied["cut_at"] = cut.get("at_ms")
            self.record(now_ms, "cut", loops=cut["loops"], buffer=bool(cut.get("buffer")))
            self.log(f"cut: {cut['loops'] if cut['loops'] == 'all' else ','.join(cut['loops'])}"
                     f"{' (buffering)' if cut.get('buffer') else ''}")
        if ctl.get("republish", 0) != self.applied["republish"]:
            self.applied["republish"] = ctl.get("republish", 0)
            self._inject += self.snapshot(now_ms, None)
            self.record(now_ms, "republish")
            self.log("republish: current values of every loop sent")
        hole = list(ctl.get("ot_hole") or [])
        if hole != self.ot_hole:
            self.ot_hole = hole
            self.record(now_ms, "ot-hole", hole=hole)
            self.log(f"ot-hole: {','.join(hole) if hole else 'none'}")
        if ctl.get("stop"):
            self.stopped = True
        self.applied["seq"] = ctl.get("seq", 0)

    def tick(self, now_ms: int, elapsed_s: float = 1.0) -> list:
        self.apply(read_json(os.path.join(self.state_dir, CONTROL)), now_ms)
        if os.path.exists(os.path.join(self.state_dir, "stop")):
            self.stopped = True
        msgs = []
        if now_ms > self.last:
            for spec in self.specs:
                rows = self.cache.slice(spec, self.last + 1, now_ms + 1)
                if rows and not in_hole(self.ot_hole, spec.loop_id):
                    self.ot.add(spec, rows)
                msgs.extend((t, spec.loop_id, p, v) for t, p, v in rows if t >= self.live_from)
            self.last = now_ms
        msgs = sorted(self._inject + msgs, key=lambda x: (x[0], x[1], RANK.get(x[2], 99)))   # time, loop, param
        out = self.router.route(msgs, elapsed_s)
        self._inject = []
        if hasattr(self.pub, "new_tick"):
            self.pub.new_tick()
        for (t, loop, item, value), flushed in out:
            spec = self.by_id[loop]
            self.pub.publish(topic(spec, item), payload(spec, item, value, t), self.retain and not flushed)
        if now_ms - self._last_ot >= self.ot_every * 1000:
            self.ot.hand_over()
            self._last_ot = now_ms
        day_end = now_ms - now_ms % DAY_MS + DAY_MS
        if day_end - now_ms <= HOUR_MS:                                # spread tomorrow's simulation over the last hour
            self.cache.prefetch(self.specs, day_end, budget=1)
        self.write_status(now_ms, "running")
        if now_ms - self._last_log >= self.log_every * 1000:
            self.log_line(now_ms)
        return out

    def status(self, now_ms: int, state: str) -> dict:
        st = {"state": state, "pid": os.getpid(), "started_ms": self.start_ms, "tick_ms": now_ms,
              "loops": [s.loop_id for s in self.specs if s.loop_id not in self.extra_loops],
              "extra_loops": self.extra_loops, "applied_seq": self.applied["seq"], "ot_hole": self.ot_hole,
              "sent": self.pub.sent, "mqtt_connected": self.pub.connected, "ot_points": self.ot.points,
              "ot_failures": self.ot.failures, "ot_last_error": self.ot.last_error, "ot_backlog": self.ot.backlog(),
              "ot_dropped": self.ot.dropped, "config": self.config}
        st.update(self.router.state())
        return st

    def write_status(self, now_ms: int, state: str) -> None:
        write_json(os.path.join(self.state_dir, STATUS), self.status(now_ms, state))

    def log_line(self, now_ms: int) -> None:
        st = self.status(now_ms, "running")
        cut = "none" if st["cut"] is None else ("all" if st["cut"] == "all" else ",".join(st["cut"]))
        self.log(f"{iso_ms(now_ms)} sent {st['sent'] - self._sent_at_log} msgs (total {st['sent']}) | OT points "
                 f"{st['ot_points'] - self._ot_at_log} (total {st['ot_points']}, failures {st['ot_failures']}) | "
                 f"cut: {cut}{' buffering ' + str(st['buffered']) if st['buffering'] else ''}"
                 f"{' flushing ' + str(st['buffered']) if st['flushing'] else ''} | dropped {st['dropped']} | "
                 f"ot-hole: {','.join(self.ot_hole) or 'none'} | mqtt {'up' if st['mqtt_connected'] else 'DOWN'}")
        self._last_log, self._sent_at_log, self._ot_at_log = now_ms, st["sent"], st["ot_points"]


def clear_retained(client, loops, extra_topics=(), listen_s: float = 5.0, sleep=time.sleep, log=print,
                   dry_run: bool = False) -> list:
    """One-time setup (fix round 2): ingestion's live door admits a retained message whatever its age, so retained
    messages an earlier publisher left on the twin's loops would replay on every re-subscribe. Subscribes to OT/HDPE/#,
    collects for listen_s the topics of these loops that deliver a retained message, adds extra_topics (the twin's own),
    and publishes an EMPTY retained payload to each, which deletes the retained message. dry_run: list, publish nothing.
    `client` is a connected paho client (loop running); returns the topics cleared (or that would be)."""
    found = set()

    def on_message(_c, _u, msg):
        parts = msg.topic.split("/")
        if msg.retain and msg.payload and len(parts) >= 5 and parts[4] in loops:
            found.add(msg.topic)
    client.on_message = on_message
    client.subscribe("OT/HDPE/#", qos=1)
    sleep(listen_s)
    client.unsubscribe("OT/HDPE/#")
    topics = sorted(found | set(extra_topics))
    for t in topics:
        if dry_run:
            log(f"[dry-run] would clear retained {t}{' (retained found)' if t in found else ''}")
        else:
            client.publish(t, b"", qos=1, retain=True).wait_for_publish(10)
    log(f"{'would clear' if dry_run else 'cleared'} {len(topics)} topic(s): {len(found)} held a retained message")
    return topics


def run_loop(twin: Twin, clock=time.time, sleep=time.sleep, max_ticks: int | None = None) -> int:
    """Ticks on whole seconds until stopped (control 'stop', the stop file, Ctrl+C or max_ticks). Returns ticks run."""
    ticks, prev = 0, clock()
    try:
        while not twin.stopped and (max_ticks is None or ticks < max_ticks):
            now = clock()
            twin.tick(int(now * 1000), now - prev)
            prev, ticks = now, ticks + 1
            sleep(max(0.05, 1.0 - (clock() % 1.0)))
    except KeyboardInterrupt:
        twin.log("Ctrl+C: stopping")
    return ticks
