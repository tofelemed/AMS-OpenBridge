# Loop types Phase 5: ratio, split range, override, feedforward (design)

Changes CHG-355..CHG-374. Branch `feat/loop-types-p5` (from a94e7eab: Phases 1-3, H1, H2, 6A). Plan items 5.1-5.6 of
[loop-types-implementation-plan.md](loop-types-implementation-plan.md); logic from
[loop-types-and-instrument-health-sme-logic.md](loop-types-and-instrument-health-sme-logic.md).

## 1. In plain words

- Four more loop types can now be **confirmed**, not only proposed: ratio, split range, override and feedforward. A
  structure can be confirmed once the signals its checks need are there: as member loops, as structure settings, or as
  extra signals declared on the member loops in the Loop Registry. The screen asks "is it ready?" and gets a list of
  what is there and what is missing, in plain sentences.
- The extra signals (wild flow, ratio set point, valve B position, selected flag, feedforward part, feedforward on/off)
  come from the DCS through the same ingestion path as PV / SP / OP. **No DCS tag name is written in code.** At go-live
  the plant's leaf names are mapped once in the data source's `param_roles`, and declared per loop in the Loop Registry.
- Until those signals arrive, nothing changes for these loops: they are judged as today and only carry a small
  `structure` object saying which signal is missing. Standalone and cascade loops are byte-identical (proven by the
  frozen digests and the parity tests).
- What changes once a structure is confirmed and its signals arrive:
  - **Ratio** (the slave that follows a wild flow): judged like a cascade slave (its set point comes from the ratio
    block). Ratio error and "does the flow follow" are measured; at very low wild flow no ratio error is judged.
  - **Split range** (one controller, two valves): the split point is **not** a limit. Each valve gets its own check
    (does its position follow its demand, is it stuck). The valve-shape check on the whole output counts only when one
    valve held the window.
  - **Override** (two controllers, a selector picks one): a controller is judged only while it is selected. Not being
    selected is **never** a fault; a controller not selected for most of the window is "not judged" with a plain reason.
  - **Feedforward** (a controlled loop whose output also carries a feedforward part): effort and valve shape are
    judged on the feedback part; the feedforward part is removed first.
- System Response: the ratio slave is modelled as an inner loop; the split-range controller gets one model per valve
  side (events across the split point are not modelled); an override candidate is captured only while selected; a
  response event during which the feedforward moved is not modelled.

## 2. How a member signal flows end to end

```
DCS leaf (e.g. FCS0101.PIC10101.VPB)          plant names: mapped at go-live, never in code
  -> OT gateway MQTT (same topic as PV/SP/OP)
  -> ingestion-service: data source param_roles {"VPB":"vp_b", ...}    CHG-356
       unmapped leaf -> dead letter UNKNOWN_PARAMETER (exactly as before)
       mapped leaf  -> tuple top-level number "vp_b" (like p / i / d) and roles{}.vp_b {value, quality, sample_ts_ms,
                       held, age_ms}; never gates emission, never moves event_ts_ms, never enters the tuple quality
  -> Kafka loop tuple (schema 1.1, prefix unchanged)
  -> Flink TupleCodec.memberSignals -> sample.roles["vp_b"]           CHG-359
  -> fan-out: the ratio slave also receives its WILD_FLOW loop's samples, the split controller its VALVE_A / VALVE_B
     loops' samples (only when those member loops exist)
  -> Long job: TypeEvaluator next to the cascade PairEvaluator -> long result "structure" object   CHG-360..363
  -> Fusion: TypeVerdict (exclude / restrict / finish) -> gate result "structure", NOT_APPLICABLE gates, notes  CHG-364
  -> FusionStep: TypeAttribution (split range: the valve finding)                                  CHG-364
  -> Response job: TypeResponseStep (inner model / side models / while selected / FF moved)         CHG-365
```

The structure itself (kind, role, partners, settings) reaches the engine on `cplm.loop.structure` in the evidence
envelope (Phase 1), now with a `settings` object for the Phase 5 kinds (CHG-358). A cascade membership is unchanged.

Member-signal age: a value older than 30 s (contract `member_signal_max_age_s`), or not GOOD, is not used. A partner
loop's PV is matched to the judged loop's sample within the same 30 s.

## 3. The roles and signals

| Kind | Judged role | Other members (judged as standalone) | Member signals (registry role -> tuple role) | Settings |
|---|---|---|---|---|
| RATIO | RATIO_SLAVE | WILD_FLOW loop | WILD_FLOW -> wild_flow (when there is no WILD_FLOW loop), RATIO_SP -> ratio_sp | ratio, ratioLowWildFlow |
| SPLIT_RANGE | MASTER (the controller) | VALVE_A / VALVE_B loops (when the valves are blocks of their own) | VP_B -> vp_b on the controller (VP stays valve A's) | aClosedAt, aOpenAt, bClosedAt, bOpenAt, splitDeadBand |
| OVERRIDE | CANDIDATE (each) | - | SEL -> sel on each candidate (1 = selected) | selector LOW / HIGH (recorded only) |
| FEEDFORWARD | SLAVE (the controlled loop) | FF_INPUT loop | FF -> ff (the feedforward part, % of output), FF_ON -> ff_on (optional, absent = on) | - |

Split points are settings, not signals (they do not move in operation). `open < closed` means the valve opens as the
output falls (valve B in the lab: closed at 50, open at 0).

Role applicability (contract `contracts/loop-roles/v1.json`, rows read by Flink and cplm-api; checks in the order
mode, SP, region limits, control error, effort, oscillation, valve shape, response, interaction):

| Role | Mode | SP (G2) | Limits (G10) | Error (G3) | Effort (G4) | Oscillation (G5/6) | Valve (G7-9, G14) | Response | Interaction |
|---|---|---|---|---|---|---|---|---|---|
| Ratio slave | as today | OFF | as today | RATIO_FOLLOW | WHILE_SP_QUIET | as today | WHILE_SP_QUIET | INNER_MODEL | LINK |
| Split controller | as today | as today | PER_VALVE | as today | PER_VALVE | as today | PER_VALVE | SIDE_MODELS | LINK |
| Override candidate | WHILE_SELECTED | as today | WHILE_SELECTED | WHILE_SELECTED | WHILE_SELECTED | WHILE_SELECTED | WHILE_SELECTED | WHILE_SELECTED | LINK |
| FF controlled loop | as today | as today | as today | as today | FF_REMOVED | as today | WHILE_FF_QUIET | FF_INPUT | LINK |

A role row only acts when the long record carries an **active** `structure` object (signal state OK or PARTIAL).

## 4. Per-type rules (Flink)

All thresholds: contract block `types` (13 values, Java `TypeDefaults`, tested equal). A mask counts when its share of
the window is at least 90 % (the Phase 2 `MASK_FULL_SHARE`).

### 4.1 Ratio (CHG-360, `RatioRules`)

- Wild flow: the WILD_FLOW loop's PV, else the slave's own `wild_flow` signal. Ratio: the `ratio_sp` signal, else the
  `ratio` setting.
- Very low wild flow: the `ratioLowWildFlow` setting, else 5 % of the wild-flow span (from the WILD_FLOW loop's PV
  range), else 5 % of the window's highest wild flow. Below it **no ratio error is judged** and those samples are taken
  out of the control-error check (G3 re-judged per sample on the rest; NA when fewer than the minimum samples remain).
- Judged samples: slave in CAS / RCAS, GOOD, wild flow at or above the limit.
- Ratio error: actual ratio (slave PV / wild flow) outside +-5 % of the ratio on more than 20 % of the judged samples ->
  note RATIO_ERROR_HIGH. Link (slave SP = ratio x wild flow within 1 % of span) -> RATIO_CHECK_LINK when broken.
  Follow (PV tracks SP within 3 % of span) -> `follow_state`. Below-limit share >= 30 % of the window -> note
  RATIO_LOW_WILD_FLOW.
- Slave checks as a cascade slave: SP behaviour OFF; valve shape and effort only while the SP is quiet >= 90 %.
- Notes only, no new diagnosis label: a ratio problem shows as notes and the measured figures.

### 4.2 Split range (CHG-361, `SplitRangeRules`)

- Side of each sample from the controller output and the split points; within `splitDeadBand` (default 2 pp) of the
  split = at the split (neither side). Shares per side, crossings per hour (>= 6 -> note SPLIT_POINT_CYCLING).
- **The split point is not a limit**: G10 (region limits) is judged on the controller's own 0-100 % range as today. An
  output resting at the split point is never a saturation.
- Per valve: demand from the output and that valve's points; position from the controller's VP (valve A) or `vp_b`
  (valve B) or the VALVE_A / VALVE_B member loop's PV. Figures: active share, mismatch share, saturated share,
  closed-by-other-side share, travel. State: NO_VP, NOT_RESOLVABLE, STUCK (position moved < 0.5 pp while its demand
  moved >= 5 pp), VP_NOT_FOLLOWING, VP_FOLLOWS. A stuck / not-following valve -> finding FINAL_ELEMENT_NONLINEARITY
  with `finding_valve` A or B and note VALVE_<X>_<STATE>.
- Whole-output valve shape (G7-G9, G14): counts only when one side held >= 90 % of the window (`dominant_side`, note
  VALVE_SHAPE_ON_VALVE_<side>); otherwise NOT_APPLICABLE with disqualifier SPLIT_RANGE_BOTH_SIDES.
- After persistence (`TypeAttribution`): a verdict of NO_CALL / INSUFFICIENT_EVIDENCE with a valve finding becomes
  DETECTED_FINAL_ELEMENT_NONLINEARITY (band LOW, confidence >= 0.35, note SPLIT_VALVE_FINDING); a banded finding gets
  "Split range: valve X is stuck / does not follow its demand." added; an EXCLUDED_* verdict is never touched.
- Effort (G4) stays as today; travel per valve is recorded for the reader.

### 4.3 Override (CHG-362, `OverrideRules`)

- `sel >= 0.5` = selected. Judged share = selected share (samples without a usable flag count as today).
- Judged share < 70 % -> **EXCLUDED_NOT_SELECTED**, reason "SELECTED:<other candidate>", recommendation "No action on
  this loop: the selector chose <other>. This controller is judged while it is selected." It counts as "not judged"
  everywhere, like the Phase 2 role exclusions. **Never a fault.**
- 70-90 %: judged; control error re-judged on the selected samples only; oscillation, effort, valve shape, limits
  NOT_APPLICABLE (ROLE_MASK_NOT_SELECTED). >= 90 %: everything as today except G3, which is still re-judged on the
  selected samples; note OVERRIDE_SWITCHED when it switched.

### 4.4 Feedforward (CHG-363, `FeedforwardRules`)

- FF part: `ff` (0 while `ff_on` < 0.5). Feedback part = output - FF part.
- `ff_explained_share` = 1 - var(output - ff) / var(output). When >= 30 %, G4 (effort) is re-judged on the feedback part
  (effort ratio x sqrt of the variance ratio against the profile's G4 thresholds); a feedback G4 of PASS also stops the
  effort family being selected (disqualifier FEEDFORWARD_PART). Below 30 % effort is judged as today.
- Valve shape only while the FF part is quiet (within 0.5 % for 60 s) on >= 90 % of the window, else NOT_APPLICABLE
  (ROLE_MASK_FF_MOVING). Note FF_DRIVES_OUTPUT when the FF part explains >= 30 % of the output variance.
- Oscillation is judged on the loop as today (a cyclic FF input is a disturbance the loop sees; the SME note keeps it).

### 4.5 Response (CHG-365, item 5.6 Phase 3 part)

| Kind | Rule | Censor |
|---|---|---|
| Ratio slave | inner model: captured also in CAS / RCAS; an SP step there is CASCADE_SP_STEP (the Phase 3 path) | - |
| Split controller | input = controller output; the event's side is judged at the close; one model per side (own holdout key) | SPLIT_POINT_CROSSED, AT_SPLIT_POINT |
| Override candidate | captured only while selected | NOT_SELECTED |
| FF controlled loop | FF as a second input: an event during which the FF part moved more than 0.5 pp is not modelled | FEEDFORWARD_MOVED |

Every such event carries a `structure` object (method `structure-response/v1`). A loop that is both a cascade member
and a Phase 5 member (plant TIC10102) follows the cascade path only (see open question Q6).

## 5. Results the UI reads

### 5.1 Long / gate result `structure` object (snake case, written after `cascade`; absent outside these structures)

```json
{"method_id":"structure-type/v1","kind":"SPLIT_RANGE","structure_id":"...","role":"MASTER","partner_loop_ids":["..."],
 "samples":720,"signal_state":"OK","signal_share":1.0,"own_judged_share":1.0,"own_exclusion":null,
 "flags":["SPLIT_POINT_CYCLING","VALVE_B_STUCK"],"finding":"FINAL_ELEMENT_NONLINEARITY","finding_valve":"B","reason":null,
 "side_a_share":0.41,"side_b_share":0.52,"at_split_share":0.07,"crossings_per_hour":8.0,"dominant_side":null,
 "valves":[{"valve":"A","position_source":"VP","active_share":0.41,"mismatch_share":0.02,"saturated_share":0.0,
            "closed_by_other_side_share":0.52,"travel_pp":31.5,"state":"VP_FOLLOWS"},
           {"valve":"B","position_source":"vp_b","state":"STUCK", "...": "..."}]}
```

Ratio fields: `wild_flow_source`, `ratio_source`, `ratio_setting`, `low_wild_flow_limit`, `low_wild_flow_share`,
`active_share`, `ratio_error_median_pct`, `ratio_error_outside_share`, `ratio_error_state`, `ratio_link_mismatch_share`,
`ratio_link_state`, `follow_outside_share`, `follow_state`, `sp_quiet_share`, `own_masked_samples`,
`own_masked_good_error_pct`. Override: `selected_share`, `not_selected_share`, `selected_unknown_share`, `selector`.
Feedforward: `ff_on_share`, `ff_quiet_share`, `ff_explained_share`, `feedback_effort_factor`. `signal_state`: OK, PARTIAL,
MISSING, NOT_CONFIGURED (with `reason`: WILD_FLOW_OR_RATIO_MISSING, SPLIT_POINTS_MISSING, FEEDFORWARD_SIGNAL_MISSING, ...).

### 5.2 cplm-api endpoints (CHG-358; all `analytics.view`; writes keep their Phase 1 policies)

| Endpoint | Answer |
|---|---|
| `GET /api/v1/cpm/structures/member-signals` | `{signals:[{role, registryRole, kinds[], carriedBy, unit, required, meaning}], settings:{RATIO:{ratio:"...", ratioLowWildFlow:"..."}, SPLIT_RANGE:{...}, OVERRIDE:{selector:"..."}, FEEDFORWARD:{}}}` (from the contract) |
| `GET /api/v1/cpm/structures/{id}/readiness` | `{structureId, kind, status, ready, items:[{key, label, state:"MET"/"MISSING", loopId?, signal?, detail?, optional?}]}` |
| `POST /api/v1/cpm/structures/readiness` | same body as a new structure, nothing saved: `{kind, ready, items}`; a body a save would refuse gets the same 400 |
| `POST /api/v1/cpm/structures` / `PUT .../{id}` | body gains `parameters` at structure level for the settings (validated: ratio > 0, split points 0..100 and A/B not equal, dead band 0..10, selector LOW / HIGH); Admin / SuperAdmin + ready -> CONFIRMED, otherwise PROPOSED with `message` "Saved as proposed: a split range is not ready to confirm. Enter the split points: ..." |
| `POST .../{id}/confirm` | 409 "This split range cannot be confirmed yet. <missing sentences>" when not ready |
| Loop Registry tag lists (bulk-activate, loop edit) | the six registry roles are accepted as optional tags (`signalRole` WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON); never projected as UNS signal assets |

Readiness items per kind: RATIO `wildFlow`, `ratio`; SPLIT_RANGE `controller`, `splitPoints`, `valveA`, `valveB`;
OVERRIDE one `selected` per candidate; FEEDFORWARD `ffSignal`, `ffOn` (optional, never blocks). A CASCADE is always
ready with no items. Envelope: a Phase 5 membership in `cplm.loop.structure` gains `settings` after `partners` only
when it has some.

## 6. What is configured per loop at go-live

1. **Data source** (ingestion, per gateway data source): add the plant's leaf names to `param_roles`, e.g.
   `{"<valve B leaf>":"vp_b","<selected leaf>":"sel","<FF leaf>":"ff"}`. The leaf names come from the DCS engineer.
2. **Loop Registry**: on each judged loop, add the extra signal tags (role VP_B / SEL / FF / FF_ON / WILD_FLOW /
   RATIO_SP, UNS path, source tag), then re-publish its evidence.
3. **Structure**: create it (kind, members and roles), enter the settings (split points per controller; ratio when the
   DCS has no ratio SP signal), check readiness, confirm. Re-publish the members' evidence.

## 7. Phase 4 hooks (left for the Phase 4 build, CHG-366)

| Hook | Where | What Phase 4 must do |
|---|---|---|
| KPI "judged" counts | KPI services in cplm-api | count EXCLUDED_NOT_SELECTED as not judged (as the Phase 2 role exclusions) |
| KPI drill-down | same | show `structure.flags` / `finding_valve` for split range, ratio error figures for ratio |
| Loop Events | event builder | a split valve finding is one event on the controller naming the valve; an override switch is not an event |
| Recalculation / backfill | `BoundedResponseReplay`, Long recalculation | member signals are not historized in IoTDB yet: a recalculated window has signal_state MISSING (judged as standalone), so recalculated windows differ from live ones for these loops until the member signals are stored |
| Replay / Window Inspector | readers of the long result | show the `structure` object; the Response `structure` stamp |
| Exports | report builders | add kind, role, signal state |

## 8. Open questions (option chosen, per the SME note)

| # | Question | Chosen |
|---|---|---|
| Q1 | Ratio problem: a new diagnosis label or notes? | notes + figures only (no label); the slave's own diagnosis stands |
| Q2 | Split range G4 (effort): per valve or on the output? | on the output as today; per-valve travel recorded (SME to confirm) |
| Q3 | Override: how much "not selected" makes the loop not judged? | < 70 % selected -> EXCLUDED_NOT_SELECTED; 70-90 % masks; contract value |
| Q4 | Feedforward: remove the FF part from oscillation too? | no: oscillation as today, only effort and valve shape (SME table) |
| Q5 | Split points: signals or settings? | settings (they do not change in operation) |
| Q6 | A loop both cascade slave and split controller (TIC10102)? | the cascade path wins in Response; the Long / Fusion apply both (cascade first) |
| Q7 | Override candidate without the SEL signal? | judged as today (never excluded on a guess) |
| Q8 | Member signals historized? | not in this phase (Phase 4 recalculation hook) |

## 9. Change numbers

| CHG | What | Where |
|---|---|---|
| CHG-355 | Contract: Phase 5 role rows, 9 rule names, `types`, `member_signals`, `settings` | contracts, Flink, cplm-api copy |
| CHG-356 | Ingestion: member signals via `param_roles`, top-level + roles{} | ingestion-service |
| CHG-357 | cplm-api: readiness, kind shapes, settings validation, registry roles, tag-map CHECK; SQL 79 / cpm-31 | cplm-api, SQL |
| CHG-358 | cplm-api: envelope `settings`, readiness and member-signal endpoints | cplm-api |
| CHG-359 | Flink: member signals on the sample, settings on the structure, fan-out of WILD_FLOW / VALVE loops | Flink jar |
| CHG-360 | Ratio rules | Flink jar |
| CHG-361 | Split-range rules | Flink jar |
| CHG-362 | Override rules | Flink jar |
| CHG-363 | Feedforward rules | Flink jar |
| CHG-364 | Fusion wiring (`TypeVerdict`) and the split valve finding (`TypeAttribution`) | Flink jar |
| CHG-365 | System Response for the four types | Flink jar |
| CHG-366 | Phase 4 hooks (section 7), not built here | - |
| CHG-367..374 | reserved for lab fixes | - |

## 10. State and savepoints

- Long / Fusion: `CplmLoopStructure.Membership` gains nullable settings fields (POJO evolution, restore proven in
  `LoopTypesPhase5InputsTest`); the long result gains `structure`. Stop with a savepoint, start from it.
- Response: new state `responseTypeContext` / `responseSideHoldout`; resubmitted **without state** as always.
