# Loop types Phase 2: gates and verdict by role (design, as built)

Branch `feat/loop-types-p2` (from the Phase 1 commit bd5d626a). Changes CHG-264 .. CHG-272; CHG-273 .. CHG-279 are
reserved for fixes found in the lab. Backend only: Flink engine and one cplm-api read endpoint. No UI (Phase 6), no SQL.

Sources: `loop-types-implementation-plan.md` (section 1 parity rule, Phase 2 table, section 8),
`loop-types-and-instrument-health-sme-logic.md` (cascade states, cause order, role table),
`loop-types-centum-mode-logic.md` (owner-decided mode rules), `loop-types-phase1-design.md`,
`plant-loop-structure-review.md`.

---

## 1. In plain words

A cascade is two loops: the **master** (for example a temperature loop) sets the set point of the **slave** (for example
a flow loop), and only the slave moves a valve. Until now the engine judged both as if each stood alone, which gives
wrong findings: a valve finding on a master that has no valve, "not in automatic" on a slave that runs in CAS as
designed, the same problem counted twice (once on each loop).

From this release, for a cascade the registry has **confirmed** (Phase 1 structures):

| # | What the engine now does |
|---|---|
| 2.1 | Every instant of a window gets a **cascade state** from both modes: closed, master in manual, master not controlling, open (slave in AUT), slave in manual, primary direct, slave not controlling, unknown. The **slave's mode decides** (owner rule). Compound CENTUM modes like `IMAN (AUT)` use the owner's order O/S > IMAN > TRK > MAN > AUT > CAS > PRD > RCAS > ROUT. |
| 2.2 | A loop is checked against **its own normal mode** (slave = CAS, master = AUT). "Not in normal mode" is a note on the result, never a block. Today's "time in automatic" check (G1) is not changed. |
| 2.3 | Checks that do not apply to the role show **"not applicable"** (never pass, never fail): no valve or effort checks on a master; no set-point check on a slave. |
| 2.4 | Checks that apply only part of the time use only that time: a master's control error and oscillation count only while the cascade is closed; a slave's valve shape and effort only while its set point is quiet. |
| 2.5 | **Pair measures** on both loops' data: closed share, link check (slave SP = scaled master output), slave follows its SP, speed ratio, slave at a limit, both cycle with the same period, who leads, slave valve position follows its output. |
| 2.6 | **Cause rules** in the SME order: instrument -> cascade not closed -> slave valve -> slave cycles on its own -> slave limited or not following -> too close in speed (ratio <= 3) -> master tuning -> not decided. The pair record names the cause loop and the affected loop. |
| 2.7 | **One problem per pair**: the problem is counted on one loop only; the other loop's result says "counted on the partner" and keeps its own diagnosis in the pair record. |
| 2.8 | **Default settings per role** in one contract file, served read-only by cplm-api. |

What does **not** change:

- every loop that is not in a confirmed cascade (all loops at Marun today: 0 confirmed structures at go-live) gets
  byte-identical results - same verdicts, gates, hashes, run ids (section 5);
- the 14 Marun slaves with no master loop (plant review) are judged alone, as today; if the registry declares their normal
  mode CAS they only gain two fields, `normal_mode` / `normal_mode_pct`, and the note `NOT_IN_NORMAL_MODE` when they ran
  off CAS;
- no new job, topic, consumer group, state, keying or operator uid. A plant savepoint restores (section 6).

---

## 2. The rules (owner and SME decisions, as implemented)

### 2.1 Cascade state (CHG-264, `structure/CascadeState`, `structure/CompoundMode`)

| Slave mode | Master mode | State | Master judged | Slave judged |
|---|---|---|---|---|
| CAS / RCAS | AUT / CAS / RCAS (SUP) | CLOSED | yes | yes |
| CAS / RCAS | MAN / ROUT | MASTER_MANUAL | no (its own G1) | yes |
| CAS / RCAS | IMAN / TRK / O/S / PRD | MASTER_NOT_CONTROLLING | no: NOT_CONTROLLING | yes |
| CAS / RCAS | none / unknown / older than 30 s | UNKNOWN | as alone | as alone |
| AUT | any | OPEN | no: WAITING_FOR_SLAVE | yes (note: not in normal mode) |
| MAN / ROUT | any | OPEN_SLAVE_MANUAL | no: WAITING_FOR_SLAVE | its own G1 (manual) |
| PRD | any | PRIMARY_DIRECT | yes (as a standalone loop) | no: BYPASSED |
| IMAN / TRK / O/S | any | SLAVE_NOT_CONTROLLING | no: WAITING_FOR_SLAVE | no: NOT_CONTROLLING |
| unknown / SUP | any | UNKNOWN | as alone | as alone |

- One time axis: the slave's samples; each is paired with the master's newest sample at or before it, at most
  `partner_max_age_s` = 30 s old.
- When a loop is not judged for more than 30 % of the window (`role_judged_min_share` 0.70), its verdict is
  `EXCLUDED_WAITING_FOR_SLAVE`, `EXCLUDED_BYPASSED` or `EXCLUDED_NOT_CONTROLLING` (the most frequent reason), with a
  plain recommendation. This sits after the data-quality exclusion and before the mode gate, so the master of an open
  cascade is never "in manual".
- `unexpected_master_mode_share`: slave out of CAS while the master still reports AUT/CAS/RCAS (CENTUM would show IMAN).
  A note for the link or the mode signal, never a finding.

### 2.2 Normal mode (CHG-265, `structure/NormalMode`)

| Declared | Counts as normal |
|---|---|
| AUT | AUT, CAS, RCAS, SUP |
| CAS | CAS, RCAS |
| RCAS | RCAS |
| MAN | MAN, ROUT |

Only for a loop whose `cplm.loop.structure` declares `normalMode` (newest sample). Published on the short result and the
verdict as `normal_mode` / `normal_mode_pct`; the flag `NOT_IN_NORMAL_MODE` when the share is below the profile's G1 pass
share. G1 itself is unchanged for every loop.

### 2.3 Applicability by role (CHG-266, `structure/RoleApplicability`, contract `roles`)

| Check (gates) | Cascade master | Cascade slave |
|---|---|---|
| Mode (G1) | as today | as today |
| Set point behaviour (G2) | as today | **off** (its SP is the master's output) |
| Region / limits (G2r, G10) | as today | as today |
| Control error (G3) | **while closed** | as today |
| Effort (G4) | **off** (no valve) | **while SP quiet** |
| Oscillation (G5, G6) | **while closed** | as today |
| Valve shape (G7, G8, G9, G14) | **off** (no valve) | **while it controls**: closed or SP quiet (CHG-274; G14 kept: it has a valve) |
| System Response | Phase 3 | Phase 3 |
| Interaction | pair (2.5-2.7) | pair (2.5-2.7) |

"Off" = the gate status is `NOT_APPLICABLE` and the family is disqualified with reason `NOT_APPLICABLE_FOR_ROLE`. Ratio,
split range, override and feedforward rows are in the contract for Phase 5; the engine applies only the two cascade rows
(`engine_phase` 2).

A master whose slave was in primary direct for >= 90 % of the window drives the valve itself: it is judged exactly as a
standalone loop (no masks, no "off").

### 2.4 Masks (CHG-267)

| Mask | Per sample | Window rule |
|---|---|---|
| While closed | state CLOSED | the check counts when closed >= 90 % (`mask_full_share`); else the family is disqualified (`ROLE_MASK_CASCADE_NOT_CLOSED`) and the gate is NOT_APPLICABLE |
| While SP quiet | slave SP stayed within 0.5 % of its span over the last 60 s | quiet >= 90 %; else `ROLE_MASK_SP_NOT_QUIET` |
| While it controls (CHG-274, slave valve shape) | state CLOSED or SP quiet | >= 90 % (`slave_valve_mask_share`); else `ROLE_MASK_NOT_CLOSED_OR_SP_QUIET`. A long record written before CHG-274 has no such share and keeps the SP-quiet rule and reason |
| Master control error | per sample | G3 re-judged on the master's own samples taken while CLOSED (good-error share vs the profile's pass share); NOT_APPLICABLE when closed < 70 % or < 32 samples; unchanged when closed the whole window |

Why window-level for oscillation, valve shape and effort: those methods (ACF, FFT, shape, effort ratio) need a
continuous record; cutting holes into it gives false periods. A window that is mostly closed / quiet is judged on all of
it; one that is not is not judged for that family. The per-sample cut is used where it is exact (the error share).

### 2.5 Pair measures (CHG-268, `structure/PairMeasures`, `structure/PairSignals`, `CascadeScales`)

| Measure | How | Result |
|---|---|---|
| Closed share and every state share | timeline (2.1) | `state_shares` |
| Link | slave SP vs slave-SP-low + master OP % x slave span, while closed; tolerance 1 % of span | OK / CHECK_LINK_OR_SCALING (> 20 % off) / NOT_RESOLVABLE (no declared slave range) |
| Slave follows | slave SP - PV within 3 % of span while closed; lag by cross-correlation (<= 600 s); CHG-275 also over the closed instants the master does not swing (`follow_outside_calm_share`) | FOLLOWS / NOT_FOLLOWING (> 10 % outside) |
| Speed ratio | median CENTUM integral time master / slave (Phase 3 replaces it with the identified models) | GOOD >= 4, ACCEPTABLE, POOR <= 3 |
| Slave limited | slave OP or master OP within 5 pp of either end while closed | limited when the limit time **while the master is not swinging** is >= 5 % of closed time (CHG-275); limit time during the swing is `slave_limited_swing_share` and goes to rule 7 |
| Master swings (CHG-275, `structure/MasterSwing`) | the master OUTPUT (= the slave SP) has a valid ACF cycle in the **slave's** class band (the swing the slave has to chase; the lab master cycled at 80 s, below the TIC band) and moves >= 10 pp of its range (`master_swing_min_pp`) peak to peak over one cycle centred on the instant | per closed instant: `master_swing_period_s`, `master_swing_share` |
| Cycling | ACF period of each PV within the loop class's period band and regularity | periods; same period within 20 % |
| Slave cycles alone | ACF on the longest stretch with the slave in AUT on a quiet SP (>= 64 samples) | TRUE / FALSE / NOT_RESOLVABLE |
| Who leads | normalised cross-correlation of the two PVs, >= 0.5 | MASTER / SLAVE / NOT_DECIDED |
| Slave valve position | VP vs slave OP % while closed, mismatch > 5 pp | VP_FOLLOWS / VP_NOT_FOLLOWING (>= 20 %) / NO_VP |
| Slave valve shape | the standard engine run on the slave's window (class default profile), only when it controlled (closed or SP quiet) >= 90 % (CHG-274; before: SP quiet only, which a closed cascade never reaches - lab 0.7 %) and the cause rules reach rule 3 | SHAPE_FOUND / NO_SHAPE / NOT_EVALUATED |

Scales come from each member loop's `cplm.loop.engineering` (`CascadeScales.fill` at parse time): slave SP range = slave
PV range (owner: master output range = slave SP range), master and slave OP ranges. Both sides use class-default
profiles and the same two sample lists, so the master's and the slave's pair records are identical (tested).

### 2.6 Cause rules (CHG-269, `structure/CauseRules`)

| # | Rule | Cause | Cause loop / counted on | Affected |
|---|---|---|---|---|
| 1 | master or slave PV bad >= 50 % of the window, or the health input says INVALID | INSTRUMENT | the bad loop (slave first) | the other |
| 2 | closed < 90 % | CASCADE_NOT_CLOSED (no pair claim; only the state shows) | - | - |
| - | no problem: neither loop cycles, slave not limited, follows, VP follows | NO_PAIR_PROBLEM | - | - |
| 3 | slave VP does not follow, or slave valve shape while it controlled (closed or SP quiet, CHG-274) | SLAVE_VALVE | slave | master |
| 4 | slave cycles alone | SLAVE_CYCLES | slave | master |
| 5 | slave limited or does not follow - CHG-275: only the slave's own evidence, i.e. limit time and follow error while the master does not swing (no swing in the window = the Phase 2 rule) | SLAVE_LIMITED_OR_NOT_FOLLOWING | slave | master |
| 6 | speed ratio <= 3 | TOO_CLOSE_IN_SPEED | master (its tuning is the remedy) | slave |
| 7 | slave follows, both cycle with the same period; or (7b, CHG-275) the master's output swing holds the slave at a limit >= 5 % of the closed time (this also counts as "a problem exists") | MASTER_TUNING_OR_DISTURBANCE | master | slave |
| 8 | otherwise | NOT_DECIDED | counted on the slave | master |

Instrument health hook (H2, built elsewhere): `structure/PairHealthInput`. Phase 2 passes `NONE` (UNKNOWN for every
loop), so rule 1 uses only the PV quality on the samples. H2 replaces `PairHealthInput.NONE` in
`LongMarkCalculator.compute` with the device state; UNKNOWN never counts as a fault.

### 2.7 One problem per pair (CHG-270, `structure/PairAttribution`, after persistence in `FusionStep`)

| This loop is | Its own diagnosis | Becomes |
|---|---|---|
| affected | a finding (DETECTED/CLASSIFIED/SUSPECTED/CONFIRMED) | `EXCLUDED_COUNTED_ON_PARTNER`; own diagnosis kept in `cascade.own_diagnosis`; flag PAIR_AFFECTED |
| affected | clear or excluded | unchanged |
| counted on (cause not INSTRUMENT) | a finding | unchanged (flag PAIR_CAUSE) |
| counted on | NO_CALL / INSUFFICIENT_EVIDENCE | `DETECTED_<label>` at the lowest band (confidence >= 0.35, severity LOW); flag PAIR_FINDING |
| counted on | excluded | unchanged |
| counted on, INSTRUMENT | a finding or clear | `EXCLUDED_INSTRUMENT_HEALTH` (no control claim) |

Labels: SLAVE_VALVE -> FINAL_ELEMENT_NONLINEARITY, SLAVE_CYCLES and MASTER_TUNING -> OSCILLATION,
SLAVE_LIMITED -> SLAVE_CAPACITY, TOO_CLOSE_IN_SPEED -> CASCADE_SPEED_RATIO, NOT_DECIDED -> PAIR_PROBLEM.

Every existing count, KPI and event frame reads `EXCLUDED_*` as "not judged", so nothing downstream needs a change to
stop double counting. The family history (persistence) keeps each loop's own family.

### 2.8 Role defaults (CHG-272, `contracts/loop-roles/v1.json`)

One file holds the 23 pair thresholds (`pair`; CHG-275 added `master_swing_min_pp` = 10 pp), the check names, the rule names and the six roles with their normal mode
and check rules. The engine's copy (`structure/RoleDefaults`, `structure/RoleApplicability`) and cplm-api's embedded copy
are tested against it. Read-only endpoint:

```
GET /api/v1/cpm/structures/role-defaults            (analytics.view)
GET /api/v1/cpm/structures/role-defaults?role=CASCADE/SLAVE
```

They are deliberately **not** Gate Configuration catalogue properties: a new catalogue property changes the catalogue
hash the running job announces (the 24 Nov "settings lost at restart" class) and would touch every loop.

---

## 3. Technical part

### 3.1 How the partner's data reaches the window (CHG-271)

The Long job already keys by loop and keeps a second list of **peer copies** (`peerBuffer`), fed by the peer fan-out
operator (`CplmPeerFanoutSupport.PeerFanoutFn`, broadcast state `PROFILE_STATE`). Phase 2 adds the cascade partners to
the fan-out's routing table: `listedBy = reverse(union(peers, partnersByLoop(entries)))`, where `partnersByLoop` parses
each `<loop>:cplm.loop.structure` entry already in the broadcast state. So the master's samples reach the slave's key and
the slave's reach the master's, as peer copies.

- The configured peer list (`configuredPeers`, G13) is still the evidence peers only, so G13 is unchanged.
- No new state, keying, uid or operator; the existing `peerBuffer` dedups by (loop, ts) and evicts at the same horizon.
- A loop with no structure has no entry, so its routing is the same as before.

`LongMarkCalculator.compute` (shared by the live Long job and the bounded recalculation job) calls
`PairEvaluator.evaluate` for each slice; it returns null - nothing added - unless the newest own sample's structure has a
CASCADE MASTER/SLAVE membership with a partner of the other role. The result rides `CplmLongDiagnosticsResult.cascade`
(JSON `cascade`), and the fusion job reads it back from the long topic.

### 3.2 Where the role rules hook into fusion

`CplmGateFusionEngine.fuse` (the 7-argument entry) now calls `fuseCore` (the old body) and then, only when the result
has a normal mode or a cascade, `RoleVerdict.finish`. Inside `fuseCore` three one-line hooks, each a no-op when
`cascade` is null: `RoleVerdict.carry` (after the interaction identity), `RoleVerdict.exclude` (after G0),
`RoleVerdict.restrict` (after `FusionEvidence.evaluate`). `FusionStep.apply` calls `PairAttribution.apply` after
`applyPersistence`. (`noFamily` / `recordDisqualifiers` moved verbatim to `fusion/FamilyOutcome` to keep the engine file
under 500 lines.)

### 3.3 New output fields (JSON only; cplm-api stores the full payload, no SQL)

| Where | Field |
|---|---|
| short result, fused verdict | `normal_mode`, `normal_mode_pct` (only for a loop with a declared normal mode) |
| long result, fused verdict | `cascade` object (only for a confirmed cascade member): `method_id` `cascade-pair/v1`, ids, `dominant_state`, `state_shares`, link / follow / speed ratio / limited / cycles / who leads / VP / shape, bad shares, `problem_exists`, `cause`, `cause_loop_id`, `affected_loop_id`, `counted_on_loop_id`, `cause_reason`, this loop's `role`, `partner_loop_id`, `own_judged_share`, `own_exclusion`, `own_masked_*`, `own_diagnosis` |
| fused verdict flags | NOT_IN_NORMAL_MODE, CASCADE_NOT_CLOSED, CASCADE_CHECK_LINK, PAIR_AFFECTED, PAIR_CAUSE, PAIR_FINDING, PAIR_INSTRUMENT |
| fused diagnoses | EXCLUDED_WAITING_FOR_SLAVE, EXCLUDED_BYPASSED, EXCLUDED_NOT_CONTROLLING, EXCLUDED_COUNTED_ON_PARTNER, DETECTED_CASCADE_SPEED_RATIO, DETECTED_SLAVE_CAPACITY, DETECTED_PAIR_PROBLEM (+ existing labels) |
| gate status | NOT_APPLICABLE (already known to the API and the screens as "N/A") |

### 3.4 Files

New: `structure/` CascadeState, CompoundMode, NormalMode, RoleApplicability, RoleDefaults, PairTimeline, PairSignals,
PairMeasures, PairAssessment, PairHealthInput, CauseRules, PairEvaluator, RoleVerdict, PairAttribution;
`CascadeScales`, `fusion/FamilyOutcome`; `contracts/loop-roles/v1.json`; cplm-api `Services/Structures/RoleDefaults.cs`
+ embedded `loop-roles.v1.json`. Changed: CplmLoopStructure (Membership scale fields), CplmLoopStructureParser,
CplmPeerFanoutSupport, LongMarkCalculator, CplmLongDiagnosticsResult, CplmShortFeatureResult, ShortFeatureCalculator,
FusionInputs, CplmGateResultFields, CplmGateResult, CplmGateFusionEngine, FusionStep, WindowEvaluation,
CpmStructuresController, cplm-api.csproj. Every file stays under 500 lines.

---

## 4. Known limits (accepted for Phase 2)

| Limit | Effect | When fixed |
|---|---|---|
| Recalculation, replay, on-demand and Window Inspector paths have no partner samples | a cascade member recalculated there gets UNKNOWN state (judged alone) | Phase 4.3 |
| When the pair has no problem, both loops' own findings can still count | possible double count of independent findings | Phase 4 (KPI dedup by structure) |
| Speed ratio uses integral times | rough; NOT_RESOLVABLE without `i` on the samples | Phase 3 (models) |
| VP compared directly to OP % | same assumption as today's VP tracking | - |
| Slave shape check runs the standalone engine once more on the slave window | extra CPU, only when the slave controlled >= 90 % and the rules reach rule 3 (CHG-274: now most closed windows that reach rule 3) | - |
| Normal mode fields absent on an insufficient-data short window | none (nothing to judge) | - |
| Master "limited" when the slave transmitter fails (plan section 7) shows as PAIR_AFFECTED / counted on partner, not a separate "limited" label | wording only | Phase 6 UI |

---

## 5. Standalone loops are unchanged (parity proof)

| Proof | Where |
|---|---|
| The Long job's frozen output digest over its scenario (peers, gaps, backfill) is unchanged | `LongMarkCalculatorTest` (`LONG_OUTPUT_SHA256`) |
| The Fusion job's frozen verdict digest is unchanged | `FusionStepTest` (`FUSION_OUTPUT_SHA256`) |
| Long + fused JSON (verdicts, gates, hashes, run ids) of a loop are byte-identical with no structure, a links-only structure (what every loop carries after Phase 1), a split-range and a ratio membership | `LoopTypesPhase2ParityTest.aLoopInNoCascadeIsByteIdentical` |
| A declared normal mode adds only `normal_mode` / `normal_mode_pct` | `LoopTypesPhase2ParityTest.aDeclaredNormalModeAddsOnlyItsTwoFields` |
| The fan-out adds partners only; G13's configured peers and a structure-less loop's routing do not change | `LoopTypesPhase2ParityTest.cascadePartnersAreFannedOutNextToThePeers` |
| A cascade master's run ids, bundle hash and dataset hash equal the standalone ones | `CascadeFusionTest.aMasterHasNoValveAndNoEffortCheck` |
| All existing fusion, short, long, identity and backfill tests touching the changed code still pass | section 7 |

Why it holds by construction: every Phase 2 branch starts from `cascade != null` or `normalMode != null`; both are null
for a loop without a confirmed cascade or declared normal mode. Identity (`ResultIdentity`, `DatasetHash`,
`RunIdentity`, `ProfileHash`) reads neither. No catalogue property was added, so the catalogue hash does not move.

---

## 6. Savepoint and restart

- State descriptors, uids, keying and operators are unchanged. The only state class that changed is
  `CplmLoopStructure.Membership` (six nullable `Double` scale fields), which lives inside `CplmNormalizedSample` in the
  Long job's buffers.
- **Plant savepoint (v2.10.3 jar)**: it has no `loopStructure` at all; Phase 1 already proved that restore
  (`CplmLoopStructureSampleTest.aSampleSavedWithoutTheFieldRestores`); the new fields are part of the new nested type.
- **Lab savepoint taken with the Phase 1 jar**: Membership without the six fields restores by POJO schema evolution,
  the new fields null (`LoopTypesPhase2ParityTest.aMembershipSavedWithoutTheScaleFieldsRestores`). A restored sample
  without scales gives link NOT_RESOLVABLE and default 0-100 % output ranges until the next sample carries them.
- Results are not in state, so the new JSON fields need no migration. The fusion history (`priorFamilies`) is unchanged.
- Restart: the usual stop-with-savepoint / start-from-savepoint of the Long and Fusion jobs (`flink-savepoint-procedure.md`).
  The pair path starts working once the structures' envelopes are in the broadcast state (bulk re-publish, plant step).

---

## 7. Tests

Unit tests (Flink, JUnit 4): `structure/CascadeStateTest` (9 x 14 mode combinations, compound modes, unknown, who is
judged), `structure/RoleApplicabilityTest` (contract vs engine, Phase 2 rows only, normal mode), `structure/CauseRulesTest`
(each rule with every later rule also true; counted loop; health hook), `structure/PairAttributionTest` (every cause x
8 x 8 own diagnoses: exactly one counts), `structure/PairEvaluatorTest` (state shares, exclusions, masks, symmetry,
no partner, no cascade, JSON round trip), `CascadeFusionTest` (real fuse per role), `LoopTypesPhase2ParityTest`
(parity, fan-out, savepoint). cplm-api: `RoleDefaultsTests` (18). Counts: see the release notes.

---

## 8. What the UI will need (Phase 6, no UI work now)

| Screen | Needs |
|---|---|
| Loop result / Window Inspector | show `cascade`: state shares bar, cause in words ("caused by the slave valve, counted on FIC10401"), partner link, own diagnosis when counted on the partner |
| Gate rows | NOT_APPLICABLE as "N/A" with the role reason in a tooltip (already maps to N/A) |
| Overview / fleet lists | the new EXCLUDED_* diagnoses as "not judged" with plain words: "waiting for slave", "bypassed (primary direct)", "not controlling", "counted on partner" |
| Normal mode | "in normal mode (CAS) 82 %" next to time in automatic; NOT_IN_NORMAL_MODE note |
| Gate Configuration | a read-only "role defaults" panel from `GET /structures/role-defaults` |
| Loop Events / KPIs | group a pair's events by `structure_id` (Phase 4) |

---

## 9. Open questions for the owner (not blocking; the option built is marked)

| # | Question | Options | Built |
|---|---|---|---|
| Q1 | When a master waits for its slave most of the window, show it as excluded ("waiting for slave") or judge the closed part only? | a) excluded when judged < 70 % (SME table) b) always judge the closed part | **a** |
| Q2 | Masks for oscillation / valve shape / effort: whole window when mostly closed / quiet, or cut the samples? | a) window rule at 90 % b) per-sample cut | **a** (methods need continuous data); G3 uses the per-sample cut |
| Q3 | A clear counted loop with a pair problem: create a finding on it? | a) yes, lowest band DETECTED_<label> b) no, only the pair record | **a** (the problem must be counted somewhere) |
| Q4 | Speed ratio before Phase 3 | a) integral-time proxy b) not shown until Phase 3 | **a**, labelled `speed_ratio_basis: INTEGRAL_TIME` |
| Q5 | Pair thresholds editable per site / per loop? | a) contract only (read-only API) b) Gate Configuration properties | **a** now; b) is a Phase 6 decision (catalogue hash) |
| Q6 | A master in AUT while its slave left CAS (CENTUM shows IMAN normally) | a) note only (`unexpected_master_mode_share`) b) a finding | **a** |
| Q7 | Not decided: count on the slave or the master? | a) slave (inner loop, closer to the valve) b) master | **a** |
| Q8 | Normal-mode note threshold | a) the profile's G1 pass share b) a role setting | **a** |
