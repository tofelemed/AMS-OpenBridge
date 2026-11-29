"""CHG-237 (task 6.1c) - the drill harness's access to the lab (LAB ONLY, never shipped).

Every interface the drills use, in one place:
- the API through the gateway (http://localhost:8081): login /api/auth/login, /api/ingestion/backfills, /gaps,
  /data-sources (ingestion-service Backfill/BackfillEndpoints.cs, Backfill/Gaps/GapEndpoints.cs, Program.cs), and the
  per-service health relay /gw/upstreams/<cluster>/health (gateway Program.cs);
- SQL through `docker exec ams-postgres psql`, in a READ-ONLY transaction (PGOPTIONS default_transaction_read_only);
- IoTDB REST v2 /query (SELECT / SHOW only) for the historian and the OT test DB;
- Kafka: kafka-get-offsets + kafka-console-consumer inside ams-kafka, assigned partitions from a timestamp's offsets,
  a throw-away group id, auto-commit off, a bounded number of records;
- Flink /jobs/overview (JobManager REST, host 8082);
- the twin's subcommands; `docker restart` (drill D6 only) and `docker exec ... printenv` of one variable.
Credentials come from the environment or the lab env file and are never printed. With dry_run nothing is executed:
each action is printed and a placeholder comes back.
"""
from __future__ import annotations

import base64
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
import labenv  # noqa: E402

READ_ONLY = ("select", "show", "with")
TIMEOUT_EXITS = (124, 137)          # GNU `timeout`: 124 after its TERM, 128 + 9 after the KILL of `-k` (task 6.3 fix 6)


class LabError(RuntimeError):
    pass


class LabTimeout(LabError):
    """A Kafka read that timed out twice under load (task 6.3): no finding, the probe is INCOMPLETE."""


def parse_console(stdout: str) -> list:
    """kafka-console-consumer --property print.timestamp=true lines 'CreateTime:<ms>\t<value>' -> [(ms, value)]."""
    rows = []
    for line in (stdout or "").splitlines():
        head, sep, value = line.partition("\t")
        if sep and head.startswith(("CreateTime:", "LogAppendTime:")) and head.split(":", 1)[1].lstrip("-").isdigit():
            rows.append((int(head.split(":", 1)[1]), value))
    return rows


def redact(body):
    """A request body as it may be printed: every password-like value replaced."""
    if isinstance(body, dict):
        return {k: ("***" if any(w in k.lower() for w in ("password", "secret", "token")) else redact(v))
                for k, v in body.items()}
    if isinstance(body, list):
        return [redact(v) for v in body]
    return body


class Lab:
    def __init__(self, cfg, dry_run: bool = False, out=print):
        self.cfg, self.dry, self.out = cfg, dry_run, out
        self.token: str | None = None
        self.calls: list = []                 # what was done (dry run: what would be done)

    def _note(self, what: str) -> None:
        self.calls.append(what)
        if self.dry:
            self.out(f"[dry-run] {what}")

    # ---- HTTP -------------------------------------------------------------------------------------------------
    def _http(self, method: str, url: str, body=None, headers=None, timeout: float = 30.0):
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(url, data=data, method=method,
                                     headers={"Content-Type": "application/json", **(headers or {})})
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                raw = r.read()
                return r.status, json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            raw = e.read()
            try:
                return e.code, json.loads(raw) if raw else None
            except ValueError:
                return e.code, {"error": raw.decode(errors="replace")[:300]}
        except (urllib.error.URLError, OSError) as e:
            raise LabError(f"{method} {url}: {e}") from e

    def login(self) -> None:
        user_names = ("LAB_SUPERADMIN_USERNAME",) if self.cfg.superadmin else ("DRILL_ADMIN_USER",)
        pw_names = ("LAB_SUPERADMIN_PASSWORD",) if self.cfg.superadmin else ("DRILL_ADMIN_PASSWORD", "AUTH_BOOTSTRAP_PASSWORD")
        user, _ = labenv.lookup(user_names, self.cfg.env_file, "admin")
        password, source = labenv.lookup(pw_names, self.cfg.env_file)
        self._note(f"POST {self.cfg.gateway}/api/auth/login as {user} (password from {source})")
        if self.dry:
            self.token = "dry-run"
            return
        if not password:
            raise LabError(f"no password for {user}: set {pw_names[0]} or the lab env file")
        status, body = self._http("POST", f"{self.cfg.gateway}/api/auth/login", {"username": user, "password": password})
        if status != 200 or not (body or {}).get("token"):
            raise LabError(f"login as {user} failed ({status})")
        self.token = body["token"]

    def api(self, method: str, path: str, body=None, dry_value=None, timeout: float = 30.0):
        """(status, json) of a gateway call. Writes (POST/PUT/DELETE) are printed in a dry run and never sent."""
        url = f"{self.cfg.gateway}{path}"
        self._note(f"{method} {url}" + (f" {json.dumps(redact(body))}" if body is not None else ""))
        if self.dry:
            return 200, dry_value
        if not self.token:
            self.login()
        status, data = self._http(method, url, body, {"Authorization": f"Bearer {self.token}"}, timeout=timeout)
        if status == 401:                                      # the access token expired: log in again once
            self.login()
            status, data = self._http(method, url, body, {"Authorization": f"Bearer {self.token}"}, timeout=timeout)
        return status, data

    def health_status(self, cluster: str) -> tuple:
        """(HTTP status, body) of /gw/upstreams/<cluster>/health; (None, reason) when unreachable; dry: (200, None)."""
        url = f"{self.cfg.gateway}/gw/upstreams/{cluster}/health"
        self._note(f"GET {url}")
        if self.dry:
            return 200, None
        try:
            return self._http("GET", url)
        except LabError as e:
            return None, str(e)

    def health(self, cluster: str) -> dict | None:
        """The /health body of a 2xx answer, else None (callers that only read counters)."""
        status, body = self.health_status(cluster)
        return body if status is not None and 200 <= status < 300 else None

    def flink_jobs(self) -> list:
        url = f"{self.cfg.flink}/jobs/overview"
        self._note(f"GET {url}")
        if self.dry:
            return []
        try:
            return (self._http("GET", url)[1] or {}).get("jobs", [])
        except LabError:
            return []

    # ---- IoTDB ------------------------------------------------------------------------------------------------
    def iotdb(self, sql: str) -> dict:
        if not sql.strip().lower().startswith(READ_ONLY):
            raise LabError(f"refusing a non-read IoTDB statement: {sql[:60]}")
        self._note(f"IoTDB query: {sql}")
        if self.dry:
            return {}
        user, _ = labenv.lookup("IOTDB_USER", self.cfg.env_file, "root")
        password, _ = labenv.lookup("IOTDB_PASSWORD", self.cfg.env_file)
        auth = base64.b64encode(f"{user}:{password or ''}".encode()).decode()
        status, data = self._http("POST", f"{self.cfg.iotdb}/rest/v2/query", {"sql": sql},
                                  {"Authorization": f"Basic {auth}"}, timeout=120)
        if status != 200 or (isinstance(data, dict) and data.get("code") not in (None, 200)):
            raise LabError(f"IoTDB {status}: {(data or {}).get('message')}")
        return data or {}

    # ---- Postgres (read-only) ---------------------------------------------------------------------------------
    def sql(self, db: str, query: str) -> list:
        if not query.strip().lower().startswith(READ_ONLY):
            raise LabError(f"refusing a non-read SQL statement: {query[:60]}")
        one_line = " ".join(query.split())
        self._note(f"psql {db}: {one_line}")
        if self.dry:
            return []
        cmd = ["docker", "exec", "-e", "PGOPTIONS=-c default_transaction_read_only=on", self.cfg.pg_container,
               "psql", "-U", self.cfg.pg_user, "-d", db, "-At", "-F", "\t", "-v", "ON_ERROR_STOP=1", "-c", one_line]
        r = subprocess.run(cmd, capture_output=True, text=True, timeout=300)
        if r.returncode != 0:
            raise LabError(f"psql {db}: {r.stderr.strip()[:300]}")
        return [line.split("\t") for line in r.stdout.splitlines() if line.strip()]

    # ---- Kafka (read-only) ------------------------------------------------------------------------------------
    def kafka_offsets(self, topic: str, at_ms: int) -> dict:
        """{partition: offset}: at_ms >= 0 -> the first record at or after it (-1 or absent = none yet); at_ms = -1 ->
        each partition's END offset (kafka-get-offsets --time -1). Killed inside the container after 90 s (`timeout -k 10`: KILL 10 s later if a hung JVM ignores TERM).
        Task 6.3 fix round 1: a timeout (exit 124 / 137, or no answer) is run once more; a second one raises LabTimeout."""
        cmd = ["docker", "exec", self.cfg.kafka_container, "timeout", "-k", "10", "90",
               "kafka-get-offsets", "--bootstrap-server",
               self.cfg.kafka_bootstrap, "--topic", topic, "--time", str(at_ms)]
        self._note(" ".join(cmd))
        if self.dry:
            return {}
        for attempt in (1, 2):
            try:
                r = subprocess.run(cmd, capture_output=True, text=True, timeout=150)
                slow = f"exit {r.returncode}: {(r.stderr or '').strip()[:200]}" if r.returncode in TIMEOUT_EXITS else None
            except subprocess.TimeoutExpired as e:
                slow = f"no answer in {e.timeout:.0f} s"
            if not slow:
                break
            if attempt == 2:
                raise LabTimeout(f"kafka-get-offsets {topic} --time {at_ms}: {slow}")
            self._note(f"kafka-get-offsets {topic} timed out ({slow}); running it once more")
        if r.returncode != 0:
            raise LabError(f"kafka-get-offsets {topic}: exit {r.returncode} {(r.stderr or '').strip()[:300]}")
        out = {}
        for line in r.stdout.splitlines():
            parts = line.strip().split(":")
            if len(parts) >= 3 and parts[-1].lstrip("-").isdigit():
                out[int(parts[-2])] = int(parts[-1])
        if at_ms == -1 and not out:
            raise LabError(f"kafka-get-offsets {topic}: no partition listed (broker down or no such topic)")
        return out

    def kafka_read(self, topic: str, since_ms: int, until_ms: int, max_per_partition: int = 60000) -> dict:
        """Every record of `topic` from since_ms up to the END offsets read at probe time (fix round 2, R1): per
        partition --partition/--offset (no group) with --max-messages = end - start, so the consumer exits by itself
        even on a topic that never goes quiet; wrapped in the container's own `timeout`, so a stuck read is killed
        INSIDE ams-kafka (no consumer JVM is left behind). Exit 0 only, and exactly end - start records, else an error
        (cp-kafka 7.5.3 exits 0 on an idle timeout and on an unreachable broker: the count catches both).
        Returns {records: [(create_ts, value)], covered, detail, error, timed_out, timeout_detail}; covered is False when a
        partition holds more than max_per_partition records since since_ms. Task 6.3 fix 6: a partition read that times
        out (lab load; D9 29 Nov "partition 1: exit 124") is read once more; a second timeout lists the partition in
        timed_out (no error) and the other partitions are still read, so a historical sample found there still fails.
        Fix round 1: kafka-get-offsets timing out twice leaves the whole topic unread: timed_out names the topic."""
        out = {"records": [], "covered": True, "detail": "", "error": None, "timed_out": [], "timeout_detail": ""}
        try:
            starts = self.kafka_offsets(topic, since_ms)
            ends = self.kafka_offsets(topic, -1)
        except LabTimeout as e:
            return dict(out, timed_out=[f"topic {topic} (kafka-get-offsets)"], timeout_detail=str(e))
        except LabError as e:
            return dict(out, covered=False, error=str(e))
        if self.dry:
            return dict(out, dry=True)
        capped = []
        for part, end in sorted(ends.items()):
            start = starts.get(part, -1)
            start = end if start < 0 else start                # nothing at or after since_ms in this partition
            want = min(end - start, max_per_partition)
            if end - start > max_per_partition:
                capped.append(f"p{part} holds {end - start} records since {since_ms}")
            if want <= 0:
                continue
            limit = 60 + want // 500
            cmd = ["docker", "exec", self.cfg.kafka_container, "timeout", "-k", "10", str(limit),
                   "kafka-console-consumer",
                   "--bootstrap-server", self.cfg.kafka_bootstrap, "--topic", topic, "--partition", str(part),
                   "--offset", str(start), "--max-messages", str(want), "--timeout-ms", "30000",
                   "--property", "print.timestamp=true"]
            self._note(" ".join(cmd))
            r, slow, partial = self._consume(cmd, limit)
            if slow:                                           # a timeout under load is no finding: read it once more
                self._note(f"partition {part} timed out ({slow}); reading it once more")
                r, slow, again = self._consume(cmd, limit)
                partial = again if len(again) > len(partial) else partial   # same start offset: the longer holds both
            if slow:                                           # fix round 2 (review I1): what it printed is judged
                out["records"] += partial
                out["timed_out"].append(part)
                out["timeout_detail"] = "; ".join(filter(None, [out["timeout_detail"], f"partition {part}: {slow} "
                                                                f"({len(partial)} of {want} records read)"]))
                continue
            if r.returncode != 0:
                return dict(out, covered=False, error=f"partition {part}: exit {r.returncode}: {(r.stderr or '').strip()[:200]}")
            rows = parse_console(r.stdout)
            if len(rows) < want:
                return dict(out, covered=False, error=f"partition {part}: {len(rows)} of {want} records "
                            f"(offsets {start}..{end}; broker down or the read stopped early)")
            out["records"] += rows
        if capped:
            out.update(covered=False, detail=f"{'; '.join(capped)}: raise --probe-records (cap {max_per_partition})")
        return out

    @staticmethod
    def _consume(cmd: list, limit: int):
        """One partition read: (CompletedProcess, None, []), or (None, why, rows) when it timed out: the container's
        `timeout` killed it (exit 124 / 137), or the docker client gave no answer 60 s after that limit. rows: the
        records it printed before (fix round 2, review I1), so a historical sample among them still FAILS."""
        try:
            r = subprocess.run(cmd, capture_output=True, text=True, timeout=limit + 60)
        except subprocess.TimeoutExpired as e:
            text = e.stdout if e.stdout is not None else e.output
            if isinstance(text, bytes):
                text = text.decode("utf-8", "replace")
            return None, f"no answer in {limit + 60} s", parse_console(text or "")
        if r.returncode in TIMEOUT_EXITS:
            return None, f"exit {r.returncode}: {(r.stderr or '').strip()[:200]}", parse_console(r.stdout)
        return r, None, []

    def flink_job_states(self, names) -> dict:
        """{name: {jid, state, numRestarts, restarting_ts, exceptions}} of the RUNNING job of each name (Flink REST:
        /jobs/overview, /jobs/<jid> timestamps.RESTARTING, /jobs/<jid>/metrics?get=numRestarts, /jobs/<jid>/exceptions
        exceptionHistory.entries[].timestamp). A failover keeps jid and start time; these show it."""
        out = {}
        for job in self.flink_jobs():
            n = job.get("name")
            if n not in names or (n in out and out[n]["state"] == "RUNNING"):
                continue
            jid = job.get("jid")
            st = {"jid": jid, "state": job.get("state"), "numRestarts": None, "restarting_ts": None, "exceptions": []}
            try:
                detail = self._http("GET", f"{self.cfg.flink}/jobs/{jid}")[1] or {}
                st["restarting_ts"] = (detail.get("timestamps") or {}).get("RESTARTING", 0)
                metrics = self._http("GET", f"{self.cfg.flink}/jobs/{jid}/metrics?get=numRestarts")[1] or []
                st["numRestarts"] = next((int(float(m["value"])) for m in metrics if m.get("id") == "numRestarts"), None)
                exc = self._http("GET", f"{self.cfg.flink}/jobs/{jid}/exceptions")[1] or {}
                st["exceptions"] = [int(e.get("timestamp") or 0)
                                    for e in ((exc.get("exceptionHistory") or {}).get("entries") or [])]
            except (LabError, ValueError, TypeError):
                pass
            out[n] = st
        return out

    # ---- containers, twin, host -------------------------------------------------------------------------------
    def printenv(self, container: str, var: str) -> str | None:
        """One variable of a container (never the whole environment: it holds secrets)."""
        self._note(f"docker exec {container} printenv {var}")
        if self.dry:
            return None
        r = subprocess.run(["docker", "exec", container, "printenv", var], capture_output=True, text=True, timeout=60)
        return r.stdout.strip() if r.returncode == 0 else None

    def read_env(self, container: str, var: str) -> str | None:
        """One variable: its value, "" when the container runs without it, None when it cannot be read (the container
        is down or docker failed) - recorded as UNKNOWN, never as the plant default."""
        self._note(f"docker exec {container} printenv {var}")
        if self.dry:
            return ""
        try:
            r = subprocess.run(["docker", "exec", container, "printenv", var], capture_output=True, text=True, timeout=60)
        except (OSError, subprocess.TimeoutExpired):
            return None
        if r.returncode == 0:
            return r.stdout.strip()
        return "" if r.returncode == 1 and not (r.stderr or "").strip() else None

    def restart(self, container: str) -> None:
        self._note(f"docker restart {container}")
        if not self.dry:
            r = subprocess.run(["docker", "restart", container], capture_output=True, text=True, timeout=300)
            if r.returncode != 0:
                raise LabError(f"docker restart {container}: {r.stderr.strip()[:200]}")

    def twin(self, *args: str, check: bool = True) -> tuple[int, str]:
        cmd = [sys.executable, os.path.join(os.path.dirname(HERE), "ot_twin.py"), "--state-dir", self.cfg.twin_state, *args]
        self._note("ot_twin.py " + " ".join(args))
        if self.dry:
            return 0, ""
        r = subprocess.run(cmd, capture_output=True, text=True, timeout=3600)
        if check and r.returncode != 0:
            raise LabError(f"ot_twin.py {' '.join(args)} -> {r.returncode}: {(r.stderr or r.stdout).strip()[:300]}")
        return r.returncode, r.stdout

    def disk_free_gb(self) -> dict:
        out = {}
        for drive in self.cfg.drives:
            try:
                out[drive] = shutil.disk_usage(drive).free / 1e9
            except OSError:
                continue
        return out

    def sleep(self, seconds: float) -> None:
        if self.dry:
            self.out(f"[dry-run] wait {seconds / 60:.1f} min")
        else:
            time.sleep(seconds)

    @staticmethod
    def now_ms() -> int:
        return int(time.time() * 1000)
