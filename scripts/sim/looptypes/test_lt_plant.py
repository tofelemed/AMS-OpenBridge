"""Offline checks of the test plant's CENTUM behaviour and the PRM feed rules (LAB ONLY). python -m unittest test_lt_plant"""
import json
import unittest

from lt_plant import Plant
from lt_scenarios import BY_NAME, SCENARIOS
import prm_sim


def run(plant, seconds, dt=0.25):
    for _ in range(int(seconds / dt)):
        plant.step(dt)


class CascadeModes(unittest.TestCase):
    def setUp(self):
        self.p = Plant()
        self.p.settle(600)
        self.m, self.s = self.p["LT_TIC10101"], self.p["LT_FIC10102"]

    def test_closed_cascade_slave_sp_follows_master_output(self):
        run(self.p, 30)
        self.assertEqual((self.m.mode, self.s.mode), ("AUT", "CAS"))
        self.assertAlmostEqual(self.s.sp, self.m.op, delta=0.5)

    def test_slave_leaves_cas_master_goes_iman_and_tracks_slave_sp(self):
        for word in ("AUT", "MAN"):
            self.s.set_mode(word)
            run(self.p, 20)
            self.assertEqual(self.m.mode, "IMAN")
            self.assertAlmostEqual(self.m.op, self.s.sp, delta=0.01)
            self.assertEqual(self.m.signals()["MODE"][0], 4.0)

    def test_return_to_cas_is_bumpless_and_master_back_in_aut(self):
        self.s.set_mode("AUT")
        run(self.p, 60)
        sp_before = self.s.sp
        self.s.set_mode("CAS")
        run(self.p, 0.25)
        self.assertEqual(self.m.mode, "AUT")
        self.assertAlmostEqual(self.s.sp, sp_before, delta=1.0)

    def test_master_man_slave_follows_operator(self):
        self.m.set_mode("MAN")
        self.m.op_manual += 5.0
        run(self.p, 5)
        self.assertEqual((self.m.mode, self.s.mode), ("MAN", "CAS"))
        self.assertAlmostEqual(self.s.sp, self.m.op, delta=0.01)


class Scenarios(unittest.TestCase):
    def test_every_scenario_runs_and_has_phase1_expectation(self):
        for sc in SCENARIOS:
            p = Plant()
            p.settle(120)
            for at, fn in sc.events:
                fn(p)
            run(p, 30)
            self.assertIn("P1", sc.expected, sc.name)

    def test_cascade_slave_sticky_valve_lags_its_output(self):
        """CHG-274: the sticking slave valve is a fair test - its position sticks and lags the output (the old model never
        lagged it by more than the band), so the positioner reading and the slave's cycle can show it."""
        p = Plant()
        p.settle(600)
        BY_NAME["cascade-slave-sticky"].events[0][1](p)
        s = p["LT_FIC10102"]
        lags, n = 0, 0
        for _ in range(int(1800 / 0.25)):
            p.step(0.25)
            n += 1
            if abs(s.valve.position - s.op) > 5.0:
                lags += 1
        self.assertGreater(lags / n, 0.10)

    def test_override_constraint_hands_over_to_pressure(self):
        p = Plant()
        p.settle(600)
        BY_NAME["override-constraint"].events[0][1](p)
        run(p, 300)
        self.assertEqual(p.selected, "LT_PIC10601")


class PrmFeed(unittest.TestCase):
    def test_timeline_rules(self):
        rows = []
        feed = prm_sim.Feed(rows.append, "fast", 10)
        for changes in prm_sim.TIMELINE:
            feed.export(changes)
        tags = [r["data"]["tag_name"] for r in rows]
        ids = [r["data"]["event_id"] for r in rows]
        self.assertNotIn(prm_sim.NEVER_REPORTS, tags)
        self.assertIn(prm_sim.UNKNOWN_TAG, tags)
        self.assertEqual(len(ids) - len(set(ids)), 1)                      # exactly one duplicate event_id
        codes = [(r["data"]["tag_name"], r["data"]["fault_code"]) for r in rows]
        self.assertLess(codes.index(("LT_FT10403", 30)), codes.index(("LT_FT10403", 50)))
        comm = next(r for r in rows if r["data"]["fault_code"] == 30)["data"]
        self.assertEqual(comm["ne107_category"], "F")
        self.assertTrue(comm["ts_start"].endswith("Z"))
        self.assertEqual((comm["ts_end"], comm["active_flag"]), ("", False))
        json.dumps(rows)

    def test_change_only(self):
        rows = []
        feed = prm_sim.Feed(rows.append, "fast", 10)
        feed.export([("LT_FT10102", "OK")])
        feed.export([("LT_FT10102", "OK")])
        self.assertEqual(len(rows), 1)


if __name__ == "__main__":
    unittest.main()
