"""CHG-237 (task 6.1h) fix round 1: C1 (sourceWide names), I2 (an unreadable register is never clean), I1 (an unknown
plant clock is never a guessed one). Nothing touches the lab."""
import datetime as dt
import os
import sys

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import drills_d1  # noqa: E402
import kpi_days  # noqa: E402
import preconditions as pre  # noqa: E402
from drills import DrillResult  # noqa: E402
from test_drill_flows import ctx_for  # noqa: E402
from test_drill_harness import KpiLab, utc  # noqa: E402
from test_drill_harness_more import GapLab  # noqa: E402


def wide(source):
    return {"gaps": {"sourceWide": [{"source": source, "start": "2026-11-07T11:50:40Z", "recovered": 11, "needed": 120}]}}


def test_c1_other_sources_entry_is_info_and_the_drill_proceeds():
    ctx = ctx_for(GapLab(health=wide("some-other-plant")))
    assert pre.gap_register_check(ctx, ["FIC1"]) is None
    assert any("another source" in n and "some-other-plant" in n for n in ctx.notes)


def test_c1_drill_sources_entry_blocks():
    c = pre.gap_register_check(ctx_for(GapLab(health=wide("plc-mqtt"))), ["FIC1"])
    assert c.skipped and "gaps.sourceWide" in c.detail and "plc-mqtt" in c.detail


def test_c1_unresolved_or_shared_name_fails_closed():
    c = pre.gap_register_check(ctx_for(GapLab(health=wide("x"), names={"other-id": "plc-mqtt"})), ["FIC1"])
    assert c.skipped and "cannot be resolved" in c.detail                       # the live source has no row
    c = pre.gap_register_check(ctx_for(GapLab(health=wide("x"), names={"782a06dd-0000-0000-0000-000000000001": ""})), ["FIC1"])
    assert c.skipped and "cannot be resolved" in c.detail                       # a row without a name
    shared = {"782a06dd-0000-0000-0000-000000000001": "plc", "o2": "plc"}
    c = pre.gap_register_check(ctx_for(GapLab(health=wide("x"), names=shared)), ["FIC1"])
    assert c.skipped and "share the name" in c.detail


def test_i2_unreadable_register_or_health_is_incomplete_never_clean():
    for status, body in ((502, {"error": "bad gateway"}), (200, {"error": "boom"}), (401, None)):
        c = pre.gap_register_check(ctx_for(GapLab(gaps=body, status=status)), ["FIC1"])
        assert c is not None and c.skipped and "not readable" in c.detail, (status, body)
    c = pre.gap_register_check(ctx_for(GapLab(health="down")), ["FIC1"])
    assert c is not None and c.skipped and "/health is not readable" in c.detail


def test_i1_unreadable_plant_clock_is_incomplete_and_starts_nothing():
    lab = KpiLab({}, set())
    lab.read_env = lambda container, var: None
    check = kpi_days.wait_for_kpi(ctx_for(lab, timing={}), 0, 10 ** 12, 1)
    assert check.skipped and "plant clock unknown" in check.detail
    lab2 = KpiLab({}, set())
    lab2.read_env = lambda container, var: None
    res = DrillResult("D1", 0)
    drills_d1.d1(ctx_for(lab2, downtime=(utc("2026-11-24T10:00:00"), utc("2026-11-25T10:00:00"))), res)
    assert res.checks and res.checks[0].skipped and "plant clock unknown" in res.checks[0].detail
    assert not any(m == "POST" and p == "/api/ingestion/backfills" for m, p, _ in lab2.calls)   # the run never started


def test_i1_offsets_and_iana_ids_give_the_right_day_ends():
    d = dt.date(2026, 11, 28)
    assert kpi_days.parse_clock("+04:00", "").end_ms(d) == utc("2026-11-28T20:00:00")
    assert kpi_days.parse_clock("-05:00", "").end_ms(d) == utc("2026-11-29T05:00:00")
    assert kpi_days.parse_clock("Asia/Tehran", "").end_ms(d) == utc("2026-11-28T20:30:00")
    assert kpi_days.parse_clock("Asia/Tehran", "06:00").start_ms(d) == utc("2026-11-28T02:30:00")
    assert kpi_days.read_clock(KpiLab({}, set(), tz="", start="")).label.startswith("local")   # set empty = product default


# ---- fix round 2: /health status, empty live-source set --------------------------------------------------------------
def test_i2_health_status_and_shape_are_judged():
    for h in ((502, {"error": "bad gateway"}), (500, {"error": "boom"}), (200, {"status": "ok"}), (None, "unreachable")):
        c = pre.gap_register_check(ctx_for(GapLab(health=h)), ["FIC1"])
        assert c is not None and c.skipped and "/health is not readable" in c.detail, h
    assert pre.gap_register_check(ctx_for(GapLab(health=(200, {"gaps": {}}))), ["FIC1"]) is None


def test_lab_health_keeps_working_for_other_callers(monkeypatch):
    import lab as labmod
    from types import SimpleNamespace
    lab = labmod.Lab(SimpleNamespace(gateway="http://x"))
    monkeypatch.setattr(lab, "_http", lambda *a, **k: (502, {"error": "bad"}))
    assert lab.health("c") is None and lab.health_status("c") == (502, {"error": "bad"})
    monkeypatch.setattr(lab, "_http", lambda *a, **k: (200, {"checks": {}}))
    assert lab.health("c") == {"checks": {}}


def test_empty_live_source_set_with_a_sourcewide_entry_is_incomplete_not_info():
    lab = GapLab(health=wide("plc-mqtt"), names={})
    lab.sql = lambda db, q: []                                   # no loop_state row, no active MQTT source
    c = pre.gap_register_check(ctx_for(lab), ["FIC1"])
    assert c is not None and c.skipped and "live sources of the drill loops unknown" in c.detail
