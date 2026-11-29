"""CHG-237 (task 6.1i) - tests of drill D10 (plant-scale backfill), drill D11 (whole-source outage), the twin's live extras and
the live-population precondition: the projection math, the refusals, the parts-to-slope summary, the stop rules and the gate-row
counts on canned data, plus dry runs. Nothing touches the lab."""
import os
import sys
from types import SimpleNamespace

import pytest

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import d10_math as dm  # noqa: E402
import drill_profile as dp  # noqa: E402
import drills_d10  # noqa: E402
import drills_d11  # noqa: E402
import ot_twin  # noqa: E402
import plant_layout as pl  # noqa: E402
import preconditions as pre  # noqa: E402
import run_drill  # noqa: E402
import twin_runtime as tr  # noqa: E402
from drills import DrillResult  # noqa: E402
from test_drill_flows import FakeLab, ctx_for  # noqa: E402
from test_ot_twin import make_twin  # noqa: E402

M, H, D = 60_000, 3_600_000, 86_400_000
NOW = 1_800_000_000_000


# ---- inputs and refusals ------------------------------------------------------------------------------------------
def test_loops_csv_first_column_header_optional_and_spread():
    assert dm.read_loops_csv("loop_id,fcs\nA1,x\n\nB2,y\nA1,z\n") == ["A1", "B2"]
    assert dm.read_loops_csv("﻿A1\nB2\n") == ["A1", "B2"]
    loops = [f"L{i}" for i in range(160)]
    sample = dm.spread(loops, 10)
    assert len(sample) == 10 and sample[0] == "L0" and sample[-1] == "L144" and dm.spread(["a", "b"], 10) == ["a", "b"]


def refuse(**kw):
    base = dict(profile="full", rate="5000", loops=["A1", "B2"], drill_loops=["D1"], extras=["E1"],
                window=(NOW - 4 * D, NOW - D), now_ms=NOW, drill_ranges=[], safe=pl.safe_node)
    base.update(kw)
    return dm.refusals(**base)


def test_refusals_fast_profile_device_node_twin_loops_range_end_and_drill_days():
    assert refuse() == []
    assert any("plant timings only" in r for r in refuse(profile="fast"))
    assert any("plant timings only" in r for r in refuse(rate="50"))
    assert any("device node" in r and "DEMO-1" in r for r in refuse(loops=["A1", "DEMO-1"]))
    assert any("drill loops" in r and "D1" in r for r in refuse(loops=["A1", "D1"]))
    assert refuse(loops=["A1", "E1"]) == []                          # the scale loops may be the twin's live extras
    assert any("at least 10 minutes ago" in r for r in refuse(window=(NOW - 3 * D, NOW - 5 * M)))
    assert any("overlaps days already backfilled" in r for r in refuse(drill_ranges=[(NOW - 5 * D, NOW - 3 * D)]))
    assert refuse(drill_ranges=[(NOW - 9 * D, NOW - 6 * D)]) == []
    assert any("--range" in r for r in refuse(window=None)) and any("no loop" in r for r in refuse(loops=[]))


def test_held_precondition_needs_under_one_percent_of_the_grid():
    f, t = NOW - 3 * D, NOW           # 3 days at 5 s = 51840 grid steps
    assert dm.held_problems({"A": 0, "B": 400}, f, t) == []
    bad = dm.held_problems({"A": 0, "B": 600}, f, t)
    assert len(bad) == 1 and bad[0].startswith("B: 600 points")


# ---- the history plan and the stop rules ------------------------------------------------------------------------------
def test_history_batches_are_per_loop_and_utc_day_and_cover_the_range_exactly():
    f, t = D * 100 + 6 * H, D * 103 + 2 * H           # 3 days minus 4 h across 4 UTC days
    b = dm.history_batches(["A", "B"], f, t)
    assert len(b) == 8 and b[0] == ("A", f, D * 101) and b[3] == ("A", D * 103, t)
    assert sum(y - x for lp, x, y in b if lp == "B") == t - f and all(x < y for _, x, y in b)
    assert dm.expected_points(160, f, t) == int(160 * (t - f) / H * 2400)


def test_old_gen_stop_rules_pause_at_2_gb_stop_at_2_5_gb_and_disk():
    assert [dm.oldgen_state(x) for x in (None, 0.3, 2.0, 2.01, 2.5, 2.51)] == ["unknown", "ok", "ok", "pause", "pause", "stop"]
    assert dm.disk_stop({"C:": 50.0, "D:": 9.9}, 10) == "free disk below 10 GB: {'D:': 9.9}"
    assert dm.disk_stop({"C:": 10.0}, 10) is None


def test_prometheus_old_gen_and_docker_memory_parse():
    page = ('# HELP x\njvm_memory_used_bytes{area="heap",id="G1 Eden Space"} 9.0E8\n'
            'jvm_memory_used_bytes{area="heap",id="G1 Old Gen"} 1.293E9\njvm_memory_max_bytes{id="G1 Old Gen"} 3.0E9\n')
    assert dm.parse_old_gen(page) == pytest.approx(1.293)
    assert dm.parse_old_gen("nothing here\n") is None
    assert dm.parse_mem("1.5GiB / 7.7GiB") == pytest.approx(1.5 * 1024 ** 3 / 1e9) and dm.parse_mem("n/a") is None


def test_ot_hour_positive_control_is_90_percent_of_2400():
    assert dm.ot_hour_problems({0: 2381, H: 2300}, [0, H]) == []
    assert len(dm.ot_hour_problems({0: 2381, H: 2159}, [0, H])) == 1 and dm.ot_hour_problems({}, [0])


# ---- parts, slope, projection ---------------------------------------------------------------------------------------
def part(seg, chunk, loops, minutes, marks=192, error="", first=0, plan_loops=None, plan_marks=None, targets="every mark"):
    """A part with the REAL manifest keys (CplmRecomputeService.BackfillManifest): backfill_loop_ids and first/last_mark_ms are the
    whole plan's; loop_ids and segment_first/last_mark_ms are the part's own."""
    man = {"segment": seg, "chunk": chunk, "loop_ids": [f"L{i}" for i in range(loops)],
           "segment_first_mark_ms": first, "segment_last_mark_ms": first + (marks - 1) * dm.MARK_MS,
           "backfill_loop_ids": [f"L{i}" for i in range(plan_loops or loops)], "first_mark_ms": 0,
           "last_mark_ms": ((plan_marks or marks) - 1) * dm.MARK_MS, "targets": targets}
    fin = None if minutes is None else int(minutes * M)
    return dm.part_from_row((f"r{seg}{chunk}", "FINISHED" if fin else "RUNNING", man, 0, fin, f"job{seg}{chunk}", error))


def test_part_table_marks_expected_rows_and_minutes():
    p = part(0, 1, 160, 95.5, marks=192)
    assert (p["loops"], p["marks"], p["expected_rows"], p["minutes"]) == (160, 192, 160 * 192 * 2, 95.5)
    assert part(0, 0, 3, None)["minutes"] is None
    assert dm.total_expected_rows([part(0, 0, 10, 1, 4), part(0, 1, 10, 1, 6)]) == 10 * 10 * 2


def test_slope_least_squares_over_two_loop_counts_and_mean_for_one():
    s = dm.slope([part(0, 0, 1, 3.7), part(0, 1, 3, 2.0), part(1, 0, 6, 10.0)])
    assert s["method"] == "least squares" and s["per_loop"] > 0 and s["at_161"] == pytest.approx(s["intercept"] + s["per_loop"] * 161, abs=0.2)
    one = dm.slope([part(0, 0, 160, 80.0), part(0, 1, 160, 100.0)])
    assert one["per_loop"] == pytest.approx(0.5625, abs=1e-3) and one["at_161"] == pytest.approx(90.6, abs=0.1)
    assert "160 loops" in one["method"] and dm.slope([part(0, 0, 160, None)])["at_161"] is None


def test_timeout_cancel_is_found_by_the_error_text():
    ok, bad = part(0, 0, 160, 60), part(0, 1, 160, 180.2, error="cancelled: " + dm.TIMEOUT_MARK)
    assert not dm.cancelled_by_timeout(ok) and dm.cancelled_by_timeout(bad)
    assert "CANCELLED by the job timeout" in dm.parts_text([ok, bad])


def test_projection_from_sink_progress_and_the_timeout_warning():
    p = dm.projection(sink_records=15_360, source_records=2e6, expected=61_440, elapsed_min=30, timeout_min=180)
    assert p["fraction"] == 0.25 and p["projected_min"] == 120.0 and not p["warn"]
    late = dm.projection(10_000, None, 61_440, 40, 180)                 # 16.3 % after 40 min -> 245.8 min
    assert late["warn"] and late["projected_min"] == pytest.approx(245.8, abs=0.1)
    line = dm.projection_line(part(0, 0, 160, None), late, 180)
    assert "WARNING" in line and "245.8" in line and "cancels nothing" in line
    early = dm.projection(100, 5, 61_440, 2, 180)                       # under 2 %: no number yet
    assert early["projected_min"] is None and "not enough progress" in dm.projection_line(part(0, 0, 160, None), early, 180)
    assert dm.projection(None, None, 61_440, 5, 180)["fraction"] is None
    assert dm.projection(70_000, None, 61_440, 50, 180)["fraction"] == 1.0   # capped


def test_live_job_restart_watch():
    base = {"j1": ("Short", 100), "j2": ("Response", 200)}
    same = [{"jid": "j1", "name": "Short", "state": "RUNNING", "start-time": 100},
            {"jid": "j2", "name": "Response", "state": "RUNNING", "start-time": 200},
            {"jid": "j9", "name": "recalc", "state": "RUNNING", "start-time": 5}]
    assert dm.restart_events(base, same) == []
    ev = dm.restart_events(base, [dict(same[0], **{"start-time": 150}), dict(same[1], state="RESTARTING")])
    assert len(ev) == 3 and any("start time changed" in e for e in ev) and any("RESTARTING" in e for e in ev)
    assert any("SUSPENDED" in e for e in dm.restart_events({}, [{"jid": "x", "name": "n", "state": "SUSPENDED"}]))
    assert any("not in the job list" in e for e in dm.restart_events(base, same[:1]))


def test_gate_rows_stamped_equal_loops_marks_kinds_and_insufficient_only_at_the_start():
    f = 100 * D + 10 * H
    t = f + 3 * D
    parts = [part(0, 0, 2, 5, marks=4)]
    marks = [f + (i + 1) * dm.MARK_MS for i in range(4)]
    full = {}
    for lp in ("L0", "L1"):
        for kind in ck.FUSED_KINDS:
            for m in marks:
                full[(lp, kind, m)] = "OK"
    for k in list(full)[:3]:
        full[k] = ck.INCOMPLETE                       # the first marks: coverage under 95 %
    chk = dm.stamped_summary(full, parts, f, t)
    assert chk.ok and "16 rows stamped, want 16" in chk.evidence
    assert not dm.stamped_summary({k: v for k, v in list(full.items())[:-1]}, parts, f, t).ok     # one row missing
    mid = dict(full)
    mid[("L0", "12h", f + 20 * H)] = ck.INCOMPLETE
    mid.pop(("L0", "12h", marks[0]))                  # keep the count at 16: replace a start row by a mid-range one
    bad = dm.stamped_summary(mid, parts, f, t)
    assert not bad.ok and "INSUFFICIENT_DATA at" in bad.detail
    assert not dm.stamped_summary({k: ck.INCOMPLETE for k in full}, parts, f, t).ok               # nothing holds a result


# ---- drills against a fake lab ------------------------------------------------------------------------------------------
def test_d10_refuses_on_the_fast_profile_and_writes_nothing(tmp_path):
    csv = tmp_path / "scale.csv"
    csv.write_text("loop_id\nA1\nB2\n")
    lab = FakeLab()
    ctx = ctx_for(lab, scale_loops_csv=str(csv), d10_range=(NOW - 4 * D, NOW - D), profile="fast", timing={}, downtime=None)
    res = DrillResult("D10", 0)
    drills_d10.d10(ctx, res)
    assert res.checks[0].skipped and "plant timings only" in res.checks[0].detail and ck.verdict(res.checks)[0] == "INCOMPLETE"
    assert not [c for c in lab.twin_calls if c[0] == "history"]


def test_d10_held_historian_is_incomplete_before_any_write(tmp_path):
    csv = tmp_path / "scale.csv"
    csv.write_text("A1\nB2\n")
    lab = FakeLab()
    lab.now_ms()
    lab.iotdb = lambda sql: {"values": [[5000]]}                    # 5000 points of 51840 grid steps: 9.6 %
    ctx = ctx_for(lab, scale_loops_csv=str(csv), d10_range=(lab.t - 4 * D, lab.t - D), timing={}, downtime=None)
    res = DrillResult("D10", 0)
    drills_d10.d10(ctx, res)
    assert res.checks[-1].skipped and "under 1 % of the grid" in res.checks[-1].name
    assert not [c for c in lab.twin_calls if c[0] == "history"]


def test_d10_and_d11_dry_run_through_run_drill(tmp_path, capsys):
    for name in ("D10", "D11"):
        assert run_drill.main(["--drill", name, "--dry-run", "--results", str(tmp_path / "r.md"), "--env-file", "",
                               "--twin-state", str(tmp_path / "twin")]) == 0
    out = capsys.readouterr().out
    assert "D10 plan: 160 loops" in out and "DRY RUN (nothing checked)" in out and "D11" in out
    assert "history batches" in out and "gate rows" in out and "more history call" in out
    assert out.count("ot_twin.py history") == 3 and "POST" in out and "backfills/preview" in out    # the plan, nothing sent
    with pytest.raises(ValueError):
        run_drill.chosen("D10", "fast")
    assert run_drill.chosen("D11", "fast") == ["D11"] and "D10" not in run_drill.chosen("all", "full")


# ---- D11 ---------------------------------------------------------------------------------------------------------------------
def test_marks_inside_a_20_minute_cut_hold_at_least_one():
    for start in (0, 7 * M, 14 * M, 15 * M):
        assert marks_ok(start)


def marks_ok(t0):
    return len(drills_d11.marks_inside(t0, t0 + 20 * M)) >= 1


def test_extras_per_minute_totals_with_edge_slack_and_a_positive_control():
    f, t = 60 * M * 10, 60 * M * 10 + 4 * M
    ot = [f + i * 1500 for i in range(0, 4 * 40)]                      # PV every 1.5 s
    want = drills_d11.cf.per_minute(drills_d11.cf.grid_join(ot, f, t, 5000))
    ours = {"E1": dict(want), "E2": dict(want)}
    ours["E2"][f] -= 1                                                  # one short on an edge minute: tolerated
    probs, got, exp = drills_d11.extras_minute_problems(ours, {"E1": ot, "E2": ot}, f, t, {f, t - M}, {})
    assert probs == [] and exp == 2 * sum(want.values()) and got == exp - 1
    ours["E2"][f + M] -= 1                                              # one short on a middle minute: fails
    probs, *_ = drills_d11.extras_minute_problems(ours, {"E1": ot, "E2": ot}, f, t, {f, t - M}, {})
    assert len(probs) == 1 and probs[0].startswith("E2 ")
    assert drills_d11.extras_minute_problems({}, {"E3": []}, f, t, set(), {})[0]            # OT holds nothing
    assert drills_d11.extras_minute_problems({}, {}, f, t, set(), {})[0]                    # no extras at all


# ---- the live-population precondition and the twin's extras ----------------------------------------------------------------
def test_cut_share_and_the_precondition_both_ways():
    assert pre.cut_share(["a", "b", "c", "d"], ["a", "b"]) == (0.5, 2, 4)
    assert pre.cut_share([], ["a"])[0] == 0.0

    def ctx_with(sending, planned_extras=()):
        lab = FakeLab()
        lab.sql = lambda db, q: [[x] for x in sending] if "last_emitted_ts_ms" in q else [["D1", "cfg1"]] if "config_id" in q else []
        c = ctx_for(lab)
        c.loops, c.extras = ["D1", "D2"], list(planned_extras)
        return c
    c = ctx_with(["D%d" % i for i in range(1, 11)] + ["other"])
    c.loops = ["D%d" % i for i in range(1, 11)]
    blocked = pre.population_check(c, "D2+")
    assert blocked.skipped and "10 of the 11" in blocked.detail and "--extra-live-loops" in blocked.detail
    c = ctx_with(["D1", "D2"] + [f"E{i}" for i in range(40)] + ["other"], [f"E{i}" for i in range(40)])
    assert pre.population_check(c, "D5") is None                          # 2 of 43 is a per-loop cut
    d11 = pre.population_check(c, "D11")
    assert d11 is None                                                    # 42 of 43 = 98 % is source-wide
    c = ctx_with(["D1", "D2"] + [f"E{i}" for i in range(40)] + [f"X{i}" for i in range(30)], [f"E{i}" for i in range(40)])
    assert pre.population_check(c, "D11").skipped                         # 42 of 72 = 58 %: no source-wide gap would open
    empty = ctx_with([])
    assert pre.population_check(empty, "D3").skipped and "no loop of the live source" in pre.population_check(empty, "D3").detail


def specs_of(n):
    rows = [(f"FIC{i:03d}", "U1", "flow", "", "") for i in range(n)] + [("DEMO-1", "U1", "flow", "", ""), ("2BAD", "U1", "flow", "", "")]
    return pl.build_specs(rows, 42)


def test_extra_live_loops_are_deterministic_alnum_never_drill_and_status_keeps_the_drill_set():
    specs = specs_of(60)
    drill = ot_twin.choose_drill_set(specs, 10, 42)
    a = ot_twin.choose_extra_loops(specs, [s.loop_id for s in drill], 40, 42)
    b = ot_twin.choose_extra_loops(list(reversed(specs)), [s.loop_id for s in drill], 40, 42)
    assert [s.loop_id for s in a] == [s.loop_id for s in b] and len(a) == 40
    ids = {s.loop_id for s in a}
    assert not ids & {s.loop_id for s in drill} and "DEMO-1" not in ids and "2BAD" not in ids and all(i.isalnum() for i in ids)
    assert ot_twin.choose_extra_loops(specs, [], 500, 42) and len(ot_twin.choose_extra_loops(specs, [], 500, 42)) == 60
    assert [s.loop_id for s in ot_twin.choose_extra_loops(specs, [], 3, 7)] != [s.loop_id for s in ot_twin.choose_extra_loops(specs, [], 3, 42)]


def test_twin_status_lists_extras_apart_and_publishes_them_live(tmp_path):
    twin, pub, ot, w = make_twin(tmp_path)
    assert twin.status(1, "running")["extra_loops"] == [] and twin.status(1, "running")["loops"] == ["FIC1", "LIC2"] \
        or twin.status(1, "running")["loops"]
    tw = tr.Twin(list(twin.specs), twin.cache, pub, ot, str(tmp_path), twin.start_ms, log=lambda *_: None,
                 extra_loops=[twin.specs[-1].loop_id])
    st = tw.status(twin.start_ms + 1000, "running")
    assert st["extra_loops"] == [twin.specs[-1].loop_id] and twin.specs[-1].loop_id not in st["loops"]
    assert len(st["loops"]) == len(twin.specs) - 1 and {"state", "pid", "applied_seq", "ot_hole"} <= set(st)   # formats unchanged


def test_ctx_cut_all_keeps_extras_flowing_unless_everything():
    lab = FakeLab()
    c = ctx_for(lab)
    c.loops, c.extras = ["D1", "D2"], ["E1"]
    c.applied_at = lambda event, cmd_ms, wait_s=10.0: cmd_ms
    c.cut("all")
    c.cut("all", everything=True)
    cuts = [a for a in lab.twin_calls if a[0] == "cut"]
    assert cuts[0][2] == "D1,D2" and cuts[1][2] == "all"
    c.extras = []
    c.cut("all")
    assert [a for a in lab.twin_calls if a[0] == "cut"][2][2] == "all"        # no extras: the old behaviour


def test_plant_default_is_auto_on_and_fast_is_detected_on_the_other_values():
    plant = dp.active(lambda c, e: "")
    assert plant["Gaps:AutoEnabled"] == "true" and dp.detect(plant) == "full"
    fast = dp.active(lambda c, e: next(f for k, _c, _d, f, _w in dp.TIMING if dp.env_name(k) == e))
    assert dp.detect(fast) == "fast"
    assert dp.detect(dict(fast, **{"Gaps:AutoEnabled": "false"})) == "fast"        # auto does not tell the profiles apart
    assert dp.detect(dict(plant, **{"Gaps:AutoEnabled": "false"})) == "full"
    assert dp.detect(dict(fast, **{"Backfill:MaxSamplesPerSecond": "5000"})) == "mixed"
