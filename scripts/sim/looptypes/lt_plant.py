"""Loop-types lab test plant: the loops and how they are wired (LAB ONLY).

One loop of every structure type plus two standalone loops, every tag prefixed LT_ so it never mixes with a real loop.
All loops sit in hdpe / section_100 / u1001_polymerization_reactor_1 (an existing unit of the lab asset model).

CENTUM behaviour that matters for the loop-types work (docs/next-release/loop-types-centum-mode-logic.md):
  * a cascade master's output range = the slave's SP range, so slave SP % = master OP %;
  * when the slave leaves CAS the master drops to IMAN by itself and its output tracks the slave SP (bumpless return);
  * a loop put in AUT from CAS keeps the last cascade SP as its local SP; a loop put in MAN holds its last output.
"""
from __future__ import annotations

import math
import random
import zlib

from lt_common import mode_value
from lt_models import Disturbance, Fopdt, Integrating, Pid, Transmitter, Valve, clamp

LOCATION = {"site": "hdpe", "area": "section_100", "unit": "u1001_polymerization_reactor_1"}
AUTOMATIC = ("AUT", "CAS", "RCAS")


class Loop:
    def __init__(self, tag, fcs, cls, loop_type, unit, lo, hi, sp_eu, desc, structure, role, normal_mode,
                 pid=None, has_vp=False, valve=None, monitored=True):
        self.tag, self.fcs, self.cls, self.loop_type = tag, fcs, cls, loop_type
        self.unit, self.lo, self.hi, self.desc = unit, lo, hi, desc
        self.structure, self.role, self.normal_mode = structure, role, normal_mode
        self.pid, self.has_vp, self.valve, self.monitored = pid, has_vp, valve, monitored
        self.tx = Transmitter(noise=0.12, rng=random.Random(zlib.crc32(tag.encode())))
        self.mode_set = normal_mode          # the operator's mode
        self.mode = normal_mode              # the actual mode (a master can be forced to IMAN)
        self.sp = self.to_pct(sp_eu)         # working SP, %
        self.sp_local = self.sp
        self.op = 50.0
        self.op_manual = 50.0
        self.pv = self.sp                    # measured PV, %
        self.extra: dict = {}                # opt-in Phase 5 leaves (VPB, SEL, ...)

    def to_pct(self, eu: float) -> float:
        return (eu - self.lo) / (self.hi - self.lo) * 100.0

    def to_eu(self, pct: float) -> float:
        return self.lo + pct / 100.0 * (self.hi - self.lo)

    def set_mode(self, word: str):
        """The operator changes the mode (CENTUM transition rules for SP and output)."""
        if word == "AUT" and self.mode in ("CAS", "RCAS"):
            self.sp_local = self.sp
        if word == "MAN":
            self.op_manual = self.op
        if word not in AUTOMATIC and self.pid:
            self.pid.reset()
        self.mode_set = word

    def control(self, dt: float, cas_sp: float | None = None, track_op: float | None = None):
        """One scan of the block: SP selection by mode, then the output."""
        if self.mode == "IMAN":
            self.op = clamp(track_op if track_op is not None else self.op)
            self.op_manual = self.op
            if self.pid:
                self.pid.reset()
            return self.op
        if self.mode == "CAS" and cas_sp is not None:
            self.sp = clamp(cas_sp)
        elif self.mode == "AUT":
            self.sp = self.sp_local
        if self.mode == "MAN" or self.pid is None:
            self.op = self.op_manual
            return self.op
        self.op = self.pid.step(dt, self.sp, self.pv, self.op)
        return self.op

    def measure(self, true_pct: float):
        self.pv = self.tx.read(true_pct)

    def signals(self) -> dict:
        """What the gateway publishes for this loop: {leaf: (value, unit, quality)}."""
        out = {
            "PV": (round(self.to_eu(self.pv), 4), self.unit, self.tx.quality),
            "SP": (round(self.to_eu(self.sp), 4), self.unit, "GOOD"),
            "OP": (round(self.op, 3), "%", "GOOD"),
            "MODE": (mode_value(self.mode), "", "GOOD"),
        }
        if self.has_vp and self.valve is not None:
            out["VP"] = (round(self.valve.position, 3), "%", "GOOD")
        return out


class ResetFeedbackPi:
    """Positional PI with external reset feedback, as an override selector needs: the integral works on the SELECTED
    output, so an unselected controller sits a proportional step away instead of winding up."""

    def __init__(self, pb: float, ti: float, direct: bool, r0: float = 50.0):
        self.kc, self.ti, self.direct, self.r = 100.0 / pb, ti, direct, r0

    def output(self, sp: float, pv: float) -> float:
        e = (pv - sp) if self.direct else (sp - pv)
        return clamp(self.kc * e + self.r)

    def feedback(self, dt: float, selected: float):
        self.r += (selected - self.r) * min(1.0, dt / self.ti)


class Plant:
    """The whole test plant. step(dt) is one controller scan of every loop, in the order the DCS would run them."""

    def __init__(self, seed: int = 260):
        rng = random.Random(seed)
        self.t = 0.0
        self.ext_sp_steps = 0.0          # extra % on the hydrogen external SP (scenario)
        self.ratio = 0.08                # butene / ethylene, t/h per t/h
        self.ff_enabled = True
        self.loops: dict[str, Loop] = {}
        L = self._add

        # ── standalone ──
        L(Loop("LT_FIC10302", "FCS0101", "Flow", "FIC", "m3/h", 0, 60, 30, "Hexane feed flow", None, None, "AUT",
               Pid(160, 5), has_vp=True, valve=Valve(1.2)))
        L(Loop("LT_LIC30101", "FCS0102", "Level", "LIC", "%", 0, 100, 50, "Flash drum level", None, None, "AUT",
               Pid(100, 600, direct=True), valve=Valve(2.0)))
        # ── cascade: reactor temperature -> cooling water flow (like TIC10101 -> TIC10102) ──
        L(Loop("LT_TIC10101", "FCS0101", "Temperature", "TIC", "degC", 0, 150, 85, "Reactor 1 temperature",
               "CASCADE", "MASTER", "AUT", Pid(25, 100, direct=True)))
        L(Loop("LT_FIC10102", "FCS0101", "Flow", "FIC", "m3/h", 0, 200, 117, "Reactor 1 cooling water flow",
               "CASCADE", "SLAVE", "CAS", Pid(150, 5), has_vp=True, valve=Valve(1.5)))
        # ── slave with an outside setpoint (no master loop), like the hydrogen feeds ──
        L(Loop("LT_FIC10405", "FCS0101", "Flow", "FIC", "kg/h", 0, 50, 20, "Hydrogen feed to reactor 1", None, None,
               "CAS", Pid(200, 4), valve=Valve(1.0)))
        # ── ratio: ethylene (wild) -> butene ──
        L(Loop("LT_FIC10401", "FCS0101", "Flow", "FIC", "t/h", 0, 40, 20, "Ethylene feed to reactor 1 (wild flow)",
               "RATIO", "WILD_FLOW", "AUT", Pid(160, 6), has_vp=True, valve=Valve(1.5)))
        L(Loop("LT_FIC10403", "FCS0101", "Flow", "FIC", "t/h", 0, 4, 1.6, "Butene feed to reactor 1 (ratio)",
               "RATIO", "RATIO_SLAVE", "CAS", Pid(180, 5), valve=Valve(1.2)))
        # ── split range: one pressure controller, valve A (gas in) and valve B (vent) ──
        L(Loop("LT_PIC30320", "FCS0102", "Pressure", "PIC", "barg", 0, 10, 6, "Degasser pressure (split range)",
               "SPLIT_RANGE", "MASTER", "AUT", Pid(120, 30)))
        L(Loop("LT_PV30320A", "FCS0102", "Pressure", "PIC", "%", 0, 100, 0, "Degasser pressure valve A (gas in)",
               "SPLIT_RANGE", "VALVE_A", "CAS", None, valve=Valve(2.0, 20.0), monitored=False))
        L(Loop("LT_PV30320B", "FCS0102", "Pressure", "PIC", "%", 0, 100, 0, "Degasser pressure valve B (vent)",
               "SPLIT_RANGE", "VALVE_B", "CAS", None, valve=Valve(2.0, 0.0), monitored=False))
        # ── override: compressor flow, low-selected against a suction-pressure limit ──
        L(Loop("LT_FIC10601", "FCS0101", "Flow", "FIC", "t/h", 0, 100, 50, "Recycle gas flow (override candidate)",
               "OVERRIDE", "CANDIDATE", "AUT", None, has_vp=True, valve=Valve(1.5)))
        L(Loop("LT_PIC10601", "FCS0101", "Pressure", "PIC", "barg", 0, 10, 3, "Recycle gas suction pressure limit",
               "OVERRIDE", "CANDIDATE", "AUT", None))
        # ── feedforward: feed flow -> reactor jacket temperature ──
        L(Loop("LT_FIC10501", "FCS0101", "Flow", "FIC", "t/h", 0, 80, 40, "Slurry feed flow (feedforward input)",
               "FEEDFORWARD", "FF_INPUT", "AUT", Pid(160, 6), valve=Valve(1.5)))
        L(Loop("LT_TIC10501", "FCS0101", "Temperature", "TIC", "degC", 0, 200, 120, "Slurry heater outlet temperature",
               "FEEDFORWARD", "SLAVE", "AUT", Pid(60, 70), has_vp=True, valve=Valve(2.0)))

        # processes (true values in % of span)
        self.proc = {
            "LT_FIC10302": Fopdt(0.9, 3.0, 1.0, 2.0), "LT_LIC30101": Integrating(0.004, 2.0, 50.0),
            "LT_TIC10101": Fopdt(-0.4, 90.0, 10.0, 80.0, 58.3), "LT_FIC10102": Fopdt(0.95, 3.0, 1.0, 0.0, 61.0),
            "LT_FIC10405": Fopdt(0.95, 2.0, 0.5, 0.0), "LT_FIC10401": Fopdt(0.95, 4.0, 1.0, 0.0),
            "LT_FIC10403": Fopdt(0.95, 3.0, 1.0, 0.0), "LT_PIC30320": Fopdt(0.5, 20.0, 2.0, 30.0, 60.0),
            "LT_FIC10601": Fopdt(0.95, 3.0, 1.0, 0.0), "LT_PIC10601": Fopdt(-0.4, 25.0, 3.0, 65.0, 50.0),
            "LT_FIC10501": Fopdt(0.95, 4.0, 1.0, 0.0), "LT_TIC10501": Fopdt(0.6, 60.0, 8.0, 30.0, 50.0),
        }
        self.dist = {tag: Disturbance(s, tau, random.Random(rng.random()))
                     for tag, s, tau in (("LT_FIC10302", 1.0, 60), ("LT_LIC30101", 3.0, 200), ("LT_TIC10101", 1.5, 300),
                                         ("LT_FIC10102", 0.8, 40), ("LT_FIC10405", 0.6, 60), ("LT_FIC10401", 0.8, 60),
                                         ("LT_FIC10403", 0.5, 60), ("LT_PIC30320", 1.0, 120), ("LT_FIC10601", 0.8, 60),
                                         ("LT_PIC10601", 0.5, 120), ("LT_FIC10501", 0.8, 80), ("LT_TIC10501", 0.8, 200))}
        self.sel_pi = {"LT_FIC10601": ResetFeedbackPi(160, 6, direct=False),
                       "LT_PIC10601": ResetFeedbackPi(50, 40, direct=True)}
        self.selected = "LT_FIC10601"
        self.ff_fb = 50.0                # feedback part of the feedforward temperature output
        for tag, lp in self.loops.items():
            if tag in self.proc:
                lp.pv = self.proc[tag].y
            lp.op = lp.op_manual = lp.valve.position if lp.valve else 50.0

    def _add(self, loop: Loop):
        self.loops[loop.tag] = loop

    def __getitem__(self, tag: str) -> Loop:
        return self.loops[tag]

    # ── one scan ─────────────────────────────────────────────────────────────
    def step(self, dt: float):
        self.t += dt
        d = {tag: dist.step(dt) for tag, dist in self.dist.items()}
        lp = self.loops
        for loop in lp.values():
            loop.mode = loop.mode_set

        # standalone
        self._valve_loop("LT_FIC10302", dt, d)
        lv = lp["LT_LIC30101"]
        lv.control(dt)
        lv.valve.step(dt, lv.op)
        lv.measure(self.proc["LT_LIC30101"].step(dt, lv.valve.flow(), d["LT_LIC30101"]))

        # cascade: the slave's mode decides; master IMAN tracks the slave SP when the slave is not in CAS
        m, s = lp["LT_TIC10101"], lp["LT_FIC10102"]
        if s.mode not in ("CAS", "RCAS") and m.mode_set != "O/S":
            m.mode = "IMAN"
        m.control(dt, track_op=s.sp)
        self._valve_loop("LT_FIC10102", dt, d, cas_sp=m.op)
        m.measure(self.proc["LT_TIC10101"].step(dt, self.proc["LT_FIC10102"].y, d["LT_TIC10101"]))

        # outside setpoint (analyser / ratio block not in the loop list): slow wander plus scenario steps
        ext = 40.0 * (1.0 + 0.08 * math.sin(2 * math.pi * self.t / 900.0)) + self.ext_sp_steps
        self._valve_loop("LT_FIC10405", dt, d, cas_sp=ext)

        # ratio: butene SP = ratio x measured ethylene flow (in the slave's units)
        w, r = lp["LT_FIC10401"], lp["LT_FIC10403"]
        self._valve_loop("LT_FIC10401", dt, d)
        self._valve_loop("LT_FIC10403", dt, d, cas_sp=r.to_pct(self.ratio * w.to_eu(w.pv)))

        self._split_range(dt, d)
        self._override(dt, d)
        self._feedforward(dt, d)

    def _valve_loop(self, tag, dt, d, cas_sp=None):
        loop = self.loops[tag]
        loop.control(dt, cas_sp=cas_sp)
        loop.valve.step(dt, loop.op)
        loop.measure(self.proc[tag].step(dt, loop.valve.flow(), d.get(tag, 0.0)))

    def _split_range(self, dt, d):
        c, a, b = self.loops["LT_PIC30320"], self.loops["LT_PV30320A"], self.loops["LT_PV30320B"]
        c.control(dt)
        # OP 0-50 % opens the vent (B) from 100 to 0 %, OP 50-100 % opens the gas inlet (A) from 0 to 100 %
        demand_b = clamp((50.0 - c.op) * 2.0)
        demand_a = clamp((c.op - 50.0) * 2.0)
        for blk, dem in ((a, demand_a), (b, demand_b)):
            blk.sp = blk.op = blk.op_manual = dem      # the valve block in CAS takes the split output as its SP / output
            blk.valve.step(dt, dem)
            blk.pv = blk.valve.position                # the block's PV is the measured valve position
        u_eff = 50.0 + (a.valve.flow() - b.valve.flow()) / 2.0
        c.measure(self.proc["LT_PIC30320"].step(dt, u_eff, d["LT_PIC30320"]))
        c.extra["VPB"] = (round(b.valve.position, 3), "%", "GOOD")

    def _override(self, dt, d):
        f, p = self.loops["LT_FIC10601"], self.loops["LT_PIC10601"]
        for loop in (f, p):
            loop.sp = loop.sp_local
        out = {tag: self.sel_pi[tag].output(lp.sp, lp.pv) for tag, lp in (("LT_FIC10601", f), ("LT_PIC10601", p))}
        if f.mode == "MAN":
            out["LT_FIC10601"] = f.op_manual
        self.selected = min(out, key=out.get)
        chosen = out[self.selected]
        for tag, pi in self.sel_pi.items():
            pi.feedback(dt, chosen)
            self.loops[tag].op = out[tag]
            self.loops[tag].extra["SEL"] = (1.0 if tag == self.selected else 0.0, "", "GOOD")
        f.valve.step(dt, chosen)
        flow = self.proc["LT_FIC10601"].step(dt, f.valve.flow(), d["LT_FIC10601"])
        f.measure(flow)
        p.measure(self.proc["LT_PIC10601"].step(dt, flow, d["LT_PIC10601"]))

    def _feedforward(self, dt, d):
        q, t = self.loops["LT_FIC10501"], self.loops["LT_TIC10501"]
        self._valve_loop("LT_FIC10501", dt, d)
        ff = (0.5 / 0.6) * (q.pv - 50.0) if self.ff_enabled else 0.0
        if t.mode in AUTOMATIC:
            t.sp = t.sp_local
            self.ff_fb = t.pid.step(dt, t.sp, t.pv, self.ff_fb)
            t.op = clamp(self.ff_fb + ff)
        else:
            t.op = t.op_manual
            self.ff_fb = clamp(t.op - ff)
            t.pid.reset()
        t.extra["FF"] = (round(ff, 3), "%", "GOOD")
        t.valve.step(dt, t.op)
        # more feed cools the outlet: the load enters through the same dynamics as the steam valve
        load = -0.5 * (self.proc["LT_FIC10501"].y - 50.0) + d["LT_TIC10501"]
        t.measure(self.proc["LT_TIC10501"].step(dt, t.valve.flow(), load))

    # ── helpers ──────────────────────────────────────────────────────────────
    def settle(self, seconds: float = 900.0, dt: float = 0.25):
        """Run silently so every loop starts the scenario from its steady state."""
        for _ in range(int(seconds / dt)):
            self.step(dt)

    def snapshot(self) -> dict:
        return {tag: {"pv": round(lp.to_eu(lp.pv), 3), "sp": round(lp.to_eu(lp.sp), 3), "op": round(lp.op, 2),
                      "mode": lp.mode, "vp": round(lp.valve.position, 2) if lp.valve else None}
                for tag, lp in self.loops.items()}
