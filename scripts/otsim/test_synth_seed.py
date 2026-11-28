"""CHG-230 - tests for the synthetic layout (plant_layout, process_models, writer, synth_seed). No socket is opened."""
import os
import statistics
import sys

import pytest

sys.path.insert(0, os.path.dirname(__file__))
import plant_layout as pl  # noqa: E402
import process_models as pm  # noqa: E402
import seed_otsim as s  # noqa: E402
import synth_seed as ss  # noqa: E402

DAY0 = 1_700_000_000_000 // pm.DAY_MS * pm.DAY_MS      # a UTC midnight
ISO0 = s.iso(DAY0)


class FakeTablets:
    def __init__(self):
        self.calls = []

    def __call__(self, endpoint, body):
        self.calls.append((endpoint, body))
        return {"code": 200}

    def series(self, measurement):
        out = {}
        for ep, b in self.calls:
            if ep == "insertTablet" and b["measurements"] == [measurement]:
                out.setdefault(b["device"], []).extend(zip(b["timestamps"], b["values"][0]))
        return out


@pytest.fixture
def csv_file(tmp_path):
    p = tmp_path / "loops.csv"
    p.write_text("loop_id,fcs,cls,unit,type\nFIC101,FCS0101,Flow,U100_PowderProduction,FIC\n"
                 "LIC202,,,U300_AuxiliaryProduction,LIC\nXYZ9,,,,UNKNOWN\n")
    return str(p)


def args(csv_file, *extra, hours=24, loops="FIC101"):
    return ["--layout", "synthetic", "--loops-csv", csv_file, "--loops", loops, "--from", ISO0,
            "--to", s.iso(DAY0 + hours * 3_600_000), "--execute", "--i-am-on-the-lab", "--http-threads", "1",
            "--direct-percent", "0", *extra]


def go(fake, csv_file, *extra, **kw):
    return s.main(args(csv_file, *extra, **kw), transport=fake)


def test_layout_paths_and_params(csv_file):
    fake = FakeTablets()
    assert go(fake, csv_file, loops="FIC101,LIC202,XYZ9") == 0
    devs = {b["device"] for _, b in fake.calls}
    assert "root.otsim.cpa.U100_PowderProduction.FIC101" in devs
    assert "root.otsim.cpa.U300_AuxiliaryProduction.LIC202" in devs
    assert "root.otsim.cpa.U000_Unassigned.XYZ9" in devs
    assert all(b["data_types"] == ["DOUBLE"] and b["is_aligned"] is False for _, b in fake.calls)
    assert {b["measurements"][0] for _, b in fake.calls} >= {"PV", "SP", "OP", "MODE"}
    assert not any(m in str(b["measurements"]).lower() for _, b in fake.calls for m in ("quality", "value"))


def test_direct_devices_under_prefix(csv_file):
    spec = pl.build_specs(pl.load_loops(csv_file), 42, direct_percent=100)
    assert pl.device_path("root.traverse.ua.cpa", spec[0]) == "root.traverse.ua.cpa.FIC101"
    assert pl.device_path("root.traverse.ua.cpa", pl.build_specs(pl.load_loops(csv_file), 42, 0)[0]) == \
        "root.traverse.ua.cpa.U100_PowderProduction.FIC101"


def test_on_change_storage(csv_file):
    fake = FakeTablets()
    go(fake, csv_file)
    n_pv = len(next(iter(fake.series("PV").values())))
    n_sp = len(next(iter(fake.series("SP").values())))
    n_mode = len(next(iter(fake.series("MODE").values())))
    assert n_pv > 50_000                       # about every 1.5 s
    assert 1 <= n_sp < n_pv // 50 and 1 <= n_mode < 20
    for m in ("SP", "OP", "MODE"):             # no two consecutive equal values were stored
        v = [x for _, x in next(iter(fake.series(m).values()))]
        assert all(a != b for a, b in zip(v, v[1:]))


def test_jitter_bounds_and_gaps():
    out = pm.simulate_day(pl.LoopSpec("FIC1", "U", "flow"), DAY0, 1)
    ts = out["PV"][0]
    iv = [b - a for a, b in zip(ts, ts[1:])]
    normal = [i for i in iv if i < 3000]
    gaps = [i for i in iv if i >= 3000]
    assert all(pm.STEP_MS - pm.JITTER_MS <= i <= pm.STEP_MS + pm.JITTER_MS for i in normal)
    assert all(3800 <= g <= 4200 or 5800 <= g <= 6200 for g in gaps)
    assert 0 < len(gaps) < len(iv) * 0.02
    assert abs(statistics.mean(normal) - pm.STEP_MS) < 20
    assert 57000 < len(ts) < 58000


def test_determinism_and_seed():
    sp = pl.LoopSpec("FIC1", "U", "flow", "oscillating")
    assert pm.simulate_day(sp, DAY0, 7) == pm.simulate_day(sp, DAY0, 7)
    assert pm.simulate_day(sp, DAY0, 7) != pm.simulate_day(sp, DAY0, 8)
    # a day does not depend on the range it is asked for
    assert pm.simulate_day(sp, DAY0 + pm.DAY_MS, 7) == pm.simulate_day(sp, DAY0 + pm.DAY_MS, 7)


def test_type_mapping_and_dynamics():
    assert [pl.infer_type(x) for x in ("FIC101", "FC7", "LIC1", "PIC9", "TIC4", "AIC5", "123")] == \
        ["flow", "flow", "level", "pressure", "temperature", "generic", "generic"]
    assert pl.infer_type("AIC1", "LIC") == "level"          # registry type wins
    d = pm.TYPES
    assert d["flow"]["tau"] < d["pressure"]["tau"] < d["temperature"]["tau"]
    assert d["temperature"]["dead"] >= 30 and d["level"]["kind"] == "int"
    assert pm.dynamics("nonsense") is d["generic"]


def test_behaviours_show_in_the_data():
    def run(b, typ="flow"):
        return pm.simulate_day(pl.LoopSpec("FIC1", "U", typ, b), DAY0, 3)
    assert statistics.pstdev(run("frozen")["PV"][1]) == 0.0
    healthy_pv = run("healthy")["PV"][1]
    osc_pv = run("oscillating")["PV"][1]
    # 6.1c: healthy loops saturate at times and oscillating loops cycle (test_process_models.py has the detail)
    assert statistics.pstdev(osc_pv) > statistics.pstdev(healthy_pv)
    assert len(run("sluggish")["OP"][1]) < len(run("healthy")["OP"][1])
    assert len(run("stiction")["OP"][1]) > len(run("healthy")["OP"][1])
    for typ in ("flow", "pressure", "temperature", "level", "generic"):
        o = run("healthy", typ)
        assert min(o["OP"][1]) >= 0.0 and max(o["OP"][1]) <= 100.0
        lo, hi = pm.TYPES[typ]["lo"], pm.TYPES[typ]["hi"]
        assert lo - 1 <= min(o["PV"][1]) and max(o["PV"][1]) <= hi + 1


def test_behaviour_mix_over_fleet():
    ids = [f"FIC{i}" for i in range(161)]
    b = pl.assign_behaviours(ids, 42)
    counts = {k: list(b.values()).count(k) for k in pl.BEHAVIOURS}
    assert counts["frozen"] == 1 and counts["stiction"] == 2 and counts["oscillating"] == 6 and counts["sluggish"] == 6
    assert b == pl.assign_behaviours(ids, 42)
    assert pl.assign_behaviours(ids, 42, {"FIC3": "frozen"})["FIC3"] == "frozen"
    with pytest.raises(ValueError):
        pl.assign_behaviours(ids, 42, {"FIC3": "wobbly"})


def test_manual_mode_holds_op_and_codes_used():
    sp = pl.LoopSpec("FIC1", "U", "flow")
    for seed in range(40):
        out = pm.simulate_day(sp, DAY0, seed, {"AUT": 11.0, "MAN": 12.0, "CAS": 13.0})
        if 12.0 in out["MODE"][1]:
            break
    else:
        pytest.fail("no MAN episode in 40 days")
    assert set(out["MODE"][1]) <= {11.0, 12.0, 13.0}
    ts, v = out["MODE"]
    i = v.index(12.0)
    a, b = ts[i], ts[i + 1] if i + 1 < len(ts) else DAY0 + pm.DAY_MS
    held = [x for t, x in zip(*out["OP"]) if a < t < b]
    assert len(set(held)) <= 1


def test_hole_percent_and_ranges(csv_file):
    full, part = FakeTablets(), FakeTablets()
    go(full, csv_file)
    go(part, csv_file, "--hole-percent", "25")
    nf = len(next(iter(full.series("PV").values())))
    npart = len(next(iter(part.series("PV").values())))
    assert 0.65 < npart / nf < 0.85
    h0, h1 = DAY0 + 3_600_000, DAY0 + 7_200_000
    ranged = FakeTablets()
    go(ranged, csv_file, "--hole", s.iso(h0), s.iso(h1))
    pv = next(iter(ranged.series("PV").values()))
    assert pv and not any(h0 <= t < h1 for t, _ in pv)
    assert len(pv) < nf


def test_only_range_is_second_half_of_a_gap(csv_file):
    whole = FakeTablets()
    go(whole, csv_file)
    a, b = DAY0 + 6 * 3_600_000, DAY0 + 12 * 3_600_000
    only = FakeTablets()
    go(only, csv_file, "--only-range", s.iso(a), s.iso(b))
    pv = dict(next(iter(only.series("PV").values())))
    assert pv and all(a <= t < b for t in pv)
    ref = dict(next(iter(whole.series("PV").values())))
    assert all(ref[t] == v for t, v in pv.items())          # same data as the one-shot run


def test_ns_timestamps(csv_file):
    ms, ns = FakeTablets(), FakeTablets()
    go(ms, csv_file, hours=1)
    go(ns, csv_file, "--ns", hours=1)
    m = next(iter(ms.series("PV").values()))
    n = next(iter(ns.series("PV").values()))
    assert [t * 1_000_000 for t, _ in m] == [t for t, _ in n]


def test_root_refusal(csv_file):
    fake = FakeTablets()
    for bad in ("root.hdpev2.cpm", "root.hdpe.cpm", "root.site1.cpm", "root.traverse", "root.otsimx", "root.**",
                "root.traverse.ua.*", "root"):
        assert go(fake, csv_file, "--plant-prefix", bad) != 0, bad
    assert not fake.calls
    for ok in ("root.traverse.ua.cpa", "root.otsim.cpa", "root.otsim"):
        assert pl.check_prefix(ok), ok
    from writer import TabletWriter
    with pytest.raises(ValueError):
        TabletWriter(fake, True, threads=1).write("root.hdpev2.cpm.L1", "PV", [1], [1.0])
    assert not fake.calls


def test_execute_needs_lab_flag_and_dry_run_sends_nothing(csv_file, capsys):
    fake = FakeTablets()
    assert s.main([a for a in args(csv_file) if a != "--i-am-on-the-lab"], transport=fake) != 0
    dry = [a for a in args(csv_file) if a not in ("--execute", "--i-am-on-the-lab")]
    assert s.main(dry, transport=fake) == 0
    assert not fake.calls
    out = capsys.readouterr().out
    assert "root.otsim.cpa.U100_PowderProduction.FIC101.PV" in out and "first: (" in out and "points/s" in out


def test_loops_csv_required_and_unknown_loop(csv_file, capsys):
    a = [x for x in args(csv_file) if x not in ("--loops-csv", csv_file)]
    assert s.main(a, transport=FakeTablets()) != 0
    assert go(FakeTablets(), csv_file, loops="NOPE") != 0


def test_tablet_rows_batching_and_throughput(csv_file, capsys):
    fake = FakeTablets()
    go(fake, csv_file, "--tablet-rows", "10000")
    pv = [b for _, b in fake.calls if b["measurements"] == ["PV"]]
    assert len(pv) >= 6 and all(len(b["timestamps"]) <= 10000 for b in pv)
    assert len(pv[0]["timestamps"]) == len(pv[0]["values"][0])
    assert "points/s" in capsys.readouterr().out


def test_mqtt_mapping_fcs_cls(csv_file, tmp_path):
    sp = {x.loop_id: x for x in pl.build_specs(pl.load_loops(csv_file), 42, 0)}
    assert (sp["FIC101"].fcs, sp["FIC101"].cls) == ("FCS0101", "Flow")
    assert (sp["LIC202"].fcs, sp["LIC202"].cls) == ("LIC202", "Level")      # default: fcs = loop, cls from the type
    assert sp["XYZ9"].cls == "Flow"
    fc = tmp_path / "fcs.csv"
    fc.write_text("loop_id,fcs\nLIC202,FCS0202\n")
    fake = FakeTablets()
    assert go(fake, csv_file, "--fcs-csv", str(fc), hours=1, loops="LIC202") == 0


def test_generator_chunking_is_irrelevant():
    from signal_api import generate
    sp = pl.LoopSpec("FIC1", "U", "flow", "healthy")
    a, b = DAY0 + 20 * 3_600_000, DAY0 + 30 * 3_600_000          # crosses midnight
    whole = list(generate(sp, 9, a, b))
    for cuts in ([a + 1_234_567, a + 7_000_001], [DAY0 + pm.DAY_MS, b - 5], [a + 1, a + 2, a + 3]):
        pts = [a] + cuts + [b]
        parts = [x for lo, hi in zip(pts, pts[1:]) for x in generate(sp, 9, lo, hi)]
        assert parts == whole
    assert whole == sorted(whole, key=lambda x: x[0])
    assert {p for _, p, _ in whole} >= {"PV", "SP", "OP", "MODE"}
    raw = list(generate(sp, 9, a, a + 3_600_000, on_change=False))
    assert sum(1 for _, p, _ in raw if p == "SP") == sum(1 for _, p, _ in raw if p == "PV")
    # history written through the seeder equals the generator (what a real-time publisher will send)
    fake = FakeTablets()
    s.main(["--layout", "synthetic", "--loops-csv", _csv(sp), "--loops", "FIC1", "--from", s.iso(a), "--to", s.iso(b),
            "--execute", "--i-am-on-the-lab", "--http-threads", "1", "--seed", "9", "--direct-percent", "0"],
           transport=fake)
    assert [x for x in whole if x[1] == "PV"] == [(t, "PV", v) for t, v in next(iter(fake.series("PV").values()))]


def _csv(spec):
    import tempfile
    f = tempfile.NamedTemporaryFile("w", suffix=".csv", delete=False)
    f.write(f"loop_id,unit,type\n{spec.loop_id},{spec.unit},{spec.loop_type}\n")
    f.close()
    return f.name
