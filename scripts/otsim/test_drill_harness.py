"""CHG-237 (task 6.1h) - tests of the harness fixes from the first lab drills, part 1: the KPI check on the plant clock,
the twin health check, D9 (held window, too-old seeds, ns INFO) and the drill set. Each test is the lab case that went
wrong: D1 with the current plant day in range, one retried OT write failure, D9 run 3.5 min after the twin start,
too-old with no seed, DEMO-* in the loops CSV. Part 2 (gap register, recheck, applied times, SQL) is
test_drill_harness_more.py. Nothing touches the lab."""
import datetime as dt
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
import drill_profile as dp  # noqa: E402
import drills_limits  # noqa: E402
import kpi_days as kd  # noqa: E402
import ot_twin  # noqa: E402
import plant_layout as pl  # noqa: E402
import twin_health as th  # noqa: E402
from drills import DrillResult  # noqa: E402
from test_drill_flows import FakeLab, ctx_for  # noqa: E402

M, H = 60_000, 3_600_000


def utc(text: str) -> int:
    return int(dt.datetime.fromisoformat(text).replace(tzinfo=dt.timezone.utc).timestamp() * 1000)


# ---- fix 1: D1 KPI check on the plant clock -------------------------------------------------------------------------
def test_wait_is_settle_plus_interval_plus_five():
    plant = dp.active(lambda c, e: "")
    fast = dp.active(lambda c, e: next(f for k, _c, _d, f, _w in dp.TIMING if dp.env_name(k) == e))
    assert kd.wait_minutes(plant) == 125 and kd.wait_minutes(fast) == 12


def test_current_plant_day_is_info_not_fail_and_ended_days_must_be_restored():
    clock = kd.parse_clock("UTC", "06:00")                     # a day starts at 06:00; named by its start date
    done = utc("2026-11-28T21:56:00")                          # day 2026-11-28 runs until 29 Nov 06:00
    f = utc("2026-11-24T10:00:00")
    stored = {f"2026-11-{d}": done + 55 * M for d in (23, 24, 25, 26, 27)}
    c = kd.kpi_days_restored(stored, {"2026-11-28"}, clock, f, done, 5)      # day 28 still invalid: it is running
    assert c.ok and "INFO: day 2026-11-28 is still running" in c.evidence and "waits for its normal store" in c.evidence
    assert "4 ended plant day(s) 2026-11-24..2026-11-27" in c.evidence       # 23rd precedes the range
    bad = kd.kpi_days_restored(dict(stored, **{"2026-11-26": done - M}), set(), clock, f, done, 5)
    assert not bad.ok and "2026-11-26 not stored after DONE" in bad.detail
    inv = kd.kpi_days_restored(stored, {"2026-11-25"}, clock, f, done, 5)
    assert not inv.ok and "2026-11-25 still invalid" in inv.detail
    few = kd.kpi_days_restored(stored, set(), clock, f, done, 2)
    assert not few.ok and "fewer than" in few.detail                       # the run's days_updated is the positive control


def test_range_inside_the_running_day_is_incomplete_not_fail():
    clock = kd.parse_clock("UTC", "00:00")
    c = kd.kpi_days_restored({}, set(), clock, utc("2026-11-28T10:00:00"), utc("2026-11-28T12:00:00"), 1)
    assert c.skipped and ck.verdict([c])[0] == "INCOMPLETE"


def test_plant_clock_reads_zone_and_day_start_like_cplm_api():
    c = kd.parse_clock("+04:00", "06:00")
    assert c.start_ms(dt.date(2026, 11, 28)) == utc("2026-11-28T02:00:00")    # 06:00 at +04:00
    assert c.day_of(utc("2026-11-28T01:59:00")) == dt.date(2026, 11, 27)
    assert kd.parse_clock("IR", "").start_ms(dt.date(2026, 11, 28)) == utc("2026-11-27T20:30:00")
    with pytest.raises(ValueError):
        kd.parse_clock("Not/AZone", "")


class KpiLab(FakeLab):
    def __init__(self, stored, pending, tz="UTC", start="06:00"):
        super().__init__()
        self.stored, self.pending, self.env = stored, pending, {"Cpm__PlantTimeZone": tz, "Cpm__PlantDayStart": start}
        self.sql_calls = []

    def read_env(self, container, var):
        return self.env.get(var, "")

    def sql(self, db, query):
        self.sql_calls.append(query)
        if "cplm_kpi_daily_run" in query:
            return [[d, str(ms)] for d, ms in self.stored.items()]
        if "cplm_kpi_day_invalidation" in query:
            return [[d] for d in self.pending]
        return super().sql(db, query)


def test_d1_waits_for_the_next_kpi_pass_then_passes_with_the_current_day_info():
    f, done = utc("2026-11-24T10:00:00"), utc("2026-11-28T21:56:00")
    lab = KpiLab({}, {"2026-11-28"})
    lab.t = done
    first = {f"2026-11-{d}": done - M for d in (24, 25, 26, 27)}          # stored before DONE: not yet re-stored
    later = {k: done + 120 * M for k in first}
    orig = lab.sql

    def sql(db, q):
        if "cplm_kpi_daily_run" in q:
            lab.stored = first if lab.t < done + 60 * M else later
        return orig(db, q)
    lab.sql = sql
    check = kd.wait_for_kpi(ctx_for(lab, timing=dp.active(lambda c, e: "")), f, done, 5)
    assert check.ok and "INFO: day 2026-11-28 is still running" in check.evidence
    assert sum("cplm_kpi_daily_run" in q for q in lab.sql_calls) >= 2     # it looked again, later
    assert lab.t < done + (125 + 10) * M                                  # inside settle + interval + 5 min


def test_kpi_never_restored_fails_after_the_wait():
    f, done = utc("2026-11-24T10:00:00"), utc("2026-11-28T21:56:00")
    lab = KpiLab({f"2026-11-{d}": done - M for d in (24, 25, 26, 27)}, set())
    lab.t = done
    check = kd.wait_for_kpi(ctx_for(lab, timing=dp.active(lambda c, e: "")), f, done, 5)
    assert not check.ok and lab.t >= done + 125 * M


# ---- fix 2: twin health ----------------------------------------------------------------------------------------------
class OtLab(FakeLab):
    """OT PV counts per minute: 40, or 0 for the minutes in `missing`."""
    def __init__(self, missing=()):
        super().__init__()
        self.missing = set(missing)

    def iotdb(self, sql):
        if "GROUP BY" in sql and "count(PV)" in sql:
            a, b = (int(x) for x in re.search(r"\(\[(\d+), (\d+)\)", sql).groups())
            ts = list(range(a, b, M))
            return {"timestamps": ts, "values": [[0 if t in self.missing else 40 for t in ts]]}
        return super().iotdb(sql)


def twin_ctx(tmp_path, lab, history=()):
    (tmp_path / "control-history.jsonl").write_text("".join(json.dumps(h) + "\n" for h in history))
    c = ctx_for(lab, twin_state=str(tmp_path))
    c.loops = ["FIC1"]
    return c


def status(**kw):
    return dict({"running": True, "mqtt_connected": True, "ot_failures": 0, "ot_dropped": 0, "ot_backlog": 0,
                 "ot_points": 1000, "sent": 500}, **kw)


def test_one_retried_ot_failure_without_a_hole_is_info(tmp_path):
    t0 = utc("2026-11-28T20:00:30")
    c = twin_ctx(tmp_path, OtLab())
    chk = th.check(c, status(), status(ot_failures=1, ot_last_error="IoTDBError: timed out"), t0, t0 + 30 * M)
    assert chk.ok and chk.info and "OT write failures +1 retried, no OT hole" in chk.evidence
    assert ck.verdict([chk])[0] == "PASS"                                    # INFO never blocks PASS


def test_an_ot_minute_hole_fails_and_mqtt_down_fails(tmp_path):
    t0 = utc("2026-11-28T20:00:30")
    hole = utc("2026-11-28T20:10:00")
    chk = th.check(twin_ctx(tmp_path, OtLab(missing=[hole])), status(), status(ot_failures=1), t0, t0 + 30 * M)
    assert not chk.ok and "OT minute hole FIC1" in chk.detail
    chk = th.check(twin_ctx(tmp_path, OtLab()), status(), status(mqtt_connected=False), t0, t0 + 30 * M)
    assert not chk.ok and "MQTT down" in chk.detail
    chk = th.check(twin_ctx(tmp_path, OtLab()), status(), status(running=False), t0, t0 + 30 * M)
    assert not chk.ok and "not running" in chk.detail


def test_a_minute_inside_an_intended_ot_hole_is_not_a_hole(tmp_path):
    t0 = utc("2026-11-28T20:00:30")
    h0, h1 = utc("2026-11-28T20:05:01"), utc("2026-11-28T20:12:01")           # D4's hole, as the twin applied it
    hist = [{"event": "ot-hole", "at_ms": h0, "hole": ["FIC1"]}, {"event": "ot-hole", "at_ms": h1, "hole": []}]
    inside = [utc(f"2026-11-28T20:{m:02d}:00") for m in range(6, 12)]         # fully inside the hole
    ok = th.check(twin_ctx(tmp_path, OtLab(missing=inside), hist), status(), status(), t0, t0 + 30 * M)
    assert ok.ok
    edge = th.check(twin_ctx(tmp_path, OtLab(missing=inside + [utc("2026-11-28T20:13:00")]), hist), status(), status(),
                    t0, t0 + 30 * M)
    assert not edge.ok                                                       # a missing minute after the hole is real
    assert th.hole_intervals(hist[:1], "FIC1", h1) == [(h0, h1)] and th.hole_intervals(hist, "LIC2", h1) == []


# ---- fix 3-5: D9 -------------------------------------------------------------------------------------------------------
OVERLAP = "overlap with held data loads only missing points"


def test_d9_overlap_uses_a_held_window_and_is_incomplete_when_none_exists():
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(FakeLab(held=120)), res)                    # 120 tuples per 10 min = the full 5-s grid
    c = next(x for x in res.checks if x.name == OVERLAP)
    assert c.ok and "onOt" in c.evidence and "toLoad 0" in c.evidence
    res = DrillResult("D9", 0)                                               # the twin went live 3.5 min ago: nothing held
    drills_limits.limits(ctx_for(FakeLab(held=0)), res)
    c = next(x for x in res.checks if x.name == "precondition: no held window")
    assert c.skipped and "run D1 first" in c.detail
    assert not any(x.name == OVERLAP for x in res.checks)
    assert all(x.ok for x in res.checks)                                     # INCOMPLETE, never FAIL
    assert ck.verdict(res.checks)[0] == "INCOMPLETE"


def test_held_window_needs_98_percent_for_every_loop_and_picks_the_newest():
    class TwoLoops(FakeLab):
        def iotdb(self, sql):
            out = super().iotdb(sql)
            if "10m)" in sql and ".LIC2 " in sql:                            # one loop holds only 90 %
                out["values"] = [[108] * len(out["timestamps"])]
            return out
    now = 1_800_000_000_000
    c = ctx_for(TwoLoops(), loop_prefix="root.hdpev2.cpm")
    assert drills_limits.held_window(c, ["FIC1"], now) is not None
    assert drills_limits.held_window(c, ["FIC1", "LIC2"], now) is None
    end, span = (now - 15 * M) // (10 * M) * (10 * M), 3 * H
    assert drills_limits.held_window(ctx_for(FakeLab(), loop_prefix="root.hdpev2.cpm"), ["FIC1"], now) == (end - span, end)


def test_too_old_without_a_seed_is_incomplete_and_the_ot_day_is_written_from_its_start():
    lab = FakeLab(seeds=0)
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(lab), res)
    c = next(x for x in res.checks if x.name.startswith("older than 13 days"))
    assert c.skipped and "SP / MODE seed" in c.detail                        # the positive control, before judging
    hist = [a for a in lab.twin_calls if a[0] == "history"]
    assert hist[0][hist[0].index("--from") + 1].endswith("T00:00:00.000Z")   # from the UTC day start, not the hour
    assert not any(m == "POST" and p == "/api/ingestion/backfills" and b["fromUtc"] < "2026-11-20"
                   for m, p, b in lab.calls)                                 # the too-old run was not started
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(FakeLab(seeds=1)), res)
    assert next(x for x in res.checks if x.name.startswith("older than 13 days")).ok


def test_ns_case_is_info_without_a_source_and_does_not_block_pass():
    res = DrillResult("D9", 0)
    drills_limits.limits(ctx_for(FakeLab(deploy=1_799_900_000_000)), res)
    c = next(x for x in res.checks if x.name.startswith("nanosecond"))
    assert c.info and c.ok and not c.skipped and "OtHistorySourceTests" in c.evidence and "IotDbTimeGuardTests" in c.evidence
    assert "the lab IoTDB is ms" in c.evidence
    assert ck.verdict(res.checks)[0] == "PASS"
    res = DrillResult("D9", 0)                                               # with --ns-source: as before
    drills_limits.limits(ctx_for(FakeLab(deploy=1_799_900_000_000), ns_source="ns1"), res)
    assert not next(x for x in res.checks if x.name.startswith("nanosecond")).info


# ---- fix 6: drill set --------------------------------------------------------------------------------------------------
def test_drill_set_skips_loops_ingestion_cannot_find():
    rows = [(f"FIC{i}", "U", "FIC", "", "") for i in range(5)] + [(f"DEMO-LIC-{i:03d}", "U", "LIC", "", "") for i in range(5)] + \
           [(f"PIC{i}", "U", "PIC", "", "") for i in range(3)]
    specs = pl.build_specs(rows, 42)
    chosen = ot_twin.choose_drill_set(specs, 10, 42)
    assert chosen and all(pl.safe_node(s.loop_id) == s.loop_id for s in chosen)
    assert not any(s.loop_id.startswith("DEMO") for s in chosen)
    assert ot_twin.renamed_loops(specs) == [f"DEMO-LIC-{i:03d}" for i in range(5)]


def test_twin_start_prints_the_naming_warning(tmp_path, capsys):
    csv_path = tmp_path / "loops.csv"
    csv_path.write_text("loop_id,unit,type\nFIC1,U1,FIC\nDEMO-LIC-001,U1,LIC\n")
    rc = ot_twin.main(["--state-dir", str(tmp_path / "s"), "run", "--loops-csv", str(csv_path), "--loops", "all",
                       "--dry-run", "--dry-run-seconds", "0"])
    err = capsys.readouterr().err
    assert rc == 0 and "DEMO-LIC-001" in err and "ingestion cannot find it on the OT side" in err and "FIC1" not in err
