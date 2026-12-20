"""Loop-types lab test plant: the scripted scenarios (plan section 7) and what CPA must show for each (LAB ONLY).

Every scenario runs the WHOLE plant; only the loops it names change, after a lead-in (`lead_s`) of normal operation so
the change itself is in the data. Expected results are per phase:
  P1  Phase 1, structure foundation (built): modes and structure reach the engine, no judgement changes
  P2  Phase 2, gates and verdict by role        P3  Phase 3, System Response
  P4  Phase 4, KPIs, events, recalculation, replay
  P5  Phase 5, ratio / split range / override / feedforward     H2  Phase H2, instrument health in the engine
A phase not listed for a scenario has nothing new to show for it.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Callable

SAME_AS_TODAY = "Results identical to today (compare with the run before the change)"
P1_CASCADE = "MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today"


@dataclass
class Scenario:
    name: str
    group: str
    title: str
    minutes: float
    loops: tuple
    events: list = field(default_factory=list)      # [(seconds after start, fn(plant))]
    expected: dict = field(default_factory=dict)    # phase -> plain sentence
    lead_s: float = 60.0


# ── event helpers (each returns fn(plant)) ───────────────────────────────────

def mode(tag, word) -> Callable:
    return lambda p: p[tag].set_mode(word)


def sp(tag, eu) -> Callable:
    def f(p):
        lp = p[tag]
        lp.sp_local = lp.to_pct(eu)
    return f


def stiction(tag, band, slip, jump=0.0) -> Callable:
    """jump > 0: the stick-slip model (VP sticks and lags OP by band - jump .. band, CHG-274); 0: the old slip-past model."""
    def f(p):
        p[tag].valve.stick_band, p[tag].valve.slip, p[tag].valve.jump = band, slip, jump
    return f


def stuck(tag) -> Callable:
    return lambda p: setattr(p[tag].valve, "stuck", True)


def capacity(tag, cap) -> Callable:
    return lambda p: setattr(p[tag].valve, "capacity", cap)


def retune(tag, pb, ti) -> Callable:
    return lambda p: p[tag].pid.retune(pb, ti)


def slow_process(tag, tau, dead) -> Callable:
    return lambda p: p.proc[tag].set_dynamics(tau, dead)


def tx_fail(tag) -> Callable:
    return lambda p: setattr(p[tag].tx, "failed", True)


def load(tag, pct) -> Callable:
    return lambda p: setattr(p.dist[tag], "offset", pct)


def calm(tag, sigma) -> Callable:
    """Smaller random load on one loop (its current deviation scaled with it), so a step can settle between steps."""
    def f(p):
        d = p.dist[tag]
        d.x = d.x * sigma / d.sigma if d.sigma else 0.0
        d.sigma = sigma
    return f


def plant_attr(name, value) -> Callable:
    return lambda p: setattr(p, name, value)


# ── the scenarios ────────────────────────────────────────────────────────────

def _cascade(name, title, events, p2, p3=None, p4=None, h2=None, minutes=10.0, p1=P1_CASCADE):
    exp = {"P1": p1, "P2": p2}
    if p3:
        exp["P3"] = p3
    exp["P4"] = p4 or "The pair counts once in KPIs and Loop Events; drill-downs list both loops"
    if h2:
        exp["H2"] = h2
    return Scenario(name, "cascade", title, minutes, ("LT_TIC10101", "LT_FIC10102"), events, exp)


M, S = "LT_TIC10101", "LT_FIC10102"
# master set-point steps (degC) so System Response has outer events to model (Phase 3)
MASTER_STEPS = [(240, sp(M, 92)), (720, sp(M, 85)), (1200, sp(M, 90))]
SCENARIOS = [
    Scenario("baseline", "plant", "Every loop in its normal mode, healthy", 15.0, (), [],
             {"P1": "All 14 LT_ loops deliver samples every grid step; modes match the normal modes",
              "P2": "Cascade closed; no findings caused by structure"}),
    # standalone (today's scenarios: the parity reference)
    Scenario("standalone-steady", "standalone", "Two standalone loops, healthy", 10.0, ("LT_FIC10302", "LT_LIC30101"), [],
             {"P1": SAME_AS_TODAY, "P2": SAME_AS_TODAY, "P3": SAME_AS_TODAY, "P4": SAME_AS_TODAY}),
    Scenario("standalone-sp-step", "standalone", "Set point steps on the standalone flow and level loops", 12.0,
             ("LT_FIC10302", "LT_LIC30101"),
             [(60, sp("LT_FIC10302", 36)), (60, sp("LT_LIC30101", 60)), (360, sp("LT_FIC10302", 30)), (360, sp("LT_LIC30101", 50))],
             {"P1": SAME_AS_TODAY, "P3": "Servo events captured as today", "P4": SAME_AS_TODAY}),
    Scenario("standalone-valve-sticky", "standalone", "Sticking valve on the standalone flow loop", 15.0, ("LT_FIC10302",),
             [(60, stiction("LT_FIC10302", 3.0, 1.5))],
             {"P1": SAME_AS_TODAY, "P2": "Valve finding exactly as today", "P4": SAME_AS_TODAY}),
    # cascade
    _cascade("cascade-closed", "Cascade closed, healthy (slave CAS, master AUT)", [],
             "Cascade state Closed; both loops judged; no pair findings"),
    _cascade("cascade-sp-steps", "Cascade closed, healthy; master set-point steps at 4, 12 and 20 min (System Response)",
             [(0, calm(M, 0.3)), (0, calm(S, 0.3))] + MASTER_STEPS,
             "Cascade state Closed. Lab 20 Dec: the step sequence itself reads as a shared cycle - candidate "
             "MASTER_TUNING_OR_DISTURBANCE, unresolved (SME question: should servo steps count as a cycle?)",
             p3="Master set-point steps give outer events (path SLAVE_SP_TO_PV) with both modes stored; slave events inner; "
                "pair record with the speed ratio from the two models well above 3 (GET /structures/{id}/response); load calmed "
                "so each step settles within its 8 min (lab run 7)", minutes=30.0),
    _cascade("cascade-open", "Slave put in AUT: cascade open, master drops to IMAN and tracks the slave SP",
             [(60, mode(S, "AUT"))],
             "Cascade state Open; master 'waiting for slave' (not judged); slave 'not in normal mode'",
             p3="A master event open at the change is censored CASCADE_NOT_CLOSED; no master events while open; the slave is "
                "captured in AUT as before, its events store partner mode IMAN",
             p4="R02 D (no required duty declared, D10): the Cascade open KPI shows the known closed time, measured = false, "
                "the cascade is not counted open; one event for the pair, not two",
             p1="Slave MODE 1, master MODE 4 from the change; master OP equals the slave SP (in %); results as today"),
    _cascade("cascade-slave-man", "Slave put in MAN: cascade open, one problem (the slave's)",
             [(60, mode(S, "MAN"))],
             "Cascade state 'Open, slave in manual'; one problem, the slave's; master not blamed",
             p3="No response events on either loop while the slave is in MAN (master not closed, slave not automatic)",
             p1="Slave MODE 2, master MODE 4 from the change; results as today"),
    _cascade("cascade-master-man", "Master put in MAN, slave stays in CAS and follows the operator's value",
             [(60, mode(M, "MAN")), (240, lambda p: setattr(p[M], "op_manual", p[M].op + 5.0))],
             "Cascade state 'Master in manual'; slave judged as following; master shown as in manual",
             p3="No master events (not in automatic); the slave's set-point step at 4 min is a CASCADE_SP_STEP (reference "
                "REMOTE, partner mode MAN)",
             p1="Master MODE 2, slave MODE 3; slave SP steps with the operator's output at 4 min; results as today"),
    _cascade("cascade-slave-sticky", "Sticking slave valve (stick-slip: sticks 8 %, jumps 3 %; VP lags OP)",
             [(60, stiction(S, 8.0, 0.0, jump=3.0))],
             "Cause SLAVE_VALVE from valve-position evidence (slave VP VP_NOT_FOLLOWING; R02: a shape alone is only a "
             "candidate), counted on the slave, master affected; the problem counted once",
             p4="One event on the slave, linked to the master; KPI counts one problem", minutes=15.0),
    _cascade("cascade-slave-at-limit", "Slave valve at its limit (cooling water supply drops, slave OP pinned at 100 %)",
             [(60, capacity(S, 0.55))],
             "R02: observations SLAVE_AT_LIMIT (+ SLAVE_NOT_FOLLOWING); cause code SLAVE_LIMITED_OR_NOT_FOLLOWING with "
             "unresolved = true and candidate causes (supply / capacity, upstream demand, valve, slave tuning); counted on "
             "the slave; master affected, not blamed for tuning"),
    _cascade("cascade-master-tuning", "Master badly tuned (oscillates), slave follows well",
             [(60, retune(M, 5.0, 25.0))],
             "Cause MASTER_TUNING_OR_DISTURBANCE counted on the master (master swing drives the slave to its limit, "
             "CHG-275); R02: unresolved, candidates MASTER_TUNING / SHARED_DISTURBANCE; slave not blamed", minutes=20.0,
             p3="Outer model shows the oscillation; inner model unchanged"),
    _cascade("cascade-speed-close", "Slave too slow: speed ratio master / slave at or below 3",
             [(60, slow_process(S, 30.0, 6.0)), (60, retune(S, 120.0, 35.0))] + MASTER_STEPS,
             "R02 M1: TOO_CLOSE_IN_SPEED only from two VALIDATED identified models; the simulator sends no integral time, "
             "so the speed ratio is UNAVAILABLE (MASTER_TI_MISSING_OR_ZERO), not a fault - no speed cause", minutes=20.0,
             p3="Speed ratio from the inner and outer models <= 3"),
    _cascade("cascade-slave-tx-failed", "Slave PV transmitter failed (value frozen, quality BAD)",
             [(60, tx_fail(S))],
             "Cause INSTRUMENT on the slave (instrument_loop_ids = slave), counted on the slave; R02 H1: only the checks "
             "using the slave PV are inhibited (inhibited_checks); no tuning or valve cause on either loop",
             h2="Instrument cause on the slave (with PRM device LT_FT10102 in F); master 'limited'",
             p1="Slave PV quality BAD and frozen from the change; results as today (data-quality exclusion)"),
    # slave whose SP comes from outside (normal mode CAS, no master loop)
    Scenario("extsp-normal", "external-sp", "Hydrogen feed in CAS following an outside set point", 10.0, ("LT_FIC10405",), [],
             {"P1": "MODE 3 (CAS); normalMode CAS on the sample; no memberships",
              "P2": "Judged as a single loop; CAS counts as normal operation; no pair judgement"}),
    Scenario("extsp-operator-aut", "external-sp", "Operator takes the hydrogen feed set point over (AUT)", 10.0,
             ("LT_FIC10405",), [(60, mode("LT_FIC10405", "AUT"))],
             {"P1": "MODE 1 from the change; results as today",
              "P2": "'Not in normal mode' (normal is CAS); no pair claim",
              "P4": "Off-normal time counted for this loop only"}),
    # ratio
    Scenario("ratio-normal", "ratio", "Butene follows ethylene at ratio 0.08", 10.0, ("LT_FIC10401", "LT_FIC10403"),
             [(60, sp("LT_FIC10401", 24)), (300, sp("LT_FIC10401", 20))],
             {"P1": "Wild flow MODE 1, ratio slave MODE 3; ratio structure PROPOSED only (not sent to the engine)",
              "P5": "Ratio slave judged on following the ratio (ratio_error_state OK; R02: needs ratioBasis + ratioBias, "
                    "else basis_state NOT_DECLARED and no ratio claim); wild flow judged as a single loop"}),
    Scenario("ratio-wild-near-zero", "ratio", "Wild flow (ethylene) cut to near zero", 10.0, ("LT_FIC10401", "LT_FIC10403"),
             [(60, sp("LT_FIC10401", 0.4))],
             {"P1": "Ratio slave SP falls to about 0.03 t/h; results as today",
              "P5": "No ratio-error finding while the wild flow is near zero (RATIO_NOT_EVALUABLE_LOW_WILD_FLOW)"}),
    # split range
    Scenario("split-normal", "split-range", "Pressure on valve A (gas in), vent B closed", 10.0,
             ("LT_PIC30320", "LT_PV30320A", "LT_PV30320B"), [],
             {"P1": "Controller and both valve blocks (MODE 3) deliver; split structure PROPOSED only",
              "P5": "Controller judged; per-valve checks on A (valve A from its member loop, VP_FOLLOWS)"}),
    Scenario("split-at-split-point", "split-range", "Controller output sits at the split point (50 %)", 12.0,
             ("LT_PIC30320", "LT_PV30320A", "LT_PV30320B"), [(60, load("LT_PIC30320", 5.0))],
             {"P1": "Controller OP hovers around 50 %, both valves near closed; results as today",
              "P5": "Not 'at limit' (no flag; at_split_share high); per-valve checks see each valve near its closed end"}),
    Scenario("split-valve-b-stuck", "split-range", "Vent valve B stuck while venting, then the load rises", 15.0,
             ("LT_PIC30320", "LT_PV30320A", "LT_PV30320B"),
             [(0, load("LT_PIC30320", 12.0)), (120, stuck("LT_PV30320B")), (240, load("LT_PIC30320", 16.0))],
             {"P1": "Valve B position frozen; controller OP saturates low; results as today",
              "P5": "Valve finding names valve B (per-valve check on its member loop position), not valve A"}, lead_s=120.0),
    # override
    Scenario("override-normal", "override", "Flow controller selected, pressure limit not selected", 10.0,
             ("LT_FIC10601", "LT_PIC10601"), [],
             {"P1": "Both loops MODE 1; override structure PROPOSED only",
              "P5": "Pressure loop (not selected): no control, tuning or valve finding. Needs the SEL leaf in the data source "
                    "param_roles; without it the selection is unknown (INSUFFICIENT_STRUCTURE_CONTEXT, R02 D08)"}),
    Scenario("override-constraint", "override", "Flow set point raised until the pressure limit takes over", 15.0,
             ("LT_FIC10601", "LT_PIC10601"), [(60, sp("LT_FIC10601", 95))],
             {"P1": "Selected loop changes from flow to pressure (SEL leaf when --extra-signals); results as today",
              "P5": "While not selected the flow loop is not judged; the pressure loop is (needs SEL in param_roles)"}),
    # feedforward
    Scenario("ff-step", "feedforward", "Feed flow step with feedforward on", 12.0, ("LT_FIC10501", "LT_TIC10501"),
             [(60, sp("LT_FIC10501", 52)), (420, sp("LT_FIC10501", 40))],
             {"P1": "Temperature OP jumps with the feed; PV barely moves; results as today",
              "P5": "No 'excessive effort' on the temperature loop for the feedforward move (needs FF in param_roles; "
                    "without it FEEDFORWARD_SIGNAL_MISSING, judged as feedback)"}),
    Scenario("ff-off-step", "feedforward", "Same feed step with feedforward switched off (reference)", 12.0,
             ("LT_FIC10501", "LT_TIC10501"),
             [(0, plant_attr("ff_enabled", False)), (60, sp("LT_FIC10501", 52)), (420, sp("LT_FIC10501", 40))],
             {"P1": "Temperature PV dips clearly before the PI recovers; results as today",
              "P5": "Judged as a feedback loop (the reference for ff-step)"}),
]

BY_NAME = {s.name: s for s in SCENARIOS}
PHASES = ("P1", "P2", "P3", "P4", "P5", "H2")


def markdown_table() -> str:
    """Scenario | loops | minutes | expected results, one line per phase ("expected after Phase N")."""
    names = {"P1": "Phase 1 (built)", "P2": "after Phase 2", "P3": "after Phase 3", "P4": "after Phase 4",
             "P5": "after Phase 5", "H2": "after Phase H2"}
    rows = ["| Scenario | Loops | Min | Expected |", "|---|---|---|---|"]
    for s in SCENARIOS:
        exp = "<br>".join(f"**{names[p]}**: {s.expected[p]}" for p in PHASES if p in s.expected)
        loops = ", ".join(s.loops) or "all"
        rows.append(f"| `{s.name}`<br>{s.title} | {loops} | {s.minutes:g} | {exp} |")
    return "\n".join(rows)
