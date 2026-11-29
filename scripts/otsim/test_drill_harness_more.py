"""CHG-237 (task 6.1h) - tests of the harness fixes, part 2: the gap-register precondition (a stale source-wide row),
--recheck, the twin's applied cut / restore times, and setup-otsim.sql. Part 1 is test_drill_harness.py."""
import json
import os
import sys

HERE = os.path.dirname(__file__)
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "drill"))
import checks as ck  # noqa: E402
import drill_profile as dp  # noqa: E402
import preconditions as pre  # noqa: E402
import run_drill  # noqa: E402
from drills import run_one  # noqa: E402
from test_drill_flows import FakeLab, ctx_for  # noqa: E402
from test_drill_harness import KpiLab, utc  # noqa: E402

M, H = 60_000, 3_600_000
SRC = "782a06dd-0000-0000-0000-000000000001"


def gap(state="OPEN", loop=None, source=SRC, gid="g1"):
    return {"gapId": gid, "dataSourceId": source, "loopId": loop, "startUtc": "2026-11-07T11:50:40.627Z", "endUtc": None,
            "state": state, "origin": "STARTUP", "reason": None, "backfillId": None}


class GapLab(FakeLab):
    def __init__(self, gaps=(), health=None, status=200, names=None):
        super().__init__()
        self._gaps, self._health, self._status = (list(gaps) if isinstance(gaps, (list, tuple)) else gaps), health, status
        self._names = {SRC: "plc-mqtt"} if names is None else names

    def api(self, method, path, body=None, dry_value=None):
        if path.startswith("/api/ingestion/gaps"):
            self.calls.append((method, path, body))
            return self._status, self._gaps
        if path == "/api/ingestion/data-sources":
            return 200, [{"configId": i, "name": n, "profileType": "MQTT_LOOP_SAMPLES", "isActive": True}
                         for i, n in self._names.items()]
        return super().api(method, path, body, dry_value)

    def health_status(self, cluster):
        if isinstance(self._health, tuple):
            return self._health
        return 200, ({"gaps": {}} if self._health is None else (None if self._health == "down" else self._health))

    def health(self, cluster):
        return self.health_status(cluster)[1]

    def sql(self, db, query):
        if "ingestion.loop_state" in query:
            return [["FIC1", SRC]]
        return super().sql(db, query)


# ---- fix 7: gap register precondition ----------------------------------------------------------------------------------
def test_stale_source_wide_row_blocks_the_drill_and_names_the_row_and_the_dismiss_command():
    c = pre.gap_register_check(ctx_for(GapLab([gap(gid="G-WIDE")])), ["FIC1"])
    assert c.skipped and "G-WIDE" in c.detail and "POST /api/ingestion/gaps/{id}/dismiss" in c.detail
    assert ck.verdict([c])[0] == "INCOMPLETE"


def test_register_blockers_by_kind_and_what_does_not_block():
    assert pre.gap_register_check(ctx_for(GapLab()), ["FIC1"]) is None            # clean, no sourceWide field at all
    assert pre.gap_register_check(ctx_for(GapLab([gap(source="other-source")])), ["FIC1"]) is None   # another source
    assert pre.gap_register_check(ctx_for(GapLab([gap(state="RECALCULATED")])), ["FIC1"]) is None
    assert pre.gap_register_check(ctx_for(GapLab([gap(state="WAITING", loop="LIC9")])), ["FIC1"]) is None  # not a drill loop
    for state in ("OPEN", "WAITING", "LOADING"):
        c = pre.gap_register_check(ctx_for(GapLab([gap(state=state, loop="FIC1", gid="G-" + state)])), ["FIC1"])
        assert c.skipped and f"G-{state}" in c.detail
    h = {"gaps": {"sourceWide": [{"source": "plc-mqtt", "start": "2026-11-07T11:50:40Z", "recovered": 11, "needed": 120}]}}
    c = pre.gap_register_check(ctx_for(GapLab(health=h)), ["FIC1"])
    assert c.skipped and "gaps.sourceWide" in c.detail
    assert pre.gap_register_check(ctx_for(GapLab(health={"gaps": {"sourceWide": []}})), ["FIC1"]) is None


def test_a_blocked_drill_starts_nothing_and_never_dismisses():
    lab = GapLab([gap(gid="G-WIDE")])
    lab.health = lambda cluster: {"checks": {"subscriber": {"status": "Running"}}}
    lab.flink_job_states = lambda names: {}
    c = ctx_for(lab, d5_loop=None, cut_min=0.0, flush_rate=500, auto_wait_min=0)
    res, = run_one("D5", c)
    assert ck.verdict(res.checks, res.error)[0] == "INCOMPLETE" and "G-WIDE" in res.checks[0].detail
    assert not any(a[0] == "cut" for a in lab.twin_calls)                         # no cut, nothing started
    assert not any(m == "POST" and "dismiss" in p for m, p, _ in lab.calls)       # the harness never dismisses
    assert len(res.checks) == 1                                                   # no common checks on a drill that did not run


def test_drills_that_do_not_cut_skip_the_precondition():
    assert "D1" not in pre.CUTTING and "D9" not in pre.CUTTING and "D2+" in pre.CUTTING and "D3B" in pre.CUTTING


# ---- fix 8: --recheck ----------------------------------------------------------------------------------------------------
def test_recheck_is_d1_only_and_dry_run_shows_it(tmp_path, capsys):
    assert run_drill.main(["--drill", "D2", "--recheck", "x", "--dry-run", "--env-file", ""]) == 2
    assert run_drill.main(["--drill", "all", "--recheck", "x", "--dry-run", "--env-file", ""]) == 2
    capsys.readouterr()
    assert run_drill.main(["--drill", "D1", "--recheck", "641cb9f1-1e82-415e-a12b-e7d4d4e5d786", "--dry-run",
                           "--env-file", "", "--twin-state", str(tmp_path)]) == 0
    out = capsys.readouterr().out
    assert "re-check of run 641cb9f1" in out
    assert "POST http://localhost:8081/api/ingestion/backfills" not in out        # nothing started


def test_recheck_judges_the_existing_run_and_starts_nothing():
    done, f, t = utc("2026-11-28T21:56:00"), utc("2026-11-24T10:00:00"), utc("2026-11-28T20:00:00")
    iso = run_drill.iso
    run = {"backfillId": "b1", "state": "DONE", "fromUtc": iso(f), "toUtc": iso(t), "loopIds": ["FIC1"], "daysUpdated": 5,
           "publishedCount": 10, "createdAt": "2026-11-28T20:35:20Z", "finishedAt": iso(done)}
    lab = KpiLab({f"2026-11-{d}": done + 90 * M for d in (24, 25, 26, 27)}, {"2026-11-28"})
    lab.t = done + 3 * H
    orig_api = lab.api
    lab.api = lambda m, p, body=None, dry_value=None: ((200, run) if p == "/api/ingestion/backfills/b1"
                                                       else orig_api(m, p, body, dry_value))
    c = ctx_for(lab, timing=dp.active(lambda c, e: ""), profile="full", timing_summary="x", services_profile="full")
    res, = run_drill.run_recheck(c, "b1")
    assert res.drill == "D1" and res.error is None
    assert any("re-check of run b1 (run started 2026-11-28T20:35:20Z)" in e for e in res.evidence)
    assert any(x.name == "plant days of KPIs stored again" and x.ok for x in res.checks)
    assert not any(m == "POST" and p == "/api/ingestion/backfills" for m, p, _ in lab.calls)
    row = run_drill.results.row(res, iso)
    assert "re-check of run b1" in row and "profile full" in row
    run["state"] = "LOADING"
    bad, = run_drill.run_recheck(c, "b1")
    assert bad.error and "still LOADING" in bad.error


# ---- fix 9: applied times --------------------------------------------------------------------------------------------
def test_cut_and_restore_use_the_times_the_twin_applied(tmp_path):
    lab = FakeLab()
    c = ctx_for(lab, twin_state=str(tmp_path))
    cmd = lab.t + 1000                                                            # the next now_ms() the cut reads
    (tmp_path / "control-history.jsonl").write_text(
        json.dumps({"event": "cut", "at_ms": cmd + 1800, "loops": "all"}) + "\n" +
        json.dumps({"event": "restore", "at_ms": cmd + 9_000_000, "replay": "first"}) + "\n")
    assert c.cut("all") == cmd + 1800                                             # the applied entry, not the command time
    assert not c.notes
    assert c.restore() == cmd + 9_000_000


def test_missing_applied_entry_falls_back_to_the_command_time_and_says_so(tmp_path):
    lab = FakeLab()
    c = ctx_for(lab, twin_state=str(tmp_path))                                    # no control-history.jsonl at all
    t = c.cut("all")
    assert t >= 1_800_000_000_000 and len(c.notes) == 1
    assert "applied time not in control-history.jsonl, command time used" in c.notes[0]
    c2 = ctx_for(FakeLab())                                                       # no twin state configured
    c2.cut("all")
    assert c2.notes


def test_d5_cut_window_is_the_applied_window(tmp_path):
    from drills import cut_and_restore
    lab = FakeLab()
    c = ctx_for(lab, twin_state=str(tmp_path), flush_rate=500)
    base = lab.t
    (tmp_path / "control-history.jsonl").write_text(
        json.dumps({"event": "cut", "at_ms": base + 2500}) + "\n" +
        json.dumps({"event": "restore", "at_ms": base + 2500 + 10 * M + 9000}) + "\n")   # applied after the command
    t0, t1 = cut_and_restore(c, ["FIC1"], 10)
    assert t0 == base + 2500 and t1 == base + 2500 + 10 * M + 9000


# ---- fix 11: setup-otsim.sql ---------------------------------------------------------------------------------------------
def test_setup_sql_grants_schema_rights():
    text = open(os.path.join(HERE, "setup-otsim.sql"), encoding="utf-8").read()
    assert "GRANT READ_DATA, READ_SCHEMA ON root.otsim.** TO USER otsim_reader;" in text
    assert "GRANT WRITE_SCHEMA, WRITE_DATA ON root.otsim.** TO USER otsim_writer;" in text
    assert "GRANT READ_SCHEMA, READ_DATA ON root.otsim.** TO USER otsim_writer;" in text
