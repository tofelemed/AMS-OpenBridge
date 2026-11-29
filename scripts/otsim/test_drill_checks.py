"""CHG-237 (task 6.1c) - the drill check functions on canned data. Every false-PASS path the 6.1c review found has a
test that shows the check now FAILS on that input (fix round 1). Nothing touches the lab."""
import json
import os
import sys

import pytest

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402

H = ck.HOUR_MS
HOURS = [0, H, 2 * H]


def probe(values, covered=True, error=None):
    return {"records": [(i, v) for i, v in enumerate(values)], "covered": covered, "error": error, "detail": "cap"}


def test_hour_counts_needs_ot_data_c2():
    ot = {0: 2400, H: 2390, 2 * H: 1200}                        # the last hour: the OT side has half
    assert ck.hour_counts({0: 720, H: 719, 2 * H: 360}, ot, HOURS).ok
    assert not ck.hour_counts({0: 720, H: 500, 2 * H: 360}, ot, HOURS).ok             # short hour
    assert not ck.hour_counts({0: 721, H: 720, 2 * H: 360}, ot, HOURS).ok             # more than the grid
    assert not ck.hour_counts({}, {}, HOURS).ok                                        # OT empty: no positive control
    assert not ck.hour_counts({}, {}, []).ok                                           # nothing checked
    assert not ck.hour_counts({0: 720, H: 0, 2 * H: 720}, {0: 2400, 2 * H: 2400}, HOURS).ok   # OT empty inside the cut
    hole = ck.hour_counts({0: 720, H: 0, 2 * H: 720}, {0: 2400, 2 * H: 2400}, HOURS, expect_ot_empty={H})
    assert hole.ok                                                                     # an intended OT hole
    assert not ck.hour_counts({0: 720, H: 5, 2 * H: 720}, {0: 2400, 2 * H: 2400}, HOURS, expect_ot_empty={H}).ok


def test_live_probe_fails_unless_it_read_something_c1():
    live = [json.dumps({"loop_id": "A", "pv": 1})]
    assert ck.no_historical(probe(live)).ok
    assert not ck.no_historical(probe(live + [json.dumps({"loop_id": "A", "historical": True})])).ok
    assert not ck.no_historical(probe([])).ok                                          # zero records
    assert not ck.no_historical(probe(live, error="exit 1: Options group and partition cannot be specified")).ok
    assert not ck.no_historical(probe(live, covered=False)).ok                         # did not reach the drill end


def test_no_flushed_live_i1():
    def tup(t, loop="A"):
        return json.dumps({"loop_id": loop, "event_ts_ms": t})
    t0, t1, skew = 0, 3_600_000, 300_000
    ok, observed = ck.no_flushed_live(probe([tup(t1 + 5000), tup(t1 - 100_000)]), {"A"}, t0, t1, skew)
    assert ok.ok and observed.startswith("1 tuples inside")                            # inside the skew: observed only
    assert not ck.no_flushed_live(probe([tup(t1 + 5000), tup(600_000)]), {"A"}, t0, t1, skew)[0].ok   # leaked
    assert not ck.no_flushed_live(probe([tup(600_000, "B")]), {"A"}, t0, t1, skew)[0].ok      # no fresh tuple
    assert not ck.no_flushed_live(probe([tup(t1 + 1)], error="boom"), {"A"}, t0, t1, skew)[0].ok


def test_flink_restarts_are_seen_i3():
    since = 1000
    base = {n: {"jid": "j" + n[-3:], "state": "RUNNING", "numRestarts": 2, "restarting_ts": 0, "exceptions": [500]}
            for n in ck.WATCHED_JOBS}
    assert ck.flink_unaffected(base, base, since).ok
    for change in ({"numRestarts": 3}, {"restarting_ts": 1500}, {"exceptions": [500, 1200]}, {"jid": "other"},
                   {"numRestarts": None}, {"state": "RESTARTING"}):
        after = {n: dict(v, **change) for n, v in base.items()}
        assert not ck.flink_unaffected(base, after, since).ok, change
    after = {n: dict(v, numRestarts=3) for n, v in base.items()}
    assert ck.flink_unaffected(base, after, since, allow_restart=True).ok


def test_health_counters_i10():
    def cplm(status="Healthy", drops=0, failed=0, hist=0):
        return {"status": status, "consumers": {"results": {"backfill": {"failed": failed, "droppedNoRun": 0,
                                                                         "historyFailed": hist}}},
                "backfill": {"counters": {"topicGuardDrops": drops}}}

    def ing(status="Healthy", too_old=0, full=0, exhausted=0, err=None):
        d = {"status": status, "lateRouting": {"outcomes": {"routed": 5.0, "too_old": too_old, "buffer_full": full}},
             "backfill": {"otReaderRetries": {"retries": 1, "exhausted": exhausted}}, "gaps": {}}
        if err:
            d["gaps"]["error"] = err
        return d
    assert ck.health_counters(cplm(), cplm(), ing(), ing()).ok
    for bad in ((cplm(), cplm(drops=1), ing(), ing()), (cplm(), cplm(status="Degraded"), ing(), ing()),
                (cplm(), cplm(failed=1), ing(), ing()), (cplm(), cplm(hist=2), ing(), ing()),
                (cplm(), cplm(), ing(), ing(too_old=3.0)), (cplm(), cplm(), ing(), ing(full=1.0)),
                (cplm(), cplm(), ing(), ing(exhausted=1)), (cplm(), cplm(), ing(), ing(err="database read failed")),
                (cplm(), {"status": "Healthy"}, ing(), ing()), (cplm(), cplm(), ing(), {"status": "Healthy"})):
        assert not ck.health_counters(*bad).ok
    # R2: an ingestion restart resets the counters - not a negative delta, and a new failure after it still counts
    assert ck.health_counters(cplm(), cplm(), ing(too_old=4.0, exhausted=2), ing()).ok
    assert not ck.health_counters(cplm(), cplm(), ing(too_old=4.0), ing(too_old=1.0)).ok
    assert ck.grown(5, 2) == 3 and ck.grown(1, 4) == 1 and ck.grown(0, 4) == 0


def test_recalculated_and_only_loop_i5():
    fin = [("r1", "FINISHED", {"backfill_loop_ids": ["A"], "loop_ids": ["A"]})]
    assert ck.recalculated(fin, 3, 1).ok
    assert not ck.recalculated([], 3, 1).ok                                            # no submission
    assert not ck.recalculated(fin, 0, 0).ok                                           # nothing written
    assert not ck.recalculated(fin + [("r2", "FAILED", {})], 3, 0).ok
    assert ck.only_loop(fin, {"A"}, {"A"}, "A", ["A", "B"]).ok
    assert not ck.only_loop([], {"A"}, set(), "A", ["A", "B"]).ok                      # no finished submission
    assert not ck.only_loop(fin, set(), set(), "A", ["A", "B"]).ok                     # the cut loop untouched
    assert not ck.only_loop(fin, {"A", "B"}, set(), "A", ["A", "B"]).ok                # another loop recalculated
    assert ck.no_live_marks([("A", "12h", 1, ck.INCOMPLETE)], 4).ok
    assert not ck.no_live_marks([], 0).ok                                              # nothing recalculated
    assert not ck.no_live_marks([("A", "12h", 1, "HEALTHY")], 4).ok


def test_d4_windows_must_be_tested_ruling_7():
    hole = [(10 * H, 11 * H + H // 2)]                         # 90 min the OT side never had
    end = 12 * H                                               # covers the whole hole
    rows = [("A", "12h", end, ck.INCOMPLETE), ("A", "24h", end, ck.INCOMPLETE), ("A", "12h", 10 * H + 600_000, "HEALTHY")]
    assert ck.coverage(end, "12h", hole) == pytest.approx(0.875) and ck.coverage(end, "24h", hole) == pytest.approx(0.9375)
    assert ck.stays_incomplete(rows, hole, ["A"]).ok
    assert not ck.stays_incomplete([("A", "12h", end, "HEALTHY")] + rows[1:], hole, ["A"]).ok    # value invented
    short = [(10 * H, 10 * H + H // 2)]                        # a 30-min hole: no window below 95 %
    assert not ck.stays_incomplete([("A", "12h", end, "HEALTHY"), ("A", "24h", end, "HEALTHY")], short, ["A"]).ok


def test_every_window_over_the_gap_ruling_8():
    gap = [(10 * H, 11 * H + H // 2)]
    rows = [("A", "12h", 12 * H, "HEALTHY", "r1"), ("A", "24h", 12 * H, "HEALTHY", "r1"),
            ("A", "12h", 10 * H + 600_000, "HEALTHY", None)]   # 98.6 %: complete live, no stamp needed
    assert ck.all_recalculated(rows, ["r1"], ["A"], gap, "x").ok
    assert not ck.all_recalculated(rows + [("A", "12h", 13 * H, "HEALTHY", None)], ["r1"], ["A"], gap, "x").ok
    assert not ck.all_recalculated(rows + [("A", "24h", 13 * H, ck.INCOMPLETE, "r1")], ["r1"], ["A"], gap, "x").ok
    assert not ck.all_recalculated(rows[:1], ["r1"], ["A"], gap, "x").ok                 # no 24 h window
    assert not ck.all_recalculated(rows, [], ["A"], gap, "x").ok


def test_kpi_tied_to_the_run_i8():
    start = 5000
    before = {"2026-11-26": 100, "2026-11-27": 200}
    assert ck.kpi_restored(before, {"2026-11-26": 6000, "2026-11-27": 7000}, start, 2, set()).ok
    first_time = {"2026-11-26": 6000, "2026-11-27": 200, "2026-11-28": 7000}           # 28th stored for the first time
    assert not ck.kpi_restored(before, first_time, start, 2, set()).ok
    assert not ck.kpi_restored(before, {"2026-11-26": 6000, "2026-11-27": 7000}, start, 1, set()).ok
    assert not ck.kpi_restored(before, {"2026-11-26": 6000, "2026-11-27": 7000}, start, 2, {"2026-11-27"}).ok


def test_gate_equality_needs_every_expected_window_minor_7():
    live = {("A", "12h", 100): ("HEALTHY", {"G0": "PASS"}), ("A", "24h", 100): ("OSCILLATING", '{"G0": "FAIL"}')}
    recs = [{"loop_id": "A", "window_kind": "12h", "windowEndMs": 100, "diagnosis": "HEALTHY", "gates": {"G0": "PASS"}},
            {"loop_id": "A", "window_kind": "24h", "windowEndMs": 100, "diagnosis": "OSCILLATING", "gates": {"G0": "FAIL"}}]
    assert ck.gate_equality(recs, live, {}, set(live)).ok
    assert not ck.gate_equality(recs[:1], live, {}, set(live)).ok                      # one window not read
    assert not ck.gate_equality([], {}, {}, set()).ok                                  # nothing to compare
    bad = [dict(recs[0], diagnosis="SLUGGISH"), recs[1]]
    assert not ck.gate_equality(bad, live, {}, set(live)).ok
    assert ck.gate_equality(bad, live, {("A", "12h", 100): ("SLUGGISH", {"G0": "PASS"})}, set(live)).ok
    assert ck.canonical_gates({"G2": "FAIL", "G10": "PASS", "G1": {"s": "P"}}) == 'G1={"s":"P"};G10=PASS;G2=FAIL'


def test_verdicts_skip_info_and_empty():
    assert ck.verdict([ck.Check("a", True)]) == ("PASS", "")
    assert ck.verdict([ck.Check("a", True), ck.skipped("ns", "no source")])[0] == "INCOMPLETE"     # ruling 11
    assert ck.verdict([ck.Check("a", False, "", "why"), ck.skipped("ns", "x")])[0] == "FAIL"
    assert ck.verdict([ck.Check("a", True)], info=True) == ("INFO", "")                            # D3b
    assert ck.verdict([], "boom", info=True)[0] == "INCOMPLETE"
    assert ck.verdict([])[0] == "FAIL" and "boom" in ck.verdict([ck.Check("a", True)], "boom")[1]


def test_small_checks_need_input():
    assert ck.no_second_live_row([]).ok and not ck.no_second_live_row([("A", "12h", "t", "2")]).ok
    assert ck.disk_free({"C:": 25.0}).ok and not ck.disk_free({"C:": 25.0, "D:": 4.0}).ok and not ck.disk_free({}).ok
    assert ck.at_most_one_revision([("A", "12h", "t", 1)]).ok
    assert not ck.at_most_one_revision([("A", "12h", "t", 2)]).ok
    assert ck.at_most_one_revision([]).skipped                                         # task 6.3 fix 4: INCOMPLETE, never PASS
    run = {"backfillId": "b", "state": "DONE", "error": "results too old to recalculate", "publishedCount": 0}
    assert ck.run_state(run).ok and not ck.run_state(run, min_published=1).ok           # nothing loaded
    assert not ck.run_state(dict(run, error=None), note="results too old to recalculate").ok
    assert ck.window_ms("12h") == 12 * H and ck.window_ms("5m") == 300_000
