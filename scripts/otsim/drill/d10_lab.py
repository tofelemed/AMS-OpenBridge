"""CHG-237 (task 6.1i) - drill D10's reads of the lab (LAB ONLY, never shipped). Read-only: Flink REST, the IoTDB metrics page,
`docker stats --no-stream`, `docker logs`, and the analysis_run table. Each helper works in a dry run (prints the action,
returns an empty value) and never raises on an unreachable service: a missing value is None and is recorded as such.
"""
from __future__ import annotations

import json
import subprocess
import urllib.request

import d10_math as dm
from ctx_data import sql_list

CONTAINERS = ("ams-flink-taskmanager", "ams-iotdb", "ams-kafka", "traverse-ingestion-service", "traverse-cplm-api")
JOBMANAGER = "ams-flink-jobmanager"
CPLM = "traverse-cplm-api"
LOG_WORDS = ("restart", "restarting", "suspended", "switched from", "failover", "exception")


def http_text(lab, url: str, timeout: float = 15.0) -> str | None:
    lab._note(f"GET {url}")
    if lab.dry:
        return ""
    try:
        with urllib.request.urlopen(url, timeout=timeout) as r:                  # noqa: S310 - the lab's own host
            return r.read().decode("utf-8", "replace")
    except (OSError, ValueError):
        return None


def old_gen_gb(lab, metrics_url: str) -> float | None:
    """The lab IoTDB old generation (GB), the probe the operator used in 6.1d (its Prometheus page)."""
    return dm.parse_old_gen(http_text(lab, metrics_url) or "")


def flink_get(lab, path: str):
    url = f"{lab.cfg.flink}{path}"
    lab._note(f"GET {url}")
    if lab.dry:
        return {}
    try:
        return lab._http("GET", url)[1] or {}
    except Exception:                                                            # noqa: BLE001 - one sample may fail
        return None


def taskmanager(lab) -> dict:
    """{heap_used_gb, heap_max_gb, gc_ms} summed over the TaskManagers (Flink REST /taskmanagers/<id>/metrics)."""
    out = {"heap_used_gb": None, "heap_max_gb": None, "gc_ms": None}
    tms = ((flink_get(lab, "/taskmanagers") or {}).get("taskmanagers") or [])
    used = mx = gc = 0.0
    seen = False
    for tm in tms:
        base = f"/taskmanagers/{tm.get('id')}/metrics"
        ids = [m.get("id", "") for m in (flink_get(lab, base) or []) if isinstance(m, dict)]
        want = ["Status.JVM.Memory.Heap.Used", "Status.JVM.Memory.Heap.Max"] + [
            i for i in ids if i.startswith("Status.JVM.GarbageCollector.") and i.endswith(".Time")]
        got = {m.get("id"): m.get("value") for m in (flink_get(lab, f"{base}?get={','.join(want)}") or [])
               if isinstance(m, dict)}
        try:
            used += float(got["Status.JVM.Memory.Heap.Used"])
            mx += float(got["Status.JVM.Memory.Heap.Max"])
            gc += sum(float(v) for k, v in got.items() if k.endswith(".Time"))
            seen = True
        except (KeyError, TypeError, ValueError):
            continue
    if seen:
        out.update(heap_used_gb=used / 1e9, heap_max_gb=mx / 1e9, gc_ms=gc)
    return out


def job_records(lab, jid: str | None) -> tuple:
    """(source records out, sink records in) of a Flink job: the first vertex's write-records and the last vertex's
    read-records (Flink REST /jobs/<jid>, vertices[].metrics); (None, None) when not readable."""
    if not jid:
        return None, None
    verts = (flink_get(lab, f"/jobs/{jid}") or {}).get("vertices") or []
    if not verts:
        return None, None

    def num(v, key):
        try:
            return float((v.get("metrics") or {}).get(key))
        except (TypeError, ValueError):
            return None
    return num(verts[0], "write-records"), num(verts[-1], "read-records")


def docker_stats(lab, names=CONTAINERS) -> dict:
    """{container: memory used in GB} from `docker stats --no-stream` (None for a container not listed)."""
    lab._note("docker stats --no-stream --format {{.Name}} {{.MemUsage}}")
    out = {n: None for n in names}
    if lab.dry:
        return out
    try:
        r = subprocess.run(["docker", "stats", "--no-stream", "--format", "{{.Name}}\t{{.MemUsage}}"],
                           capture_output=True, text=True, timeout=120)
    except (OSError, subprocess.TimeoutExpired):
        return out
    for line in r.stdout.splitlines():
        name, _, mem = line.partition("\t")
        if name in out:
            out[name] = dm.parse_mem(mem)
    return out


def job_timeout_min(lab) -> tuple:
    """(minutes, note): Cplm:Backfill:JobTimeoutMinutes as cplm-api runs it, read the way the harness reads the other timings
    (printenv of one variable); not set = 180 (the default), unreadable = 180 and said so."""
    v = lab.read_env(CPLM, "Cplm__Backfill__JobTimeoutMinutes")
    if v is None:
        return dm.DEFAULT_JOB_TIMEOUT_MIN, "UNKNOWN (could not read it), the default 180 is used"
    try:
        return float(v), "read from cplm-api"
    except ValueError:
        return dm.DEFAULT_JOB_TIMEOUT_MIN, "not set: the default 180"


def part_rows(ctx, bid: str) -> list:
    """The recalculation parts of a backfill as d10_math.part_from_row dicts (queue markers excluded)."""
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT analysis_run_id, state, manifest::text, floor(extract(epoch from created_at) * 1000)::bigint,
               COALESCE(floor(extract(epoch from finished_at) * 1000)::bigint::text, ''), COALESCE(flink_job_id, ''),
               COALESCE(error, '')
        FROM analytics.analysis_run
        WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = {sql_list([bid])}
          AND manifest->>'recalc_queue' IS DISTINCT FROM 'true' ORDER BY created_at""") if bid else []
    out = []
    for r in rows:
        fin = int(r[4]) if r[4] else None
        out.append(dm.part_from_row((r[0], r[1], json.loads(r[2] or "{}"), int(r[3]), fin, r[5] or None, r[6])))
    return out


def live_baseline(lab) -> dict:
    """{jid: (name, start-time)} of every RUNNING Flink job before the run: the live jobs the run must not disturb."""
    return {j.get("jid"): (j.get("name"), j.get("start-time")) for j in lab.flink_jobs() if j.get("state") == "RUNNING"}


def jobmanager_lines(lab, since_ms: int, limit: int = 12) -> list:
    """The JobManager log lines (docker logs since the run began) that mention a restart, a suspension or an exception."""
    import datetime as dt
    since = dt.datetime.fromtimestamp(since_ms / 1000, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    lab._note(f"docker logs --since {since} {JOBMANAGER}")
    if lab.dry:
        return []
    try:
        r = subprocess.run(["docker", "logs", "--since", since, JOBMANAGER], capture_output=True, text=True, timeout=120)
    except (OSError, subprocess.TimeoutExpired):
        return ["(JobManager log not readable)"]
    lines = [ln.strip()[:240] for ln in (r.stdout + r.stderr).splitlines() if any(w in ln.lower() for w in LOG_WORDS)]
    return lines[-limit:]
