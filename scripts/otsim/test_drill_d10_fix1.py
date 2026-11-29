"""CHG-237 (task 6.1i fix round 1) - tests of the review findings: C1 (a part's own loops and marks, real manifest keys),
C2 (D11 readiness on the source's loadable loops, run ceiling, all-empty sample), I1-I3, M1-M4. Nothing touches the lab."""
import os
import sys
from types import SimpleNamespace

import pytest

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import d10_math as dm  # noqa: E402
import drills_d10  # noqa: E402
import drills_d11  # noqa: E402
import preconditions as pre  # noqa: E402
from drills import DrillResult, run_one  # noqa: E402
from test_drill_d10 import part  # noqa: E402
from test_drill_flows import FakeLab, ctx_for  # noqa: E402

M, H, D = 60_000, 3_600_000, 86_400_000


def test_c1_parts_use_their_own_loops_and_marks_two_chunks_and_two_segments():
    c0 = part(0, 0, 160, 50, marks=192, plan_loops=160, plan_marks=288)          # 3 days = 288 marks, chunks of 192 and 96
    c1 = part(0, 1, 160, 30, marks=96, first=192 * dm.MARK_MS, plan_loops=160, plan_marks=288)
    assert (c0["loops"], c0["marks"], c1["marks"]) == (160, 192, 96)
    assert dm.total_expected_rows([c0, c1]) == 160 * 288 * 2                     # not 2 x the plan's total
    s0, s1 = part(0, 0, 100, 40, marks=96, plan_loops=160), part(1, 0, 60, 20, marks=96, plan_loops=160)
    assert dm.total_expected_rows([s0, s1]) == 160 * 96 * 2
    assert [p["loops"] for p in (s0, s1)] == [100, 60] and dm.slope([s0, s1])["method"] == "least squares"
    old = dm.part_from_row(("x", "FINISHED", {"backfill_loop_ids": ["a", "b"], "first_mark_ms": 0,
                                               "last_mark_ms": 3 * dm.MARK_MS}, 0, 60_000, None, ""))
    assert (old["loops"], old["marks"]) == (2, 4)                                  # the old keys still work as a fallback
    f = 100 * D
    rows = {(f"L{i}", k, f + (m + 1) * dm.MARK_MS): "OK" for i in range(160) for k in ck.FUSED_KINDS for m in range(288)}
    assert dm.stamped_summary(rows, [c0, c1], f - 12 * H, f + 3 * D).ok
    p = dm.projection(1000, None, dm.total_expected_rows([c0, c1]), 10, 180)       # expected = the true total, not doubled
    assert p["expected"] == 160 * 288 * 2


def test_c1_a_part_with_a_target_count_is_not_judged_for_equality():
    p = part(0, 0, 10, 5, marks=4, targets="7")
    chk = dm.stamped_summary({("L0", "12h", 1): "OK"}, [p], 0, D)
    assert chk.ok and chk.info and "equality not judged" in chk.evidence
    assert p["expected_rows"] == 0 and dm.projection(100, None, p["expected_rows"], 5, 180)["fraction"] is None


def test_i1_i3_m1_m2_m4_d10_guards(tmp_path):
    csv = tmp_path / "scale.csv"
    csv.write_text("A1\nB2\n")
    lab = FakeLab()
    lab.now_ms()
    gap = {"gapId": "g1", "loopId": "A1", "state": "CLOSED", "startUtc": drills_d10.iso(lab.t - 3 * D),
           "endUtc": drills_d10.iso(lab.t - 3 * D + H)}
    api = lab.api
    lab.api = lambda m, p, b=None, dry_value=None, timeout=30.0: (200, [gap]) if p.startswith("/api/ingestion/gaps") \
        else api(m, p, b, dry_value)
    ctx = ctx_for(lab, scale_loops_csv=str(csv), d10_range=(lab.t - 4 * D, lab.t - D), timing={}, downtime=None)
    assert drills_d10.open_gap_rows(ctx, ["A1", "B2"], lab.t - 4 * D, lab.t - D)            # I3: overlaps a scale loop's row
    assert not drills_d10.open_gap_rows(ctx, ["B2"], lab.t - 4 * D, lab.t - D)
    assert not drills_d10.open_gap_rows(ctx, ["A1"], lab.t - 2 * D, lab.t - D)             # does not overlap
    res = DrillResult("D10", 0)
    drills_d10.d10(ctx, res)
    assert res.checks[-1].skipped and "gap row" in res.checks[-1].name and not [c for c in lab.twin_calls if c[0] == "history"]
    lab2 = FakeLab()                                                                        # M2: the preview times out

    def boom(*a, **k):
        raise drills_d10.LabError("read timed out")
    lab2.api = boom
    ctx2 = ctx_for(lab2)
    ctx2.ds_id = "d"
    assert drills_d10.preview_totals(ctx2, ["A1"], 0, H)[0] is None
    from d10_monitor import Monitor                                                         # M1: unknown, never 0.00
    mon = Monitor.__new__(Monitor)
    mon.max = {k: None for k in ("heap_used_gb", "heap_max_gb", "old_gen_gb", "gc_ms", *drills_d10.dl.CONTAINERS)}
    mon.disk_before, mon.disk_min, mon.samples, mon.csv_path = {"C:": 50.0}, {"C:": 40.0}, 3, "x.csv"
    text = mon.summary()
    assert "old gen unknown GB" in text and "0.00" not in text and "heap unknown of unknown" in text
    line = dm.elapsed_line(part(0, 0, 160, None), 150, 180)                                 # M4
    assert "150 of 180 min" in line and "WARNING" in line and "WARNING" not in dm.elapsed_line(part(0, 0, 1, None), 60, 180)
    assert dm.oldgen_state(2.6) == "stop"                                                   # I1: the rule watch() applies


def test_i1_watch_stops_on_old_gen_and_cancels_nothing():
    lab = FakeLab()
    ctx = ctx_for(lab)
    ctx.run = lambda bid: {"state": "RECALCULATING"}
    drills_d10.dl.part_rows = lambda c, b: []
    mon = SimpleNamespace(sample=lambda run, parts: {"iotdb_old_gen_gb": 2.7}, project=lambda *a, **k: None)
    lab.disk_free_gb = lambda: {"C:": 50.0}
    run, parts, seen, stop = drills_d10.watch(ctx, mon, "b1", 60)
    assert "2.70 GB is above 2.5" in stop and "cancels nothing" in stop and not [c for c in lab.calls if c[0] == "DELETE"]


def test_m3_positive_control_is_90_percent():
    assert dm.ot_hour_problems({0: 2161, H: 2380}, [0, H]) == [] and dm.ot_hour_problems({0: 2159}, [0])


def test_c2_ot_coverage_counts_loadable_loops_with_data():
    prev = {"loops": [{"loopId": "A", "hours": [{"onOt": 100}]}, {"loopId": "B", "hours": [{"onOt": 0}]},
                      {"loopId": "C", "hours": [{"onOt": 5}]}], "skipped": [{"loopId": "D", "reason": "no OT device"}]}
    assert drills_d11.ot_coverage(prev, ["A", "B", "C", "D"]) == (3, 2, 1)
    assert drills_d11.ot_coverage(None, ["A"]) == (1, 0, 0)


def d11_ctx(with_data, registry_n):
    lab = FakeLab()
    reg = [f"R{i}" for i in range(registry_n)]
    lab.sql = lambda db, q: [[x] for x in reg] if "loop_registry" in q else []
    lab.api = lambda m, p, b=None, dry_value=None, timeout=30.0: (200, {"loops": [
        {"loopId": x, "hours": [{"onOt": 50 if i < with_data else 0}]} for i, x in enumerate(reg)], "skipped": []})
    c = ctx_for(lab, d11_cut_min=20.0)
    c.ds_id = "d"
    return c


def test_c2_d11_precondition_is_info_for_loops_without_data_and_incomplete_when_all_empty():
    c = d11_ctx(20, 100)
    ok, n = drills_d11.readiness_precondition(c, 1_800_000_000_000)      # 20 of 100: INFO since 87bc0b96, not a skip
    assert ok is None and n == 100 and any("INFO: 20 of 100 loadable" in x for x in c.notes)
    bad, n = drills_d11.readiness_precondition(d11_ctx(0, 100), 1_800_000_000_000)   # all-empty sample stays INCOMPLETE
    assert bad.skipped and "0 of 100 loadable" in bad.detail and n == 100


def test_c2_run_ceiling_from_the_latest_d10_row_else_four_hours():
    text = ("| D10 | a | b | PASS | per-loop job cost: 0.4 min per loop (mean); recalculation 70.0 min in 2 part(s), total 90 min |\n"
            "| D9 | x |\n")
    assert dm.latest_d10_cost(text) == (0.4, 2) and dm.latest_d10_cost("| D9 |") is None
    assert dm.run_ceiling_minutes((0.4, 2), 190) == round(0.4 * 190 * 2 * 1.5 + 30)
    assert dm.run_ceiling_minutes(None, 190) == 240.0


def test_c2_all_empty_sample_is_incomplete_not_fail(monkeypatch):
    lab = FakeLab()
    ctx = ctx_for(lab, d11_cut_min=0.0, gap_open_min=0.0, auto_wait_min=0.0, run_timeout_min=1, results_path=None)
    ctx.twin_loops = lambda: ["D1"]
    ctx.extras = []
    ctx.ot_source = lambda create=True: "ds1"
    ctx.auto_enabled = lambda: True
    ctx.cut = lambda *a, **k: lab.t
    ctx.restore = lambda *a, **k: lab.t
    ctx.wait_new_run = lambda *a, **k: None
    monkeypatch.setattr(drills_d11, "readiness_precondition", lambda c, n: (None, 1))
    sw = {"gapId": "sw1", "loopId": None, "state": "WAITING", "reason": "no OT data yet",
          "startUtc": drills_d10.iso(lab.t), "endUtc": drills_d10.iso(lab.t)}
    monkeypatch.setattr(drills_d11, "gaps_since", lambda c, since, states=None: [sw])
    res = DrillResult("D11", 0)
    drills_d11.d11(ctx, res)
    assert res.checks[-1].skipped and "readiness sample held no OT data" in res.checks[-1].detail
    assert ck.verdict([res.checks[-1]])[0] == "INCOMPLETE"


def test_i2_gapped_silent_loops_count_on_both_sides_and_d6_range_is_not_blocked():
    sending, cut = ["s%d" % i for i in range(40)], ["s%d" % i for i in range(10)]
    assert pre.cut_share(sending, cut)[0] == 0.25
    share, hit, n = pre.cut_share(sending, cut, ["g%d" % i for i in range(30)])
    assert (hit, n) == (40, 70) and share == pytest.approx(40 / 70)
    assert pre.cut_share(["a", "b"], ["a"], ["b"])[2] == 2                         # a gapped loop that also sends counts once
    lab = FakeLab()
    lab.health = lambda c: {"checks": {"subscriber": {"status": "Running"}}, "gaps": {}}
    lab.flink_job_states = lambda names: {}
    lab.kafka_read = lambda *a, **k: {"records": [], "covered": True, "error": None}
    lab.disk_free_gb = lambda: {"C:": 50.0}
    lab.sql = lambda db, q: [["FIC1"], ["LIC2"]] if "last_emitted_ts_ms" in q else []     # 2 of 2 would be 100 %
    kw = dict(cut_min=0.0, flush_rate=500, auto_wait_min=0, ingestion_container="ing")
    c = ctx_for(lab, d6_range=(1, 2), **kw)
    c.ot_source = lambda create=True: (_ for _ in ()).throw(RuntimeError("stop here"))
    res, = run_one("D6", c)
    assert "stop here" in (res.error or "")                                         # the drill started: not blocked
    res2, = run_one("D6", ctx_for(lab, d6_range=None, **kw))
    assert res2.checks and res2.checks[0].skipped and "source-wide" in res2.checks[0].detail
