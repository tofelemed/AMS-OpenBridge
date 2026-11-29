"""CHG-237 (task 6.1c) - fast profile tests: the override file matches the timing table, the profile is detected from
the running values, the harness refuses a fast run on slow services and D8 before 12 h of clean twin, the per-minute
historian check, gap dismissal, and the D2+ dry run with its three rows. Nothing touches the lab."""
import os
import re
import sys
from types import SimpleNamespace

import pytest
import yaml

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import checks_fast as cf  # noqa: E402
import drill_profile as dp  # noqa: E402
import drills_fast  # noqa: E402
import run_drill  # noqa: E402

OVERRIDE = os.path.join(HERE, "drill-fast.override.yml")
M = 60_000


def test_override_file_sets_every_fast_value_and_documents_it():
    text = open(OVERRIDE, encoding="utf-8").read()
    env = {}
    for svc in yaml.safe_load(text)["services"].values():
        env.update(svc["environment"])
    services = {dp.ING: "traverse-ingestion-service", dp.CPLM: "cplm-api"}
    doc = yaml.safe_load(text)["services"]
    for key, container, default, fast, _why in dp.TIMING:
        assert env[dp.env_name(key)] == fast, key                               # the file sets the fast value
        assert dp.env_name(key) in doc[services[container]]["environment"], key  # on the right service
        line = next(ln for ln in text.splitlines() if ln.startswith(f"# {key} "))
        assert re.search(rf"\s{re.escape(default)}\s+{re.escape(fast)}\s", line), line   # header: key, default, fast
    assert "MinEndAge 10 min" in text and "NEVER at the plant" in text


def test_profile_detection_from_the_running_values():
    fast = dp.active(lambda c, e: next(f for k, _c, _d, f, _w in dp.TIMING if dp.env_name(k) == e))
    assert dp.detect(fast) == "fast"
    plant = dp.active(lambda c, e: "")                                         # nothing set: the plant defaults
    assert dp.detect(plant) == "full" and plant["Gaps:OpenAfterMinutes"] == "10"
    down = dp.active(lambda c, e: None if c == dp.CPLM else "")                # cplm-api unreadable: UNKNOWN
    assert down["Cpm:KpiDaily:SettleMinutes"] == dp.UNKNOWN and dp.detect(down) == "unknown"
    assert dp.number(down, "Cpm:KpiDaily:SettleMinutes") == 60.0
    assert dp.detect(dict(plant, **{"Gaps:AutoEnabled": "true"})) == "full"     # D2's lab switch alone
    assert dp.detect(dict(fast, **{"LateRouting:QuietMinutes": "10"})) == "mixed"
    assert "gapOpen=2" in dp.summary(fast) and "Gaps:OpenAfterMinutes" in dp.table(fast)


def test_fast_drill_list_and_names():
    assert run_drill.chosen("all", "fast") == ["D2+", "D3", "D3b", "D4", "D5", "D11", "D8"]
    assert run_drill.chosen("d2+,d3b", "fast") == ["D2+", "D3b"]
    for name in ("D2", "D6", "D7"):
        with pytest.raises(ValueError):
            run_drill.chosen(name, "fast")                                     # together as D2+ in the fast profile
    assert run_drill.chosen("D2", "full") == ["D2"]


class GateLab:
    def __init__(self, values, now):
        self.values, self.t = values, now

    def read_env(self, container, env):
        return self.values.get(env, "")

    def now_ms(self):
        return self.t


def gate(profile, env, now, clean=None, names=("D3", "D8")):
    a = SimpleNamespace(profile=profile, dry_run=False)
    cfg = SimpleNamespace(d8_range=None, clean_since=clean)
    return run_drill.timing_gate(a, cfg, GateLab(env, now), list(names)), cfg


def test_timing_gate_refuses_d1_on_fast_timings_and_fast_on_unknown(capsys):
    fast_env = {dp.env_name(k): f for k, _c, _d, f, _w in dp.TIMING}
    names, _ = gate("fast", fast_env, 10**13, names=("D1", "D3"))
    assert names == ["D3"] and "D1 refused" in capsys.readouterr().err        # 2 days at 50 samples/s
    unknown = dict(fast_env)
    del unknown["Cpm__KpiDaily__SettleMinutes"]
    lab = GateLab(unknown, 10**13)
    lab.read_env = lambda c, e: None if e == "Cpm__KpiDaily__SettleMinutes" else unknown.get(e, "")
    a = SimpleNamespace(profile="fast", dry_run=False)
    assert run_drill.timing_gate(a, SimpleNamespace(d8_range=None, clean_since=None), lab, ["D3"]) is None


def test_timing_gate_refuses_fast_on_slow_services_and_early_d8(capsys):
    fast_env = {dp.env_name(k): f for k, _c, _d, f, _w in dp.TIMING}
    names, cfg = gate("fast", {}, 10**13)
    assert names is None and "drill-fast.override.yml" in capsys.readouterr().err
    clean = 1_800_000_000_000
    names, cfg = gate("fast", fast_env, clean + 3 * 3_600_000, clean)
    err = capsys.readouterr().err
    assert names == ["D3"] and "D8 refused" in err and "earliest start" in err   # 12 h of clean twin first
    assert cfg.gap_open_min == 2.0 and cfg.late_quiet_min == 2.0 and cfg.services_profile == "fast"
    names, _ = gate("fast", fast_env, dp.d8_earliest(clean) + 1, clean)
    assert names == ["D3", "D8"]
    names, _ = gate("fast", fast_env, 10**13, None, names=("D8",))
    assert names is None                                                         # nothing left to run


def test_minute_counts_prove_the_hole_and_the_fill():
    buckets = [i * M for i in range(6)]
    ot = {b: 40 for b in buckets}
    ot.update({2 * M: 0, 3 * M: 0})                                              # the OT hole
    first = {b: 12 for b in buckets}
    first.update({2 * M: 0, 3 * M: 0})
    assert ck.bucket_counts(first, ot, buckets, M, expect_ot_empty={2 * M, 3 * M}).ok
    invented = {**first, 2 * M: 3}
    assert not ck.bucket_counts(invented, ot, buckets, M, expect_ot_empty={2 * M, 3 * M}).ok
    no_hole = {b: 40 for b in buckets}                                           # the OT hole did not happen
    assert not ck.bucket_counts(first, no_hole, buckets, M, expect_ot_empty={2 * M, 3 * M}).ok
    assert not ck.bucket_counts({**first, 4 * M: 9}, ot, buckets, M, expect_ot_empty={2 * M, 3 * M}).ok
    full = {b: 12 for b in buckets}
    assert ck.bucket_counts(full, no_hole, buckets, M).ok                        # second run: complete
    assert not ck.bucket_counts(first, no_hole, buckets, M).ok                   # still missing -> FAIL


class GapLab:
    dry = False

    def __init__(self, gaps, dismiss_status=204):
        self.gaps, self.dismissed, self.status = gaps, [], dismiss_status

    def api(self, method, path, body=None, dry_value=None):
        if method == "GET":
            return 200, self.gaps
        self.dismissed.append(path.split("/")[-2])
        return self.status, None


def test_dismiss_only_new_gaps_of_the_drill_loops():
    since = 1_800_000_000_000
    iso = drills_fast.iso
    gaps = [{"gapId": "a", "loopId": "FIC1", "startUtc": iso(since + M), "state": "OPEN"},
            {"gapId": "b", "loopId": None, "startUtc": iso(since + M), "state": "CLOSED"},        # whole source
            {"gapId": "c", "loopId": "OTHER", "startUtc": iso(since + M), "state": "OPEN"},       # not a drill loop
            {"gapId": "d", "loopId": "FIC1", "startUtc": iso(since - 10 * M), "state": "OPEN"},   # older
            {"gapId": "e", "loopId": "FIC1", "startUtc": iso(since + M), "state": "DISMISSED"}]
    lab = GapLab(gaps)
    ctx = SimpleNamespace(lab=lab)
    assert drills_fast.dismiss_new_gaps(ctx, ["FIC1"], since) == ["a", "b"] and lab.dismissed == ["a", "b"]
    with pytest.raises(RuntimeError):
        drills_fast.dismiss_new_gaps(SimpleNamespace(lab=GapLab(gaps, 409)), ["FIC1"], since)


def test_fast_dry_run_gives_three_rows_for_d2plus(tmp_path, capsys):
    path = str(tmp_path / "r.md")
    assert run_drill.main(["--profile", "fast", "--drill", "D2+,D4", "--dry-run", "--results", path, "--env-file", "",
                           "--twin-state", str(tmp_path / "twin")]) == 0
    out = capsys.readouterr().out
    for name in ("D2", "D7", "D6", "D4"):
        assert f"{name}: DRY RUN (nothing checked)" in out
    assert "profile fast (services full:" in out and " | PASS | " not in out and not os.path.exists(path)
    assert "gaps?from=" in out and "docker restart traverse-ingestion-service" in out and "GROUP BY" in out
    assert "1m)" in out                                                          # D4 fast: per-minute counts


def test_minute_check_matches_the_joined_ot_points_f4():
    """F4: a twin 6 s PV gap makes a grid tick reuse the previous sample; the expected count follows the OT samples."""
    ot = list(range(700, 2 * M, 1500))                       # one sample every 1.5 s for two minutes
    ot = [t for t in ot if not 30_000 < t < 36_000]          # a 6 s gap in the first minute
    joined = cf.grid_join(ot, 0, 2 * M)
    want = cf.per_minute(joined)
    assert want[0] < 12 and want[M] == 12                    # the gap costs a grid point
    assert cf.minute_counts(dict(want), ot, [0, M]).ok
    short = {0: want[0] - 1, M: 12}
    assert not cf.minute_counts(short, ot, [0, M]).ok                       # a lost point inside the range FAILS
    assert cf.minute_counts(short, ot, [0, M], edges={0}).ok                # one either way on an edge minute
    assert not cf.minute_counts({0: want[0] + 1, M: 12}, ot, [0, M]).ok      # more than joined = duplicates
    assert not cf.minute_counts({0: 0, M: 0}, [], [0, M]).ok                # no OT data at all


def test_minute_check_hole_needs_enough_hole_minutes():
    ot = [t for t in range(700, 6 * M, 1500) if not 2 * M <= t < 4 * M]
    ours = cf.per_minute(cf.grid_join(ot, 0, 6 * M))
    hole = {2 * M, 3 * M}
    assert cf.minute_counts(ours, ot, [i * M for i in range(6)], expect_ot_empty=hole, min_hole_buckets=2).ok
    assert not cf.minute_counts(ours, ot, [i * M for i in range(6)], expect_ot_empty=hole, min_hole_buckets=3).ok
    assert not cf.minute_counts({**ours, 2 * M: 1}, ot, [i * M for i in range(6)], expect_ot_empty=hole).ok


def test_flink_outside_d6_window_f1():
    start = {n: {"jid": "j", "state": "RUNNING", "numRestarts": 0, "restarting_ts": 0, "exceptions": []}
             for n in ck.WATCHED_JOBS}
    pre = start
    post = {n: dict(v, numRestarts=1, restarting_ts=500, exceptions=[510]) for n, v in start.items()}   # D6's restart
    window = {"pre": pre, "pre_at": 400, "post": post, "post_at": 700}
    assert cf.flink_outside_window(start, 100, window, post).ok             # only D6's planned restart
    later = {n: dict(v, numRestarts=2, exceptions=[510, 900]) for n, v in post.items()}
    assert not cf.flink_outside_window(start, 100, window, later).ok        # a failover after D6's window
    early = {n: dict(v, numRestarts=1, exceptions=[300]) for n, v in start.items()}
    assert not cf.flink_outside_window(start, 100, dict(window, pre=early), post).ok   # one before it
    assert not cf.flink_outside_window(start, 100, None, post).ok            # no planned restart at all


def test_short_cuts_use_the_per_minute_check_f3():
    import drills
    calls = []
    fake = SimpleNamespace(minute_check=lambda loop, a, b, ot_holes=(), end_info=False: calls.append(("minute", loop)) or ck.Check("m", True),
                           hour_check=lambda loop, a, b, ot_holes=(): calls.append(("hour", loop)) or ck.Check("h", True))
    res = SimpleNamespace(checks=[])
    drills.filled(fake, res, ["A"], 0, 10 * M)                                 # D3 / D5 fast: 10 min
    drills.filled(fake, res, ["A"], 0, 80 * M)                                 # D2: 80 min
    assert calls == [("minute", "A"), ("hour", "A")]


def test_read_env_tells_unset_from_unreadable(monkeypatch):
    import lab as labmod
    cfg = SimpleNamespace(env_file="")
    answers = iter([SimpleNamespace(returncode=0, stdout="2\n", stderr=""),
                    SimpleNamespace(returncode=1, stdout="", stderr=""),
                    SimpleNamespace(returncode=1, stdout="", stderr="Error response from daemon: container is not running")])
    monkeypatch.setattr(labmod.subprocess, "run", lambda *a, **k: next(answers))
    lab = labmod.Lab(cfg)
    assert lab.read_env("c", "X") == "2" and lab.read_env("c", "X") == "" and lab.read_env("c", "X") is None


def test_d2plus_cut_is_80_min_and_d7_starts_at_40(tmp_path, capsys):
    assert dp.CUTS["fast"]["d2"] == 80
    assert run_drill.main(["--profile", "fast", "--drill", "D2+", "--dry-run", "--env-file", "",
                           "--twin-state", str(tmp_path / "twin")]) == 0
    out = capsys.readouterr().out
    assert "waiting 40 min: the link stays down before D7 starts" in out
    assert "waiting 80 min: the 80-min cut" in out


class MinuteLab:
    """IoTDB answers for one loop: our points (timestamps) and the OT PV timestamps."""
    dry = False

    def __init__(self, ours_ts, ot_ts):
        self.ours_ts, self.ot_ts = ours_ts, ot_ts

    def iotdb(self, sql):
        if sql.startswith("SHOW DEVICES"):
            return {"column_names": ["Device"], "values": [["root.otsim.cpa.U1.FIC1"]]}
        if "count(pv)" in sql:
            f, t = (int(x) for x in re.search(r"\(\[(\d+), (\d+)\)", sql).groups())
            per = cf.per_minute([x for x in self.ours_ts if f <= x < t])
            mins = list(range(f, t, M))
            return {"timestamps": mins, "values": [[per.get(m, 0) for m in mins]]}
        lo, hi = (int(x) for x in re.findall(r"time [<>]=? (-?\d+)", sql))
        return {"timestamps": [x for x in self.ot_ts if lo <= x < hi]}


def minute_ctx(ours_ts, ot_ts, grid=5):
    from ctx import Ctx
    c = Ctx(MinuteLab(ours_ts, ot_ts), SimpleNamespace(ot_prefix="root.otsim.cpa", loop_prefix="root.hdpev2.cpm"),
            out=lambda *_: None)
    c._grids = {"FIC1": grid}
    return c


def test_d3_boundary_minute_is_info_only_n1():
    base = 100 * M
    ot = list(range(base + 700, base + 10 * M, 1500))
    skew_point = base + 7 * M + 20_000                       # restore - skew falls inside minute 7
    joined = cf.grid_join(ot, base - M, base + 10 * M)
    ours = [x for x in joined if x < skew_point]             # later samples went live: nothing at their old times
    c = minute_ctx(ours, ot)
    strict = c.minute_check("FIC1", base, skew_point)
    assert not strict.ok and str(base + 7 * M) in strict.detail             # judged, the partial minute fails
    info = c.minute_check("FIC1", base, skew_point, end_info=True)
    assert info.ok and "INFO boundary minute" in info.evidence              # recorded, not judged
    lost = [x for x in ours if not base + 3 * M <= x < base + 3 * M + 6000]
    assert not minute_ctx(lost, ot).minute_check("FIC1", base, skew_point, end_info=True).ok   # a whole minute still exact


def test_cut_just_before_a_minute_boundary_n4():
    base = 200 * M
    ot = list(range(base - 2 * M + 700, base + 5 * M, 1500))
    start = base + M - 400                                   # the cut starts 0.4 s before a minute boundary
    joined = cf.grid_join(ot, base - 2 * M, base + 5 * M)
    ours = joined + [base + M + 900]                         # the last live point stamped just after that boundary
    check = minute_ctx(sorted(ours), ot).minute_check("FIC1", start, base + 5 * M)
    assert check.ok and str(base + M) in check.evidence                     # that minute is INFO, not a failure


def test_live_minutes_judged_unchanged_n2():
    ot = list(range(700, 4 * M, 1500))
    before = {0: 12, M: 11, 2 * M: 12, 3 * M: 12}            # live: the arrival cutoff dropped a point - fine
    mins = [0, M, 2 * M, 3 * M]
    assert cf.live_unchanged(before, dict(before), ot, mins, "x").ok
    assert not cf.live_unchanged(before, {**before, M: 12}, ot, mins, "x").ok       # the backfill touched a live minute
    assert not cf.live_unchanged({**before, 2 * M: 0}, {**before, 2 * M: 0}, ot, mins, "x").ok   # no live data there
    assert not cf.live_unchanged(before, before, [], mins, "x").ok                  # no OT data: nothing proven
    assert not cf.live_unchanged({}, {}, ot, [], "x").ok


def test_loop_grid_follows_ingestion_order_n3():
    def src(cid, profile, active, created, grid=None, li=True):
        pc = {"loop_ingest": ({"grid_seconds": grid} if grid else {})} if li else {}
        return {"configId": cid, "profileType": profile, "isActive": active, "createdAt": created, "profileConfig": pc}
    mq_old = src("m1", "MQTT_LOOP_SAMPLES", True, "2026-01-01", 2)
    mq_new = src("m2", "MQTT_LOOP_SAMPLES", True, "2026-06-01", 10)
    ot_src = src("ot", "IOTDB_LOOP_HISTORY", True, "2026-02-01", li=False)
    sources = [mq_new, mq_old, ot_src]
    assert cf.loop_grid_seconds("A", [("A", "m2")], sources, "ot") == 10      # the source that maps the loop
    assert cf.loop_grid_seconds("B", [], sources, "ot") == 2                  # else the oldest active MQTT source
    ot_own = src("ot", "IOTDB_LOOP_HISTORY", True, "2026-02-01", 3)
    assert cf.loop_grid_seconds("B", [], [mq_new, mq_old, ot_own], "ot") == 3   # else the OT source's own loop_ingest
    assert cf.loop_grid_seconds("B", [], [src("m3", "MQTT_LOOP_SAMPLES", True, "x")], None) == 5   # no grid_seconds
    assert cf.loop_grid_seconds("B", [], [], None) == 5
    ot = list(range(700, 3 * M, 1500))
    ten = cf.per_minute(cf.grid_join(ot, 0, 3 * M, 10_000))
    assert ten[M] == 6 and minute_ctx(cf.grid_join(ot, 0, 3 * M, 10_000), ot, grid=10).minute_check("FIC1", 0, 3 * M).ok
