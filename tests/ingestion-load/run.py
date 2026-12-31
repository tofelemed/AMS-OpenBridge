"""CHG-454 load rig driver (README.md). Usage: python run.py <scenario> [--image IMG] [--minutes N] [--rate R] ..."""
import argparse, collections, json, os, subprocess, sys, threading, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
API = "http://127.0.0.1:15000"
SAMPLES, LETTERS = "traverse.cpa.loop.samples.v1", "traverse.ingestion.ot-dlq"
FILTERS = [f"OT/HDPE/+/+/+/PIDParams/{p}" for p in "PV SP OP MODE P I D GW VP SV MV".split()]   # the plant's 11 filters


def sh(*cmd, env=None, check=True):
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", cwd=HERE, env={**os.environ, **(env or {})})
    if check and r.returncode:
        raise RuntimeError(f"{' '.join(cmd)}\n{r.stdout[-800:]}\n{r.stderr[-800:]}")
    return r.stdout


def compose(*args, env=None): return sh("docker", "compose", *args, env=env)
def kafka(*args): return sh("docker", "exec", "ingload-kafka-1", *args)
def pg(sql): return sh("docker", "exec", "ingload-postgres-1", "psql", "-U", "postgres", "-d", "traverse_ingestion", "-tAc", sql).strip()


def http(path, body=None):
    req = urllib.request.Request(API + path, data=json.dumps(body).encode() if body else None, headers={
        "Content-Type": "application/json", "X-Auth-Subject": "ingload", "X-Auth-Username": "ingload",
        "X-Auth-Permissions": "ingestion.view,ingestion.manage"})
    try:
        with urllib.request.urlopen(req, timeout=10) as r: return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"null")


def wait(what, test, seconds=120):
    for _ in range(seconds):
        try:
            if test(): return
        except Exception: pass
        time.sleep(1)
    sys.exit(f"timed out: {what}\n" + sh("docker", "logs", "--tail", "40", "ingload-ingestion-1", check=False))


def start(a):
    env = {"IMAGE": a.image, "LOOPS": str(a.loops), "POLICY": a.policy, "OUTBOX": str(a.outbox)}
    compose("down", "-v", env=env)
    compose("up", "-d", "mosquitto", "kafka", "postgres", "registry", env=env)
    wait("kafka", lambda: kafka("kafka-topics", "--bootstrap-server", "localhost:9092", "--create", "--if-not-exists",
                                "--topic", SAMPLES, "--partitions", "16", "--config", "compression.type=lz4"), 30)
    kafka("kafka-topics", "--bootstrap-server", "localhost:9092", "--create", "--if-not-exists", "--topic", LETTERS, "--partitions", "2")
    compose("up", "-d", "ingestion", env=env)
    wait("ingestion", lambda: http("/health")[0] == 200)
    code, body = http("/data-sources", {"profileType": "MQTT_LOOP_SAMPLES", "name": "load", "connectionUrl": "mqtt://mosquitto:1883",
        "username": "x", "password": "x", "profileConfig": {
            "mqtt": {"topics": FILTERS, "qos": 1, "clean_session": a.clean_session, "client_id": "ingload"},
            "loop_ingest": {"mode_value_map": {"1": "AUT"}}}})
    if code != 201: sys.exit(f"data source refused: {code} {body}")
    wait("subscriber", lambda: (stats() or {}).get("connected") and stats().get("registryLoops") == a.loops)


def stats():
    rows = http("/stats")[1]
    return rows[0] if rows else None


def starved():
    """Seconds in which every thread of the service waited for a CPU: above a few, the PC was measured, not the service."""
    line = [l for l in sh("docker", "exec", "ingload-ingestion-1", "cat", "/sys/fs/cgroup/cpu.pressure").splitlines() if l.startswith("full")][0]
    return round(int(line.split("total=")[1]) / 1e6, 1)


def feed():
    code, h = http("/health")
    src = ((h.get("checks") or {}).get("feed") or {}).get("sources") or [{}]
    return code, h.get("status"), src[0].get("feed") or {}, src[0]


class Watch(threading.Thread):
    """Every 5 s: health word, lag, queue, unsent samples, memory and CPU."""
    def __init__(self): super().__init__(daemon=True); self.rows, self.stop, self.t0 = [], False, time.time()
    def run(self):
        while not self.stop:
            try:
                code, word, f, src = feed()
                cpu, mem = sh("docker", "stats", "--no-stream", "--format", "{{.CPUPerc}}|{{.MemUsage}}", "ingload-ingestion-1").strip().split("|")
                self.rows.append(dict(t=round(time.time() - self.t0), code=code, word=word, reasons=f.get("reasons"), p95=f.get("lagP95Seconds"),
                    max=f.get("lagMaxSeconds"), queue=f.get("queueDepth"), unsent=src.get("unsentSamples"),
                    cpu=float(cpu.strip("%")), mem=mem.split("/")[0].strip()))
            except Exception as e: self.rows.append(dict(t=round(time.time() - self.t0), error=str(e)[:80]))
            time.sleep(5)


def load(a, seconds, wait_for=True, **extra):
    opts = {"rate": a.rate, "registered-share": a.share, "loops": a.loops, "seconds": seconds, "bad": a.bad, **extra}
    # Inside the test network: through Docker's port proxy the generator itself adds seconds of delay.
    cmd = ["docker", "run", "--rm", "--cpu-shares", "20000", "--name", "ingload-gen", "--network", "ingload_default", "-v",
           os.path.join(HERE, "loadgen", "bin", "Release", "net8.0") + ":/app:ro", "mcr.microsoft.com/dotnet/aspnet:8.0", "dotnet", "/app/loadgen.dll"]
    for k, v in opts.items(): cmd += ["--" + k, str(v)]
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, text=True)
    return json.loads(p.communicate()[0]) if wait_for else p


def topic(name):
    ends = kafka("kafka-run-class", "kafka.tools.GetOffsetShell", "--broker-list", "localhost:9092", "--topic", name)
    count = sum(int(l.split(":")[2]) for l in ends.split() if l.count(":") == 2)
    if not count: return []
    out = kafka("kafka-console-consumer", "--bootstrap-server", "localhost:9092", "--topic", name, "--from-beginning",
                "--max-messages", str(count), "--timeout-ms", "60000")
    rows = [json.loads(l) for l in out.splitlines() if l.startswith("{")]
    if len(rows) != count: sys.exit(f"{name}: read {len(rows)} of {count} records")
    return rows


def slots(rows, loops):
    """T-2: one sample per loop per 5 s slot by ingest_ts_ms, event time strictly rising in topic (partition) order."""
    by = collections.defaultdict(list)
    for r in rows: by[r["loop_id"]].append((r["ingest_ts_ms"], r["event_ts_ms"]))
    order = sum(1 for v in by.values() for x, y in zip(v, v[1:]) if y[1] <= x[1])
    first = max(v[0][0] for v in by.values()) // 5000 + 1; last = min(v[-1][0] for v in by.values()) // 5000
    two = 0; holes = collections.Counter()
    for v in by.values():
        c = collections.Counter(i // 5000 for i, _ in v)
        two += sum(n > 1 for n in c.values())
        for s in range(first, last + 1):
            if s not in c: holes[s] += 1
    ages = sorted((i - e) / 1000 for v in by.values() for i, e in v if i // 5000 >= first)
    half = [sorted((i - e) / 1000 for v in by.values() for i, e in v if lo <= i // 5000 < hi)
            for lo, hi in ((first, (first + last) // 2), ((first + last) // 2, last + 1))]
    p95 = lambda x: round(x[int(.95 * len(x))], 2) if x else None
    return dict(samples=len(rows), loops=f"{len(by)} of {loops}", slotsChecked=(last - first + 1) * len(by), emptySlots=sum(holes.values()),
                slotsWithTwo=two, outOfOrder=order, sampleAgeP95=p95(ages), sampleAgeMax=round(ages[-1], 2),
                sampleAgeP95FirstHalf=p95(half[0]), sampleAgeP95SecondHalf=p95(half[1]),
                holeSlots=[(s - first, n) for s, n in sorted(holes.items())][:12])


def report(a, name, watch, sent, extra=None):
    watch.stop = True
    time.sleep(12)                      # the last grid tick and Kafka confirmation
    s = stats() or {}; waited = round(starved() - a.starved, 1)
    letters = topic(LETTERS)
    ok = [r for r in watch.rows if "error" not in r]
    num = lambda k: [r[k] for r in ok if r.get(k) is not None]
    out = dict(scenario=name, image=a.image, sent=sent, cpuStarvedSeconds=waited,
        stats={k: s.get(k) for k in ("messagesReceived", "parked", "deadLettered", "tuplesEmitted", "kafkaFailures", "samplesDropped", "deadLettersDropped")},
        slots=slots(topic(SAMPLES), a.loops), deadLetters=dict(collections.Counter(l["reason"] for l in letters)),
        lagP95=max(num("p95"), default=None), lagMax=max(num("max"), default=None), queueMax=max(num("queue"), default=None),
        unsentMax=max(num("unsent"), default=None), cpuAvg=round(sum(num("cpu")) / max(1, len(num("cpu"))), 1), cpuMax=max(num("cpu"), default=None),
        memory=[r["mem"] for r in ok][:: max(1, len(ok) // 6)],
        health=[(r["t"], r["code"], r["word"], r["reasons"]) for i, r in enumerate(ok) if i == 0 or r["word"] != ok[i - 1]["word"]],
        log=[l for l in sh("docker", "logs", "ingload-ingestion-1", check=False).splitlines() if "FEED " in l], **(extra or {}))
    print(json.dumps(out, indent=1))


def unknown_rows():
    return dict(rows=pg("select count(*) from ingestion.unknown_sources"), messages=pg("select coalesce(sum(message_count),0) from ingestion.unknown_sources where reason='LOOP_NOT_REGISTERED'"),
                wrappedRaw=pg("select count(*) from ingestion.unknown_sources where last_payload ? 'raw'"))


def main():
    p = argparse.ArgumentParser()
    p.add_argument("scenario", choices=["steady", "burst", "stall", "kafka-freeze", "kafka-slow", "broker-restart", "kill"])
    p.add_argument("--image", default="ingload-ingestion:local"); p.add_argument("--minutes", type=float, default=2)
    p.add_argument("--rate", type=float, default=600); p.add_argument("--share", type=float, default=.2)
    p.add_argument("--loops", type=int, default=77); p.add_argument("--bad", type=float, default=0)
    p.add_argument("--policy", default=""); p.add_argument("--clean-session", type=lambda v: v != "false", default=True)
    p.add_argument("--pause", type=float, default=0, help="seconds Kafka is stopped"); p.add_argument("--outbox", type=int, default=50000)
    a = p.parse_args()
    if not os.path.exists(os.path.join(HERE, "loadgen", "bin", "Release", "net8.0", "loadgen.dll")):
        sh("dotnet", "build", "-c", "Release", "--nologo", "-v", "q", "loadgen")
    start(a); a.starved = starved(); w = Watch(); w.start(); secs = a.minutes * 60; extra = None
    if a.scenario == "steady":
        sent = load(a, secs); time.sleep(65); extra = dict(unknownSources=unknown_rows())
    elif a.scenario == "burst": sent = load(a, secs, **{"burst-every": 45})
    elif a.scenario == "stall":
        sent = [load(a, 60)]; time.sleep(180); sent.append(load(a, 100))
    elif a.scenario in ("kafka-freeze", "kafka-slow"):
        g = load(a, secs, wait_for=False); time.sleep(40)
        sh("docker", "pause", "ingload-kafka-1"); time.sleep(a.pause or (60 if a.scenario == "kafka-freeze" else 100)); sh("docker", "unpause", "ingload-kafka-1")
        sent = json.loads(g.communicate()[0]); time.sleep(20)
        extra = dict(dataGaps=pg("select coalesce(loop_id,'all loops'), state, origin, round((end_ms-start_ms)/60000.0,1) || ' min' from ingestion.data_gap").splitlines())
    elif a.scenario == "broker-restart":
        g = load(a, secs, wait_for=False); time.sleep(40); sh("docker", "restart", "ingload-mosquitto-1"); sent = json.loads(g.communicate()[0])
    elif a.scenario == "kill":
        g = load(a, secs, wait_for=False); time.sleep(40)
        before = feed(); at = time.time(); sh("docker", "kill", "ingload-ingestion-1"); time.sleep(5); sh("docker", "start", "ingload-ingestion-1")
        wait("back", lambda: (stats() or {}).get("connected")); extra = dict(queueAtKill=before[2].get("queueDepth"), unsentAtKill=before[3].get("unsentSamples"), downSeconds=round(time.time() - at, 1))
        sent = json.loads(g.communicate()[0])
    report(a, a.scenario, w, sent, extra)


if __name__ == "__main__": main()
