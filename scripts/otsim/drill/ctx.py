"""CHG-237 (task 6.1c) - shared steps of the drills: the twin, the OT data source, backfill runs and waits (LAB ONLY,
never shipped). The reads and the common checks are in ctx_data.py.

Endpoints (gateway route /api/ingestion/* strips the prefix, docs/api-gateway.md):
  POST /api/ingestion/backfills, /backfills/preview; GET /backfills, /backfills/{id}   Backfill/BackfillEndpoints.cs
  GET /api/ingestion/gaps?state=&from=                                                Backfill/Gaps/GapEndpoints.cs
  GET/POST /api/ingestion/data-sources, POST /data-sources/{id}/test                   ingestion-service Program.cs
  /gw/upstreams/ingestion-service/health: backfill, lateRouting, gaps (Health/IngestionHealthReport.cs, commit 80125852)
  /gw/upstreams/cplm-api/health: status, consumers, backfill (Services/HealthReport.cs, commit 0a53940e)
"""
from __future__ import annotations

import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
import labenv  # noqa: E402

from ctx_data import Reads, iso, sql_list  # noqa: E402,F401  (iso, sql_list re-exported for the drill modules)

END_STATES = ("DONE", "FAILED", "CANCELLED")
GATE_TOPIC = "traverse.cpa.clpm.gate.results.v1"            # cplm-api CplmOptions.GateResultsTopic
OT_PROFILE = "IOTDB_LOOP_HISTORY"                           # DataSourceValidation.IotDbProfile
MQTT_PROFILE = "MQTT_LOOP_SAMPLES"


def parse_iso(text: str) -> int:
    import datetime as dt
    d = dt.datetime.fromisoformat(text.replace("Z", "+00:00"))
    return int((d if d.tzinfo else d.replace(tzinfo=dt.timezone.utc)).timestamp() * 1000)


class Ctx(Reads):
    def __init__(self, lab, cfg, out=print):
        self.lab, self.cfg, self.out = lab, cfg, out
        self.loops: list = []
        self.extras: list = []                                # live-only extra loops of the twin (never drill loops)
        self.notes: list = []                                 # evidence lines the drill steps add (fallbacks)
        self.marks: list = []                                 # extra live-topic probe points (restores, backfill starts)
        self.ds_id: str | None = None
        self._ot_devices: dict | None = None
        self._status: dict = {}
        self.flink_window: dict | None = None             # D6's planned TaskManager restart (fast fix F1)
        self.flink_final: dict = {}
        self.junctions: list = []                             # (ms, label) of this session (task 6.3 fix 1); run_one resets

    def log(self, msg: str) -> None:
        self.out(f"{iso(self.lab.now_ms())} {msg}")

    def mark(self, at_ms: int) -> None:
        self.marks.append(at_ms)

    def junction(self, at_ms, label: str) -> None:
        """Task 6.3 fix 1: a point where backfilled points (exact grid) may meet live points (arrival jitter): a cut or a
        restore the twin applied (ingestion's gap rows start and end there) and a run's range edge. The hour checks allow
        one point more per junction (checks.merge_junctions joins the same point seen several times)."""
        if at_ms:
            self.junctions.append((int(at_ms), label))

    # ---- twin --------------------------------------------------------------------------------------------------
    def twin_status(self) -> dict:
        if self.lab.dry:
            self._status = {"running": True, "mqtt_connected": True, "loops": list(self.cfg.dry_loops), "config": {}}
            return self._status
        try:
            rc, text = self.lab.twin("status", "--json", check=False)
            self._status = json.loads(text or "{}")
        except Exception as e:                                # noqa: BLE001 - reported by twin_loops / the common checks
            self._status = {"error": f"{type(e).__name__}: {e}"}
        return self._status

    def twin_loops(self) -> list:
        st = self.twin_status()
        if not st.get("running"):
            raise RuntimeError(f"the OT twin is not running: start it first (runbook step 2) {st.get('error') or ''}")
        self.loops = list(st.get("loops") or [])
        self.extras = list(st.get("extra_loops") or [])      # status.json "extra_loops": absent on a twin without extras
        return self.loops

    def twin_history(self) -> list | None:
        from twin_control import HISTORY, read_history
        state = getattr(self.cfg, "twin_state", None)
        return read_history(os.path.join(state, HISTORY)) if state else None

    def twin_args(self) -> list:
        """The twin's own run settings (status.json config), so an OT fill repeats exactly its values."""
        c = dict((self._status or {}).get("config") or {})
        csv = c.get("loops_csv") or self.cfg.loops_csv or "<loops.csv>"
        a = ["--loops-csv", csv, "--seed", str(c.get("seed", self.cfg.seed)),
             "--direct-percent", str(c.get("direct_percent", self.cfg.direct_percent)),
             "--ot-prefix", c.get("ot_prefix") or self.cfg.ot_prefix, "--rest-url", c.get("rest_url") or self.cfg.iotdb]
        for flag, key in (("--fcs-csv", "fcs_csv"), ("--behavior-map", "behavior_map"), ("--mode-map", "mode_map"),
                          ("--ot-user", "ot_user")):
            if c.get(key):
                a += [flag, str(c[key])]
        if not c.get("fcs_csv") and self.cfg.fcs_csv:
            a += ["--fcs-csv", self.cfg.fcs_csv]
        return a

    def applied_at(self, event: str, cmd_ms: int, wait_s: float = 10.0) -> int:
        """Task 6.1h fix 9: the time the twin APPLIED the control issued at cmd_ms (up to about 2 s late), from its
        control-history.jsonl: the first entry of that event at or after cmd_ms - 1 s. Missing after wait_s: the command
        time, said in the evidence (self.notes)."""
        if self.lab.dry:
            return cmd_ms
        deadline = self.lab.now_ms() + wait_s * 1000
        while True:
            hit = next((h["at_ms"] for h in self.twin_history() or [] if h.get("event") == event
                        and h.get("at_ms", 0) >= cmd_ms - 1000), None)
            if hit is not None:
                return int(hit)
            if self.lab.now_ms() > deadline:
                self.notes.append(f"twin {event} at {iso(cmd_ms)}: applied time not in control-history.jsonl, "
                                  "command time used")
                return cmd_ms
            self.lab.sleep(0.5)

    def cut(self, loops, buffer: bool = False, everything: bool = False) -> int:
        """Cuts the live output; returns the time the twin applied it. "all" means the drill loops: a twin that also
        publishes live extras keeps them flowing (a per-loop cut like the plant's), unless everything=True (D11)."""
        if loops == "all" and self.extras and not everything:
            loops = list(self.loops or self.twin_loops())
        cmd = self.lab.now_ms()
        self.lab.twin("cut", "--loops", loops if isinstance(loops, str) else ",".join(loops), *(["--buffer"] if buffer else []))
        t = self.applied_at("cut", cmd)
        self.junction(t, "cut")
        return t

    def restore(self, replay: str = "first", rate: int = 500) -> int:
        """Restores the live output; returns the time the twin applied it (the end of the cut)."""
        cmd = self.lab.now_ms()
        self.lab.twin("restore", "--replay", replay, "--flush-rate", str(rate))
        self.mark(self.lab.now_ms())
        t = self.applied_at("restore", cmd)
        self.junction(t, "restore")
        return t

    def republish(self) -> None:
        self.lab.twin("republish")

    def ot_hole(self, loops, on: bool) -> int:
        cmd = self.lab.now_ms()
        self.lab.twin("ot-hole", "--loops", ",".join(loops), "--on" if on else "--off")
        return self.applied_at("ot-hole", cmd)

    def ot_history(self, from_ms: int, to_ms: int, loops) -> None:
        self.lab.twin("history", *self.twin_args(), "--loops", ",".join(loops), "--from", iso(from_ms), "--to", iso(to_ms),
                      "--i-am-on-the-lab")

    # ---- data sources, switches ----------------------------------------------------------------------------------
    def ot_source(self, create: bool = True) -> str | None:
        """The IoTDB data source on the OT test DB (path root.otsim.cpa.**.{loop}); created when missing."""
        pattern = f"{self.cfg.ot_prefix}.**.{{loop}}"
        status, rows = self.lab.api("GET", "/api/ingestion/data-sources", dry_value=[])
        for r in rows or []:
            h = ((r.get("profileConfig") or {}).get("iotdb_history") or {})
            if r.get("profileType") == OT_PROFILE and h.get("path_template") == pattern:
                self.ds_id = r.get("configId")
                if not r.get("isActive"):
                    raise RuntimeError(f"the OT data source {self.ds_id} is not active: activate it on the Data sources screen")
                return self.ds_id
        if not create:
            return None
        user, _ = labenv.lookup("OTSIM_READER_USER", self.cfg.env_file, "otsim_reader")
        password, source = labenv.lookup(("OTSIM_READER_PASSWORD",), self.cfg.env_file)
        if not password and not self.lab.dry:
            raise RuntimeError("OTSIM_READER_PASSWORD is not set: needed to create the OT data source")
        self.log(f"creating the OT data source ({user}, password from {source})")
        body = {"sourceType": "IOTDB", "profileType": OT_PROFILE, "name": "OT twin (lab drill)",
                "description": "Lab OT test DB written by scripts/otsim/ot_twin.py (CHG-237)",
                "connectionUrl": self.cfg.ds_rest_url, "username": user, "password": password or "<from env>",
                "timeoutSeconds": 30,
                "profileConfig": {"iotdb_history": {"rest_url": self.cfg.ds_rest_url, "path_template": pattern,
                                                    "value_measurement": "", "quality_measurement": "",
                                                    "timestamp_precision": "ms", "quality_when_absent": "GOOD"}}}
        status, made = self.lab.api("POST", "/api/ingestion/data-sources", body, dry_value={"configId": "<new>"})
        if status not in (200, 201):
            raise RuntimeError(f"creating the OT data source failed ({status}): {made}")
        self.ds_id = (made or {}).get("configId")
        _, test = self.lab.api("POST", f"/api/ingestion/data-sources/{self.ds_id}/test", dry_value={"ok": True})
        if not (test or {}).get("ok") and not self.lab.dry:
            raise RuntimeError(f"the new OT data source does not connect: {(test or {}).get('error')}")
        return self.ds_id

    def auto_enabled(self) -> bool | None:
        """gaps.autoBackfillEnabled of ingestion /health (authoritative), else the container's Gaps__AutoEnabled."""
        gaps = (self.lab.health("ingestion-service") or {}).get("gaps") or {}
        if isinstance(gaps.get("autoBackfillEnabled"), bool):
            return gaps["autoBackfillEnabled"]
        v = self.lab.printenv(self.cfg.ingestion_container, "Gaps__AutoEnabled")
        return None if v is None else v.strip().lower() in ("true", "1", "yes")

    def past_skew_ms(self) -> int:
        """loop_ingest.past_skew_max_seconds of the active MQTT source (default 300, LoopIngestConfig.cs)."""
        _, rows = self.lab.api("GET", "/api/ingestion/data-sources", dry_value=[])
        for r in rows or []:
            li = (r.get("profileConfig") or {}).get("loop_ingest") or {}
            if r.get("profileType") == MQTT_PROFILE and r.get("isActive") and li.get("past_skew_max_seconds") is not None:
                return int(li["past_skew_max_seconds"]) * 1000
        return int(self.cfg.past_skew_s) * 1000

    def ingestion_subscribed(self, timeout_min: float = 5) -> bool:
        """Waits until ingestion's MQTT subscriber is connected again (after a restart)."""
        deadline = self.lab.now_ms() + timeout_min * 60_000
        while self.lab.now_ms() < deadline and not self.lab.dry:
            sub = ((self.lab.health("ingestion-service") or {}).get("checks") or {}).get("subscriber") or {}
            if sub.get("status") == "Running":
                return True
            self.lab.sleep(5)
        return self.lab.dry

    # ---- backfill runs -------------------------------------------------------------------------------------------
    def start_backfill(self, from_ms: int, to_ms: int, loops, wait_free_min: float = 120) -> str:
        """POST /backfills; a 409 (another run active) waits and retries."""
        body = {"dataSourceId": self.ds_id, "loopIds": list(loops), "fromUtc": iso(from_ms), "toUtc": iso(to_ms)}
        deadline = self.lab.now_ms() + wait_free_min * 60_000
        while True:
            status, data = self.lab.api("POST", "/api/ingestion/backfills", body, dry_value={"backfillId": "<run>"})
            if status in (200, 202):
                bid = (data or {}).get("backfillId")
                self.mark(self.lab.now_ms())
                self.junction(from_ms, "run from")
                self.junction(to_ms, "run to")
                self.log(f"backfill {bid} started for {len(list(loops))} loop(s) {iso(from_ms)} .. {iso(to_ms)}")
                return bid
            if status != 409 or self.lab.now_ms() > deadline:
                raise RuntimeError(f"backfill start refused ({status}): {data}")
            self.log("another backfill is running; waiting 1 min")
            self.lab.sleep(60)

    def run(self, bid: str) -> dict | None:
        """The run's DTO; None while the API is unreachable (ingestion-service restarting in D6)."""
        try:
            status, data = self.lab.api("GET", f"/api/ingestion/backfills/{bid}",
                                        dry_value={"backfillId": bid, "state": "DONE"})
        except Exception as e:                                # noqa: BLE001 - keep polling through a restart
            self.log(f"backfill {bid}: not reachable ({e})")
            return None
        return data if status == 200 else None

    def wait_run(self, bid: str, timeout_min: float, until=END_STATES, poll_s: float = 15) -> dict | None:
        deadline, last = self.lab.now_ms() + timeout_min * 60_000, None
        while True:
            r = self.run(bid) or {}
            if r.get("state") != last:
                last = r.get("state")
                self.log(f"backfill {bid}: {last} (read {r.get('readCount')}, published {r.get('publishedCount')})")
            if last in until or self.lab.dry:
                for key, label in (("fromUtc", "run from"), ("toUtc", "run to")):   # an AUTO run's range (fix 1)
                    try:
                        self.junction(parse_iso(r[key]) if r.get(key) else 0, label)
                    except ValueError:
                        pass
                return r
            if self.lab.now_ms() > deadline:
                raise RuntimeError(f"backfill {bid} still {last} after {timeout_min} min")
            self.lab.sleep(poll_s)

    def runs_since(self, since_ms: int, trigger: str | None = None) -> list:
        _, rows = self.lab.api("GET", "/api/ingestion/backfills", dry_value=[])
        out = [r for r in rows or [] if parse_iso(r.get("createdAt", "1970-01-01T00:00:00Z")) >= since_ms]
        return [r for r in out if trigger is None or r.get("trigger") == trigger]

    def wait_new_run(self, since_ms: int, trigger: str, timeout_min: float, loops=None) -> dict | None:
        deadline = self.lab.now_ms() + timeout_min * 60_000
        while True:
            for r in self.runs_since(since_ms, trigger):
                if loops is None or set(loops) & set(r.get("loopIds") or []):
                    self.log(f"{trigger} run {r.get('backfillId')} found ({r.get('state')})")
                    return r
            if self.lab.dry:
                return {"backfillId": f"<{trigger.lower()} run>", "state": "DONE", "trigger": trigger, "loopIds": loops}
            if self.lab.now_ms() > deadline:
                return None
            self.lab.sleep(30)

    def wait_until(self, at_ms: int, why: str, chunk_min: float = 15) -> None:
        """Sleeps until at_ms, with a progress line every chunk_min minutes."""
        left = at_ms - self.lab.now_ms()
        if left > 0:
            self.log(f"waiting {left / 60_000:.0f} min: {why}")
        while left > 0:
            self.lab.sleep(min(left, chunk_min * 60_000) / 1000)
            if self.lab.dry:
                return
            left = at_ms - self.lab.now_ms()
            if left > 0:
                self.log(f"... {left / 60_000:.0f} min left: {why}")
