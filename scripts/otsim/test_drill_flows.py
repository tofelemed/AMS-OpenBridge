"""CHG-237 (task 6.1c) - drill harness tests with fakes: the Kafka probe and Flink reads of the lab layer, the context's
strict OT device and queue-marker filter, D9 against a fake lab, run_one, the results file and the dry run."""
import json
import os
import re
import sys
from types import SimpleNamespace

import pytest

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import drills_limits  # noqa: E402
import lab as labmod  # noqa: E402
import results  # noqa: E402
import run_drill  # noqa: E402
from ctx import Ctx, parse_iso  # noqa: E402
from drills import DrillResult, run_one  # noqa: E402

KCFG = SimpleNamespace(kafka_container="ams-kafka", kafka_bootstrap="kafka:9092", flink="http://f", env_file="",
                       gateway="http://x", pg_container="p", pg_user="u")


def fake_kafka(monkeypatch, short=0, consumer_rc=0, ends="t:0:110\nt:1:40\n",
               starts="t:0:10\nt:1:-1\n", hang=False):
    """A fake runner for an ENDLESS topic: the consumer returns exactly --max-messages records (more keep arriving),
    minus `short`; `hang` = the docker client never returns."""
    calls = []

    def run(cmd, **kw):
        calls.append(cmd)
        if "kafka-get-offsets" in cmd:
            return SimpleNamespace(returncode=0, stdout=ends if cmd[-1] == "-1" else starts, stderr="")
        if hang:
            raise labmod.subprocess.TimeoutExpired(cmd, kw.get("timeout"))
        n = int(cmd[cmd.index("--max-messages") + 1]) - short
        line = "CreateTime:{}\t{{\"loop_id\":\"A\",\"pv\":{}}}\n"
        out = "".join(line.format(1000 + i, i) for i in range(max(n, 0)))
        err = "ERROR Error processing message, terminating consumer process: TimeoutException" if short else ""
        return SimpleNamespace(returncode=consumer_rc, stdout=out, stderr=err)
    monkeypatch.setattr(labmod.subprocess, "run", run)
    return calls


def test_kafka_probe_reads_to_the_end_offsets_and_exits_r1(monkeypatch):
    calls = fake_kafka(monkeypatch)
    p = labmod.Lab(KCFG).kafka_read("t", 5, 1001, max_per_partition=1000)
    consumer = [c for c in calls if "kafka-console-consumer" in c]
    assert len(consumer) == 1                                                  # partition 1 has nothing since t=5
    c = consumer[0]
    assert c[:7] == ["docker", "exec", "ams-kafka", "timeout", "-k", "10", c[6]] and int(c[6]) >= 60   # killed INSIDE (KILL after 10 s)
    assert c[c.index("--offset") + 1] == "10" and c[c.index("--max-messages") + 1] == "100"   # end - start
    assert not any("group" in a for a in c) and "--partition" in c
    assert p["error"] is None and p["covered"] and len(p["records"]) == 100 and ck.no_historical(p).ok
    capped = labmod.Lab(KCFG).kafka_read("t", 5, 1001, max_per_partition=50)  # more since the start than the cap
    assert not capped["covered"] and not ck.no_historical(capped).ok


def test_kafka_probe_fails_on_short_read_broker_down_and_timeout_r1(monkeypatch):
    fake_kafka(monkeypatch, short=7)                                           # exit 0, TimeoutException, too few
    p = labmod.Lab(KCFG).kafka_read("t", 5, 1001)
    assert "93 of 100" in p["error"] and not ck.no_historical(p).ok
    fake_kafka(monkeypatch, short=100)                                         # broker down: exit 0, 0 records
    assert not ck.no_historical(labmod.Lab(KCFG).kafka_read("t", 5, 1001)).ok
    fake_kafka(monkeypatch, ends="")                                           # no end offsets: broker down
    assert "no partition" in labmod.Lab(KCFG).kafka_read("t", 5, 1001)["error"]
    calls = fake_kafka(monkeypatch, consumer_rc=124)                           # killed by the in-container timeout, twice
    p = labmod.Lab(KCFG).kafka_read("t", 5, 1001)                               # task 6.3 fix 6: no finding, INCOMPLETE
    assert p["error"] is None and p["timed_out"] == [0] and "exit 124" in p["timeout_detail"]
    assert sum("kafka-console-consumer" in c for c in calls) == 2 and ck.no_historical(p).skipped
    fake_kafka(monkeypatch, consumer_rc=1)
    assert labmod.Lab(KCFG).kafka_read("t", 5, 1001)["error"]
    fake_kafka(monkeypatch, hang=True)                                         # the docker client never returns, twice
    p = labmod.Lab(KCFG).kafka_read("t", 5, 1001)
    assert "no answer" in p["timeout_detail"] and ck.verdict([ck.no_historical(p)])[0] == "INCOMPLETE"


def test_flink_job_states_read_restarts_and_exceptions(monkeypatch):
    name = ck.WATCHED_JOBS[0]
    answers = {"http://f/jobs/overview": {"jobs": [{"jid": "j1", "name": name, "state": "RUNNING"}]},
               "http://f/jobs/j1": {"timestamps": {"RESTARTING": 77}},
               "http://f/jobs/j1/metrics?get=numRestarts": [{"id": "numRestarts", "value": "3"}],
               "http://f/jobs/j1/exceptions": {"exceptionHistory": {"entries": [{"timestamp": 99}]}}}
    lab = labmod.Lab(KCFG)
    monkeypatch.setattr(lab, "_http", lambda method, url, *a, **k: (200, answers[url]))
    assert lab.flink_job_states(ck.WATCHED_JOBS) == {name: {"jid": "j1", "state": "RUNNING", "numRestarts": 3,
                                                            "restarting_ts": 77, "exceptions": [99]}}


def test_lab_guards_and_redaction(monkeypatch):
    lab = labmod.Lab(KCFG)
    ran = []
    monkeypatch.setattr(labmod.subprocess, "run", lambda *a, **k: ran.append(a))
    for bad in ("DELETE FROM analytics.analysis_run", "insert into x values (1)", "update t set a=1"):
        with pytest.raises(labmod.LabError):
            lab.sql("traverse_cplm", bad)
    with pytest.raises(labmod.LabError):
        lab.iotdb("DELETE FROM root.otsim.cpa.** WHERE time < 5")
    assert not ran
    assert labmod.redact({"password": "s", "n": [{"apiToken": "t"}]}) == {"password": "***", "n": [{"apiToken": "***"}]}
    assert labmod.parse_console("CreateTime:12\t{\"a\":1}\nnoise\n") == [(12, '{"a":1}')]


class FakeLab:
    """Canned answers: an active OT source, previews, runs, IoTDB counts, SQL by pattern."""
    dry = False

    def __init__(self, p7=400, published=720, deploy=None, segments=(0, 1), devices=("root.otsim.cpa.U1.FIC1",),
                 seeds=1, held=120):
        self.t, self.calls, self.twin_calls = 1_800_000_000_000, [], []
        self.p7, self.published, self.deploy, self.segments, self.devices = p7, published, deploy, segments, devices
        self.seeds, self.held = seeds, held                  # OT SP / MODE points before the hour; tuples per 10 min

    def _note(self, what):
        pass

    def now_ms(self):
        self.t += 1000
        return self.t

    def sleep(self, s):
        self.t += int(s * 1000)

    def api(self, method, path, body=None, dry_value=None):
        self.calls.append((method, path, body))
        if path == "/api/ingestion/data-sources":
            return 200, [{"configId": "ds1", "profileType": "IOTDB_LOOP_HISTORY", "isActive": True,
                          "profileConfig": {"iotdb_history": {"path_template": "root.otsim.cpa.**.{loop}"}}},
                         {"configId": "m1", "name": "plc", "profileType": "MQTT_LOOP_SAMPLES", "isActive": True}]
        if path.startswith("/api/ingestion/gaps"):
            return 200, []
        if path.endswith("/preview"):
            f, t = parse_iso(body["fromUtc"]), parse_iso(body["toUtc"])
            if t - f > 7 * 86_400_000:
                return self.p7, {"error": "The range can be at most 7 days", "field": "toUtc"}
            if f < self.t - 90 * 86_400_000:
                return 400, {"error": "From can be at most 90 days ago", "field": "fromUtc"}
            return 200, {"loops": [{"loopId": "FIC1", "hours": [{"expected": 720, "onOt": 2400, "inOurs": 720, "toLoad": 0}] * 3}]}
        if method == "POST" and path == "/api/ingestion/backfills":
            old = parse_iso(body["fromUtc"]) < self.t - 13 * 86_400_000
            return 202, {"backfillId": "b-old" if old else "b-dep"}
        if path == "/api/ingestion/backfills/b-old":
            return 200, {"backfillId": "b-old", "state": "DONE", "error": drills_limits.TOO_OLD, "publishedCount": self.published}
        if path == "/api/ingestion/backfills/b-dep":
            return 200, {"backfillId": "b-dep", "state": "DONE", "publishedCount": 0}
        return 404, None

    def health(self, cluster):
        return None

    def printenv(self, container, var):
        return None

    def twin(self, *args, check=True):
        self.twin_calls.append(args)
        return 0, json.dumps({"running": True, "mqtt_connected": True, "loops": ["FIC1", "LIC2"], "config": {}})

    def sql(self, db, query):
        if "last_emitted_ts_ms" in query:                                     # the live population (task 6.1i): 32 sending loops
            return [[f"L{i}"] for i in range(30)] + [["FIC1"], ["LIC2"]]
        if "cpm.config_deployment" in query:
            return [[str(self.deploy)]] if self.deploy else []
        if "analysis_run" in query and "'b-dep'" in query:
            assert "recalc_queue" in query                                    # queue markers excluded by the query
            return [[f"r{i}", "FINISHED", json.dumps({"segment": s})] for i, s in enumerate(self.segments)]
        return []

    def iotdb(self, sql):
        if sql.startswith("SHOW DEVICES"):
            return {"column_names": ["Device"], "values": [list(self.devices)]}
        if "count(SP)" in sql:
            return {"values": [[self.seeds], [self.seeds]]}
        if "10m)" in sql:                                     # the held-window scan: tuples per 10-min bucket
            a, b = (int(x) for x in re.search(r"\(\[(\d+), (\d+)\)", sql).groups())
            ts = list(range(a, b, 600_000))
            return {"timestamps": ts, "values": [[self.held] * len(ts)]}
        if "WHERE time" in sql:
            return {"values": [[0]]}
        start = int(re.search(r"\(\[(\d+),", sql).group(1))
        return {"timestamps": [start], "values": [[720 if "count(pv)" in sql else 2400]]}


def ctx_for(lab, **cfg):
    base = dict(ot_prefix="root.otsim.cpa", env_file="", run_timeout_min=5, ns_source=None, dry_loops=[], seed=42,
                direct_percent=3.0, loops_csv="l.csv", fcs_csv=None, iotdb="http://i", loop_prefix="root.hdpev2.cpm",
                probe_records=10, min_free_gb=10.0, past_skew_s=300, ingestion_container="ing", profile="full",
                gap_open_min=10.0, late_quiet_min=10.0, d5_cut_min=90.0)
    base.update(cfg)
    return Ctx(lab, SimpleNamespace(**base), out=lambda *_: None)


def test_d9_skips_make_it_incomplete_and_too_old_is_proven_ruling_11():
    lab = FakeLab()
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(lab), res)
    assert ck.verdict(res.checks)[0] == "INCOMPLETE"                          # ns and deployment skipped: never PASS
    assert all(c.ok for c in res.checks), [(c.name, c.detail) for c in res.checks]
    assert any(a[0] == "history" for a in lab.twin_calls)                    # the OT hour was written first
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(FakeLab(published=0)), res)                 # the too-old run loaded nothing
    assert not next(c for c in res.checks if c.name.startswith("older than 13 days")).ok
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(FakeLab(p7=200)), res)
    assert not next(c for c in res.checks if c.name == "range over 7 days refused").ok


def test_d9_segments_ignore_queue_markers_i11():
    def seg_check(segments):
        res = DrillResult("D9", 0)
        drills_limits.limits(ctx_for(FakeLab(deploy=1_799_900_000_000, segments=segments), ns_source="ns1"), res)
        return next(c for c in res.checks if c.name.startswith("a deployment"))
    assert seg_check((0, 1)).ok
    assert not seg_check((0, -1)).ok                                          # one segment plus a queue marker


def test_ot_device_must_exist_c2():
    c = ctx_for(FakeLab(devices=("root.otsim.cpa.U1.LIC2",)))
    with pytest.raises(RuntimeError):
        c.ot_device("FIC1")
    c2 = ctx_for(FakeLab(devices=("root.otsim.cpa.U1.FIC1", "root.otsim.cpa.FIC1")))
    with pytest.raises(RuntimeError):
        c2.ot_device("FIC1")                                                  # found twice


def test_auto_switch_read_from_health_minor_9():
    lab = FakeLab()
    lab.health = lambda cluster: {"gaps": {"autoBackfillEnabled": True}}
    lab.printenv = lambda *a: pytest.fail("printenv is only the fallback")
    assert ctx_for(lab).auto_enabled() is True


def test_run_one_records_an_exception_and_d0_without_downtime_is_incomplete():
    class Boom(FakeLab):
        def twin(self, *args, check=True):
            raise RuntimeError("twin gone")

        def flink_job_states(self, names):
            return {}

        def health(self, cluster):
            return {"checks": {"subscriber": {"status": "Running"}}}

        def kafka_read(self, *a, **k):
            return {"records": [], "covered": True, "error": None}

        def disk_free_gb(self):
            return {"C:": 50.0}
    res, = run_one("D5", ctx_for(Boom()))
    assert res.error and "twin gone" in res.error and ck.verdict(res.checks, res.error)[0] == "FAIL"
    lab = Boom()
    lab.twin = FakeLab.twin.__get__(lab)
    lab.iotdb = lambda sql: {"values": [[lab.t]]}
    res, = run_one("D0", ctx_for(lab, downtime=None, ds_rest_url="http://iotdb:8181"))
    assert res.error is None and any(c.skipped for c in res.checks), res.error   # minor 10: no silent pass


def test_results_rows_carry_the_verdicts(tmp_path):
    path = str(tmp_path / "results.md")
    with open(path, "w", encoding="utf-8") as f:
        f.write("# Results\n\nIntro.\n")
    results.append(path, results.row(DrillResult("D2", 0, 60_000, [ck.Check("x", False, "a|b", "why\nnow")], ["run b1"]),
                                     lambda ms: f"t{ms}"))
    results.append(path, results.row(DrillResult("D9", 0, 1, [ck.Check("y", True), ck.skipped("ns", "none")]), lambda ms: f"t{ms}"))
    results.append(path, results.row(DrillResult("D3b", 0, 1, [ck.Check("z", True)], ["obs"], info=True), lambda ms: f"t{ms}"))
    lines = open(path, encoding="utf-8").read().strip().splitlines()
    assert sum(1 for line in lines if line == results.HEADER_LINE) == 1
    assert lines[-3].startswith("| D2 | t0 | t60000 | FAIL | run b1; x: a\\|b |") and "why now" in lines[-3]
    assert " | INCOMPLETE | " in lines[-2] and " | INFO | " in lines[-1]


def test_run_drill_dry_run_writes_nothing_and_says_so(tmp_path, capsys):
    path = str(tmp_path / "r.md")
    assert run_drill.main(["--drill", "D9,D3,D3b", "--dry-run", "--results", path, "--env-file", "",
                           "--twin-state", str(tmp_path / "twin")]) == 0
    out = capsys.readouterr().out
    assert not os.path.exists(path) and "DRY RUN (nothing checked)" in out and ": PASS" not in out
    assert "ot_twin.py restore --replay concurrent" in out and "ot_twin.py restore --replay first" in out
    assert "--group" not in out and "group.id" not in out
    assert run_drill.main(["--drill", "D12", "--dry-run"]) == 2


def test_every_drill_republishes_first_and_restores_after_an_error():
    lab = FakeLab()
    lab.health = lambda cluster: {"checks": {"subscriber": {"status": "Running"}}, "gaps": {}}
    lab.flink_job_states = lambda names: {}
    lab.kafka_read = lambda *a, **k: {"records": [], "covered": True, "error": None}
    lab.disk_free_gb = lambda: {"C:": 50.0}
    c = ctx_for(lab, d5_loop=None, cut_min=0.0, flush_rate=500, auto_wait_min=0, ingestion_container="ing")
    c.ot_source = lambda create=True: (_ for _ in ()).throw(RuntimeError("source gone"))
    res, = run_one("D5", c)
    names = [a[0] for a in lab.twin_calls]
    assert "republish" in names and names.index("republish") < names.index("restore")   # republish before the drill
    assert ("restore", "--replay", "concurrent") in lab.twin_calls                     # flush behind live, never first
    assert ("ot-hole", "--loops", "all", "--off") in lab.twin_calls                    # and no OT hole left on
    assert res.error and "source gone" in res.error


def test_d8_refuses_an_untrue_clean_since_and_skips_recalculated_rows_f2(tmp_path):
    import drills_more
    import twin_control as tc
    clean = 1_800_000_000_000 - 20 * 3_600_000
    lab = FakeLab()
    lab.health = lambda cluster: None
    hist = tmp_path / tc.HISTORY
    hist.write_text('{"event": "start", "at_ms": %d}\n{"event": "cut", "at_ms": %d}\n' % (clean - 1000, clean + 3_600_000))
    c = ctx_for(lab, twin_state=str(tmp_path), clean_since=clean, d8_range=None)
    problems = drills_more.clean_problems(c, ["FIC1"], clean)
    assert any("twin cut" in p for p in problems)                             # a cut after --clean-since
    res = DrillResult("D8", 0)
    drills_more.d8(c, res)
    assert res.checks and res.checks[0].skipped and "not clean" in res.checks[0].detail
    hist.write_text('{"event": "start", "at_ms": %d}\n' % (clean - 1000))
    assert drills_more.clean_problems(c, ["FIC1"], clean) == []
    (tmp_path / tc.HISTORY).unlink()
    assert any("cannot be read" in p for p in drills_more.clean_problems(c, ["FIC1"], clean))
    import inspect
    src = inspect.getsource(drills_more.d8)
    assert "analysis_run_id IS NULL" in src and "old_payload->>'analysis_run_id'" in src


def test_d2plus_rows_count_flink_restarts_outside_a_planned_window_f1():
    start = {n: {"jid": "j", "state": "RUNNING", "numRestarts": 0, "restarting_ts": 0, "exceptions": []}
             for n in ck.WATCHED_JOBS}
    later = {n: dict(v, numRestarts=1) for n, v in start.items()}            # a failover during the drill
    lab = FakeLab()
    states = iter([start] + [later] * 10)
    lab.flink_job_states = lambda names: next(states)
    lab.health = lambda cluster: {"checks": {"subscriber": {"status": "Running"}}, "gaps": {"autoBackfillEnabled": False}}
    lab.kafka_read = lambda *a, **k: {"records": [], "covered": True, "error": None}
    lab.disk_free_gb = lambda: {"C:": 50.0}
    rows = run_one("D2+", ctx_for(lab, timing_summary="x", services_profile="fast"))
    flink = {r.drill: next(c for c in r.checks if c.name.startswith("Short and Response")) for r in rows}
    assert [r.drill for r in rows] == ["D2", "D7", "D6"]
    assert not flink["D2"].ok and not flink["D7"].ok and "outside D6" in flink["D2"].name
    # task 6.3 fix 5: one rule for every row, D6's too; the drill stopped before D6's restart, so nothing was planned
    assert not flink["D6"].ok and "outside D6" in flink["D6"].name
