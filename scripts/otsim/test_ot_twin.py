"""CHG-237 (task 6.1c) - OT twin tests with fakes: control state machine, buffering and flush order, payload format,
on-change, OT side, history, CLI. No socket is opened."""
import json
import os
import sys
import types

import pytest

sys.path.insert(0, os.path.dirname(__file__))
import ot_twin  # noqa: E402
import plant_layout as pl  # noqa: E402
import process_models as pm  # noqa: E402
import twin_control as tc  # noqa: E402
import twin_runtime as tr  # noqa: E402
from loop_step_sim import envelope  # noqa: E402
from signal_api import DayCache, generate  # noqa: E402

DAY0 = 1_700_000_000_000 // pm.DAY_MS * pm.DAY_MS
SPEC_A = pl.LoopSpec("FIC1", "U1", "flow", fcs="FCS01", cls="Flow")
SPEC_B = pl.LoopSpec("LIC2", "U1", "level", fcs="FCS02", cls="Level")


def m(t, loop="FIC1", p="PV", v=1.0):
    return (t, loop, p, v)


# ---- control file and router ---------------------------------------------------------------------------------
def test_commands_build_the_control():
    c = tc.command(None, "cut", loops=["FIC1"], buffer=True, now_ms=5)
    assert c["cut"] == {"loops": ["FIC1"], "buffer": True, "at_ms": 5} and c["seq"] == 1
    c = tc.command(c, "ot-hole", loops=["A", "B"], on=True)
    c = tc.command(c, "ot-hole", loops=["A"], on=False)
    assert c["ot_hole"] == ["B"]
    c = tc.command(c, "restore", flush_rate=200, replay="concurrent")
    assert c["cut"] is None and c["restore"] == 1 and c["flush_rate"] == 200 and c["replay"] == "concurrent"
    assert tc.command(c, "stop")["stop"] is True and tc.command(c, "stop")["seq"] == c["seq"] + 1
    assert tc.parse_loops(" all ") == "all" and tc.parse_loops("A, B") == ["A", "B"]
    with pytest.raises(ValueError):
        tc.command(c, "restore", replay="sideways")
    with pytest.raises(ValueError):
        tc.parse_loops(" , ")


def msgs(out, flushed=None):
    return [x for x, f in out if flushed is None or f == flushed]


def test_cut_without_buffer_drops_and_others_stay_live():
    r = tc.LiveRouter()
    r.cut(["FIC1"], buffer=False)
    out = r.route([m(1), m(2, "LIC2"), m(3)])
    assert out == [(m(2, "LIC2"), False)] and r.dropped == 2 and not r.buffer
    assert r.restore() == frozenset({"FIC1"}) and not r.flushing
    assert r.route([m(4)]) == [(m(4), False)]


def test_buffer_then_flush_oldest_first_at_the_rate_with_original_times():
    r = tc.LiveRouter()
    r.cut("all", buffer=True)
    for t in range(0, 1000, 10):
        assert r.route([m(t), m(t + 1, "LIC2")]) == []
    assert len(r.buffer) == 200
    r.restore(flush_rate=50, replay="first")
    sent = []
    for k in range(3):
        out = r.route([m(5000 + k)], elapsed_s=1.0)
        assert len(out) == 50 and all(f for _, f in out)    # bounded rate; all from the buffer
        sent += msgs(out)
    assert sent == sorted(sent) and sent[0] == m(0)           # oldest first, original times untouched
    assert all(x[0] < 5000 for x in sent)                     # 'first': live waits behind the buffer
    while r.flushing:
        sent += msgs(r.route([], elapsed_s=1.0))
    times = [x[0] for x in sent if x[1] == "FIC1"]
    assert times == sorted(times) and 5000 in times           # the queued live message came after the old ones
    assert r.flushed == 203 and not r.buffer


def test_concurrent_replay_sends_live_first_then_old():
    r = tc.LiveRouter()
    r.cut(["FIC1"], buffer=True)
    r.route([m(1), m(2), m(3)])
    r.restore(flush_rate=2, replay="concurrent")
    out = r.route([m(100)], elapsed_s=1.0)
    assert out == [(m(100), False), (m(1), True), (m(2), True)]
    assert r.route([m(101)], elapsed_s=1.0) == [(m(101), False), (m(3), True)] and not r.flushing


def test_concurrent_replay_never_flushes_a_signal_before_its_fresh_value():
    """Fix round I1: a buffered value of a signal goes only after that signal's fresh live value."""
    r = tc.LiveRouter()
    r.cut("all", buffer=True)
    r.route([m(1, "A", "PV"), m(2, "A", "SP"), m(3, "B", "PV"), m(4, "A", "PV")])
    r.restore(flush_rate=100, replay="concurrent")
    out = r.route([m(100, "A", "PV")], elapsed_s=1.0)          # only A.PV is fresh this tick
    assert msgs(out, True) == [m(1, "A", "PV"), m(4, "A", "PV")] and len(r.buffer) == 2
    out2 = r.route([m(101, "B", "PV"), m(102, "A", "SP")], elapsed_s=1.0)
    assert msgs(out2, True) == [m(2, "A", "SP"), m(3, "B", "PV")] and not r.flushing
    seen_fresh = set()
    for (t, loop, p, v), flushed in out + out2:                # the order the broker receives them
        if flushed:
            assert (loop, p) in seen_fresh
        else:
            seen_fresh.add((loop, p))


def test_a_loop_cut_again_during_the_flush_keeps_its_messages():
    r = tc.LiveRouter()
    r.cut("all", buffer=True)
    r.route([m(1, "A"), m(2, "B"), m(3, "A")])
    r.restore(flush_rate=100, replay="first")
    r.cut(["A"], buffer=True)
    out = r.route([], elapsed_s=1.0)
    assert msgs(out, True) == [m(2, "B")] and [x[1] for x in r.buffer] == ["A", "A"] and r.flushing


def test_first_replay_keeps_uncut_loops_live():
    r = tc.LiveRouter()
    r.cut(["FIC1"], buffer=True)
    r.route([m(1), m(2)])
    r.restore(flush_rate=1, replay="first")
    assert r.route([m(10), m(11, "LIC2")], elapsed_s=1.0) == [(m(1), True), (m(11, "LIC2"), False)]


def test_buffer_is_bounded():
    r = tc.LiveRouter(max_buffer=3)
    r.cut("all", buffer=True)
    r.route([m(t) for t in range(5)])
    assert [x[0] for x in r.buffer] == [2, 3, 4] and r.overflow == 2


# ---- payload ---------------------------------------------------------------------------------------------------
def test_topic_and_envelope_match_loop_step_sim_with_the_sample_time():
    assert tr.topic(SPEC_A, "PV") == "OT/HDPE/FCS01/Flow/FIC1/PIDParams/PV"
    body = json.loads(tr.payload(SPEC_A, "OP", 42.5, DAY0 + 1234))
    ref = json.loads(envelope("FCS01", "Flow", "FIC1", "OP", 42.5, "%"))
    assert set(body) == set(ref) and {k: v for k, v in body.items() if k != "ts"} == {k: v for k, v in ref.items() if k != "ts"}
    assert body["ts"] == "2023-11-14T00:00:01.234Z" and tr.iso_ms(DAY0) == "2023-11-14T00:00:00.000Z"
    assert json.loads(tr.payload(SPEC_A, "MODE", 2.0, DAY0))["unit"] == ""


# ---- the twin with fakes ---------------------------------------------------------------------------------------
class FakePub:
    def __init__(self):
        self.msgs, self.sent, self.connected = [], 0, True

    def publish(self, topic, body, retain):
        self.msgs.append((topic, json.loads(body), retain))
        self.sent += 1

    def close(self):
        pass


class FakeWriter:
    def __init__(self, fail=0):
        self.series, self.fail = {}, fail

    def write(self, dev, param, ts, vals):
        if self.fail:
            self.fail -= 1
            raise OSError("iotdb down")
        self.series.setdefault((dev, param), []).extend(zip(ts, vals))
        return len(ts)


def make_twin(tmp_path, start=DAY0 + 10 * 3_600_000, specs=(SPEC_A, SPEC_B), writer=None, retain=False):
    cache = DayCache(seed=3)
    pub, w = FakePub(), writer or FakeWriter()
    ot = tr.OtSink(w, "root.otsim.cpa")
    twin = tr.Twin(list(specs), cache, pub, ot, str(tmp_path), start, ot_every_s=1, log=lambda *_: None, retain=retain)
    return twin, pub, ot, w


def ctl(tmp_path, name, **kw):
    path = os.path.join(str(tmp_path), tc.CONTROL)
    tc.write_json(path, tc.command(tc.read_json(path), name, **kw))


def live_items(pub, loop):
    return [(b["item"], b["ts"]) for t, b, _ in pub.msgs if b["device"] == loop]


def test_twin_cut_stops_live_but_ot_continues_and_restore_flushes(tmp_path):
    start = DAY0 + 10 * 3_600_000
    twin, pub, ot, w = make_twin(tmp_path, start)
    twin.tick(start + 5000)
    first = len(pub.msgs)
    assert first > 0 and {i for i, _ in live_items(pub, "FIC1")} >= {"SP", "OP", "MODE", "PV"}   # snapshot + data
    ctl(tmp_path, "cut", loops=["FIC1"], buffer=True, now_ms=1)
    for k in range(1, 61):
        twin.tick(start + 5000 + k * 1000)
    assert not [x for x in pub.msgs[first:] if x[1]["device"] == "FIC1"]          # cut: nothing live for FIC1
    assert [x for x in pub.msgs[first:] if x[1]["device"] == "LIC2"]               # the other loop stays live
    ot.close()
    fic_pv = [t for t, _ in w.series[("root.otsim.cpa.U1.FIC1", "PV")]]
    assert max(fic_pv) > start + 60_000                                            # OT kept recording
    buffered = twin.router.state()["buffered"]
    assert buffered > 30
    ctl(tmp_path, "restore", flush_rate=10_000, replay="first")
    before = len(pub.msgs)
    twin.tick(start + 70_000)
    replayed = [b for _, b, retain in pub.msgs[before:] if b["device"] == "FIC1"]
    assert len(replayed) >= buffered
    ts = [b["ts"] for b in replayed]
    assert ts[0] < tr.iso_ms(start + 10_000) and ts == sorted(ts)                  # original times, oldest first
    assert not [r for _, b, r in pub.msgs[before:] if b["device"] == "FIC1" and r and b["ts"] < tr.iso_ms(start + 60_000)]


def test_twin_ot_hole_and_stop_and_status(tmp_path):
    start = DAY0 + 3_600_000
    twin, pub, ot, w = make_twin(tmp_path, start)
    ctl(tmp_path, "ot-hole", loops=["LIC2"], on=True)
    for k in range(1, 31):
        twin.tick(start + k * 1000)
    ot.close()
    assert not [k for k in w.series if k[0].endswith("LIC2")] and [k for k in w.series if k[0].endswith("FIC1")]
    assert [x for x in pub.msgs if x[1]["device"] == "LIC2"]                       # live unaffected by ot-hole
    st = tc.read_json(os.path.join(str(tmp_path), tc.STATUS))
    assert st["state"] == "running" and st["ot_hole"] == ["LIC2"] and st["applied_seq"] == 1 and st["loops"] == ["FIC1", "LIC2"]
    ctl(tmp_path, "stop")
    twin.tick(start + 32_000)
    assert twin.stopped


def test_twin_live_is_on_change_and_matches_the_generator(tmp_path):
    start = DAY0 + 5 * 3_600_000
    twin, pub, ot, _ = make_twin(tmp_path, start, specs=(SPEC_A,))
    snap = len(twin.snapshot(start, None))                                         # the start's integrity publish
    assert {x[2] for x in twin.snapshot(start, None)} >= {"PV", "SP", "OP", "MODE"}
    for k in range(1, 601):
        twin.tick(start + k * 1000)
    sent = [(b["item"], b["ts"], b["value"]) for _, b, _ in pub.msgs[snap:]]
    ref = [(p, tr.iso_ms(t), v) for t, p, v in generate(SPEC_A, 3, start, start + 600_001)]
    assert sent == ref                                                             # the same values as history
    op = [v for i, _, v in sent if i == "OP"]
    assert op and all(a != b for a, b in zip(op, op[1:]))                          # stored on change only


def test_ot_sink_retries_failed_writes(tmp_path):
    w = FakeWriter(fail=1)
    ot = tr.OtSink(w, "root.otsim.cpa")
    ot.add(SPEC_A, [(1, "PV", 1.0), (2, "PV", 2.0)])
    ot.hand_over()
    ot.add(SPEC_A, [(3, "PV", 3.0)])
    ot.close()
    assert w.series[("root.otsim.cpa.U1.FIC1", "PV")] == [(1, 1.0), (2, 2.0), (3, 3.0)]
    assert ot.failures == 1 and ot.points == 3 and "iotdb down" in ot.last_error


def test_run_loop_stops_on_max_ticks_and_stop_file(tmp_path):
    twin, *_ = make_twin(tmp_path)
    first_s = (DAY0 + 10 * 3_600_000) // 1000 + 1
    clock = iter(range(first_s, first_s + 1000))
    assert tr.run_loop(twin, clock=lambda: float(next(clock)), sleep=lambda s: None, max_ticks=3) == 3
    open(os.path.join(str(tmp_path), "stop"), "w").close()
    assert tr.run_loop(twin, clock=lambda: float(next(clock)), sleep=lambda s: None, max_ticks=10) == 1


# ---- history, loop choice, CLI ---------------------------------------------------------------------------------
def test_write_history_equals_the_generator():
    w = FakeWriter()
    a, b = DAY0 + 23 * 3_600_000, DAY0 + 25 * 3_600_000
    n = ot_twin.write_history([SPEC_A], 3, None, a, b, type("W", (), {"write": w.write, "close": lambda s: None})(),
                              "root.otsim.cpa", log=lambda *_: None)
    pv = w.series[("root.otsim.cpa.U1.FIC1", "PV")]
    assert n > 4000 and pv == [(t, v) for t, p, v in generate(SPEC_A, 3, a, b) if p == "PV"]


def test_drill_set_mixes_types():
    rows = [(f"FIC{i}", "U", "FIC", "", "") for i in range(8)] + [(f"PIC{i}", "U", "PIC", "", "") for i in range(5)] + \
           [(f"TIC{i}", "U", "TIC", "", "") for i in range(5)] + [(f"LIC{i}", "U", "LIC", "", "") for i in range(5)] + \
           [(f"XIC{i}", "U", "", "", "") for i in range(3)]
    specs = pl.build_specs(rows, 42)
    chosen = ot_twin.choose_drill_set(specs, 10, 42)
    kinds = [s.loop_type for s in chosen]
    assert len(chosen) == 10 and kinds.count("flow") == 3 and kinds.count("level") == 2 and kinds.count("generic") == 1
    assert any(s.behaviour != "healthy" for s in chosen) and chosen == ot_twin.choose_drill_set(specs, 10, 42)


def test_cli_control_commands(tmp_path, capsys):
    d = str(tmp_path)
    assert ot_twin.main(["--state-dir", d, "cut", "--loops", "FIC1", "--buffer", "--dry-run"]) == 0
    assert "would write" in capsys.readouterr().out and not os.path.exists(os.path.join(d, tc.CONTROL))
    assert ot_twin.main(["--state-dir", d, "cut", "--loops", "all", "--wait", "0.2"]) == 3       # no twin running
    assert tc.read_json(os.path.join(d, tc.CONTROL))["cut"]["loops"] == "all"
    tc.write_json(os.path.join(d, tc.STATUS), {"state": "running", "tick_ms": 0, "applied_seq": 9})
    assert ot_twin.main(["--state-dir", d, "status"]) == 3                                        # stale status
    with pytest.raises(SystemExit):
        ot_twin.main(["--state-dir", d, "ot-hole", "--loops", "A", "--on", "--off"])


def test_cli_run_requires_lab_flag_and_dry_run_writes_nothing(tmp_path, capsys):
    csv = tmp_path / "loops.csv"
    csv.write_text("loop_id,fcs,cls,unit,type\nFIC1,FCS1,Flow,U1,FIC\n")
    d = str(tmp_path / "state")
    assert ot_twin.main(["--state-dir", d, "run", "--loops-csv", str(csv), "--loops", "FIC1"]) == 2
    assert ot_twin.main(["--state-dir", d, "run", "--loops-csv", str(csv), "--loops", "FIC1", "--dry-run",
                         "--dry-run-seconds", "1", "--ot-prefix", "root.hdpe.cpm"]) == 2
    assert ot_twin.main(["--state-dir", d, "history", "--loops-csv", str(csv), "--loops", "FIC1", "--dry-run",
                         "--from", tr.iso_ms(DAY0), "--to", tr.iso_ms(DAY0 + 60_000)]) == 0
    out = capsys.readouterr().out
    assert "[dry-run] insertTablet root.otsim.cpa.U1.FIC1.PV" in out and not os.path.exists(d)


def test_restore_tick_sends_each_signal_fresh_before_its_buffered_values_and_never_retains_them(tmp_path):
    """Fix round I1 + I2 on the twin itself: concurrent replay, live messages retained (--retain), a short cut so the
    buffered messages are only seconds old - they must still go out with retain=false, after the fresh value."""
    start = DAY0 + 7 * 3_600_000
    twin, pub, ot, _ = make_twin(tmp_path, start, retain=True)
    twin.tick(start + 1000)
    ctl(tmp_path, "cut", loops="all", buffer=True, now_ms=1)
    for k in range(2, 6):
        twin.tick(start + k * 1000)
    buffered = {(tr.iso_ms(t), loop, p, v) for t, loop, p, v in twin.router.buffer}
    assert buffered
    ctl(tmp_path, "restore", flush_rate=10_000, replay="concurrent")
    before = len(pub.msgs)
    twin.tick(start + 6000)
    tick = [(b["device"], b["item"], b["ts"], b["value"], r) for _, b, r in pub.msgs[before:]]
    flushed = {(ts, dev, item, v) for dev, item, ts, v, r in tick if not r}
    assert flushed == buffered                                   # exactly the buffer, every one with retain=false
    first_fresh, first_flushed = {}, {}
    for i, (dev, item, ts, v, r) in enumerate(tick):
        (first_fresh if r else first_flushed).setdefault((dev, item), i)
    assert first_flushed and all(first_fresh.get(k, 10**9) < i for k, i in first_flushed.items()), (first_fresh, first_flushed)


def test_republish_sends_every_loop_and_stop_is_confirmed(tmp_path, capsys):
    start = DAY0 + 9 * 3_600_000
    twin, pub, _, _ = make_twin(tmp_path, start)
    twin.tick(start + 1000)
    ctl(tmp_path, "republish")
    before = len(pub.msgs)
    twin.tick(start + 2000)
    items = {(b["device"], b["item"]) for _, b, _ in pub.msgs[before:]}
    assert {("FIC1", "SP"), ("FIC1", "MODE"), ("LIC2", "SP"), ("LIC2", "PV")} <= items
    d = str(tmp_path)
    tc.write_json(os.path.join(d, tc.STATUS), {"state": "stopped", "tick_ms": 10**13, "applied_seq": 99})
    assert ot_twin.main(["--state-dir", d, "stop", "--wait", "1"]) == 0            # a final "stopped" status confirms


def test_ot_sink_retries_a_failed_series_without_new_points():
    w = FakeWriter(fail=1)
    ot = tr.OtSink(w, "root.otsim.cpa")
    ot.add(SPEC_A, [(1, "SP", 5.0)])                                               # fails once
    ot.hand_over()
    ot.add(SPEC_A, [(2, "PV", 1.0)])                                               # another series only
    ot.hand_over()
    ot.close()
    assert w.series[("root.otsim.cpa.U1.FIC1", "SP")] == [(1, 5.0)] and ot.dropped == 0


def test_twin_writes_only_under_root_otsim(tmp_path):
    csv = tmp_path / "loops.csv"
    csv.write_text("loop_id,fcs,cls,unit,type\nFIC1,FCS1,Flow,U1,FIC\n")
    for bad in ("root.traverse.ua.cpa", "root.traverse.ua"):
        assert ot_twin.main(["--state-dir", str(tmp_path), "run", "--loops-csv", str(csv), "--loops", "FIC1",
                             "--dry-run", "--ot-prefix", bad]) == 2
    assert ot_twin.twin_prefix_ok("root.otsim.cpa") and not ot_twin.twin_prefix_ok("root.otsimx")


class FakeMqtt:
    """A paho-like client: subscribing delivers the broker's retained messages."""

    def __init__(self, retained):
        self.retained, self.published, self.on_message = retained, [], None

    def subscribe(self, topic_, qos=0):
        for t, payload, retain in self.retained:
            self.on_message(self, None, types.SimpleNamespace(topic=t, payload=payload, retain=retain))

    def unsubscribe(self, topic_):
        pass

    def publish(self, topic_, payload, qos=0, retain=False):
        self.published.append((topic_, payload, retain))
        return types.SimpleNamespace(wait_for_publish=lambda timeout=None: True)


def test_clear_retained_deletes_old_retained_messages_of_the_twin_loops():
    old = [("OT/HDPE/FIC1/Flow/FIC1/PIDParams/SP", b'{"value": 1}', True),       # an earlier publisher's topic
           ("OT/HDPE/X/Flow/OTHER/PIDParams/SP", b'{"value": 2}', True),         # not a twin loop: left alone
           ("OT/HDPE/FCS01/Flow/FIC1/PIDParams/PV", b'{"value": 3}', False)]     # not retained
    own = [tr.topic(SPEC_A, "PV")]
    client = FakeMqtt(old)
    done = tr.clear_retained(client, {"FIC1"}, own, listen_s=0, sleep=lambda s: None, log=lambda *_: None)
    assert done == sorted({"OT/HDPE/FIC1/Flow/FIC1/PIDParams/SP", own[0]})
    assert client.published == [(t, b"", True) for t in done]                        # empty retained = deleted
    dry = FakeMqtt(old)
    assert tr.clear_retained(dry, {"FIC1"}, own, listen_s=0, sleep=lambda s: None, log=lambda *_: None, dry_run=True) == done
    assert dry.published == []


def test_clear_retained_cli_needs_the_lab_flag(tmp_path):
    csv = tmp_path / "loops.csv"
    csv.write_text("loop_id,fcs,cls,unit,type\nFIC1,FCS1,Flow,U1,FIC\n")
    base = ["--state-dir", str(tmp_path), "clear-retained", "--loops-csv", str(csv), "--loops", "FIC1"]
    assert ot_twin.main(base) == 2
    a = ot_twin.parser().parse_args(base + ["--dry-run", "--listen-seconds", "0"])
    client = FakeMqtt([("OT/HDPE/FCS1/Flow/FIC1/PIDParams/SP", b"x", True)])
    assert ot_twin.cmd_clear_retained(a, client=client) == 0 and client.published == []
