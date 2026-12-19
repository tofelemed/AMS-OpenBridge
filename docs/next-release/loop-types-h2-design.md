# Loop types H2: instrument health in the engine (design)

Part of [loop-types-implementation-plan.md](loop-types-implementation-plan.md), section 4, Phase H2. Branch
`feat/loop-types-h2` (from abfbe1ce = Phase 1 + Phase 2 + H1 + lab fixes). CHG-300..307; CHG-308..309 = the System
Response hook (section 9, built 19 Dec 2026 on `feat/loop-types-fix` after Phase 3).
Status: **built 18 Dec 2026**, unit tests listed in [loop-types-release-notes.md](loop-types-release-notes.md) (H2
section); database and end-to-end tests pending the lab. Backend only (Flink jar + cplm-api + SQL); the screens come in
Phase 6. System Response was not part of this phase; its hook was wired after Phase 3 (section 9).

## In plain words

- The engine now **reads the device state of every linked instrument** (from the PRM feed of H1) and knows what each state
  means for each loop: a failed transmitter means "no verdict, the instrument is the cause"; a failed valve positioner
  means "no valve finding, the PV figures stay"; a calibration or an out-of-specification device makes the result
  "limited"; maintenance is a note only; a device that never reported is "not checked", **never healthy**.
- It looks at the **whole window**, not only the newest state: a fault for one minute at the end of a 12-hour window is a
  short fault (a note), not a reason to throw the window away. A fault for more than half of the window blocks.
- In a **cascade**, each loop also watches its partner's transmitter and valve. A failed slave transmitter is the slave's
  problem; the master is "limited by partner" and makes no tuning or cause claim. Both loops reach the same answer.
- Five faults of the old health chain are fixed (section 2): no failed device can read healthy any more.
- A **watch-only switch** (site-wide, and per unit) decides whether health may change results. At go-live it is
  **WATCH** everywhere: the state is visible and recorded, and for every window CPA writes what health **would** change
  (the "health effect" list) - but **no published result changes**. After two weeks of watching, an Admin or SuperAdmin
  switches it to ENFORCE unit by unit (or for the site). Switching earlier needs an explicit "I know it is short" tick.
- The **new instrument links replace the old device binding table** as the engine's source (owner decision O-6). The old
  rows are copied into the new links once; the old table stays readable as history; nothing writes it any more.
- Backfill recalculation, replay, the historical rebuild and on-demand evaluation use **the same health** as the live
  engine, read from the same topic, so they give the same answer.

## 1. Where it lives

| Piece | Where | CHG |
|---|---|---|
| Device state per PRM row: per-diagnostic flags, "No comm" mark, PRM ordering rule, no STALE for PRM | Flink `health/DeviceStateMachine`, `HealthInterval` | 300 |
| Which diagnostic reaches which signal; the worst diagnostic wins; unknown outputs count | Flink `health/HealthEligibilityPolicy` | 300 |
| Lanes: one record per binding, clipped to the link's validity; NOT_CHECKED for a silent device; the switch stamped on it | Flink `health/CplmInstrumentContextJob`, `LoopHealthContext`, `LoopBindings` | 301 |
| Window reading (shares of each state per lane) | Flink `health/HealthTimeline`, `LaneShare`; `fusion/HealthLanes.windowed` | 302 |
| Effects table, flags, cascade hook | Flink `health/HealthEffects`, `fusion/HealthVerdict`, `structure/CauseRules.applyHealth`, `PairHealthInput.positioner` | 303 |
| Switch in the engine, HEALTH_EFFECT records | Flink `health/HealthModes`, `fusion/HealthFusion`, `fusion/HealthEffectRecord`, `CplmGateFusionStreamJob` | 304 |
| Switch storage, API, links → `cplm.loop.binding` projection, old path retired | cplm-api `Services/Instruments/*`, `CpmInstrumentHealthModeController`, SQL 77 / cpm-29 | 304, 305 |
| Backfill, replay, historical rebuild, on-demand | Flink `health/HealthHistory`, `CplmParameterUpdateReader.readDeviceIntervals`, `WindowEvaluation`, `RecalcWalk`, `CplmHistoricalReplayJob`, `EvidenceReconstruction`, `ondemand/*` | 306 |
| Engine reseed after a fresh start | cplm-api `EngineReseed`, `POST /instruments/reseed-engine` | 307 |

No new Kafka topic, no new Flink job, no new consumer group. HEALTH_EFFECT records ride the existing compacted context
topic `traverse.cpa.context.instrument-health.v1` (key `effect:<loop>:<kind>`); cplm-api's health mirror stores them.

## 2. The five faults (H2.1)

Each has a test that shows the old behaviour and the fixed one (section 10).

| # | Fault (analysis 8.5) | Fix |
|---|---|---|
| 1 | A failed positioner changed nothing | A positioner lane (VP, or OP with kind VALVE_POSITIONER, one lane per valve) failed for >= 50 % of the window: stiction and geometry are disqualified (`stiction:/geometry:INSTRUMENT_POSITIONER_FAILED`), G7, G8, G9, G14 = NOT_EVALUATED, flag HEALTH_POSITIONER_FAILED. PV figures stay. In a cascade, a failed slave positioner turns SLAVE_VALVE into INSTRUMENT |
| 2 | Flags and variables of all diagnostics were pooled: a whole-device F plus any message on another variable read healthy | The interval keeps each diagnostic's own flags, variables and impact; each is judged on its own and the worst wins. Flags no diagnostic carries hit the whole device |
| 3 | A device variable CPA does not know read as "independent", so a failure passed as healthy | Only another signal of the **same loop** (`<loop>.<role>`) named is independent. Any other name counts. When the link names the output it reads (`variable_id`), only that output counts |
| 4 | After a link was replaced or removed, the old device's fault could stay on the loop | Each lane is clipped to its link's validity (`valid_to` of an ended link); cplm-api publishes open **and** ended links, so the engine always knows where a link ends. A linked device that never reported is NOT_CHECKED over its link |
| 5 | A late correction overwrote the live state (one record per role in the fusion job) | The fusion job keeps one entry per lane interval (`lane|from|revision`); at each instant the highest revision wins, so a correction of the past changes only the past. The display shows the record in force at the window end |

PRM rule (H1 hook 3): rows of a change-only producer (`--change-only-producers`, default `cpa-prm-adapter`) are ordered by
their corrected observed time, never by arrival; a row older than the last real state changes nothing (cplm-api
`PrmStateRule` does the same). No STALE for them (H1 hook 2): PRM sends changes only, no heartbeat. For the same reason a
source OFFLINE notice does not mark them (it would never clear: an unchanged device is never re-sent); PRM reports a comm
loss per device (code 30). Code 30 (comm loss =
an incomplete snapshot): the last real state is kept with a "No comm" mark; never F; a real row at or after the comm loss
clears the mark, so an F after code 30 is never hidden.

## 3. Effects per device state (H2.2, SME note 4.3)

The share is the part of the window the lane spent in the state. BLOCK = 50 % (`RoleDefaults.INSTRUMENT_BAD_SHARE`),
MATERIAL = 10 %.

| State (NE107) | PV transmitter (main device) | Valve positioner | Redundant / compensation / dependency | Partner's device (cascade) |
|---|---|---|---|---|
| **F** failure / measurement invalid | >= BLOCK: no verdict (`EXCLUDED_INSTRUMENT_HEALTH`), cause instrument. >= MATERIAL: limited. < MATERIAL: note SHORT_FAULT | >= BLOCK: no valve finding (fault 1), PV figures stay | limited | LIMITED_BY_PARTNER flag; cascade cause rule 1 (section 4) |
| **C** function check | limited + FUNCTION_CHECK flag | limited | limited | LIMITED_BY_PARTNER |
| **S** out of specification | limited (HEALTH_LIMITED) | limited | limited | LIMITED_BY_PARTNER |
| **M** maintenance | note (HEALTH_MAINTENANCE), never blocks | note | note | note only |
| Stale / unknown / offline collection | limited | limited | limited | LIMITED_BY_PARTNER |
| Linked, never reported | NOT_CHECKED caveat (never healthy) | same | same | same |
| No comm (code 30) | the last real state's effect + note NO_COMM | same | same | same |
| No link at all | HEALTH_NOT_CONFIGURED, as before | same | same | - |

"Limited" = the engine's existing HEALTH_LIMITED flag and the caveat on claims; it never adds or subtracts score (SME
principle "no arithmetic on flags"). The F / C / S / M rows are evaluated per diagnostic (fault 2).

## 4. Roles and structure dependencies (H2.2, SME note 4.2)

Signal kinds come from the link (`kind`): PRIMARY, VALVE_POSITIONER, REDUNDANT, COMPENSATION, DEPENDENCY. cplm-api adds,
for every confirmed cascade, the partner's PV and VP devices as `PARTNER_PV` / `PARTNER_VP` (kind DEPENDENCY,
`partner_loop_id` set, valid only while the structure is). Lane keys: `PV`, `VP`, `OP`, `OP#VALVE_POSITIONER#<device>`,
`PARTNER_PV`, `PARTNER_VP`, `<role>#<kind>#<device>`.

| Loop | Lanes | Effect |
|---|---|---|
| Standalone | PV, VP / OP positioner | table above |
| Cascade master | own PV, VP; PARTNER_PV, PARTNER_VP (slave) | slave transmitter failed: cause INSTRUMENT on the slave; master counted on partner (Phase 2 attribution: no tuning or cause claim) + LIMITED_BY_PARTNER |
| Cascade slave | own PV, VP; PARTNER_PV, PARTNER_VP (master) | master transmitter failed: cause INSTRUMENT on the master (Phase 2 rule 1; see open question Q1) |
| Split range | one positioner lane per valve | the worst valve counts for the pair hook; each valve's F disqualifies valve findings |
| Ratio / feedforward / compensated flow | DEPENDENCY / COMPENSATION lanes | limited |
| 2-out-of-3 / median | PRIMARY + REDUNDANT lanes | primary F blocks; each redundant bad = limited (Q3) |
| Override | PRIMARY per selectable PV | every linked PV counts (the selector state is not known yet; Q4) |

**Cascade hook.** Phase 2's `PairHealthInput` (was `NONE`) is answered from the lanes
(`HealthEffects.pairInput`): `measurement(loop)` from PV or PARTNER_PV, `positioner(loop)` from VP / OP positioners or
PARTNER_VP. INVALID when F >= BLOCK, VALID when healthy + note >= 50 %, else UNKNOWN (never a fault by itself).
`CauseRules.applyHealth` runs before fusion (in `FusionStep` and `WindowEvaluation`): rule 1 from device states (slave
first) and "SLAVE_VALVE with VP not following + slave positioner failed → INSTRUMENT". Both loops of a pair hold both
devices, so both decide the same cause and Phase 2's "one problem per pair" stays consistent. It is wired at fusion, not
in the Long job: the Long job has no health stream and its restore took 45 min at the plant.

## 5. Across the window (H2.3)

The fusion job keeps every lane interval that can still touch a window (it drops closed intervals that ended more than
26 h before the newest window end). For a window [start, end) each lane is swept: at each instant the record in force is
the highest revision, then the latest start, then the latest emitted; its state adds its duration to the lane's share
(fail, function check, limited, not checked, note, healthy, unlinked; no comm counted on top). Effects use the shares
(section 3). Records written before H2 (no `health_mode` on them) keep the exact old reading (newest per role); once a
loop has H2 lanes its pre-H2 records are ignored.

## 6. The watch-only switch (H2.4)

| Item | Decision |
|---|---|
| Where | `cpm.instrument_health_mode`: one SITE row (scope `*`) and optional UNIT rows (scope = `loop_registry.unit`). Every change is a `cpm.instrument_health_mode_history` row (who, when, from, to, note, short-watch acknowledgement) and an audit event `CPM_INSTRUMENT_HEALTH_MODE_CHANGED` |
| Default | **No row = WATCH.** At go-live nothing is configured, so every loop is watch-only |
| Who | Admin / SuperAdmin (O-1). `PUT /api/v1/cpm/instruments/health-mode` `{scope: SITE|UNIT, unit?, mode: WATCH|ENFORCE|null, note, acknowledgeShortWatch}`; null clears a unit override |
| 14-day guard | ENFORCE is refused (409) unless the scope has watched >= 14 days or `acknowledgeShortWatch` is set (recorded). Watching starts at the scope's earliest open link (its start, or its creation when entered with an earlier installation date) |
| How it reaches the engine | The unit's effective mode and its full timeline (`health_mode_history`, at most 50 steps) ride on the loop's `cplm.loop.binding` value; a switch republishes the bindings of the affected loops. The context job stamps them on every lane record |
| Which mode a window uses | The mode in force at the **window end** (so a window never mixes modes; Q5) |
| WATCH | The lanes are read and the device states stay visible (instrument screens, `cpm.loop_health_context`), but the verdict is fused with `HealthLanes.none()` - **byte-identical to a loop with no link**. If health would change the verdict, a HEALTH_EFFECT record says what (`changed`: diagnosis, severity, family, confidence, G0..G15, cascade cause, flags; `with` / `without`; `effects`; lanes; `applied=false`) |
| ENFORCE | The verdict uses the lanes; the HEALTH_EFFECT record says what health changed (`applied=true`) |
| Review | `GET /api/v1/cpm/instruments/health-effects?unit=&loopId=&from=&to=` (rows kept 90 days). The Long job marks every 15 min, so a lasting effect is written again only after 12 h of window time; a new or different effect is written at once. Only the live Fusion job writes them (not backfill or replay) |

How "unchanged while watching" is proven: (a) unit test - the same long results through the real fusion operator with
and without failed PV + positioner lanes under WATCH give identical verdict lists (and digests); (b) FusionStepTest's and
LongMarkCalculatorTest's frozen digests are unchanged (pre-H2 records read as before); (c) on the lab, the bulk
recalculation of a window range with watch-only health compares equal to the same range before the jar swap.

## 7. Links replace the old binding table (O-6, CHG-305)

- cplm-api publishes `cplm.loop.binding` (value version 2, `source: instrument_link`) from `cpm.instrument_link` on every
  link change (with the cascade partners), beside every evidence re-publish (a structure change re-publishes the pair),
  on every switch change (the unit's loops, or all for the site) and on `POST /instruments/republish-bindings` (all loops). Device id =
  tag key, source `prm`. A loop whose links were all removed publishes an empty list (NOT_CONFIGURED); a deleted loop
  keeps its last value.
- SQL 77 / cpm-29 copies the old `cpm.signal_device_binding_history` rows whose device is in the catalogue into
  `cpm.instrument_link` (link id = old binding id; VP → VALVE_POSITIONER, else PRIMARY; note "migrated from ..."); rows
  that overlap a link already there are skipped and counted. The old POST endpoint now answers 410; the old table stays
  readable (the instrument detail shows it as history).
- The engine still accepts a version-1 value (kind PRIMARY, mode WATCH), so a value published before the swap is safe.

## 8. Bounded paths (H2.5) and the reseed

- Backfill recalculation, historical replay, evidence reconstruction and on-demand evaluation read the DEVICE_INTERVAL
  records of the context topic (`readDeviceIntervals`) and the loop's `cplm.loop.binding` from the parameter registry,
  and rebuild exactly the lanes the context job would have published (`HealthHistory.timeline`: a NOT_CHECKED base per
  link, device intervals clipped on top). The same `HealthFusion.choose` decides (WATCH → none, ENFORCE → lanes, by the
  mode at the window end). Unreadable history → `CPLM_HEALTH_HISTORY_UNAVAILABLE` and the window is fused without
  health, as before H2.
- Limit: the context topic keeps DEVICE_INTERVAL records by key (compacted) - every interval since the device first
  reported - but the plant's **health input** topic keeps 3 days; a window older than the oldest interval reads
  NOT_CHECKED for its linked devices (a caveat, never a fault).
- Reseed (H1 hook 4): after a fresh start of the Instrument Context job (it has a new state name, so the H2 swap is one)
  `POST /instruments/reseed-engine` re-sends each device's last state from `cpm.instrument_state` in the PRM adapter's
  record shape (gateway flag SEED; the mirror skips it), plus the comm-loss row when the No comm mark is set.

## 9. System Response hook (CHG-308 live, CHG-309 recalculation; built after Phase 3)

An event captured while the loop's PV transmitter or one of its own valve positioners was failed (F) or in a function
check (C: calibration, simulation) must never teach a model (G12). One rule, `response/ResponseHealthGate`, used by the
live Response job and by the bounded replay (response recalculation):

| Step | Rule |
|---|---|
| Health read | the loop's H2 timeline across the event - from its pre-support (120 s before the step) to its end, or to now while it is open - through `HealthFusion.choose(timeline, from, to)` (the switch at the span's end decides WATCH / ENFORCE) |
| Blocks | in this order: `HealthEffects.pvFails` (PV transmitter F >= 50 %), the PV transmitter in F or C for >= 10 % (`MATERIAL_SHARE`), `positionerFails` (own positioner F >= 50 %), an own positioner in F or C for >= 10 %. Reason `PV_TRANSMITTER_FAILED:<device>`, `PV_TRANSMITTER_FUNCTION_CHECK:<device>`, `POSITIONER_FAILED:<device>`, `POSITIONER_FUNCTION_CHECK:<device>` |
| Does not block | a fault under 10 % of the span (the short-fault note), S / M / stale / not checked, a cascade partner's devices (they limit, section 4), records written before H2 |
| ENFORCE | the open event is censored HEALTH_INELIGIBLE (`CaptureStateMachine.onHealthIneligible` through `ResponseCapture.setHealthIneligible`) and no new event opens while a block lasts (the span a new event would use = pre-support + step dwell); the result names the reason in `health_exclusions`; it never becomes the holdout and gives no model |
| WATCH (default) | capture and results exactly as without health; a result whose event would have been excluded carries `health_watch_note` = `WOULD_EXCLUDE:<reason>` |

Live (CHG-308): the Response job reads `traverse.cpa.context.instrument-health.v1` from the beginning at every start (the
compacted topic, as Fusion does) with the new consumer group `<response group>-health-in`, keyed by loop and joined to
the samples in the operator `cplm-response-capture-evaluate` (now a two-input operator, `ResponseHealthProcess`, wrapping
the same per-loop step; new keyed map state `responseHealth`, one entry per lane interval, dropped after the 26 h horizon).
The Response job is always resubmitted without state, so the operator change needs nothing at the swap.

Recalculation (CHG-309): `RecalcResponse.replay` takes the loop's `HealthHistory` timeline (the one the recalculated Long and
Fusion windows already use, CHG-306) and `BoundedResponseReplay.withHealth` applies the same rule per sample.

Proof (`ResponseHealthGateTest`): no health, healthy devices under ENFORCE, a 10 s fault under ENFORCE and WATCH (note
removed) all give the frozen Phase 3 standalone digests (results and evidence); ENFORCE with a 200 s function check inside
one event censors exactly that event, and the replay decides the same events the same way.

## 10. Savepoint compatibility

| State | Change | Restore |
|---|---|---|
| Fusion `health-by-role` (MapState of `LoopHealthContextRecord`, POJO) | 6 fields added; H2 entries keyed `lane|from|rev` | Savepoint restore works (POJO evolution, test `H2StateCompatibilityTest`); old entries read as pre-H2 |
| Fusion `cplm-fusion-health-effect-last` (MapState String → String) | new: the last effect record written per window kind | starts empty on restore (the first effect after the swap is written at once) |
| Fusion other state | unchanged | - |
| Instrument Context job machine (Kryo `DeviceStateMachine`) | state renamed `cplm-device-machine-v2` | **Fresh start of this job only** (`--allowNonRestoredState` or no savepoint), then reseed. The plant had no linked device before H2 |
| Context job broadcast bindings (JSON strings) | new optional fields | parsed with defaults |
| Long, Short, KPI jobs | unchanged | savepoint |

## 11. Open questions (option built)

| # | Question | Built |
|---|---|---|
| Q1 | Slave seeing a failed master transmitter: SME table says "note only"; Phase 2 rule 1 says cause INSTRUMENT on the master (slave affected) | Phase 2 rule 1 (Phase 2 defaults accepted); the slave also gets LIMITED_BY_PARTNER |
| Q2 | Thresholds | BLOCK 50 % (same as Phase 2's instrument share), MATERIAL 10 %; constants, not Gate Configuration properties |
| Q3 | 2-out-of-3: "2 bad = not valid" | each redundant bad = limited; primary F blocks. Needs the DCS selection data (loop-types DCS inputs) |
| Q4 | Override: only the selected PV counts | every linked PV counts until the selector state is available |
| Q5 | A switch inside a window | the mode at the window end decides the whole window |
| Q6 | Code 30 | last real state's effect + NO_COMM note (owner decision) |
| Q7 | 14-day guard measured from | the scope's earliest open link (a switch back to WATCH does not restart the count) |
| Q8 | "Not checked" | a caveat flag only; never blocks |
