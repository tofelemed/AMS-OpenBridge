"""CHG-230 - tests for seed_otsim.py. A fake IoTDB stands behind the HTTP layer; nothing here opens a socket."""
import os
import re
import sys

import pytest

sys.path.insert(0, os.path.dirname(__file__))
import seed_otsim as s  # noqa: E402

PREFIX = "root.hdpev2.cpm"
T0 = 1_700_000_000_000
MIN = 60_000


class FakeIoTDB:
    """In-memory historian: {device: {ts_ms: {measurement: value}}}. Records every statement."""

    def __init__(self, loops, n=100):
        self.data = {f"{PREFIX}.{l}": {T0 + i * MIN: {"pv": float(i), "sp": 1.0, "op": 2.0, "vp": 3.0, "mode": "AUTO"}
                                       for i in range(n)} for l in loops}
        self.stmts = []

    def __call__(self, endpoint, sql):
        self.stmts.append((endpoint, sql))
        if sql.lower().startswith("show devices"):
            return {"column_names": ["Device"], "values": [list(self.data)]}
        m = re.match(r"select (.+) from (\S+) where time >= (\d+) and time < (\d+)(?: limit (\d+))?", sql, re.I)
        if m:
            cols = [c.strip() for c in m.group(1).split(",")]
            rows = sorted((t, v) for t, v in self.data[m.group(2)].items() if int(m.group(3)) <= t < int(m.group(4)))
            if m.group(5):
                rows = rows[:int(m.group(5))]
            return {"expressions": [f"{m.group(2)}.{c}" for c in cols], "timestamps": [t for t, _ in rows],
                    "values": [[v[c] for _, v in rows] for c in cols]}
        m = re.match(r"delete from (\S+)\.\* where time >= (\d+) and time < (\d+)", sql, re.I)
        if m:
            dev = m.group(1)
            self.data[dev] = {t: v for t, v in self.data[dev].items() if not (int(m.group(2)) <= t < int(m.group(3)))}
            return {"code": 200}
        return {"code": 200}

    def inserts(self):
        """One entry per point (multi-row statements are split), shaped like a single-row insert."""
        out = []
        for _, q in self.stmts:
            if q.lower().startswith("insert into"):
                head, rows = q.split(" values", 1)
                out += [f"{head} values{r}" for r in re.findall(r"\([^()]*\)", rows)]
        return out

    def insert_statements(self):
        return [q for _, q in self.stmts if q.lower().startswith("insert into")]


def run(fake, *argv):
    return s.main(list(argv), transport=fake)


COMMON = ["--source-prefix", PREFIX, "--loops", "L1", "--from", "2023-11-14T22:13:20Z",
          "--to", "2023-11-14T23:53:20Z", "--execute", "--i-am-on-the-lab"]


def test_series_path_follows_template():
    assert s.series_path("root.otsim.{site}.{loop}.{param}", "site1", "FIC101", "PV") == "root.otsim.site1.FIC101.PV"
    assert s.series_path("root.x.{loop}.{param}.{site}", "a", "L", "SP") == "root.x.L.SP.a"
    fake = FakeIoTDB(["L1"], 3)
    run(fake, *COMMON, "--site", "plantA", "--path-template", "root.otsim.{site}.{loop}.{param}")
    ins = fake.inserts()
    assert ins and all(f"root.otsim.plantA.L1." in q for q in ins)
    assert {re.search(r"L1\.(\w+)\(", q).group(1) for q in ins} == {"PV", "SP", "OP", "MODE", "VP"}
    assert all("(timestamp,value,quality)" in q.replace(" ", "") for q in ins)
    assert all("'GOOD'" in q for q in ins)


def test_safe_node_matches_csharp():
    assert s.safe_node("FIC-101.A") == "FIC_101_A"
    assert s.safe_node("101X") == "_101X"
    assert s.safe_node("  ") == "unknown" and s.safe_node("") == "unknown"
    assert s.safe_node("a b") == "a_b"


def test_cut_gap_writes_no_point_inside_gap():
    fake = FakeIoTDB(["L1"], 100)
    gap_from, gap_to = T0 + 20 * MIN, T0 + 40 * MIN
    rc = run(fake, "--source-prefix", PREFIX, "--loops", "L1", "--cut-gap", s.iso(gap_from), s.iso(gap_to),
             "--execute", "--i-am-on-the-lab")
    assert rc == 0
    ts = set(fake.data[f"{PREFIX}.L1"])
    assert not any(gap_from <= t < gap_to for t in ts)
    assert len(ts) == 80 and T0 in ts and gap_to in ts
    assert not fake.inserts()


def test_cut_gap_refused_without_both_flags():
    fake = FakeIoTDB(["L1"], 10)
    base = ["--source-prefix", PREFIX, "--loops", "L1", "--cut-gap", "2023-11-14T22:13:20Z", "2023-11-14T22:20:00Z"]
    assert run(fake, *base, "--execute") != 0
    assert run(fake, *base, "--i-am-on-the-lab") == 0      # lab flag alone is still a dry run
    assert run(fake, *base) == 0          # dry run is only a print
    assert len(fake.data[f"{PREFIX}.L1"]) == 10
    assert not any(q.lower().startswith("delete") for _, q in fake.stmts)


def test_fill_percent_writes_that_share():
    fake = FakeIoTDB(["L1"], 100)
    run(fake, *COMMON, "--fill-percent", "30")
    pv = [q for q in fake.inserts() if ".PV(" in q]
    assert len(pv) == 30
    full = FakeIoTDB(["L1"], 100)
    run(full, *COMMON)
    assert len([q for q in full.inserts() if ".PV(" in q]) == 100


def test_ns_option_scales_timestamps():
    fake = FakeIoTDB(["L1"], 2)
    run(fake, *COMMON, "--ns")
    first = next(q for q in fake.inserts() if ".PV(" in q)
    assert re.search(rf"values\s*\({T0 * 1_000_000},", first)


def test_dry_run_is_default_and_sends_no_write(capsys):
    fake = FakeIoTDB(["L1"], 3)
    argv = [a for a in COMMON if a != "--execute"]
    assert run(fake, *argv) == 0
    assert not fake.inserts()
    assert "insert into" in capsys.readouterr().out.lower()


def test_loops_all_lists_devices():
    fake = FakeIoTDB(["L1", "L2"], 2)
    run(fake, "--source-prefix", PREFIX, "--loops", "all", "--from", "2023-11-14T22:13:20Z",
        "--to", "2023-11-14T23:53:20Z", "--execute", "--i-am-on-the-lab")
    assert any("otsim" in q and ".L2." in q for q in fake.inserts())


def test_password_from_env_only(monkeypatch):
    monkeypatch.setenv("OTSIM_WRITER_PASSWORD", "pw")
    assert s.read_password() == "pw"
    monkeypatch.delenv("OTSIM_WRITER_PASSWORD")
    with pytest.raises(SystemExit):
        s.read_password()


def test_execute_requires_lab_flag():
    fake = FakeIoTDB(["L1"], 3)
    assert run(fake, *[a for a in COMMON if a != "--i-am-on-the-lab"]) != 0
    assert not fake.insert_statements()


def test_path_template_outside_otsim_refused():
    fake = FakeIoTDB(["L1"], 3)
    assert run(fake, *COMMON, "--path-template", "root.hdpev2.cpm.{loop}.{param}") != 0
    assert not fake.stmts


def test_writes_are_batched():
    fake = FakeIoTDB(["L1"], 3000)
    run(fake, "--source-prefix", PREFIX, "--loops", "L1", "--from", s.iso(T0), "--to", s.iso(T0 + 3000 * MIN),
        "--execute", "--i-am-on-the-lab")
    st = fake.insert_statements()
    assert len(st) == 5 * 3          # 5 params x 3000 points / 1000 per statement
    assert len(fake.inserts()) == 5 * 3000
    assert all(q.count("),(") + 1 <= 1000 for q in st)


def test_source_queries_are_time_chunked_and_paged(monkeypatch):
    monkeypatch.setattr(s, "PAGE", 40)
    fake = FakeIoTDB(["L1"], 100)       # 100 min = 2 chunks of 1 h
    run(fake, *COMMON, "--from", s.iso(T0), "--to", s.iso(T0 + 100 * MIN))
    sel = [q for e, q in fake.stmts if q.lower().startswith("select")]
    assert len(sel) >= 4 and all(" limit 40" in q for q in sel)
    assert len([q for q in fake.inserts() if ".PV(" in q]) == 100      # nothing lost or doubled at page edges


def test_non_finite_floats_skipped(capsys):
    fake = FakeIoTDB(["L1"], 3)
    fake.data[f"{PREFIX}.L1"][T0]["pv"] = float("nan")
    fake.data[f"{PREFIX}.L1"][T0 + MIN]["sp"] = float("inf")
    run(fake, *COMMON)
    assert len([q for q in fake.inserts() if ".PV(" in q]) == 2
    assert len([q for q in fake.inserts() if ".SP(" in q]) == 2
    assert not any("nan" in q.lower() or "inf" in q.lower() for q in fake.insert_statements())
    assert "skipped 2" in capsys.readouterr().out


# ---- CHG-230 plant layout ----
PLANT = COMMON + ["--layout", "plant"]


def plant_pts(fake, param):
    return [q for q in fake.inserts() if re.search(rf"\(timestamp,{param}\)", q)]


def test_plant_layout_paths_and_columns(tmp_path):
    um = tmp_path / "units.csv"
    um.write_text("loop_id,unit\nL1,U100_Powder\n")
    fake = FakeIoTDB(["L1"], 3)
    assert run(fake, *PLANT, "--unit-map", str(um)) == 0
    ins = fake.inserts()
    assert all(q.startswith("insert into root.otsim.cpa.U100_Powder.L1(timestamp,") for q in ins)
    assert {re.search(r"\(timestamp,(\w+)\)", q).group(1) for q in ins} == {"PV", "SP", "OP", "MODE", "VP"}
    assert not any("quality" in q.lower() or "'GOOD'" in q for q in ins)
    assert len(plant_pts(fake, "PV")) == 3


def test_plant_default_unit_and_prefix():
    fake = FakeIoTDB(["L1"], 2)
    run(fake, *PLANT, "--plant-prefix", "root.otsim.cpa2")
    assert all(q.startswith("insert into root.otsim.cpa2.UNIT.L1(") for q in fake.inserts())


def test_plant_mode_encoded_numeric(tmp_path):
    fake = FakeIoTDB(["L1"], 2)
    run(fake, *PLANT)
    assert all(re.search(r"values\(\d+,1\.0\)", q) for q in plant_pts(fake, "MODE"))
    mm = tmp_path / "m.csv"
    mm.write_text("mode_text,code\nauto,7\n")
    fake = FakeIoTDB(["L1"], 2)
    run(fake, *PLANT, "--mode-map", str(mm))
    assert all(q.endswith(",7.0)") for q in plant_pts(fake, "MODE"))


def test_plant_unmapped_mode_skipped(tmp_path, capsys):
    mm = tmp_path / "m.csv"
    mm.write_text("AUT,1\n")
    fake = FakeIoTDB(["L1"], 2)
    run(fake, *PLANT, "--mode-map", str(mm))          # source says AUTO, the map only knows AUT
    assert plant_pts(fake, "MODE") == []
    assert "skipped 2" in capsys.readouterr().out


def test_plant_on_change_suppresses_unchanged():
    fake = FakeIoTDB(["L1"], 10)
    fake.data[f"{PREFIX}.L1"][T0 + 5 * MIN]["sp"] = 9.0
    fake.data[f"{PREFIX}.L1"][T0 + 6 * MIN]["mode"] = "MAN"
    run(fake, *PLANT, "--on-change")
    assert len(plant_pts(fake, "PV")) == 10
    assert len(plant_pts(fake, "VP")) == 10          # VP is not an on-change parameter
    assert len(plant_pts(fake, "SP")) == 3            # first value, the change, the change back
    assert len(plant_pts(fake, "OP")) == 1
    assert len(plant_pts(fake, "MODE")) == 3          # AUTO, MAN, AUTO again
    off = FakeIoTDB(["L1"], 10)
    run(off, *PLANT)
    assert len(plant_pts(off, "SP")) == 10


def test_plant_on_change_state_survives_chunks():
    fake = FakeIoTDB(["L1"], 100)                     # two 1 h chunks
    run(fake, *PLANT, "--on-change", "--from", s.iso(T0), "--to", s.iso(T0 + 100 * MIN))
    assert len(plant_pts(fake, "SP")) == 1


def test_plant_guard_and_kept_options():
    fake = FakeIoTDB(["L1"], 3)
    assert run(fake, *PLANT, "--plant-prefix", "root.traverse.ua.cpa") != 0
    assert run(fake, *PLANT, "--plant-prefix", "root.otsimx") != 0
    assert not fake.stmts
    assert run(fake, *[a for a in PLANT if a != "--i-am-on-the-lab"]) != 0
    fake = FakeIoTDB(["L1"], 100)
    run(fake, *PLANT, "--fill-percent", "30", "--ns")
    pv = plant_pts(fake, "PV")
    assert len(pv) == 30 and re.search(r"values\(\d+000000,", pv[0])
    dry = FakeIoTDB(["L1"], 3)
    assert run(dry, *[a for a in PLANT if a != "--execute"]) == 0 and not dry.inserts()


def test_plant_batched():
    fake = FakeIoTDB(["L1"], 3000)
    run(fake, "--source-prefix", PREFIX, "--loops", "L1", "--layout", "plant", "--from", s.iso(T0),
        "--to", s.iso(T0 + 3000 * MIN), "--execute", "--i-am-on-the-lab")
    assert len(fake.insert_statements()) == 5 * 3 and len(fake.inserts()) == 5 * 3000
