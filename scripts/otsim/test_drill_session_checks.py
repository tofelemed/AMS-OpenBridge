"""CHG-237 task 6.3 - the six drill-harness checks that failed on correct behaviour in D2+ and D9 (29 Nov), on fakes.
Nothing touches the lab:
  1. an hour may hold one historian point more per live/backfill junction inside it;
  2. the gap rows are polled until RECALCULATED (the scheduler's next pass), then judged;
  3. a live row of a mark older than the cut start is INFO (a refinement), not FAIL;
  4. no revision to compare is INCOMPLETE;
  5. a restart inside a planned restart's window counts for no drill of the session, one outside fails with its time;
  6. a Kafka probe timeout reads that partition once more, then INCOMPLETE naming it, never FAIL.
"""
import inspect
import json
import os
import sys
from types import SimpleNamespace

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import checks_fast as cf  # noqa: E402
import checks_session as cs  # noqa: E402
import drills  # noqa: E402
import drills_fast  # noqa: E402
import drills_more  # noqa: E402
import lab as labmod  # noqa: E402
import run_drill  # noqa: E402
import test_drill_flows as tf  # noqa: E402  (module import: its tests are not collected again here)
from ctx import Ctx, iso  # noqa: E402

H, M = ck.HOUR_MS, 60_000
T0 = 1_795_964_400_000                                     # 29 Nov 2026 15:00 UTC, the hour of D2(a)


class ClockLab:
    """A fake lab clock: sleep advances it."""
    dry = False

    def __init__(self, t=T0 + 50 * M):
        self.t, self.twin_calls = t, []

    def now_ms(self):
        return self.t

    def sleep(self, s):
        self.t += int(s * 1000)

    def twin(self, *args, check=True):
        self.twin_calls.append(args)
        return 0, ""


# ---- fix 1: one point more per junction ------------------------------------------------------------------------------
def test_hour_allows_one_point_per_junction_fix1():
    events = [(T0 + 2 * M + 35_412, "cut"), (T0 + 2 * M + 38_000, "run from"),      # one junction, seen twice
              (T0 + 12 * M + 40_000, "run to"), (T0 + 12 * M + 39_163, "restore")]  # the second one
    junctions = ck.merge_junctions(events)
    assert len(junctions) == 2
    ot = {T0: 2400}
    assert ck.hour_counts({T0: 722}, ot, [T0], junctions=junctions).ok                # 720 + 2
    over = ck.hour_counts({T0: 723}, ot, [T0], junctions=junctions)
    assert not over.ok and "723 > 722" in over.detail
    assert iso(T0 + 2 * M + 35_412) in over.detail and iso(T0 + 12 * M + 39_163) in over.detail   # names the junctions
    assert not ck.hour_counts({T0: 721}, ot, [T0]).ok                                  # no junction: strict as before
    two = ck.hour_counts({T0: 720, T0 + H: 721}, {T0: 2400, T0 + H: 2400}, [T0, T0 + H], junctions=junctions)
    assert not two.ok and f"{T0 + H}: 721 > 720" in two.detail                         # a junction counts in its own hour


class HourLab(ClockLab):
    """IoTDB: one OT device; our count 722 in the hour, the OT side 2400. The run DTO carries its range."""
    def iotdb(self, sql):
        if sql.startswith("SHOW DEVICES"):
            return {"column_names": ["Device"], "values": [["root.otsim.cpa.U1.FIC1"]]}
        return {"timestamps": [T0], "values": [[722 if "count(pv)" in sql else 2400]]}

    def api(self, method, path, body=None, dry_value=None, timeout=30.0):
        return 200, {"backfillId": "b1", "state": "DONE", "fromUtc": iso(T0 + 13 * M + 39_712),
                     "toUtc": iso(T0 + 93 * M)}


def test_session_junctions_reach_the_hour_check_fix1():
    def ctx():
        return Ctx(HourLab(), SimpleNamespace(ot_prefix="root.otsim.cpa", loop_prefix="root.hdpev2.cpm"),
                   out=lambda *_: None)
    assert not ctx().hour_check("FIC1", T0, T0 + H).ok                                 # no junction recorded
    c = ctx()
    c.lab.t = T0 + 2 * M
    c.cut("all")                                                                       # recorded at the applied time
    c.lab.t = T0 + 12 * M
    c.restore()
    assert [lbl for _, lbl in c.junctions] == ["cut", "restore"]
    assert c.hour_check("FIC1", T0, T0 + H).ok                                         # 722 with 2 junctions
    c2 = ctx()
    c2.wait_run("b1", 1)                                                               # an AUTO run's range edges
    assert [lbl for _, lbl in c2.junctions] == ["run from", "run to"]


# ---- fix 2: gap rows polled until RECALCULATED -----------------------------------------------------------------------
class GapsLab(ClockLab):
    def __init__(self, states, bid="b1"):
        super().__init__()
        self.states, self.bid, self.reads = states, bid, 0

    def api(self, method, path, body=None, dry_value=None, timeout=30.0):
        self.reads += 1
        st = self.states[min(self.reads, len(self.states)) - 1]
        return 200, [{"gapId": f"g{i}", "loopId": "FIC1", "backfillId": self.bid, "state": st, "startUtc": iso(T0)}
                     for i in range(2)] + [{"gapId": "x", "backfillId": "other", "state": "LOADING", "startUtc": iso(T0)}]


def gap_ctx(lab, every="1"):
    return SimpleNamespace(lab=lab, cfg=SimpleNamespace(timing={"Gaps:CheckEveryMinutes": every}), log=lambda m: None)


def test_gap_rows_polled_until_recalculated_fix2():
    lab = GapsLab(["LOADING", "RECALCULATED"])
    c = drills.gaps_recalculated(gap_ctx(lab), "b1", T0, lab.now_ms() - 5000)
    assert c.ok and lab.reads == 2 and "s after the run ended" in c.evidence
    lab = GapsLab(["LOADING"])
    start = lab.now_ms()
    c = drills.gaps_recalculated(gap_ctx(lab), "b1", T0, start)
    assert not c.ok and lab.now_ms() - start >= 240_000 and "LOADING" in c.detail       # 4 passes of 1 min, then FAIL
    assert not drills.gaps_recalculated(gap_ctx(GapsLab(["RECALCULATED"], bid="z")), "b1", T0, T0).ok   # no row of the run
    assert cs.follow_timeout_s({"Gaps:CheckEveryMinutes": "0.25"}) == 120                # at least 120 s
    assert cs.follow_timeout_s({"Gaps:CheckEveryMinutes": "15"}) == 3600                 # plant: 4 x 15 min
    assert cs.follow_timeout_s({}) == 3600                                               # unreadable: the plant default


# ---- fix 3: live rows of older marks are INFO --------------------------------------------------------------------------
def test_live_row_of_an_older_mark_is_info_fix3():
    cut = T0 + 2 * M + 35_412
    refire = ("FIC30202", "24h", T0 - 4 * H + 15 * M, "CLASSIFIED_OSCILLATION")       # mark 11:15, created_at in the cut
    out = cs.live_marks([refire], 20, cut)
    assert ck.verdict(out)[0] == "PASS"
    assert any(c.info and "refinement of an older mark" in c.evidence and "FIC30202" in c.evidence for c in out)
    fresh = ("PIC40201", "12h", cut + 12 * M, "CONFIRMED_EXCESSIVE_EFFORT")           # window_end inside the cut
    out = cs.live_marks([refire, fresh], 20, cut)
    assert ck.verdict(out)[0] == "FAIL" and "PIC40201" in out[0].detail and "FIC30202" not in out[0].detail
    assert ck.verdict(cs.live_marks([("A", "12h", cut, ck.INCOMPLETE)], 20, cut))[0] == "PASS"   # judged; Not enough data
    assert ck.verdict(cs.live_marks([refire], 0, cut))[0] == "FAIL"                     # nothing recalculated
    assert "cs.live_marks(" in inspect.getsource(drills_fast.d2plus) and "cs.live_marks(" in inspect.getsource(drills_more.d7)


# ---- fix 4: no revision to compare -------------------------------------------------------------------------------------
def test_no_revision_to_compare_is_incomplete_fix4():
    c = ck.at_most_one_revision([])
    assert c.skipped and "no revision to compare" in c.detail and ck.verdict([c])[0] == "INCOMPLETE"
    assert ck.verdict([ck.at_most_one_revision([("A", "12h", 1, 2)])])[0] == "FAIL"
    assert ck.verdict([ck.at_most_one_revision([("A", "12h", 1, 1)])])[0] == "PASS"


# ---- fix 5: the planned restart's window, for every drill of the session -----------------------------------------------
def jobs(restarts=0, state="RUNNING", restarting=0, exc=()):
    return {n: {"jid": "j", "state": state, "numRestarts": restarts, "restarting_ts": restarting, "exceptions": list(exc)}
            for n in ck.WATCHED_JOBS}


class FlinkLab(ClockLab):
    """flink_job_states from a timeline [(from_ms, states)]: the last entry at or before now."""
    def __init__(self, t, timeline):
        super().__init__(t)
        self.timeline = timeline

    def flink_job_states(self, names):
        return [s for at, s in self.timeline if at <= self.t][-1]


def test_planned_restart_window_ends_two_minutes_after_running_again_fix5():
    cmd = T0 + 56 * M
    e1, e2, e3 = cmd + 15_000, cmd + 2 * M, cmd + 4 * M
    pre = jobs()
    lab = FlinkLab(cmd, [(0, pre),                                                     # JobManager has not noticed yet
                         (e1, jobs(2, "RESTARTING", e1, [e1])),
                         (cmd + 3 * M, jobs(4, "RUNNING", e2, [e1, e2])),             # RUNNING again
                         (e3, jobs(5, "RUNNING", e3, [e1, e2, e3]))])                 # one more failover in the 2 min
    window = dict(drills_more.settle_flink(Ctx(lab, SimpleNamespace(), out=lambda *_: None), pre, cmd), pre=pre, pre_at=cmd)
    assert window["running_at"] >= cmd + 3 * M and window["post_at"] >= window["running_at"] + 2 * M
    start = jobs()
    assert cf.flink_outside_window(start, cmd - 50 * M, window, window["post"]).ok      # the planned restart: not counted
    late = cmd + 60 * M
    c = cf.flink_outside_window(start, cmd - 50 * M, window, jobs(6, "RUNNING", late, [e1, e2, e3, late]))
    assert not c.ok and iso(late) in c.detail and iso(e1) not in c.detail             # unplanned: FAIL with its time
    early = cmd - 20 * M
    c = cf.flink_outside_window(start, cmd - 50 * M, dict(window, pre=jobs(1, "RUNNING", early, [early])), window["post"])
    assert not c.ok and iso(early) in c.detail                                         # before the window: FAIL too


def test_every_row_of_the_session_uses_the_window_fix5(monkeypatch):
    held = {}
    lab = tf.FakeLab()
    lab.flink_job_states = lambda names: held.get("final") or jobs()
    lab.health = lambda cluster: {"checks": {"subscriber": {"status": "Running"}}, "gaps": {"autoBackfillEnabled": True}}
    lab.kafka_read = lambda *a, **k: {"records": [], "covered": True, "error": None}
    lab.disk_free_gb = lambda: {"C:": 50.0}

    def planned(ctx, rows, extra=False):                         # D6's TaskManager restart inside the drill
        now = ctx.lab.now_ms()
        post = jobs(4, "RUNNING", now + 15_000, [now + 15_000])
        ctx.flink_window = {"pre": jobs(), "pre_at": now, "post": post, "post_at": now + 5 * M, "running_at": now + 3 * M}
        held["final"] = jobs(5, "RUNNING", now + 60 * M, [now + 15_000, now + 60 * M]) if extra else post
    for extra, want in ((False, True), (True, False)):
        held.clear()
        monkeypatch.setattr(drills_fast, "d2plus", lambda ctx, rows, e=extra: planned(ctx, rows, e))
        rows = drills.run_one("D2+", tf.ctx_for(lab, timing_summary="x", services_profile="fast"))
        flink = {r.drill: next(c for c in r.checks if c.name.startswith("Short and Response")) for r in rows}
        assert {d: c.ok for d, c in flink.items()} == {"D2": want, "D7": want, "D6": want}, flink


# ---- fix 6: a probe timeout is read once more, then INCOMPLETE ---------------------------------------------------------
def kafka(monkeypatch, plan, historical=False):
    """plan: {partition: [exit code of each consumer call]}; partition 0: 100 records, partition 1: 50."""
    calls = []

    def run(cmd, **kw):
        if "kafka-get-offsets" in cmd:
            return SimpleNamespace(returncode=0, stdout="t:0:110\nt:1:60\n" if cmd[-1] == "-1" else "t:0:10\nt:1:10\n",
                                   stderr="")
        part = int(cmd[cmd.index("--partition") + 1])
        calls.append(part)
        rc = plan[part].pop(0)
        if rc:
            return SimpleNamespace(returncode=rc, stdout="", stderr="Processed a total of 0 messages")
        n = int(cmd[cmd.index("--max-messages") + 1])
        rec = [{"loop_id": "A", "pv": i} for i in range(n)]
        if historical and part == 0:
            rec[3]["historical"] = True
        return SimpleNamespace(returncode=0, stdout="".join(f"CreateTime:{1000 + i}\t{json.dumps(r)}\n"
                                                            for i, r in enumerate(rec)), stderr="")
    monkeypatch.setattr(labmod.subprocess, "run", run)
    return calls


def test_probe_timeout_reads_the_partition_once_more_fix6(monkeypatch):
    calls = kafka(monkeypatch, {0: [0], 1: [124, 0]})                                 # times out once, then answers
    p = labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001)
    assert calls == [0, 1, 1] and p["timed_out"] == [] and len(p["records"]) == 150 and ck.no_historical(p).ok
    calls = kafka(monkeypatch, {0: [0], 1: [124, 124]})                               # twice: INCOMPLETE, never FAIL
    p = labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001)
    c = ck.no_historical(p)
    assert calls == [0, 1, 1] and p["timed_out"] == [1] and p["error"] is None
    assert c.skipped and "partition 1" in c.detail and ck.verdict([c])[0] == "INCOMPLETE"
    kafka(monkeypatch, {0: [0], 1: [137, 124]}, historical=True)                      # a historical sample read elsewhere
    c = ck.no_historical(labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001))
    assert not c.ok and not c.skipped                                                  # still fails
    kafka(monkeypatch, {0: [1], 1: [0]})                                              # any other exit: a failed probe
    assert not ck.no_historical(labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001)).ok
    assert ck.probe_ok({"records": [], "covered": True, "error": None, "timed_out": [1]}, "gate-results probe").skipped
    flushed, _ = ck.no_flushed_live({"records": [], "covered": True, "error": None, "timed_out": [0]}, {"A"}, 0, 10, 1)
    assert flushed.skipped and "partition 0" in flushed.detail                        # D3's probe: INCOMPLETE too


def test_timed_out_partial_read_is_judged_fix_round_2(monkeypatch):
    """Review I1: the records a timed-out read printed before the kill are judged; a hit there FAILS, never INCOMPLETE."""
    def run(cmd, **kw):
        if "kafka-get-offsets" in cmd:
            return SimpleNamespace(returncode=0, stdout="t:0:110\nt:1:60\n" if cmd[-1] == "-1" else "t:0:10\nt:1:10\n",
                                   stderr="")
        part = int(cmd[cmd.index("--partition") + 1])
        recs = [{"loop_id": "A", "pv": i} for i in range(100 if part == 0 else 20)]  # partition 1: 20 of 50, then killed
        if part == 1 and hist:
            recs[7]["historical"] = True
        out = "".join(f"CreateTime:{1000 + i}\t{json.dumps(r)}\n" for i, r in enumerate(recs))
        if part == 1 and hang:
            raise labmod.subprocess.TimeoutExpired(cmd, kw.get("timeout"), output=out.encode())
        return SimpleNamespace(returncode=124 if part == 1 else 0, stdout=out, stderr="Processed a total of 20 messages")
    monkeypatch.setattr(labmod.subprocess, "run", run)
    for hist, hang in ((True, False), (True, True)):                                  # exit 124 twice / no answer twice
        p = labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001)
        c = ck.no_historical(p)
        assert p["timed_out"] == [1] and len(p["records"]) == 120, hang
        assert not c.ok and not c.skipped and "1 historical" in c.evidence, hang     # FAIL, not INCOMPLETE
    hist, hang = False, False                                                          # a clean partial read: INCOMPLETE
    c = ck.no_historical(labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001))
    assert c.skipped and "partition 1" in c.detail


def offsets(monkeypatch, plan):
    """plan: what each kafka-get-offsets call does, in order (exit code, or "hang" = no answer); the consumer answers."""
    calls = []

    def run(cmd, **kw):
        if "kafka-get-offsets" in cmd:
            calls.append(cmd[-1])
            rc = plan.pop(0)
            if rc == "hang":
                raise labmod.subprocess.TimeoutExpired(cmd, kw.get("timeout"))
            return SimpleNamespace(returncode=rc, stdout="" if rc else ("t:0:11\n" if cmd[-1] == "-1" else "t:0:10\n"),
                                   stderr="Processed a total of 0 messages" if rc else "")
        return SimpleNamespace(returncode=0, stdout='CreateTime:1\t{"loop_id":"A"}\n', stderr="")
    monkeypatch.setattr(labmod.subprocess, "run", run)
    return calls


def test_offsets_timeout_is_read_once_more_then_incomplete_fix_round_1(monkeypatch):
    calls = offsets(monkeypatch, [124, 0, 0])                                         # start offsets: timeout, then answer
    p = labmod.Lab(tf.KCFG).kafka_read("traverse.cpa.loop.samples.v1", 5, 1001)
    assert calls == ["5", "5", "-1"] and p["error"] is None and not p["timed_out"] and ck.no_historical(p).ok
    calls = offsets(monkeypatch, [0, 124, "hang"])                                    # end offsets: twice, never FAIL
    p = labmod.Lab(tf.KCFG).kafka_read("traverse.cpa.loop.samples.v1", 5, 1001)
    c = ck.no_historical(p)
    assert calls == ["5", "-1", "-1"] and p["error"] is None and p["records"] == []
    assert c.skipped and "traverse.cpa.loop.samples.v1" in c.detail and "kafka-get-offsets" in c.detail
    assert ck.verdict([c])[0] == "INCOMPLETE" and ck.probe_ok(p, "gate-results probe").skipped
    offsets(monkeypatch, [1])                                                         # any other exit: still a failed probe
    assert not ck.no_historical(labmod.Lab(tf.KCFG).kafka_read("t", 5, 1001)).ok


# ---- the changed drills still run end to end (dry) ---------------------------------------------------------------------
def test_dry_runs_of_the_changed_drills_still_run(tmp_path, capsys):
    for args in (["--profile", "fast", "--drill", "D2+"], ["--drill", "D2,D6,D7"]):
        assert run_drill.main(args + ["--dry-run", "--env-file", "", "--twin-state", str(tmp_path / "twin"),
                                      "--results", str(tmp_path / "r.md")]) == 0
    out = capsys.readouterr().out
    assert out.count("DRY RUN (nothing checked)") == 6 and " stopped: " not in out and not (tmp_path / "r.md").exists()
