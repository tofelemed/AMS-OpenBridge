# SME review R01 + R02 (19 Dec 2026) checked against the code, and what we build

## 0. R02 update (read this first)

R02 (31 pages, 19 Dec 2026) supersedes R01. It accepted all six "PDF should be corrected" points below (section 4):
G03 SP observation kept, G06 effort = controller activity (`travel_per_day` separate), the period-division
criticism withdrawn, 3/4/10 accepted as an engineering choice, the boiler note withdrawn as a PRD source, and the
compound-mode section reference corrected. Its worked-example arithmetic is unchanged (E01-E18) plus **E19**
(equal Ti does not mean equal response speed).

**Owner decision (19 Dec):** most gaps are on the app side; fix and build them in **this** release, by severity.
Everything that needs plant/DCS data is built with R02's "behaviour while pending" (section 0.3), so nothing waits on
the DCS engineer to ship.

### 0.1 Build list for this release

R01 item numbers (#) refer to the table in section 2; T = R02 acceptance test; E = R02 worked example.

**High (R02 release blockers, or a false/hidden fault at the plant)**

| ID | What to build or fix | R02 | Tests |
|---|---|---|---|
| H1 | An instrument fault inhibits only the calculations that use that signal. The partner loop's independent findings stay; two faults stay two issues. With a bad master PV the slave's own tracking is still reported, marked "upstream demand not valid" (#15) | 6, 12.4, 16 | T38 |
| H2 | Valve position used only when its quality and update age are good and the positioner is healthy, before "stuck" or "not following". A failed travel sensor is a feedback fault of its own, never stiction (#29) | 12.1 | T24 |
| H3 | Compare valve position with that valve's own branch command everywhere (cascade pair check, G14, split rules), never with the whole controller output. An unconfirmed branch gets no position (TIC10102) (#30) | 10, D06 | T16 |
| H4 | Function check / simulation (NE107 C) on the used PV removes that time from KPIs, performance and model learning, also in watch-only mode (#34) | 12.2, 12.3 | T25 |
| H5 | Slave RCAS / supervisory SP is not a closed local cascade. States the gateway does not send stay UNKNOWN; no "contains CAS" rules; the base code is kept (#6, #5) | 4 | T01-T03, T47 |
| H6 | Shape alone (geometry/FFT/ACF) is a description, never the cause "slave valve" or confirmed stiction. E18 healthy ellipse as a regression fixture (#19, #20) | 7 | T09-T11 |
| H7 | Override: the shared valve is judged once, whatever is selected; no tuning blame on an unselected loop; an unselected transmitter's fault stays visible as a readiness issue (#31) | 11 | T22, T23 |
| H8 | Health freshness judged at the sample's event time in replay and backfill; wall-clock age only for the live screen; observation time kept apart from receipt time (#40) | 14, 15 | T30-T32 |
| H9 | Split each window on material changes (mode, selector, branch regime, quality). Pair-dynamics checks use only eligible homogeneous time and report eligible minutes and excluded reasons; no gluing pieces into one waveform (#44) | 15.1 | T33 |
| H10 | F/BAD on a required signal removes that interval from dependent calculations (no 50 % window rule); every active device condition is kept, none erases another (#33) | 12.3 | T26, T27 |

**Medium**

| ID | What to build or fix | R02 | Tests |
|---|---|---|---|
| M1 | Speed ratio carries its method: identified model or `TI_PROXY` (provisional). A proxy or unvalidated model never confirms a cause; 3/4/10 kept with explicit boundaries (#13) | 6, E19 | T08, T48 |
| M2 | "Not following" and "at limit" are observations with candidate explanations (supply, demand, valve, tuning), not named causes; the model residual is used when a model exists (#12, #17) | 5, 6 | T07 |
| M3 | Replace first-rule-wins with eligible evidence, a list of candidate causes and an explicit "unresolved" result | 1 (item 6), 6 | T38 |
| M4 | Ratio: bias, mass/volume basis (density), declared limit, reverse-flow policy, declared low-flow limit; "ratio not evaluable at low wild flow" instead of a ratio error (#24, #26) | 9 | T12-T15 |
| M5 | Normal-mode KPI = closed-when-required over required-and-known time; unknown time shown separately; "unavailable", never 0 or 100 %, when nothing is known; a per-loop required-duty setting (#45) | 15.2, D10 | T34 |
| M6 | Persistence counts disjoint windows or eligible duration, not overlapping windows as separate votes (#48) | 15.1 | T39 |
| M7 | Episodes: stay open when the finding moves to the partner; valve recovery needs movement (excitation); "diagnosis corrected" differs from "recovered"; a replaced device ends the episode with that reason (#50, #51) | 16 | T37, T41, T43, T44 |
| M8 | Every structure a loop belongs to is judged along its command path, not only the first; missing context = "structure context missing" (#1) | 3 | T40 |
| M9 | Per-check status: evaluated / not applicable / invalid input / not enough data / unknown context / not enough movement. A value is absent when not calculated, never 0 | 17 | all |
| M10 | Split range: branch availability, more than two branches, demanded travel per branch, overlap as its own regime (#28) | 10 | T16-T19 |
| M11 | Feedforward: no FF re-judge while the output is clipped; a failed FF transmitter that still drives the output stays visible (#23) | 8, 12.4 | T20, T21 |
| M12 | Time-weighted statistics for irregular updates (#46) | 15.3 | T35 |

**Low**

| ID | What to build or fix | R02 | Tests |
|---|---|---|---|
| L1 | Compound-mode precedence (RCAS/ROUT) only after the licensed manual is supplied; until then unknown (#4) | 4, D01 | T03 |
| L2 | Link check applies declared transforms (rate limit, bias); wording "unexplained demand mismatch" (#11) | 5, E01 | T06 |
| L3 | Allow for positioner lag in the position-vs-command check (#21) | 7 | T10 |
| L4 | Selector switch count, dwell and chatter (#32) | 11 | T22 |
| L5 | 2oo3 / median / compensated PVs and other classes not built (VFD, multi-stage cascade, batch): return "not supported", never a verdict (#42) | 13, 18 | T28, T29 |
| L6 | Duplicate input / window refire / checkpoint recovery: stable episodes, no extra votes (verify + test) | 15.5 | T39 |
| L7 | Master "slave-demand movement" naming; `travel_per_day` definition documented (#22) | 8 | T46 |
| L8 | R02 calculation pack (E01-E19 fixtures) wired into the regression tests | App. A | T06-T36 |

### 0.1a Deferred to a later release (owner, 19 Dec)

- **#42 / R02 section 13 (T28, T29): redundant, voted and compensated PVs.** This release only marks such loops
  "not supported" (L5). The real calculation comes in a later release once the plant names the loops and their
  configured algorithm: source rejection and deviation tests, the remaining-source rule and fallback, the quality of the
  selected output, and the compensation formula (density basis, absolute or gauge, where the square root is taken,
  held values). Those loops are then enabled.

### 0.2 R02 items we already meet (keep, add a regression test)

SP observation on followers (T45), G4 vs `travel_per_day` separate (T46), identified models first, split-range gap and
overlap rules (T17, T18), ratio low-flow exclusion, E18 corner rule, stale/unlinked never healthy, event-time device
bindings (T32), retained message not fresh, unavailable evaluation keeps an episode open (T37), score not shown as a
probability, read-only CPA.

### 0.3 Needs plant/DCS data (built with "behaviour while pending")

D01 mode semantics, D02 gateway coverage, D03 cascades C1-C4, D04 the 14 masterless slaves, D05 the 24 split loops,
D06 TIC10102 valve position, D07 ratio feeds, D08 override selector, D09 feedforward, D10 required cascade duty,
D11 simulation/function-check status, D12 health freshness, D13 positioner fallback, D14 speed method (ours to
document). Until each arrives the app shows the reduced result R02 lists for it (section 21 of R02), never a guess.

---

# R01 check (kept for the record)

Input: *Traverse CPA Loop Structure & Instrument Health, independent design review R01*, 25 pages. The PDF reviews the
8-page proposal `loop-types-and-instrument-health-sme-logic.md`, not the code. This file checks each of its points
against the **code** and against published sources.

Code read: `AMS-open-looptypes-p5` (Flink, contracts) and `AMS-open-looptypes-6b2b` (cplm-api, UI).
`cplm/` = `src/flink/src/main/java/com/ams/flink/cplm/`. Where the code and the design docs differ, this file follows the
code. Read-only review: nothing was run against the lab or the plant.

## 1. Verdict summary

- **53 items:**
  - 20 AGREE
  - 22 APP WRONG
  - 6 ENGINEERING CHOICE
  - 3 NOT IN APP
  - 1 SME WRONG (premise only)
  - 1 UNCLEAR
- **The PDF's arithmetic is right.** E01 to E18 were recomputed by hand, including the E18 ellipse: 0.5554, PI loop and
  plant equations verified. No published source contradicts its direction.
- **The PDF overstates a few points.** It did not see the code, so some of its "release blockers" are already handled:
  - event-time device bindings
  - stale or unlinked health is never shown as healthy
  - a retained message is not counted as fresh
  - split-range branch maps
  - the ratio low-flow cut-off
  - the corner rule that stops a linear ellipse from being called stiction
  - the evidence score is not presented as a probability
- **The top four fixes (High).** Each one either hides a real fault or creates a false one:
  1. Cause rule 1 ("instrument") hides the partner loop's independent findings.
  2. The split-range valve position is used without a quality or positioner-health check, so a frozen or failed
     position reads as "valve stuck".
  3. A split-range loop's position is compared with the *parent* output in the cascade position check and in G14. This
     affects TIC10102.
  4. NE107 **C** (function check or simulation) only limits the result, so a simulated PV still earns KPI credit.
- **Medium fixes:**
  - "Slave RCAS" counts as a closed cascade.
  - The integral-time speed-ratio proxy still names a cause.
  - The follow and saturation rules name a cause instead of an observation.
  - Shape evidence alone becomes a "slave valve" cause.
  - The ratio check has no bias and no unit basis.
  - The override logic drops the shared-actuator evidence.
  - Health freshness uses the wall clock during replay.
  - The normal-mode KPI counts unknown mode as off-normal.
  - Persistence counts overlapping windows as separate votes.
  - An episode closes when its loop's finding moves to the partner.
  - Only one Phase-5 structure per loop is judged.

## 2. Item table

| # | Topic | SME (page) | App (code) | Verdict | Source | Fix | Sev |
|---|---|---|---|---|---|---|---|
| 1 | Structures must compose | p5 | `structure/TypeEvaluator.java:26-33`. Cascade plus only the FIRST Phase-5 membership (order: ratio > split > override > FF); the rest are ignored | APP WRONG | [S4] combined cascade + split heating/cooling | Judge every membership along one command path | Med |
| 2 | Process type is its own dimension | p5 | The profile has LoopClass, DynamicClass, ServiceObjective (TIGHT/AVERAGING/CONSTRAINT/QUALITY) and outputDrives (VALVE/VFD) | AGREE | [T1] averaging level | – | – |
| 3 | Missing context gets an explicit status | p5, 19 | Uses signal_state MISSING/NOT_CONFIGURED, CascadeState.UNKNOWN, NOT_RESOLVABLE, reason codes | AGREE | – | – | – |
| 4 | Compound-mode precedence | p6 | `CompoundMode.java:23`: O/S>IMAN>TRK>MAN>AUT>CAS>PRD>RCAS>ROUT, so "RCAS (AUT)" reads as AUT | UNCLEAR (likely app wrong) | [C1]: the highest-priority mode is active; RCAS/ROUT stack on MAN/AUT/CAS | Confirm in the licensed FB manual; put RCAS/ROUT above MAN/AUT/CAS. Low at Marun (gateway sends codes 1-4 only) | Low |
| 5 | Substring mode rules | p6 | `ModeVocabulary.java:261`: "contains AUTO/CASCADE" is a fallback for unmapped vendor strings only | ENG. CHOICE | – | Prefer UNKNOWN plus an ingestion warning | Low |
| 6 | Slave RCAS from APC is not the local cascade | p6 (4.1) | `CascadeState.java:152-156`: slave CAS **or RCAS** with master AUT gives CLOSED | APP WRONG | [C1]: CAS = SP from upstream block, RCAS = SP from computer | Slave RCAS → "SP from computer", no closed-pair claim | Med |
| 7 | Mode table rows (master MAN / IMAN / PRD / unknown) | p6 (4.2) | CascadeState: slave mode decides; MASTER_MANUAL (slave judged); OPEN (master WAITING_FOR_SLAVE, slave standalone); PRIMARY_DIRECT; UNKNOWN (no pair claim) | AGREE | [C1] cascade init/IMAN | – | – |
| 8 | Partner data missing = unknown, not open | p6 | `PairTimeline`: partner >30 s old gives UNKNOWN. `FleetKpiModels.cs:107-115`: closed-of-known, unknown shown separately | AGREE | – | – | – |
| 9 | MAN + BAD PV is not proof of an instrument trip | p7 (4.3) | The proposal's rule was **not implemented**; no transition cause is assigned | AGREE | [S5] fallback is configurable | Keep it out | – |
| 10 | "SP behaviour Off" on slaves | p7 (G03) | Only the operator-SP gate (G2) is NOT_APPLICABLE. The SP is still observed in the link, follow and SP-quiet masks | SME WRONG (premise) | – | None. Optionally show SP movement as a description | Low |
| 11 | Link check 1 % of span (E01) | p7 | `PairMeasures.link`: \|slave SP − scaled master OP\| >1 % for >20 % of closed samples gives CHECK_LINK_OR_SCALING. No rate limit, bias, filter or lag | APP WRONG (minor) | E01 arithmetic correct | Apply the declared transforms; word it "unexplained mismatch" | Low |
| 12 | 3 % follow band (E02) | p7-8 | `PairMeasures.follow`: >10 % of closed samples outside 3 % gives NOT_FOLLOWING, which names cause rule 5 | APP WRONG | [T1] FOPDT ramp error = rate×(θ+τ) | Use the inner model's predicted PV when one exists; otherwise an observation, not a cause | Med |
| 13 | Speed ratio needs identified dynamics | p8 (G04) | `PairMeasures.speedRatio`: model θ+τ ratio (CANDIDATE models allowed), else **Ti_master/Ti_slave**. POOR on either basis gives cause TOO_CLOSE_IN_SPEED | APP WRONG | [L1][L2]: compare closed-loop speeds; Ti is not speed | No cause from the INTEGRAL_TIME basis or from unvalidated models; advisory only | Med |
| 14 | Ratio thresholds 3 / 4 / 10 | p8 | `RoleDefaults`: POOR ≤3, GOOD ≥4, preferred 10 | ENG. CHOICE | [L1] ≥5×, [L2] 4×, [S6] 5-10 | – | – |
| 15 | First-match rule 1: an instrument fault ends the analysis | p8 (table, last row) | `CauseRules.java:47-56` and `PairAttribution`: a bad master PV makes the slave's **own** banded finding EXCLUDED_COUNTED_ON_PARTNER | APP WRONG | T38; independent faults | The bad PV inhibits only the calculations that use it; keep the partner's independent finding | **High** |
| 16 | Rule 4: slave cycles in AUT on a fixed SP = slave | p8 | `CauseRules` rule 4 gives SLAVE_CYCLES on the slave | ENG. CHOICE | A shared disturbance is possible [L3] | Word it "cycle enters at the inner loop (tuning or disturbance)" | Low |
| 17 | Rule 5: saturation = slave capacity/tuning | p8 | Labelled SLAVE_CAPACITY (`PairAttribution.label`) | APP WRONG | Saturation is an observation | Show "slave at limit" plus hypotheses (supply, demand, valve, tuning) | Med |
| 18 | Rule 7: same period, slave follows | p8 | "MASTER_TUNING_OR_DISTURBANCE": the ambiguity is kept in the text | AGREE | [L3] | – | – |
| 19 | Rule 3: valve shape on the slave = slave valve | p9 (G05) | `PairMeasures.slaveShape`: stiction **or geometry** family at DETECTED+ gives cause SLAVE_VALVE | APP WRONG | [L4] linear loops give ellipses; test for nonlinearity first | Pair cause only from stiction-qualified multi-evidence or VP evidence; geometry alone = "valve suspected" | Med |
| 20 | E18: a healthy ellipse is not stiction | p9-10 | G9 is the same area/bbox metric. Fusion needs **corners** plus ≥2 non-geometry evidences for stiction, and CONFIRMED needs G14 (`FusionEvidence.java:117-130`) | AGREE | [L4][L5] | Add the E18 CSV as a regression test | Low |
| 21 | VP vs OP evidence needs actuator dynamics | p10 | `PairMeasures.vp`: \|VP−OP\| >5 pp for ≥20 % gives VP_NOT_FOLLOWING, then SLAVE_VALVE | APP WRONG (minor) | [S8] dynamic error is separate | Allow for positioner lag/rate; mismatch = candidate | Low |
| 22 | Master effort = "slave-demand movement" | p11 | Master EFFORT = OFF (`RoleApplicability`) | ENG. CHOICE | – | Optional: show it under that name | Low |
| 23 | FF effort and travel (E09/E10) | p10 | `travel_per_day` stays total OP travel (E09 OK). G4 re-judged on var(OP−FF) even when OP is clipped (E10) | APP WRONG (minor) | [S9] | Skip the FF re-judge while OP is at a limit | Low |
| 24 | Ratio formula: bias, basis, units (E03/E04) | p11 | `RatioRules`: expected SP = ratio×wild; error = \|PV/wild−r\|/r. No bias, no mass/volume conversion | APP WRONG | [R1][R2] ratio blocks carry a bias | Add bias and basis settings; expected SP = the installed formula | Med |
| 25 | Ratio: three checks (route, tracking, achieved) | p11 (E05) | CHECK_RATIO_LINK, follow and ratio error are separate. Declared limits are not modelled | AGREE | – | Add a declared-limit field later | Low |
| 26 | Ratio low wild flow | p11 | Excluded below the setting, else 5 % of span, else 5 % of the window max; NOT_RESOLVABLE plus a flag | AGREE | – | Require a declared limit (the window-max fallback refers to itself) | Low |
| 27 | Split: branch maps, gap, overlap, split point not a limit | p12 (E06-E08) | `SplitRangeRules`: per-valve demand from split points; gap = neither side (no stiction); overlap = both; saturation per branch | AGREE | [S10] | – | – |
| 28 | Split: >2 branches, availability, demanded branch travel | p12 | Two valves only; no availability; travel from position only | NOT IN APP | [S10] | Add when the plant needs it | Low |
| 29 | Split valve position used unchecked | p13 (E12) | `MemberSignals.vp` has no quality/held-age check (unlike `vpEligible`). STUCK when demand moves ≥5 pp and position <0.5 pp. `TypeAttribution` ignores positioner health | APP WRONG | [S11] travel-sensor fallback | Use `vpEligible` plus positioner health before STUCK/VP_NOT_FOLLOWING | **High** |
| 30 | VP compared with the parent OP on split loops | p12 | `PairMeasures.vp` (cascade slave TIC10102 is CAS-SPLIT) and G14 `VpTrackingMath` compare VP with the **unmapped** OP | APP WRONG | [S10] | Map OP through the branch geometry everywhere VP is compared | **High** |
| 31 | Override: keep the physical evidence | p12-13 (G09) | `OverrideRules`: >30 % unselected excludes the whole window; valve checks need selected ≥90 %, so switching windows lose the actuator evidence for both loops | APP WRONG | [S9] | Judge the shared actuator once, regardless of selection; show unselected PV health | Med |
| 32 | Selector chatter / dwell / ties | p13 | Only an OVERRIDE_SWITCHED flag | NOT IN APP | [S9] | Add switch count and dwell | Low |
| 33 | PV failure (F) handled by time | p14 (12.3) | `HealthEffects`: F ≥50 % of the window excludes it; 10-50 % only LIMITED (samples stay in) | APP WRONG | [N1] F = invalid signal | Remove the F interval from dependent calculations | Med |
| 34 | C (function check / simulation) | p14 (E13) | `HealthEligibilityPolicy:269-292`: C = LIMITED; KPIs still computed; learning blocked only under ENFORCE | APP WRONG | [N1] C = output temporarily invalid | Exclude C time from KPI/model learning when it affects the used PV | **High** |
| 35 | S has no fixed penalty; M = advisory, does not override BAD | p14 | No score arithmetic; M = context only | AGREE | [N1] | – | – |
| 36 | Positioner failure ≠ stuck valve; keep the device fault | p13-14 | Valve families off; HEALTH_POSITIONER_FAILED kept; pair gives INSTRUMENT "positioner failed" | AGREE | [S11] | Optional: list the device fault as its own issue | Low |
| 37 | Stale / unknown / unlinked never healthy | p14 | NOT_CONFIGURED, NOT_CHECKED, LIMITED; UI says "not checked" | AGREE | – | – | – |
| 38 | Diagnostic on an unused output | p14 | `HealthEligibilityPolicy.affects`: FLAG_ON_INDEPENDENT_VARIABLE | AGREE | [S13] | – | – |
| 39 | Event-time device bindings (T32) | p16 | `LoopBindings` valid_from/to; intervals clipped; late corrections become REVISION intervals | AGREE | [S19] | – | – |
| 40 | Freshness at event time, not at replay | p15-16 | `DeviceStateMachine:248-253`: age = **wall clock** − verified_at, so a replayed old snapshot opens STALE | APP WRONG | [S19][S20] | Judge age against the record's event time in replay/backfill | Med |
| 41 | Retained GOOD is not fresh; MQTT vs Kafka | p15 | Freshness = max(3×scan, 120 s) from verified_at; retained age honoured | AGREE | [S18][S12] | – | – |
| 42 | 2oo3 / median / compensated PV | p15 (G11) | Link kinds only; no voting or compensation logic (the proposal's "1 bad = limited" rule is not built) | NOT IN APP | [S14][S15] | Build before enabling such loops | Low |
| 43 | Watch-only period | p14 | HealthModes WATCH default; DCS sample quality still applies | ENG. CHOICE | – | – | – |
| 44 | Segment on mode/state changes | p16 (15.1) | Per-instant state masks for link/follow/limit; cycle period and slave shape use the whole window; judged ≥70 %, cause ≥90 % closed | ENG. CHOICE | – | Run cycle/shape on closed samples only | Low |
| 45 | Normal-mode KPI denominator (E15) | p17 | `NormalMode.share`: sample count; **unknown mode counted as off-normal**; 0 when no samples; no "required" duty | APP WRONG | [L6] service factor | Unknown out of the denominator and shown; "unavailable", not 0 | Med |
| 46 | Duration weighting (E16) | p17 | MAE/goodError/shares are count-based; IAE dt-weighted; historian forward-fills to 5 s upstream | APP WRONG (minor) | – | Weight by hold duration | Low |
| 47 | Aliasing / cadence (E17) | p17 | `MethodEligibility`: BANDWIDTH limitation; no interpolation | AGREE | – | – | – |
| 48 | Overlapping windows are not independent votes | p17 | `CplmGateFusionEngine.applyPersistence`: 3 windows / 2 agree over overlapping windows (episodes use disjoint support: OK) | APP WRONG | – | Count only disjoint windows | Med |
| 49 | Unavailable evaluation must not close an issue | p18 (G14) | `EventFrameLifecycle.cs:120-129`: stays OPEN, UNOBSERVABLE | AGREE | – | – | – |
| 50 | A competing finding must not resolve the old issue | p18 | `EventFrameLifecycle.cs:131-133`: EXCLUDED_COUNTED_ON_PARTNER **closes** the episode | APP WRONG | – | Keep it open; link it to the partner's issue | Med |
| 51 | Recovery needs excitation (T44) | p18 | RECOVERED after 6 h of qualified clear support; no excitation test | APP WRONG (minor) | – | Require movement/excitation for a valve recovery | Low |
| 52 | Score is not a calibrated probability | p10 | UI "Evidence score, not a probability" (`evidenceScore.ts`) | AGREE | – | – | – |
| 53 | One physical issue counted once across loops | p4, 18 | `FleetKpiCascade.cs`: one row per cascade | AGREE | – | Keep #15 apart: independent faults stay two issues | – |

## 3. App must fix (by severity)

**High**
1. #15: the instrument rule must not hide the partner loop's independent findings (`CauseRules`, `PairAttribution`).
2. #29: the split-range valve position needs a quality/held-age check and positioner health before "stuck" or "not following" (`SplitRangeRules`, `MemberSignals.vp`, `TypeAttribution`).
3. #30: wherever VP is compared on a split-range loop (cascade pair check, G14), map the OP through the branch geometry first. TIC10102 is affected.
4. #34: NE107 C (simulation or function check) on the used PV must exclude that time from KPIs and model learning, not only limit it.

**Medium**
5. #6: slave RCAS is not a closed local cascade.
6. #13: no cause from the integral-time proxy or from unvalidated models.
7. #12 and #17: "not following" and "at limit" become observations with hypotheses, not named causes.
8. #19: geometry alone must not produce the pair cause "slave valve".
9. #24: add ratio bias and basis/units.
10. #31: judge the override's shared actuator independently of selection, and show unselected PV health.
11. #33: remove the F interval from calculations, instead of applying a 50 % window share.
12. #40: health freshness must use event time in replay and backfill.
13. #45: the normal-mode KPI must leave unknown mode out of the denominator, and show "unavailable" rather than 0.
14. #48: persistence must count only disjoint windows.
15. #50: an episode must not close when its loop's finding moves to the partner.
16. #1: judge every structure membership a loop has.

**Low**
- #4: compound-mode order, after the manual is confirmed.
- #11: transforms in the link check.
- #21: positioner lag.
- #23: FF re-judge while clipped.
- #26: declared low-flow limit.
- #44: cycle/shape on closed samples only.
- #46: duration weighting.
- #51: excitation for recovery.
- #28, #32, #42: not built yet; return "not supported" until they are.

## 4. PDF should be corrected

1. **G03 (p7).** The proposal turns off only the operator set-point *check* on followers. The SP is still observed: the
   app uses it for the link, follow and SP-quiet masks. The finding should say "keep SP observation", which is already
   the case. It should not say the measurement is turned off.
2. **G06 (p10).** "Effort" in the proposal is controller activity (G4), not valve duty. The app keeps total OP travel
   (`travel_per_day`) separately. The objection holds only if effort is reported as wear; say so.
3. **G04 counterexample (p8).** Dividing observed oscillation periods was never proposed and is not built. The app uses
   identified models, with Ti as a fallback. The valid point is the fallback (#13), not period division.
4. **The PDF's speed-ratio guidance (p8) cites only 5-10 [S6].** Published rules of thumb run from 3-5× as a minimum to
   about 10× as preferred [L1][L2]. The app's 3/4/10 sits inside that range: an engineering choice, not an error.
5. **S3 (p7) is a boiler single-element/three-element application note.** It is not a CENTUM PRD reference. Cite the
   CENTUM function-block manual for PRD.
6. **The scope note says "no source code audit".** Several items marked "release blocker" are already handled in code
   (#20, #26, #27, #37, #39, #41, #49, #52). The R02 revision should take these off the blocker list.

## 5. Needs plant / DCS data

- **Mode strings.** The exact compound-mode strings and precedence from the plant's licensed CENTUM FB manual (#4).
  Whether the gateway can send RCAS, PRD, TRK and O/S codes; today it sends only 1 AUT, 2 MAN, 3 CAS, 4 IMAN.
- **Cascade pairs.** Confirm pairs C1-C4. Say which slaves get their SP from APC/RCAS or from ratio blocks
  (the 14 masterless slaves).
- **Split range.** For the 24 split loops: split points, valve B position tag, branch availability/bypass, overlap or
  gap, and whether TIC10102's VP is valve A.
- **Ratio.** For the H2/C4 feeds: ratio and bias source, mass or volume basis, units, low-flow limit.
- **Override and feedforward.** Selector-selected signal, FF processed term and enable flag.
- **Duty and simulation.** Which loops must be in cascade, and when (the "required" duty for E15). Which DCS status
  marks simulation or function check on a PV (for #34).
- **Health source.** Scan interval and verified_at semantics. Positioner fallback configuration (DVC6200-type).

## 6. Sources

- [C1] CENTUM VP Function Blocks overview (mirror): block modes, compound mode "active is the mode with the highest
  priority", CAS = SP from upstream block, RCAS = SP from computer.
  https://pdfcoffee.com/01-centum-vp-function-blocks-pdf-free.html
- [S1]-[S20]: as listed in the PDF, Appendix B (Yokogawa TI33K01B10-50E, IM01B08J02-01EN, IM05D01A01-02E, IM21B04C01-01EN;
  Emerson D102227X012, D103412X012, D104713X012; Rockwell PPID/PAIM; OPC UA Part 4 §7.11; OASIS MQTT 5.0;
  Apache Flink 2.1 joins/watermarks).
- [L1] Washington Univ. ChE 433, "Five Rules": cascade inner closed-loop response ≥5× faster.
  https://classes.engineering.wustl.edu/che433/article/Five%20Rules.pdf
- [L2] Control Global, "Cascade control perspective tips" (4× rule).
  https://www.controlglobal.com/home/blog/11333367/cascade-control-perspective-tips
- [L3] Thornhill & Horch, plant-wide disturbance diagnosis: a shared oscillation needs root-cause analysis, not
  attribution from co-periodicity. (Control Eng. Practice 15, 2007)
- [L4] Choudhury, Shah, Thornhill, "Diagnosis of poor control-loop performance using higher-order statistics",
  Automatica 40(10) 2004: test for nonlinearity (NGI/NLI) before using the PV-OP shape.
  https://www.ualberta.ca/~slshah/files/Diagnosis_Loop_performance2004.pdf
- [L5] Jelali & Huang (eds.), *Detection and Diagnosis of Stiction in Control Loops*, Springer 2010: no single shape
  method is conclusive.
- [L6] Desborough & Miller, "Increasing customer value of industrial control performance monitoring", CPC-VI 2002:
  service factor = time in normal mode over the time the loop should be in service.
- [N1] Endress+Hauser, NAMUR NE 107: F = invalid signal; C = signal temporarily invalid (simulation, test); S = outside
  specification; M = still valid. https://www.us.endress.com/en/support-overview/learning-center/namur-ne-107
- [R1] GE iFIX Ratio Bias block. https://gevernova.com/software/documentation/ifix/version65/database-manager/dbm_block_rb_dlg.htm
- [R2] Yokogawa JUXTA VJXS ratio setter, Y = K1·(X+A1)+A2. https://www.manualsdir.com/manuals/360373/yokogawa-juxta-vjxs.html?page=5
- [T1] Seborg, Edgar, Mellichamp, Doyle, *Process Dynamics and Control*, 4th ed.: FOPDT ramp response, cascade and
  ratio control, averaging level control.
