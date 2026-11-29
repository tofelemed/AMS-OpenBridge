"""CHG-237 task 6.1l: D11/D10 follow-up for the announced-loops rule (87bc0b96) and the loop batches (6.2d)."""
import os
import sys

import pytest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "drill"))
import d10_math as dm  # noqa: E402
import d11_announced as da  # noqa: E402
import d10_monitor  # noqa: E402,F401

ALL = [f"L{i}" for i in range(50)]


def man(loops, announced=None, limit=20):
    m = {"loop_ids": loops, "backfill_loop_ids": announced if announced is not None else ALL}
    if limit is not None:
        m["max_loops_per_job"] = limit
    return m


def three():
    return [man(ALL[:17]), man(ALL[17:34]), man(ALL[34:])]


def test_batches_ok_union_equals_announced_and_none_over_limit():
    ms = [man(ALL[:25]), man(ALL[25:])]
    assert not da.batches_check(three(), set(ALL), 20, []).detail.startswith("x")
    assert da.batches_check(three(), set(ALL), 20, []).ok
    c = da.batches_check(ms, set(ALL), 20, [])
    assert not c.ok and "over max_loops_per_job 20" in c.detail


def test_batches_union_missing_and_not_announced_fail():
    c = da.batches_check(three()[:2], set(ALL), 20, [])
    assert not c.ok and "union holds 34 loops" in c.detail
    c = da.batches_check([man(ALL + ["X"], announced=ALL)], set(ALL), 0, [])
    assert not c.ok and "not announced" in c.detail and "no max_loops_per_job recorded" in c.evidence


def test_announced_of_reads_backfill_loop_ids_and_flags_empty_or_differing():
    assert da.announced_of(three()) == (set(ALL), [])
    assert da.announced_of([])[1] and da.announced_of([{"loop_ids": ["A"]}])[1]
    assert da.announced_of([man(ALL[:1], ["A"]), man(ALL[1:2], ["B"])])[1]
    assert da.part_limit(three()) == 20 and da.part_limit([man(ALL, limit=None)]) == 0


def pts(loaded, empty=()):
    return {**{lp: 5 for lp in loaded}, **{lp: 0 for lp in empty}}


def test_equality_passes_and_proves_narrowing_with_empty_loops():
    out = da.announcement_checks(set(ALL), ALL + ["E1", "E2"], pts(ALL, ["E1", "E2"]), ALL[:10])
    assert all(c.ok for c in out) and not any(c.info or c.skipped for c in out)


def test_over_announcement_fails_and_lists_ids():
    out = da.announcement_checks(set(ALL) | {"E1"}, ALL + ["E1"], pts(ALL, ["E1"]), ALL[:10])
    assert not out[0].ok and "over-announced" in out[0].detail and "E1" in out[0].detail
    assert not out[-1].ok and "E1" in out[-1].detail


def test_under_announcement_fails_for_loops_outside_the_twin_too():
    out = da.announcement_checks(set(ALL[:-1]), ALL + ["X9"], pts(ALL + ["X9"]), ALL[:10])
    assert not out[0].ok and "under-announced" in out[0].detail and "L49" in out[0].detail and "X9" in out[0].detail


def test_member_not_announced_fails_and_no_empty_loop_is_info():
    out = da.announcement_checks(set(ALL[1:]), ALL, pts(ALL), ALL[:10])
    assert not out[1].ok and "L0" in out[1].detail
    ok = da.announcement_checks(set(ALL), ALL, pts(ALL), ALL[:10])
    assert ok[-1].info and ok[-1].ok


def test_unreadable_count_is_incomplete_never_zero():
    p = pts(ALL)
    p["L3"] = None
    out = da.announcement_checks(set(ALL), ALL, p, ALL[:10])
    assert len(out) == 1 and out[0].skipped and "L3" in out[0].detail


def test_registry_left_out_loops_are_info_not_a_failure_but_other_gaps_fail():
    ann = set(ALL) | {"U1"}
    ms = [man(ALL[:17], sorted(ann)), man(ALL[17:34], sorted(ann)), man(ALL[34:], sorted(ann))]
    out = da.announced_checks(ms, ALL + ["U1"], pts(ALL + ["U1"]), ALL[:10], set(ALL))
    assert out[0].ok and out[1].info and "U1" in out[1].evidence and all(c.ok for c in out)
    bad = da.announced_checks([man(ALL[:17], sorted(ann))], ALL + ["U1"], pts(ALL + ["U1"]), ALL[:10], set(ALL))
    assert not bad[0].ok and "union" in bad[0].detail


def part_row(loops, mx, minutes):
    m = {"segment": 0, "chunk": 0, "loop_ids": [f"L{i}" for i in range(loops)], "max_loops_per_job": mx,
         "segment_first_mark_ms": 0, "segment_last_mark_ms": 3 * dm.MARK_MS}
    return dm.part_from_row(("r", "FINISHED", m, 0, int(minutes * dm.MIN), "j", ""))


def test_parts_carry_max_loops_and_batch_sizes_and_slope_uses_each_parts_loops():
    parts = [part_row(18, 20, 9.0) for _ in range(8)] + [part_row(17, 20, 8.5)]
    assert parts[0]["max_loops_per_job"] == 20
    assert dm.batch_sizes(parts) == "8 x 18, 17" and dm.limit_text(parts) == "20"
    s = dm.slope(parts)
    assert s["method"] == "least squares" and s["per_loop"] == pytest.approx(0.5, abs=0.01)
    assert dm.limit_text([part_row(5, 0, 1)]) == "none recorded"


def test_part_number_prefers_part_over_chunk():
    assert dm.part_number({"part": 3, "ofParts": 8, "chunk": 3, "ofChunks": 8}) == (3, 8)
    assert dm.part_number({"chunk": 2, "ofChunks": 4}) == (2, 4) and dm.part_number(None) == (None, None)


HEALTH = {"backfill": {"recalculation": {"active": {"backfillId": "B1", "part": 3, "ofParts": 8, "chunk": 3, "ofChunks": 8}}}}


def test_part_of_comes_from_cplm_health_backfill_recalculation():
    assert dm.part_number(dm.recalc_active(HEALTH, "B1")) == (3, 8)
    assert dm.recalc_active(HEALTH, "OTHER") is None and dm.recalc_active({"backfill": {}}) is None
    assert dm.recalc_active(None) is None and dm.part_number(dm.recalc_active(None)) == (None, None)
    old = {"backfill": {"recalculation": {"active": {"chunk": 2, "ofChunks": 4}}}}
    assert dm.part_number(dm.recalc_active(old)) == (2, 4)


def test_monitor_part_of_column_reads_the_cplm_health(tmp_path, monkeypatch):
    import d10_lab as dl
    from test_drill_flows import FakeLab, ctx_for
    lab = FakeLab()
    lab.dry = True
    lab.flink_jobs = lambda: []
    lab.disk_free_gb = lambda: {}
    lab.health = lambda cluster: HEALTH if cluster == "cplm-api" else None
    monkeypatch.setattr(dl, "taskmanager", lambda l: {})
    monkeypatch.setattr(dl, "docker_stats", lambda l: {})
    monkeypatch.setattr(dl, "old_gen_gb", lambda l, u: None)
    mon = d10_monitor.Monitor(ctx_for(lab), "B1", str(tmp_path / "m.csv"), "", 180)
    row = mon.sample({"state": "RECALCULATING"}, [])
    assert row["part_of"] == "3/8"


def test_gained_is_after_minus_before_and_none_when_unreadable():
    g = da.gained({"A": 100, "B": 0, "C": None}, {"A": 100, "B": 50, "C": 5, "D": 1}, ["A", "B", "C", "D"])
    assert g == {"A": 0, "B": 50, "C": None, "D": None}


def test_live_flowing_loop_held_before_the_run_is_not_expected_and_cut_loop_filled_by_run_is():
    loadable = ["LIVE", "CUT", "EMPTY"]
    g = da.gained({"LIVE": 240, "CUT": 0, "EMPTY": 0}, {"LIVE": 240, "CUT": 240, "EMPTY": 0}, loadable)
    out = da.announcement_checks({"CUT"}, loadable, g, ["CUT"])
    assert all(c.ok for c in out) and not any(c.skipped for c in out)
    # the same loop announced although it gained 0: over-announcement FAIL
    bad = da.announcement_checks({"CUT", "LIVE"}, loadable, g, ["CUT"])
    assert not bad[0].ok and "LIVE" in bad[0].detail


def test_snapshot_taken_after_the_run_started_is_incomplete():
    assert da.snapshot_check(1000, 2000) is None
    late = da.snapshot_check(2000, 2000)
    assert late.skipped and "not before the run started" in late.detail
    assert da.snapshot_check(None, 2000).skipped and da.snapshot_check(1000, None).skipped
