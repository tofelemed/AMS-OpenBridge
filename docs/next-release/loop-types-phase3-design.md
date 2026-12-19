# Loop types Phase 3: System Response for cascades (design, as built)

Branch `feat/loop-types-p3` (from 3a2137b4 = Phase 1 + Phase 2 + H1 + lab test plant). Change numbers CHG-290..CHG-296
(CHG-297..299 reserved for lab fixes). Plan: `loop-types-implementation-plan.md` section 3, Phase 3 table (3.1..3.5).
Rules: `loop-types-and-instrument-health-sme-logic.md`, `loop-types-centum-mode-logic.md`. Earlier phases:
`loop-types-phase1-design.md`, `loop-types-phase2-design.md`. System Response itself: `system-response-*.md`.

---

## 1. In plain words

- **A cascade has two loops, one inside the other.** The slave (inner, e.g. a flow loop) moves the valve. The master
  (outer, e.g. a temperature loop) does not move a valve: its output is the slave's set point.
- **System Response now knows this.** For a confirmed cascade:
  - the **slave** is modelled as before (its output drives its valve). It is also captured while it is in CAS, because
    in CAS its set point comes from the master; such a step is called a *cascade set-point step*;
  - the **master** is modelled against the slave's set point (its own output), **only while the cascade is closed**
    (slave in CAS). If the cascade opens during a response, that response is cut off ("cascade not closed").
- **Every cascade response event records both loops' modes** (at the start and at the end), the cascade state and the
  partner loop, so a reader can see in what situation the event was taken.
- **Speed ratio from the two models.** Once the slave has a model and the master has one, the engine compares how fast
  each loop reacts. A good cascade has a master at least 4 times slower than its slave (10 preferred); 3 or less is poor.
  When the samples are too slow to tell a loop's speed, the ratio is **"not resolvable"** instead of a guessed number.
  This ratio replaces the Phase 2 stand-in from integral times wherever it can be resolved; the cause "too close in
  speed" uses it.
- **Split range and feedforward:** only the building blocks are in (which side of the split a sample is on; a place for
  the feedforward signal). They switch on when the extra signals arrive (Phase 5).
- **Every loop that is not in a confirmed cascade gives exactly the same System Response results as today**, byte for
  byte (events, ids, run ids, hashes, models, evidence). This is proven by a test with frozen digests.
- **No screen changes now.** The new data is stored and readable through the API; the screens come in Phase 6.

---

## 2. The rules, as built

### 2.1 Who is a cascade member (CHG-290, `response/cascade/CascadeRole`)

A sample is a cascade member when its `loopStructure` (Phase 1 envelope) has a CASCADE membership with role MASTER or
SLAVE **and** a partner of the other role (`PairEvaluator.cascadeMembership` / `partnerOf`, same rule as Phase 2). Any
other structure (links only, split range, ratio, a cascade without the other role) is standalone for System Response.
The role signature is `structureId|role|partner`.

### 2.2 Master: modelled against the slave set point, only while closed (items 3.1, 3.3; CHG-290)

| Rule | As built |
|---|---|
| Input of the master's model | Its own output (OP). CENTUM rule (owner): master output range = slave SP range = slave PV range, so the master OP *is* the slave SP target while the cascade is closed. |
| Input path | New command path `SLAVE_SP_WHILE_CLOSED` -> `InputPathResolver` path `SLAVE_SP_TO_PV`, `u_applied_available = true`, reason `MASTER_OP_IS_THE_SLAVE_SP_WHILE_CLOSED`. The old `OP_TO_SLAVE_SP` (not available) is unchanged. |
| Estimator legality | `EstimatorRegistry` 4-argument overloads: `SLAVE_SP_TO_PV` with the applied input available is treated like `OP_TO_PV` (closed-loop PEM for servo / cascade SP steps). The 3-argument methods are unchanged. |
| When captured | Only while the cascade state is CLOSED (Phase 2 `CascadeState` from both modes, the slave decides). The master's own mode test is replaced by "closed". |
| Leaving | When the cascade stops being closed during an event, the event is censored `CASCADE_NOT_CLOSED` (new censor reason, `CaptureStateMachine.onCascadeNotClosed`). |
| VP | Never used for the master (`forceOp`): the master has no valve. |
| Partner data | The slave's newest mode within 30 s (`RoleDefaults.PARTNER_MAX_AGE_S`), kept in `PartnerTrack`. Older or missing = state UNKNOWN = not closed: the master is not captured. |

### 2.3 Slave: inner model, CAS captured (items 3.3; CHG-290)

| Rule | As built |
|---|---|
| Input of the slave's model | Its own output (or VP where usable), path as today. |
| When captured | In the job's capture modes (AUT, owner 22 Nov) **and** in CAS / RCAS (its normal cascade mode). |
| Set-point step in CAS / RCAS | Typed `CASCADE_SP_STEP` (the set point came from the master); same closed-loop method as `SERVO_STEP`. In AUT a step stays `SERVO_STEP`. |
| AUT <-> CAS on the slave | Not a censor (both are captured modes); the end modes are recorded. |

### 2.4 Inner first, then outer (item 3.3; CHG-292)

The pair stage keeps the slave's newest model (inner) and the master's newest model (outer). No ratio without the inner
model (`INNER_MODEL_MISSING`); then no ratio without the outer model (`OUTER_MODEL_MISSING`). The outer model only exists
from closed-cascade events (2.2), so "outer only while closed" holds by construction.

### 2.5 What is stored on each cascade response event (item 3.2; CHG-291, `response/cascade/CascadeStamp`)

A `cascade` object on the G12 result JSON (written after `controller_snapshot`, only for cascade members):

| Key | Meaning |
|---|---|
| `method_id` | `cascade-response/v1` |
| `structure_id`, `role`, `partner_loop_id`, `model` | the pair; `model` INNER (slave) / OUTER (master) |
| `input` | `MASTER_OP_AS_SLAVE_SP` (master) / `OWN_OUTPUT` (slave) |
| `reference` | slave only: `REMOTE` (CAS / RCAS: SP from the master) or `LOCAL` |
| `own_mode_at_start`, `partner_mode_at_start`, `state_at_start` | both modes and the cascade state when the event opened |
| `own_mode_at_end`, `partner_mode_at_end`, `state_at_end` | the same when it closed (`UNKNOWN` partner when no fresh partner data) |
| `samples`, `closed_share` | samples in the event and the share taken while closed |

cplm-api already stores the whole G12 payload, so no column is needed for the per-event object.

### 2.6 Speed ratio from the models (item 3.4; CHG-292, `response/cascade/SpeedRatio`)

| Step | Rule |
|---|---|
| Model used per role | Newest VALIDATED model, else newest CANDIDATE (`PairResponseFunction.Slot`). |
| Effective time | Self-regulating: dead time + lag(s) (theta + tau, or theta + tau1 + tau2), basis `DEAD_TIME_PLUS_LAGS`. Integrating: the event's observed closed-loop t63, basis `CLOSED_LOOP_T63`; none -> `INTEGRATING_WITHOUT_T63`. |
| Ratio | outer effective time / inner effective time. |
| Not resolvable | A model whose effective time is shorter than 3 sample intervals of its event (subgate A `sample_grid_s`) -> `NOT_RESOLVABLE`, reason `SAMPLES_TOO_SLOW`. When only the inner model is too fast, `ratio_lower_bound` = outer / (3 x inner grid) is recorded; the state stays NOT_RESOLVABLE. |
| Bands | Phase 2 role defaults: POOR <= 3, GOOD >= 4 (10 preferred), ACCEPTABLE between. |
| Where it goes | A pair record (`record_kind` `CASCADE_PAIR_RESPONSE`, `cascade-pair-response/v1`) on the response results topic, keyed by the master -> cplm-api `analytics.cascade_response_pair` -> the newest record goes onto both members' structure envelope (`speedRatio`) -> the Long job's pair measures. |
| Long job use (CHG-294) | `PairMeasures`: a resolved model ratio wins (basis `MODEL`); otherwise the Phase 2 integral-time proxy stays, with `speed_ratio_model_state` / `speed_ratio_model_reason` added to the pair assessment so the reader sees why. Cause rule 6 (TOO_CLOSE_IN_SPEED) reads the resulting band. |

### 2.7 Split range: one model per side (item 3.5; CHG-295, `response/cascade/SplitRangeSides`)

Structure only. A sample's side from the controller output and the split point: `A`, `B`, `AT_SPLIT` (inside the dead
band) of the output; an event whose input lies clearly on both sides is `CROSSED` and would be censored `SPLIT_POINT_CROSSED`; the holdout key
gets the side so each side has its own model history. **Not wired**: the engine applies only CASCADE rows, so split-range
loops are standalone for System Response (parity test variant SPLIT). Wiring needs per-valve signals (Phase 5).

### 2.8 Feedforward: a second input (item 3.5; CHG-295, `response/cascade/FeedforwardInput`)

Structure only. The feedforward signal is read from the sample's role observation `ff` (NaN unless present and good);
an event during which it moves beyond the step floor would be censored `FEEDFORWARD_MOVED` (until a two-input estimator
exists). **Not wired**: the signal arrives in Phase 5.

---

## 3. Technical part

### 3.1 Data flow in the Response job (`CplmResponseAnalysisJob`)

```
samples -> flatMap CascadePartnerFanout (uid cplm-response-partner-fanout)
             emits the sample, plus a peer copy to its cascade partner (stateless, from the sample's own loopStructure)
        -> keyBy(peerOfLoopId ?: loopId) -> ResponseProcessFunction (uid unchanged)
             peer copy  -> PartnerTrack update, nothing else
             standalone -> ResponseCapture.onSample(s, vp)              (the old call; no new state touched)
             member     -> CascadeResponseStep.onSample(...)            (RoleInput, stamps, context)
             results    -> main output (unchanged); members also -> side output PAIR_NOTES (PairModelNote)
        PAIR_NOTES -> keyBy(structureId) -> PairResponseFunction (uid cplm-response-cascade-pair)
        results.union(pair records) -> the existing results sink
```

- New keyed state in `ResponseProcessFunction`: `responseCascadePartner` (`PartnerTrack`, up to 64 partner samples in
  120 s) and `responseCascadeContext` (`CascadeResponseContext`: role signature, open event's start modes). Both are
  only read or written for cascade members and peer copies.
- `ResponseCapture` (Kryo state) has **no new field**: the role arrives per call (`RoleInput`), the command path is the
  existing field. Detector settings moved to `CaptureDetectorSettings` (verbatim) to keep the file under 500 lines.
- A role change while an event is open (structure confirmed / ended, partner changed) censors it `CONTEXT_CHANGED` via
  `ResponseCapture.onContextChanged` (same as a binding change today).
- CHG-308 (after Phase 3, H2 design section 9): the instrument-health context topic is joined in the same operator
  (uid unchanged; now two inputs, `ResponseHealthProcess` wrapping the same per-loop step, new keyed map state
  `responseHealth`, consumer group `<response group>-health-in`). Under ENFORCE an event taken on a failed or
  function-checked PV transmitter / own positioner is censored HEALTH_INELIGIBLE; under WATCH only `health_watch_note`.
  A cascade partner's devices never censor. CHG-309: the same in response recalculation.

### 3.2 Storage and API (CHG-293, cplm-api)

| Item | Where |
|---|---|
| Table | `analytics.cascade_response_pair` (pair_record_id PK, structure_id, master/slave loop ids, speed_ratio, state, reason, basis, ratio_lower_bound, inner/outer event ids and model states, computed_at_ms, purpose, the whole record as jsonb); index `ix_cascade_response_pair_structure (structure_id, computed_at_ms DESC)`; no FK. `database/scripts/76_cplm_cascade_response.sql`, `scripts/cpm-28-cascade-response.sql` (+ `.rollback.sql`), appended to `migration/schema/03-traverse_cplm.sql`; also ensured at start-up (`CascadePairSchema`). |
| Consumer | `ResponseResultStore` routes `record_kind = CASCADE_PAIR_RESPONSE` before the event-id check; upsert on `pair_record_id`. A pair record on the backfill topic is dropped (counted). |
| Envelope | When the newest record's (state, value to 0.1, reason) changes, both members' evidence is re-published; the CASCADE membership gets `speedRatio {value, state, basis, reason, atMs, innerEventId, outerEventId}` after `partners`. Without a record the envelope is byte-identical. |
| Read endpoint | `GET /api/v1/cpm/structures/{structureId}/response?limit=20` (1..200, `analytics.view`): `{structureId, latest, history[]}`; 404 for an unknown structure. |
| Retention | The RESPONSE evidence retention (90 days at the plant) via `EvidenceRetentionSweeper`; the newest record per structure is always kept. |

### 3.3 Files

Flink (`src/flink/src/main/java/com/ams/flink/cplm/`): new `response/cascade/` (CascadeRole, CascadeResponseRules,
RoleInput, PartnerTrack, CascadeResponseContext, CascadeStamp, CascadeResponseStep, CascadePartnerFanout, PairModelNote,
SpeedRatio, PairResponseRecord, PairResponseFunction, SplitRangeSides, FeedforwardInput), new
`response/CaptureDetectorSettings`; changed `response/ResponseCapture`, `response/CplmResponseAnalysisJob`,
`response/BoundedResponseReplay`, `response/ResponseEvaluator`, `response/G12Result`, `response/event/CaptureStateMachine`,
`response/event/InputPathResolver`, `response/estimation/EstimatorRegistry`, `CplmLoopStructure` (Membership speed-ratio
fields), `CplmLoopStructureParser`, `structure/PairMeasures`, `structure/PairEvaluator`, `structure/PairAssessment`.
cplm-api: `Services/Structures/CascadePair*.cs`, `ResponseResultStore`, `CplmResponseConsumerService`,
`StructureEnvelope`, `CpmStructuresController`, `EvidenceRetentionSweeper`, `Program.cs`.

---

## 4. Standalone loops are unchanged (parity proof)

| Proof | Where |
|---|---|
| A standalone loop's live results, live evidence and bounded-replay results over a 4 h scenario (servo steps, a manual output step) have the digests recorded on the Phase 2 code (3a2137b4, built separately with the same test); the records were also dumped from both builds and compared. Only the fit's wall-clock time (`subgates.D.outputs.fit_ms`) and the build identity are left out, and the G12 fit budget is lifted (it is wall-clock: on a loaded machine a 15 s fit can overrun the 20 s budget in one run and not the next, which first showed as a false difference) | `LoopTypesPhase3ParityTest.aStandaloneLoopIsFrozen` |
| The same digests with a links-only structure, a split-range membership, a ratio membership and a cascade membership without a partner of the other role | `LoopTypesPhase3ParityTest.aLoopInNoCascadeIsByteIdentical` |
| No `cascade` object on a standalone result | same tests |
| Kryo state field lists of `ResponseCapture`, `CaptureStateMachine`, `ResponseEvent` unchanged | `LoopTypesPhase3StateTest` |
| Long / Fusion frozen digests unchanged (the envelope's `speedRatio` exists only on CASCADE memberships) | `LoopTypesPhase2ParityTest`, `LongMarkCalculatorTest`, `FusionStepTest` |

Why it holds by construction: a non-member takes the old `ResponseCapture.onSample(s, vp)` path (now `onSample(s, vp,
null)`, every new branch starts from `role != null`); the fan-out passes it through untouched (no partner); event ids
(`ResponseEvent.idFor(loop, t0, type, bundleHash)`), method run ids, bundle and dataset hashes read nothing new; the 3-arg
`EstimatorRegistry` methods are unchanged; `G12Result.cascade` is written only when non-null.

---

## 5. Savepoint and restart

- **Response job**: per the System Response runbook it is always **resubmitted without state** (its `ResponseCapture`
  state is Kryo; no field was added anyway). New operators: `cplm-response-partner-fanout`,
  `cplm-response-cascade-pair` (new uids; a state-less start creates them). New state descriptors in the existing
  operator are created empty. CHG-308 makes `cplm-response-capture-evaluate` a two-input operator and adds the source
  `cplm-response-health-source` / `cplm-response-health-parse`: a state-less start needs nothing else.
- **Long and Fusion jobs**: the only changed state class is `CplmLoopStructure.Membership` (four nullable fields:
  `speedRatio`, `speedRatioState`, `speedRatioReason`, `speedRatioAtMs`) inside `CplmNormalizedSample` in the Long
  buffers. POJO schema evolution: a Membership saved by the Phase 2 jar (with scales, without ratio fields) and by the
  Phase 1 jar (without both) restores with the new fields null (`LoopTypesPhase3StateTest`). The plant v2.10.3 jar has no
  `loopStructure` at all; that restore was proven in Phase 1 (`CplmLoopStructureSampleTest`) and is unchanged.
- Order: stop Long / Fusion **with a savepoint**, start from it; resubmit Response fresh. A restored sample without a
  ratio uses the integral-time proxy until the envelope carries the model ratio.

---

## 6. Recalculation and replay (what Phase 3 leaves to Phase 4)

`BoundedResponseReplay` (recalculation / backfill of response events, CHG-296) runs the same `CascadeResponseStep`, but
it has no partner samples (it reads one loop's history). So:

- a **master** gets no outer events in a recalculation (no partner = state UNKNOWN = not closed);
- a **slave** gets its inner events as live (CAS captured), stamped `partner_mode_* = UNKNOWN`;
- no pair records are made by the replay (no `PAIR_NOTES` there).

Standalone loops replay byte-identical (parity test). **Phase 4.3** brings the partner's history into the recalculation,
then master events and pair records can be recomputed; until then a cascade window's recalculated response differs from
live on purpose (documented, not a defect).

---

## 7. Tests

Flink (JUnit 4): `response/cascade/CascadeResponseRulesTest` (master closed-only, force OP, slave CAS capture, remote
reference), `response/cascade/SpeedRatioTest` (inner first, outer missing, bands, integrating t63, samples too slow,
lower bound), `response/cascade/CascadeInputsTest` (partner track, fan-out, split-range sides, feedforward),
`response/CascadeResponseLiveTest` (simulated cascade through the real operator: master modelled against the slave SP
while closed; outer events only while closed and censored CASCADE_NOT_CLOSED on opening; slave CASCADE_SP_STEP with both
modes; role change CONTEXT_CHANGED), `structure/PairModelSpeedRatioTest` (envelope ratio into the Long pair measures,
proxy fallback with the model state), `LoopTypesPhase3StateTest` (POJO evolution, new state classes, Kryo field lists),
`response/LoopTypesPhase3ParityTest` (section 4). cplm-api (xUnit): `CascadePairRecordTests`, `CascadePairRoutingTests`,
`CascadePairEnvelopeTests`, `CascadePairViewTests`; `CascadePairStoreTests` (Integration, needs the lab Postgres).
Counts: release notes.

---

## 8. What the UI will need (Phase 6, no UI work now)

| Screen | Needs |
|---|---|
| System Response event list / detail | `CASCADE_SP_STEP` as "set-point step from the master"; censor `CASCADE_NOT_CLOSED` as "cascade opened"; the `cascade` object: role, partner link, both modes at start / end, closed share |
| Master model view | "modelled against the slave's set point" (path SLAVE_SP_TO_PV) instead of "valve" |
| Pair view (structure page) | inner and outer model side by side, speed ratio with its band, or "not resolvable: samples too slow" (+ lower bound), from `GET /structures/{id}/response` |
| Long pair assessment | show the ratio's basis (model / integral times) and the model state when the proxy is used |
| Split range / feedforward | per-side models and feedforward-moved censor (after Phase 5) |

---

## 9. Open questions (not blocking; the option built is marked)

| # | Question | Options | Built, and why |
|---|---|---|---|
| Q1 | The master's model input | a) its own OP as the slave SP target b) the slave's measured SP | **a**: CENTUM doc - master output range = slave SP range; the OP is on every master sample, the slave SP is a partner value up to 30 s old |
| Q2 | Capture the slave in CAS without a job argument | a) yes, by role b) only when the capture-mode argument lists CAS | **a**: CAS is the slave's normal mode (SME note); standalone loops still follow the argument |
| Q3 | Effective time for the ratio | a) theta + lags; closed-loop t63 for integrating b) closed-loop t63 for all c) time constants only | **a**: the SME note compares the loops' own speeds (model), dead time included; integrating models have no lag |
| Q4 | Which model per role | a) newest VALIDATED, else newest CANDIDATE b) VALIDATED only | **a**: plant has few validated models yet (0 reviewed, Nov); the record carries `model_state` |
| Q5 | Not resolvable in the Long job | a) fall back to the integral-time proxy, show the model state b) no ratio | **a**: keeps the Phase 2 behaviour where the models cannot decide (owner accepted Q4 of Phase 2) |
| Q6 | A lower bound >= 4 | a) still NOT_RESOLVABLE, bound shown b) GOOD | **a**: the plan's literal rule ("not resolvable when samples are too slow"); the bound is visible for the reader |
| Q7 | Slave AUT <-> CAS during an event | a) no censor b) censor | **a**: the slave controls the valve in both; the change is recorded in the end modes |
| Q8 | Recalculation of cascades | a) as built in 6 (no outer events) b) skip cascade members | **a**: slave inner events are still valid; Phase 4.3 completes it |
| Q9 | Split range / feedforward now | a) structure only b) wire with the current signals | **a**: the plan says structure only; the signals arrive in Phase 5 |
| Q10 | Pair-record retention | a) RESPONSE evidence days (90 at the plant), newest per structure kept b) forever | **a**: same lifetime as the events it compares |
