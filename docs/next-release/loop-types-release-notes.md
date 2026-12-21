# Loop types + instrument health: release notes (collected while building)

One release at the end (owner, 18 Dec 2026). Items are added phase by phase; they become the runbook, `changes_tracker.md`
and `prod_decision.md` entries at release time.

## Order of steps at the plant

| # | Step | From |
|---|---|---|
| 1 | Run `scripts/cpm-26-control-structures.sql` **before** swapping cplm-api (rollback: `cpm-26-control-structures.rollback.sql`) | Phase 1 |
| 2 | Run `scripts/cpm-27-instruments.sql` **before** swapping cplm-api (rollback: `cpm-27-instruments.rollback.sql`); it prints cpm-27 OK with tables 5 of 5 and both link constraints | H1 |
| 2b | Run `scripts/cpm-28-cascade-response.sql` **before** swapping cplm-api (rollback: `cpm-28-cascade-response.rollback.sql`); it creates `analytics.cascade_response_pair` (empty) | Phase 3 |
| 2c | Run `scripts/cpm-29-instrument-health-h2.sql` as postgres **before** swapping cplm-api (rollback: `cpm-29-instrument-health-h2.rollback.sql`, stop the new cplm-api first); it prints cpm-29 OK with tables 3 of 3 and context columns 4 of 4 (see "H2 at the plant") | H2 |
| 2d | Run `scripts/cpm-30-loop-types-phase4.sql` **before** swapping cplm-api (rollback: `cpm-30-loop-types-phase4.rollback.sql`); it prints cpm-30 OK with 4 of 4, 5 of 5 and the affected index | Phase 4 |
| 2e | Run `scripts/cpm-31-member-signal-roles.sql` **before** swapping cplm-api (rollback: `cpm-31-member-signal-roles.rollback.sql`); it widens the `cpm.loop_tag_map` role CHECK by the six member-signal roles | Phase 5 |
| 2f | Run `scripts/cpm-32-loop-types-r02.sql` **before** swapping cplm-api (rollback: `cpm-32-loop-types-r02.rollback.sql`); it adds `required_duty` and `linked_loop_id` | R02 |
| 2g | Run `scripts/cpm-33-loop-class.sql` **before** swapping cplm-api (rollback: `cpm-33-loop-class.rollback.sql`); it adds `cpm.loop_registry.loop_class` (empty = Standard) | R02 E |
| 3 | Swap cplm-api and ingestion-service (PRM adapter; Phase 5 member signals); nothing subscribes to PRM until step 6. After the swap the KPI daily job re-stores the kept days once (rule versions 3, 4 and 5 move together: one re-store, expect one longer pass) | Phase 1, H1, Phase 4, Phase 5 |
| 4 | **Bulk re-publish evidence for all loops**, so typed links, `cplm.loop.structure` and the B3 value reach the engine at once | Phase 1 |
| 5 | Swap the Flink jar: stop the Short, Long, Fusion and Condition jobs **with a savepoint**, start them from it (proven on the lab 20 Dec with `scripts/sim/looptypes/lab-engine-switch.ps1` + `scripts/flink-upgrade-job.ps1` for Condition). Instrument Context, System Response and On-Demand start **fresh**; then `POST /instruments/republish-bindings` and `POST /instruments/reseed-engine`. Long can take about 45 min to run again after its restore | Phase 2, R02 |
| 5b | Same jar swap: resubmit the System Response job **without state** (as always for that job); it now has two new operators (`cplm-response-partner-fanout`, `cplm-response-cascade-pair`) and (CHG-308) reads the instrument-health context topic with the new consumer group `<response group>-health-in` (source `cplm-response-health-source`). Phase 5 adds the state `responseTypeContext` / `responseSideHoldout`. Long / Fusion still restore from their savepoints (POJO evolution of `Membership`) | Phase 3, CHG-308, Phase 5 |
| 5c | Same jar: the backfill / replay / on-demand jobs pick up the new jar at their next submission (Phase 4: partner data and the structure of the time; with CHG-309 the response recalculation also reads instrument health) | Phase 4, CHG-309 |
| 6 | PRM subscription, see "H1 at the plant" below | H1 |
| 7 | Import the Instrumental device export: dry run, read the counts, then apply (Admin / SuperAdmin) | H1 |
| 8 | After a cascade is confirmed, re-publish that pair's evidence (both loops), so the structure and the engineering ranges reach the fan-out and the Long job together | Phase 2 |
| 9 | Phase 5 go-live, only when the DCS engineer has named the extra signals: map the leaves in the data source `param_roles`, declare them in the Loop Registry, create / confirm the structures, re-publish (see "Phase 5 at the plant") | Phase 5 |

## Checks before the release

| Check | Expected | Why |
|---|---|---|
| `SELECT count(*) FROM cpm.loop_registry WHERE command_path = 'OP_TO_SLAVE_SP';` | 0 (presets are OP_TO_VALVE) | B3 makes valve-position checks "not applicable" for such loops; if any exist, their results change on purpose |

## Behaviour changes to record in prod_decision.md

| Item | Change |
|---|---|
| B3 | A loop whose output drives a slave set point is "valve position not applicable", not "missing" |
| B8 | Shelved loops leave the priority list; the shelved count is real |
| B9 | The output-limit gate now appears in 12 h / 24 h KPI history for new results only; old history is not refilled |
| Structures | Admin / SuperAdmin save directly; Engineer proposals need a second person. Ending a structure needs no second person (it only returns loops to standalone judging). A structure ends automatically when one of its loops is retired or deleted |
| Mode words | RCAS counts as automatic; TRK, PRD, O/S as not automatic. No effect at Marun until a mode code maps to them |
| Cascade state (P2) | For a confirmed cascade only: the slave's mode decides closed / open; compound CENTUM modes by O/S > IMAN > TRK > MAN > AUT > CAS > PRD > RCAS > ROUT; master partner data older than 30 s = unknown (no pair claim) |
| Role exclusions (P2) | A cascade member not judged for > 30 % of a window is EXCLUDED_WAITING_FOR_SLAVE / EXCLUDED_BYPASSED / EXCLUDED_NOT_CONTROLLING (not "in manual"); these count as "not judged" everywhere |
| Role checks (P2) | Master: valve (G7-G9, G14) and effort (G4) N/A; control error (G3) on closed periods; oscillation only when closed >= 90 %. Slave: set point (G2) N/A; effort only when its SP is quiet >= 90 %; valve shape (CHG-274) while it controls - cascade closed or SP quiet - >= 90 % (a closed cascade's slave SP is almost never quiet: lab 0.7 %) |
| Master swing (CHG-275) | A slave's limit time and follow error while the master's output swings (a cycle in the slave's period band, >= 10 pp peak to peak) are the master's: they no longer make "slave limited / not following"; limit time during the swing >= 5 % of the closed time = MASTER_TUNING_OR_DISTURBANCE counted on the master. New threshold `master_swing_min_pp` = 10 (23 pair values) |
| Response and instrument health (CHG-308 / 309) | WATCH (default): System Response unchanged; a result whose event ran while the PV transmitter or the loop's own positioner was F or C for >= 10 % of it carries `health_watch_note` (WOULD_EXCLUDE:...). ENFORCE: such an event is censored HEALTH_INELIGIBLE, names the device in `health_exclusions`, teaches no model and is no holdout; no event opens while it lasts. A partner's devices never block. Same in response recalculation |
| Normal mode (P2) | A loop with a declared normal mode publishes `normal_mode` / `normal_mode_pct` and the note NOT_IN_NORMAL_MODE; G1 unchanged |
| One problem per pair (P2) | The pair's problem is counted on one loop; the other shows EXCLUDED_COUNTED_ON_PARTNER (own diagnosis kept); a clear counted loop gets DETECTED_<label> at the lowest band |
| Pair thresholds (P2) | 22 values (23 with CHG-275) in `contracts/loop-roles/v1.json` (read-only, GET /api/v1/cpm/structures/role-defaults); not Gate Configuration properties, so the catalogue hash does not move |
| Standalone loops (P2) | Byte-identical results (verdicts, gates, hashes, run ids); proven by the frozen Long and Fusion digests and the parity test |
| Cascade response (P3) | Confirmed cascade members only: the master's response is modelled against the slave set point (its own OP, path SLAVE_SP_TO_PV) and captured only while the cascade is closed (censor CASCADE_NOT_CLOSED when it opens); the slave is also captured in CAS / RCAS and a set-point step there is CASCADE_SP_STEP; every such event carries a `cascade` object with both loops' modes at start and end |
| Speed ratio (P3) | From the two response models (outer / inner effective time); NOT_RESOLVABLE when a model is faster than 3 sample intervals (lower bound recorded); stored per pair in `analytics.cascade_response_pair` (RESPONSE retention, newest per structure kept) and put on both members' structure envelope; the Long job uses it when resolved, else the Phase 2 integral-time proxy with the model state shown |
| Recalculation (P3) | Response recalculation of a cascade master gives no outer events and no pair record (no partner history until Phase 4.3); slave events are recalculated with the partner mode UNKNOWN. **Superseded by Phase 4 (CHG-346)**: the partner's samples are replayed |
| Standalone loops (P3) | Byte-identical System Response output (events, ids, run ids, hashes, models, evidence), live and replay; proven by frozen digests recorded on the Phase 2 code |
| Phase 5 types (P5) | Ratio / split range / override / feedforward structures can be confirmed once ready (signals + settings); without their member signals these loops are judged exactly as before and carry a `structure` object with `signal_state` MISSING / NOT_CONFIGURED |
| Split range (P5) | The split point is never a limit; whole-output valve shape only when one valve held >= 90 % of the window; per-valve stuck / not following -> FINAL_ELEMENT_NONLINEARITY naming the valve |
| Override (P5) | Selected < 70 % of the window -> EXCLUDED_NOT_SELECTED (never a fault, counts as not judged); 70-90 % -> only G3 on selected samples |
| Ratio / feedforward (P5) | Ratio slave judged as a cascade slave, no ratio error below the very-low wild flow; feedforward effort judged on the feedback part when the FF part explains >= 30 % of the output variance |
| Member signals (P5) | Plant leaf names only in the data source `param_roles` and the Loop Registry, never in code; 13 type thresholds in `contracts/loop-roles/v1.json` `types` (read-only); member signals are not historized (recalculated windows of these loops are judged as standalone) |

## Changes so far

| CHG | Phase | What | Services |
|---|---|---|---|
| CHG-260 | 1 | One mode vocabulary (`contracts/mode-vocabulary/v1.json`), five copies tested against it; RCAS automatic; TRK, PRD, O/S, OOS known as not automatic | Flink jar, ingestion-service, ams-frontend |
| CHG-261 | 1 | Engine keeps `cplm.loop.structure` and typed links on the sample (not read for judgement); no hash or run id moves; savepoint restore proven | Flink jar |
| CHG-262 | 1 | Control structures: tables, rules, approval, API, envelope attribute, typed links, automatic end when a member loop is retired or deleted | cplm-api, SQL 74 / cpm-26 |
| CHG-263 | 1 | Repairs B1 (registry edit / re-import / duplicate role), B3 (slave-SP loops not "valve missing"), B8 (shelved loops out of the priority list), B9 (G10 in 12 h / 24 h history) | cplm-api, ams-frontend |
| CHG-264 | 2 | Cascade state per instant from both modes (slave decides), compound CENTUM modes, role exclusions | Flink jar |
| CHG-265 | 2 | Judged against the loop's own normal mode: `normal_mode` / `normal_mode_pct`, NOT_IN_NORMAL_MODE note | Flink jar |
| CHG-266 | 2 | Check applicability by role: NOT_APPLICABLE gates, role disqualifiers | Flink jar |
| CHG-267 | 2 | Mode masks: while closed (master G3, G5/G6), while SP quiet (slave G4, G7-G9) | Flink jar |
| CHG-268 | 2 | Pair measures (closed share, link, follows, speed ratio, limited, cycles, who leads, slave VP, slave shape); member scales from `cplm.loop.engineering` | Flink jar |
| CHG-269 | 2 | Cause rules in the SME order; instrument-health hook for H2 (`PairHealthInput`) | Flink jar |
| CHG-270 | 2 | One problem per pair in the verdict (after persistence) | Flink jar |
| CHG-271 | 2 | Cascade partners added to the peer fan-out (G13 peers unchanged) | Flink jar |
| CHG-272 | 2 | Role defaults contract `contracts/loop-roles/v1.json` + read-only endpoint `GET /api/v1/cpm/structures/role-defaults` | Flink jar, cplm-api |
| CHG-273 | 2 | Lab fix: a cascade window with no slave samples read dominant state CLOSED; now UNKNOWN (`PairTimeline.dominant`) | Flink jar |
| CHG-274 | 2 (lab fix) | A closed cascade's slave valve shape is judged while it controls (closed or SP quiet), not only on a quiet SP; mask `WHILE_CLOSED_OR_SP_QUIET`, `slave_valve_mask_share`; test plant's sticking slave valve now sticks (stick-slip, VP lags OP) | Flink jar, cplm-api (embedded contract) |
| CHG-275 | 2 (lab fix) | Master swing: slave limit time / follow error during the master's output swing count toward master tuning (rule 7b), not "slave limited" (rule 5); `master_swing_min_pp` | Flink jar, cplm-api (embedded contract) |
| CHG-276..279 | 2 | Reserved for lab fixes | - |
| CHG-290 | 3 | Response capture by cascade role: partner fan-out and partner track, master captured only while closed against the slave SP (path SLAVE_SP_TO_PV, censor CASCADE_NOT_CLOSED), slave captured in CAS / RCAS (CASCADE_SP_STEP), estimator legality for the master path | Flink jar |
| CHG-291 | 3 | `cascade` object on cascade response events: role, partner, both modes and cascade state at start and end, closed share | Flink jar |
| CHG-292 | 3 | Pair stage: inner model first, then outer; model-based speed ratio with the not-resolvable rule; pair record `CASCADE_PAIR_RESPONSE` on the response results topic | Flink jar |
| CHG-293 | 3 | Pair records stored (`analytics.cascade_response_pair`), envelope `speedRatio`, `GET /api/v1/cpm/structures/{id}/response`, retention | cplm-api, SQL 76 / cpm-28 |
| CHG-294 | 3 | Long pair measures read the model ratio from the envelope (Phase 2 proxy as fallback) | Flink jar |
| CHG-295 | 3 | Split range per-side and feedforward building blocks (not wired; Phase 5) | Flink jar |
| CHG-296 | 3 | Response recalculation / replay runs the cascade step without partner (Phase 4.3 completes it) | Flink jar |
| CHG-297..299 | 3 | Reserved for lab fixes | - |
| CHG-355 | 5 | Contract `loop-roles/v1.json`: Phase 5 role rows, 9 rule names, `types` (13), `member_signals`, `settings` | Flink jar, cplm-api |
| CHG-356 | 5 | Member signals through ingestion: mapped by the data source `param_roles`, tuple top-level + roles{} | ingestion-service |
| CHG-357 | 5 | Readiness (confirm ratio / split range / override / feedforward when ready), kind shapes, settings validation, six registry roles, tag-map CHECK | cplm-api, SQL 79 / cpm-31 |
| CHG-358 | 5 | Envelope `settings`; readiness + member-signal endpoints | cplm-api |
| CHG-359 | 5 | Engine: member signals on the sample, settings on the structure, WILD_FLOW / VALVE loops in the fan-out | Flink jar |
| CHG-360 | 5 | Ratio: follow, ratio error, link; no ratio error at very low wild flow | Flink jar |
| CHG-361 | 5 | Split range: sides, crossings, per-valve follow / stuck; split point not a limit | Flink jar |
| CHG-362 | 5 | Override: judged only while selected; EXCLUDED_NOT_SELECTED | Flink jar |
| CHG-363 | 5 | Feedforward: effort on the feedback part, valve shape while FF quiet | Flink jar |
| CHG-364 | 5 | Fusion wiring (`TypeVerdict`) and the split valve finding (`TypeAttribution`) | Flink jar |
| CHG-365 | 5 | System Response: ratio inner model, split range one model per side, override while selected, FF moved censor | Flink jar |
| CHG-366 | 5 | Phase 4 hooks listed (KPIs, events, recalculation for these types), not built | - |
| CHG-367..374 | 5 | Reserved for lab fixes | - |

## Lab tests (Phase 1), run 18 Dec 2026 at bd5d626a

| Test | Result |
|---|---|
| `cpm-26` on the lab `traverse_cplm`: apply, re-apply, rollback, apply | Pass. Re-apply changes nothing; rollback leaves 0 tables and no column; owner `ams_user`, 8 indexes |
| cplm-api rebuilt from this branch | Healthy through the gateway (rollback image `docker-cplm-api:pre-looptypes`) |
| `ControlStructureStoreTests` + `FleetPriorityShelfStateTests` | 9 of 9 pass. The shelf test failed twice while the lab was busy building (a 30 s query limit, then a 5 s connect limit); it passed on every run once the load dropped |
| vitest on the three changed test files | 24 of 24 pass |
| eslint on the 7 changed frontend files | Clean |
| `npm run build` | Pass |
| API: Admin creates a cascade | Saved as CONFIRMED with PROPOSE + CONFIRM in the history |
| API: second master for one slave, a circle | Both refused (409, plain reason) |
| API: a ratio | Saved as PROPOSED; confirming gives 409; reject ends it |
| API: normal mode | GET, PUT CAS, a wrong word gives 422, clearing works; the envelope carries `normalMode` |
| Metadata topic | Both loops carry `cplm.loop.structure` with role and partner, and `links`; after the end, both carry empty memberships |
| A member loop retired, a member loop deleted | Each structure ends by itself, the history says why, and the other loops are republished with empty memberships |
| Engineer proposes, a second person confirms | Through the database test only: the lab Engineer passwords are unknown |
| Engine samples | Not checked: the lab Flink jobs still run the old jar |

## Phase 2: gates and verdict by role

Design: `loop-types-phase2-design.md`. No SQL script (new fields ride the JSON payload cplm-api already stores whole).
Images: Flink jar, cplm-api. No UI change (Phase 6).

### Tests run on the build machine (Docker Maven, dotnet)

18 Dec 2026, targeted only (Docker `maven:3.9-eclipse-temurin-11`, `-Dtest=<list>`; dotnet `--filter`):

| Run | Classes | Result |
|---|---|---|
| Flink, new Phase 2 tests | CascadeStateTest 6, RoleApplicabilityTest 5, CauseRulesTest 4, PairAttributionTest 5, PairEvaluatorTest 8, CascadeFusionTest 8, LoopTypesPhase2ParityTest 4 | 40 run, 0 failures |
| Flink, existing tests over the changed code | LongMarkCalculatorTest (frozen Long digest), FusionStepTest (frozen Fusion digest), CplmLoopStructureSampleTest, CplmLoopStructureParserTest, ModeVocabularyContractTest, ShortFeatureCalculatorTest, ResultIdentityTest, EvidenceReconstructionTest, LongBackfillCatchUpTest, LongBackfillProfileTest, Fusion* (6 classes), BandAndRecommendationTest, CplmFormulaContractTest, CplmGateEngineQualityTest, CplmLoopDynamicsAwareTest, CplmPipelineSynTic001Test, DataQualityCompletenessBasisTest, LimitEpisodesTest, GateArtifactsTest, HypothesisStatesTest, VpApplicabilityTest | 144 run, 0 failures, 2 skipped (existing skips in CplmLoopDynamicsAwareTest) |
| cplm-api | `RoleDefaultsTests` | 18 passed |

The first Flink run had 5 failures, all in the new tests' own expectations (the stiction label is
FINAL_ELEMENT_NONLINEARITY; G14 is N/A for any non-valve family; the normal-mode note) plus one real bug fixed in
`CompoundMode` (`MAN/O/S` must read O/S); the rerun of those three classes: 18 run, 0 failures.

### Lab tests (Phase 2), run 18 Dec 2026 at 3a2137b4

Jar `9f71b499` (built from 3a2137b4; it announces `source_commit` bd5d626a because the manual Docker build left an old
`git.properties` - build the release jar with `scripts/build-flink-jar.ps1`, which writes it). The lab ran the
v2.10.1-line jar `4f7294e3` (96058764) before the drill.

| Test | Result |
|---|---|
| Savepoint drill, Long + Fusion (old jar's savepoints, new jar started from them) | Pass, CAPABILITY shows `9f71b499` on both. Fusion restored at once. **Long took ~45 min to run again**: the savepoint is a full copy (1.12 GB, 300 s, against 114 MB incremental checkpoints), and the restore rewrites the whole sample buffer (new POJO fields; ~13 min, then the peer buffer ~2 min). Two restore attempts were lost on the busy lab (ZooKeeper leadership loss, then a TaskManager heartbeat timeout that restarted every job); the third finished. Plan a long quiet slot at the plant and watch the job until its first checkpoint |
| Short job | **Not swapped**: cancelling it was refused on the lab, so it still runs the old jar (commands handed to the owner). `normal_mode` / the NOT_IN_NORMAL_MODE note come from the Short job: **not checked** |
| `cascade` only on confirmed members | Pass: last 2 h of Long records - 7 test pairs 126 of 126 with `cascade`, LT_ plant 12 of 210 (the confirmed LT_ pair only), standalone LT_ loops none. No real-loop feed on the lab, so real loops were not compared |
| 7 cascade scenarios (isolated copies LTA..LTG, 2 runs of 25 + 14 min) | At the 15:00 mark both sides of every pair gave the same state and cause (one problem per pair: `counted_on_loop_id` = the slave on both). Healthy: CLOSED, no problem. Master IMAN / slave AUT: OPEN, master WAITING_FOR_SLAVE. Slave MAN: OPEN_SLAVE_MANUAL, master WAITING_FOR_SLAVE. Slave transmitter failed: INSTRUMENT. **Differs from the plan**: sticking slave valve gave NO_PAIR_PROBLEM (VP followed OP, no cycle found, and the shape check never runs because a closed cascade's slave SP is quiet only 0.7 % of the time); master badly tuned gave SLAVE_LIMITED_OR_NOT_FOLLOWING (the slave hit its limit 14 % of the time, rule 5 comes before master tuning); slave too slow gave NO_PAIR_PROBLEM / MASTER_TUNING (speed ratio NOT_RESOLVABLE: the simulator sends no integral time). For the SME: is the shape check reachable for a closed cascade? |
| First mark after the restore | The two sides differed (slave UNKNOWN 100 %, master CLOSED): partner copies arrived late during the catch-up. Later marks matched. A side with no partner samples read dominant CLOSED: fixed (CHG-273; PairEvaluatorTest, CascadeStateTest, CauseRulesTest, PairAttributionTest 24 run, 0 failures; not yet in the lab jar) |
| Fused verdicts (12 h / 24 h) | INSUFFICIENT_DATA for every test loop (a 40 min feed is far below G0 completeness), so N/A gates by role could not be seen on the lab; the `cascade` summary rides the fused row |
| Fan-out load | Long checkpoint 6.8 MB after the runs; no live plant feed on the lab, so the plant-size effect is not measured |
| `GET /api/v1/cpm/structures/role-defaults` (gateway, Admin) | Pass: 200, 6 roles, 22 values; `?role=SLAVE` one role; unknown role 404 |
| Recalculation of a cascade window | **Not run**: needs an IoTDB history of the LT_ loops and the On-Demand job on the new jar |
## H1: instrument catalogue, links and the PRM feed (CHG-280..285)

Design: [loop-types-h1-design.md](loop-types-h1-design.md). **No result changes**: nothing reaches the engine's judgement
before H2 (no `cplm.loop.binding` is published from the new links). No new Kafka topic, Flink job or consumer group.

| CHG | What | Services |
|---|---|---|
| CHG-280 | Instrument catalogue keyed by tag, change history, imports (tables `cpm.instrument`, `_history`, `_import`) | cplm-api, SQL 75 / cpm-27 |
| CHG-281 | CSV import of the Instrumental export as it is: dry run (new / changed / unchanged / decommissioned / rejected with reasons, devices not in the file), apply in one transaction; never deletes; starting state "from import" | cplm-api |
| CHG-282 | Links loop signal → device with kind and valid from / to; a replacement ends the old link; database exclusion constraints (`cpm.instrument_link`) | cplm-api, SQL |
| CHG-283 | Suggestions per loop from tag number and device type (confirmed by a person); the device dropdown | cplm-api |
| CHG-284 | PRM adapter: MQTT_PRM data source subscribes `prm/data/+/device_diagnostics`, corrects `ts_start` (−03:30), removes duplicates by `event_id`, code 30 = "No comm" (keeps the last real state, never F), code 50 = F (codes are settings), refused rows to the health DLQ; cplm-api keeps each device's state (`cpm.instrument_state`) and the unknown-tag list | ingestion-service, cplm-api |
| CHG-285 | Coverage list: loops without a device, devices never reported, unknown tags | cplm-api |
| CHG-286 | Lab fixes: "An override / a ratio ..." in structure messages (was "A override"); `InstrumentStoreDbTests` removes its own import rows | cplm-api |

### H1 at the plant

| Step | Detail |
|---|---|
| Topics | none to create: `traverse.cpa.instrument.health.v1` and `traverse.ingestion.health-dlq` are in `migration/kafka/topics.txt` (3 d). Check: `kafka-topics --describe --topic traverse.cpa.instrument.health.v1` |
| Broker user | ask the EMQX admin for a CPA user that may **only subscribe** to `prm/data/+/device_diagnostics` (no publish). The password is typed on the Data Sources screen only; ingestion stores it encrypted with `ENCRYPTION_KEY` in `ingestion.data_source_configs`. Never put it in `.env`, a script or a ticket |
| Data source | Data Sources → add → profile "PRM (MQTT Gateway)" (MQTT_PRM): the same broker URL as the loop-sample source, the user above, topic `prm/data/+/device_diagnostics`, QoS 1. No `prm` settings block is needed at Marun (defaults: codes 30 / 50, offset +03:30) |
| Check | ingestion `/stats`: the source is connected, `received` grows at the next hourly export, `dlq` stays 0 (else read `traverse.ingestion.health-dlq` for the reason). cplm-api: `GET /api/v1/cpm/instruments/unknown-tags` lists PRM tags not yet imported |
| Import | `POST /api/v1/cpm/instruments/import/dry-run` with the export (expect about 538 rows, 8 decommissioned, 130 with a starting state), then `/import/apply` |
| Rollback | deactivate the MQTT_PRM data source; roll back ingestion-service and cplm-api; `cpm-27-instruments.rollback.sql` (drops the five tables; the PRM ledger rows stay) |

### Behaviour to record in prod_decision.md (H1)

| Item | Decision |
|---|---|
| PRM source | CPA reads the PRM feed Instrumental reads, read-only, same broker; change-only feed, so no "stale" rule |
| Code 30 | "No comm" mark, last real state kept, never F; a real state after it is never hidden |
| Time | PRM `ts_start` is Tehran wall clock labelled Z: 3 h 30 min subtracted (setting `ts_start_offset`) |
| Catalogue | devices are never deleted; a device missing from a later file is kept and marked; decommissioned devices cannot be linked |
| Who | import and links: Admin / SuperAdmin (open question O-1) |
| Volume | ~540 devices, at most one PRM row per device per hour: well under 10 MB a year in the ledger |

### Tests (H1)

- Run (unit, no database): cplm-api `InstrumentImportTests`, `PrmStateRuleTests`, `InstrumentLinkTests` 30 / 30 pass;
  ingestion `PrmHealthTests` 27 / 27 pass; unchanged suites re-run: cplm-api `ConsumerMalformedRecordTests` +
  `ConsumerDbRetryRound2Tests` 28 / 28, ingestion InstrumentalHealth / DataSource / ConfigMechanism 11 / 11.
- Lab, 18 Dec 2026 at 3a2137b4 (cplm-api and ingestion-service rebuilt; rollback images `:pre-phase2`):

| Test | Result |
|---|---|
| `cpm-27`: apply, re-apply, rollback, apply | Pass: tables 5 of 5, both link constraints, owner `ams_user`; rollback leaves 0 tables; the 21 existing ledger rows untouched |
| `InstrumentStoreDbTests` | 3 of 3 pass. They left 5 import rows behind: fixed (CHG-286). Note: the test's apply marks every other device "not in the last file", so never run it on a database with a real catalogue |
| MQTT_PRM source on the test broker (the lab EMQX refuses `prm/#`) | Connected. 23 rows sent: received 23, forwarded 20, duplicate 1, DLQ 2 (SCHEMA_INVALID "ne107_category 'Q' ...", NOT_JSON) |
| Device state | Code 30 keeps the last real state and sets No comm; F after it is shown; a later OK clears it; rows older than the state change only the ledger; unknown tag listed (1) |
| Instruments endpoints | List with filters (state, text, type, area), detail, history, coverage (254 loops, 25 devices, 15 never reported, 1 unknown tag), unknown tags: pass. The type filter needs the exact type name |
| Import of `instrumental-devices-sample.csv` | Dry run and apply agree: new 6, decommissioned 1, rejected 3 (no tag, repeated tag, bad characters), unknown health word warned; re-import: unchanged 7, no new history |
| Links | Link, link from a suggestion, replacement (old link ends with a note), overlap 409, decommissioned device 409, future start 422, valve on PV 422, end twice 409; history and options pass. LT_ tags get only valve suggestions (the `LT_` prefix reads as a level tag; plant tags are not affected) |
| Instrument Context job | 46 records in 20 min, all DEVICE_INTERVAL, none with a loop: no verdict change |
| Clean-up | Data source deleted; instrument, history, import, state, link rows and 28 PRM ledger rows removed |

## H2: instrument health in the engine (CHG-300..307)

Design: [loop-types-h2-design.md](loop-types-h2-design.md). Branch `feat/loop-types-h2` (from abfbe1ce). **No result
changes at go-live**: the watch-only switch starts at WATCH everywhere (no row = WATCH), and a watched loop's verdict is
byte-identical to a loop with no device link. System Response is **not** wired (Phase 3 is rebuilt elsewhere; hook in
design section 9). No new Kafka topic, Flink job or consumer group.

| CHG | What | Services |
|---|---|---|
| CHG-300 | Device side: per-diagnostic flags (fault 2), unknown device outputs count (fault 3), PRM rows ordered by corrected time (cplm-api `PrmStateRule`), no STALE and no source-OFFLINE marking for the change-only PRM producer (`--change-only-producers`, default `cpa-prm-adapter`), code 30 keeps the last real state with a No comm mark | Flink jar |
| CHG-301 | Instrument Context job: one lane per link, clipped to the link's validity (fault 4), NOT_CHECKED for a linked device that never reported, the switch stamped on every lane; machine state renamed `cplm-device-machine-v2` | Flink jar |
| CHG-302 | Fusion reads each lane across the window (shares of F / C / S / M / not checked / healthy); one state entry per lane interval, so a late correction changes only the past (fault 5) | Flink jar |
| CHG-303 | Effects table per state and per signal kind; failed positioner disqualifies valve findings (fault 1); cascade hook `PairHealthInput` wired from the lanes (partner PV / VP), cause rule 1 from device states | Flink jar |
| CHG-304 | Watch-only switch: site + unit rows, history, 14-day guard, API (`GET/PUT /api/v1/cpm/instruments/health-mode`, `/health-mode/history`, `/health-effects`); engine applies health only in ENFORCE (mode at the window end); HEALTH_EFFECT records (what health changes or would change; a lasting effect re-written every 12 h of window time) stored 90 days in `cpm.instrument_health_effect` | Flink jar, cplm-api, SQL 77 / cpm-29 |
| CHG-305 | `cplm.loop.binding` v2 from `cpm.instrument_link` (device = tag key, kind, partner devices of a cascade, the switch timeline); old `signal_device_binding_history` rows copied once, old POST = 410, old table read-only history (owner O-6); `POST /instruments/republish-bindings` | cplm-api, SQL |
| CHG-306 | The same health in backfill recalculation, historical replay, evidence reconstruction and on-demand evaluation (device intervals read from the context topic) | Flink jar |
| CHG-307 | `POST /instruments/reseed-engine`: re-sends each device's last state from `cpm.instrument_state` after a fresh start of the Instrument Context job | cplm-api |
| CHG-308 | System Response hook (H2 design section 9), live: health context joined to the Response job; ENFORCE censors HEALTH_INELIGIBLE + `health_exclusions`, WATCH `health_watch_note` | Flink jar |
| CHG-309 | The same in response recalculation (`RecalcResponse` / `BoundedResponseReplay` with the loop's `HealthHistory` timeline) | Flink jar |

### H2 at the plant

| Step | Detail |
|---|---|
| Before the swap | `scripts/cpm-29-instrument-health-h2.sql` as postgres (it alters `cpm.loop_health_context`); prints `cpm-29 OK \| tables: 3 of 3 \| context columns: 4 of 4 \| old binding rows ... migrated ... not migrated ... \| mode rows: 0 \| owner ...`. Rollback: `cpm-29-instrument-health-h2.rollback.sql` (stop the new cplm-api first) |
| Swap | cplm-api and the Flink jar. Fusion, Long and the other jobs: stop with a savepoint and start from it (Fusion state gains fields + one new MapState: savepoint-compatible). **Instrument Context job: fresh start** (its machine state has a new name; `--allowNonRestoredState` if started from a savepoint). The plant had no linked device, so nothing is lost |
| After the swap | `POST /api/v1/cpm/instruments/republish-bindings` (overwrites any old `cplm.loop.binding` value), then `POST /api/v1/cpm/instruments/reseed-engine` (after every fresh start of the Instrument Context job) |
| Check | `GET /instruments/health-mode` shows SITE = WATCH (no row); Fusion logs no error; context topic gets lanes with `health_mode: WATCH`; verdicts of linked loops unchanged (compare a recalculated range before / after) |
| Watching | 2 weeks: read `GET /instruments/health-effects?unit=...` with the SME (what health would change, per window) |
| Switch on | Admin / SuperAdmin: `PUT /instruments/health-mode` `{scope: "UNIT", unit: "...", mode: "ENFORCE", note: "..."}` per unit (or SITE). Before 14 days of watching it answers 409 unless `acknowledgeShortWatch: true` (recorded). Back: the same with `mode: "WATCH"`; `mode: null` clears a unit override. Each switch republishes the bindings of the loops concerned; windows ending after the step use the new mode |
| Rollback of results | switch back to WATCH (no restart); to remove H2 entirely: previous jar + cplm-api, rollback SQL |

### Behaviour to record in prod_decision.md (H2)

| Item | Decision |
|---|---|
| Switch | WATCH by default (site and every unit); ENFORCE per unit or site by Admin / SuperAdmin after 14 days of watching (or with a recorded short-watch acknowledgement); every change in `cpm.instrument_health_mode_history` + audit |
| WATCH | device states visible, verdicts unchanged (byte-identical to no link), would-be effects stored 90 days |
| Thresholds | a lane in F for >= 50 % of the window blocks (PV: no verdict; positioner: no valve finding); >= 10 % limits; < 10 % is a short-fault note. Constants, not Gate Configuration properties |
| Effects | F blocks, C = limited + function check (no models), S = limited, M = note, stale / unknown = limited, never reported = not checked, code 30 = last real state + note; redundant / compensation / dependency devices only limit |
| Cascade | each loop watches its partner's PV and VP; a failed transmitter is counted on its own loop (Phase 2 rule 1), the partner is "limited by partner" |
| Links | `cpm.instrument_link` is the only source of `cplm.loop.binding`; `cpm.signal_device_binding_history` is read-only history |
| PRM in the engine | change-only: no freshness expiry and no source-OFFLINE marking (comm loss comes per device as code 30); rows ordered by corrected observed time; after a fresh start of the Instrument Context job run reseed-engine |
| Volume | HEALTH_EFFECT rows only when health changes something; a lasting effect ~2 rows a day per loop and window kind; deleted after 90 days |

### Tests (H2), build machine 18 Dec 2026

Flink through Docker Maven (`maven:3.9-eclipse-temurin-11`, `-Dtest=<list>`), dotnet with `--filter`. Targeted only.

| Run | Result |
|---|---|
| New H2 tests (final code) | 36 / 36 pass: `H2DeviceStateTest` 7 (faults 2 and 3, PRM ordering, code 30, no STALE and no source-OFFLINE for PRM), `H2TimelineTest` 10 (faults 4 and 5 with the old reading shown failing, window weighting, switch timeline, expiry, bounded rebuild = live lanes), `H2FusionEffectsTest` 8 (fault 1 with the old reading, effects per state and per kind, short fault, watch-only byte-identical for every state, HEALTH_EFFECT record and its 12 h repeat rule), `H2StructureHealthTest` 5 (slave transmitter → slave counted, master limited by partner; master transmitter; slave positioner; WATCH leaves Phase 2 alone), `H2WatchParityTest` 3 (FusionStepTest's scenario through the real operator: WATCH verdicts identical to no health, digest equal; ENFORCE changes them; a switch step mid-scenario), `H2StateCompatibilityTest` 3 (a pre-H2 `LoopHealthContextRecord` restores under the H2 POJO serializer; Kryo machine round-trip under `cplm-device-machine-v2`; version-1 binding value parses) |
| Unchanged suites re-run (final code) | 66 / 66 pass: `FusionStepTest` 2 (frozen `FUSION_OUTPUT_SHA256` unchanged), `LongMarkCalculatorTest` 2 (frozen digest unchanged), `FusionHealthLanesTest` 5, `DeviceStateMachineTest` 8, `HealthEligibilityPolicyTest` 10, `CascadeFusionTest` 8, `LoopTypesPhase2ParityTest` 4, `CauseRulesTest` 4, `PairAttributionTest` 5, `GateArtifactsTest` 16, `LiveEvidenceEmissionTest` 2 |
| Bounded paths (code before the last three live-only edits: effect-record repeat rule, PRM source-offline rule, display record) | 26 / 26 pass: `OnDemandEvaluationTest` 4, `EvidenceReconstructionTest` 3, `RecalcEvidenceTest` 5, `CplmBackfillRecalcJobTest` 9, `CplmHistoricalReplayJobTest` 5 (first run: 127 / 127 incl. the other suites above) |
| cplm-api (dotnet, no database) | 145 / 145 pass at build time (new `BindingProjectionTests`, `HealthModeRulesTests`, `InstrumentHealthH2Tests` + `BindingResolutionTests`, `InstrumentImportTests`, `PrmStateRuleTests`, `InstrumentLinkTests`, `ConsumerMalformedRecordTests` (+2 HEALTH_EFFECT cases), `StructureEnvelopeTests`, `StructureDepartureTests`, `ControlStructureRulesTests`, `RoleDefaultsTests`, `BulkRepublishTests`); re-run of the instrument / binding / consumer subset at the end: 74 / 74 |
| Red first | Faults 1, 2, 4 and 5: each test also reads the same input the pre-H2 way and asserts the old wrong answer, then the fixed one. Fault 3 has no old path left to call (the policy itself changed); its test pins the new rule. The fixes were written before these tests in this session, so no separate failing run was recorded |

### Pending the lab (H2)

| Test | Expect |
|---|---|
| `cpm-29`: apply, re-apply, rollback, apply (as postgres) | `cpm-29 OK`, tables 3 of 3, columns 4 of 4; old binding rows copied (lab: 1) |
| cplm-api DB tests `InstrumentHealthH2DbTests`, `InstrumentHealthReadsTests` | pass on the lab database (port 5436) |
| Swap: Fusion from savepoint, Instrument Context job fresh, `republish-bindings`, `reseed-engine` | lanes with `health_mode: WATCH` on the context topic for linked loops; NOT_CHECKED for silent devices |
| Watch parity on real data | a recalculated range of linked loops equals the same range before the swap (WATCH) |
| HEALTH_EFFECT | with a PRM F injected on a linked PV: one record per window kind, `applied: false`, row in `cpm.instrument_health_effect`; again after 12 h of window time only |
| ENFORCE on one lab unit | that unit's windows ending after the step change (EXCLUDED_INSTRUMENT_HEALTH for the F device); other units unchanged; back to WATCH restores |
| Cascade pair with a failed slave transmitter | both loops agree: INSTRUMENT counted on the slave; master LIMITED_BY_PARTNER |
| 14-day guard | 409 without `acknowledgeShortWatch`; the acknowledgement is in the history |

### After Phase 3 (System Response)

Built: CHG-308 / CHG-309, see "Lab fixes after Phase 2 and H2" below and H2 design section 9.

## Phase 6A screens (CHG-310..329)

Owner-approved samples `docs/theme/redesign/samples/loop-types-*.html` (18 Dec 2026), owner decisions 1-10. **Change of
decision 10 (owner, 18 Dec): there are no side drawers.** A structure and a device each open on their own sub-page under Loop
Registry. Short actions open centred dialogs.

**Images: ams-frontend only.** No API was added. cplm-api, the SQL and the Flink jar are unchanged by this phase.

| CHG | Screen | What changed |
|---|---|---|
| CHG-310..313 | (shared) | API clients and hooks for structures, normal mode and instruments. The site-zone day helpers |
| CHG-314..316 | (shared) | Words for structures and devices. NE107 code + word: OK is a plain check, not green; "Not checked"; the "No comm" mark; "from file" |
| CHG-317 | Loop Registry · Loops | New tabs Loops · Structures · Instruments (`?tab=`). A new **Structure** column after Type: "Single loop", or the kind · role with the partner loop as a link, and "! To confirm" while a structure waits. A new **Loop structure** dropdown next to "Loops shown", with counts (`?structure=`). All structures come from one read (`GET /structures`), never one read per row. Nothing else moved |
| CHG-318 | Loop Registry · Structures | The list, filters and counts. The "N structures wait" notice with "Show them". Export CSV. Add structure and Import CSV in the page head. Filters are kept in the address (`sq`, `skind`, `sstatus`, `spage`) |
| CHG-319 | Structure page `/cpm/registry/structures/:id` | "‹ Structures" returns to the same filtered list. Shows the loops with their role, normal mode and what the output sets, then the period, note and history. Waiting: Reject (centred dialog, reason required) and Confirm. The person who proposed it cannot decide, but an Administrator decides alone. Confirmed: Change (dialog) and End structure (dialog with date and reason). Owner Q6: an Engineer may end a confirmed structure alone; cplm-api already allowed this, so the server was not changed |
| CHG-320 | Import structures (dialog) | Reads a CSV in the browser (`structure,first_loop,second_loop,slave_output,valid_from,note`) and shows each row as new, unchanged or refused, with the reason. Each new row is saved with one call to the existing `POST /structures` |
| CHG-321 / 323 | Loop form · Structure tab | A new tab between Classification and Signals. It holds the normal mode and this loop's structures (Change / End), with "+ Add structure". The Classification tab's **Control structure** field is removed (owner decision 1). Its stored value (`loop_registry.topology`, read by the engine profile) is **kept and re-sent unchanged** on every save. It shows read-only as "Earlier setting: …" |
| CHG-322 | Loop form · Signals | Each signal shows its device: the Instrument under PV, and the Valve positioner under VP, or under OP when VP is not mapped. Suggested devices come first, then devices that fit. Change, End link (dialog) and "+ Add another device". Linking is for Admin / SuperAdmin only; an Engineer sees the controls disabled with the reason |
| CHG-324 | Loop form · Review / after saving | The normal mode, a new structure and devices linked in this session appear in Changes. The normal mode and the structure are saved right after the loop. An Engineer's structure shows "Sent for confirmation"; an Administrator's cascade shows "Saved … is confirmed". A refusal is stated plainly, and the loop itself stays saved |
| CHG-325 / 326 | Loop Registry · Instruments | Three to-do tiles (loops without a device, never reported, tags not in the list). One filter row; the NE107 counts appear only in the State dropdown (Q8). Area and unit come from the plant selector (Q7). Filters are kept in the address (`dq`, `dstate`, `dtype`, `dlinked`, `dpage`). "Link devices" opens the loop's Edit loop on Signals (`?edit=signals`, dropped from the address once used) |
| CHG-327 | Device page `/cpm/registry/instruments/:tag` | "‹ Instruments" returns to the same filtered list. Shows the state (now, since, and the last fault with its cause and what to do), the loops it is linked to (ended links kept; End link dialog), the state history, and the device facts |
| CHG-328 | Import device list (dialog) | File · Review · Apply on the existing dry-run and apply endpoints. Admin / SuperAdmin only (Q5) |
| CHG-329 | (shared) | Sub-pages and their routes, filters kept in the address, the End link dialog, labels on narrow tables |

### Tests (Phase 6A)

- vitest, targeted at the changed areas (registry structures, instruments, wizard, RegistryList, LoopDetailPage,
  LoopRegistry): 11 files, 128 / 128 pass.
- eslint `--max-warnings 0` on the 47 changed or new files: clean. `npm run build` (tsc + vite): pass.
- Browser round on the lab, 18 Dec 2026: Vite dev server and admin, at 1440 / 390 px in Day and Night. Covered the
  registry list and its structure filter, Structures, a confirmed and a waiting structure page with their dialogs, and
  Instruments with an import of `tests/fixtures/instrumental-devices-sample.csv` (6 new, 1 decommissioned, 3 refused). Also a
  device page with the End link dialog, the loop form's Structure, Signals (a device linked) and Review tabs, and `?edit=signals`.
  No console errors. Clean-up: the imported devices, their history, state, the import row and the test link were deleted;
  structures and normal modes were not changed (5 structures, 6 history rows, as before).
## Phase 6B round 1: loop types on the loop pages (CHG-330..339)

Plan section 5.2, the items whose data exists now. Owner decision 19 Dec: built and tested through 6B without a sample round;
seeded data allowed for the screenshots. No side drawers: sub-pages with their own route and back link, or centred dialogs.
Existing pages only gained items; nothing moved or was removed, every filter stays.

**Images: ams-frontend + cplm-api.** No new endpoint. No SQL, no Flink change. cplm-api needs `cpm-28` / `cpm-29` (Phase 3 / H2)
already applied.

| CHG | Where | What changed |
|---|---|---|
| CHG-330 | cplm-api | Gate matrix reads (`gates/latest`, window reads) carry the engine's `cascade` object and `normalMode`; the summary projection carries a compact `cascade` (role, partner, dominant state, closed share, cause, cause loop). `GateMatrixCascade.cs`. **Fix:** `GET /instruments/health-effects` returned 500 on Postgres (Npgsql reports `text[]` as `System.Array`, Dapper could not match the record); it now reads into a row class (`HealthEffectSql.cs`). Frontend API client `api/cpm/looptypes.ts` |
| CHG-331 | (shared) | `hooks/useLoopRelations.ts` (membership, partner, pair records, role defaults, health mode, health effects, devices per signal and their state history, all cached and shared, no per-row reads); `Cpm/looptypes/` words, state segments, `StateBand`, role badge, partner link, cascade chip, device chip, "Not applicable for this role" |
| CHG-332 | Loop header (every loop page) | After the loop picker: type · role, "with <partner>" (one click, keeps the page and its filters), and the cascade state of the newest 12 h result |
| CHG-333 | Loop Explorer | Relationships: a **Pair** block on top (both loops with role and normal mode, who leads, a "Last 24 h" cascade state band). Signals: a **Device** line under PV / VP (NE107 code + word, "No comm", "Not checked"), linking to the device page |
| CHG-334 | Historical · Trend | Historical: a Cascade lane and one lane per linked device, under the existing lanes. Trend: "Add <partner> signals" adds the partner's PV / SP / OP as dotted pens (`partner=`, `partnerRoles=` in the address); "Remove … signals" takes them away |
| CHG-335 | Investigation · Workbench · Window Inspector | Investigation: the cause line names the loop ("In the cascade: …") and the instrument when the engine names one. Workbench: checks that do not apply to the role show "Not applicable for this role" (ø mark from the gate mark source). Window Inspector: Cascade block (state band + shares), "Partner signals" link to Trend for the same window, Devices band for the window |
| CHG-336 | Evidence Replay | The partner's trend under the loop's trend with the same cursor; a States band (cascade + devices) |
| CHG-337 | Calculations · System Response | Calculations: a "Pair measures" category (closed share, link, follows, speed ratio incl. "not resolvable" and its basis, limits, cycles, who leads, slave valve) with inputs and thresholds (`?metric=pair-*`). System Response: a **Model pair** card on Models (inner / outer model, speed ratio with its bands or reason), event type "Cascade set point step" and censor reason "Cascade not closed" in plain words |
| CHG-338 | Gate Configuration | "Settings per role" sub-page `/cpm/config/roles` (read-only role defaults, "applies to: cascade slaves"); a role line on the scope page. Additive only |
| CHG-339 | Data Sources · Instruments | Data Sources: the PRM source entry shows its status (messages, last message, errors). Instruments: one line "Device health in results: Watch only · Settings and history". Sub-pages `/cpm/registry/instruments/health` (site and per-unit Watch / Use in results, centred dialog with the 14-day guard and its acknowledgement, history) and `/cpm/registry/instruments/health/effects` ("What health would change": counts per effect are filters, each row opens the loop and the window) |

### Tests (Phase 6B round 1)

- vitest on the 46 new or changed test files and the page tests of every LoopBand page: 46 files, 462 / 462 pass.
- eslint `--max-warnings 0` on the 96 changed or new ts/tsx files: clean. `npm run build` (tsc + vite): pass.
- dotnet (cplm-api.Tests, lab DB): GateMatrixCascade, GateMatrixProjection, InstrumentHealthH2DbTests: 14 / 14 pass
  (the H2 effects read test covers the 500 fix).
- Browser round on the lab, 19 Dec 2026 (Vite + admin, Day / Night 1440 and Day 390): every changed page except Gate
  Configuration and Data Sources (SuperAdmin only on the lab; not used). Console: no exceptions; a few lab time-outs (503).
  Seeded for the screenshots and deleted afterwards: 3 devices (LT_TT10101, LT_FT10102, LT_FV10102) and their links, 7 PRM
  observations, 3 device states, 3 health effect rows, 2 pair response records. LT_ loops and the 5 structures were kept.
  The lab cplm-api runs this build (rollback image `docker-cplm-api:pre-6b`).

### Limits seen on the lab

- Historical's Cascade lane uses evaluated windows only (as the result lane does); every LT_ window on the lab was "not enough
  data", so the lane was empty there.
- The engine writes `cascade` only on confirmed cascade members' long / fused rows; single loops and proposed structures show
  no cascade state.

### Round 2 extension points

- Overview "Cascade open" and health KPI tiles: `useLoopRelations` + the compact `cascade` in window summaries.
- Performance normal-mode / role filter, pair counted once: `cascade.counted_on_loop_id` in the compact summary.
- Loop Events cause / affected loop: `pairCauseOf` / `PairCauseLines` (pairEvidence).
- KPI drill-downs for the new KPIs: `HealthEffectsPage` filters (`heffect`, `hunit`, `hloop`) and `?metric=pair-*`.
- Phase 5 types (ratio / split / override / feedforward): `RoleBadge`, `roleWords`, `pairMeasures` take new kinds by word only.
- Backend asks: an `effect=` filter on `/instruments/health-effects` (now filtered in the page over the newest rows), and a read
  of a unit's linked loops.

## Phase 6B round 2a: loop types on the fleet pages (CHG-375..379)

Plan section 5.2, the items that need the Phase 4 APIs. Owner decision 19 Dec: built and tested through 6B, seeded data allowed
for the screenshots. No side drawers; existing pages only gained items; nothing moved or was removed; every filter stays.
Phase 5 types (ratio / split range / override / feedforward) are not in this round (extension points below).

**Images: ams-frontend + cplm-api.** SQL: `cpm-30` gains a guard (CHG-375, below); no other SQL. No Flink change.

| CHG | Where | What changed |
|---|---|---|
| CHG-375 | cplm-api, SQL | **Fix (lab):** every fleet KPI read (`fleet/kpis`, drill-down, trend, daily store) returned 500 on Postgres: `payload->'cascade' - 'state_segments'` parses as `payload -> ('cascade' - 'state_segments')`; now bracketed (`FleetKpiSql.cs`). **Fix (lab):** a `CREATE INDEX CONCURRENTLY` in `cpm-30` that fails under `lock_timeout` (the evidence prune was running) left `idx_cplm_event_frames_affected` INVALID, a re-run skipped it (`IF NOT EXISTS`) and still printed OK; `cpm-30` now drops an invalid leftover first (`\gexec`) and reports `INVALID (re-run this script)`; cplm-api's start-up self-heal drops and rebuilds an invalid one too (`CplmEventFrameService.Schema.cs`). `GET /instruments/health-effects` gains `site`, `area` and `effect` filters and `summary.linkedLoops` (loops of the scope with a device link in force; `HealthEffectSql.cs`) |
| CHG-376 | (shared), Overview | **One rule for a cascade's closed time** (`looptypes/cascadeClosure.ts`): the number is always the closed share of the time the state was known (the Cascade open KPI's own value); >= 95 % "Cascade closed", 50-95 % "Mostly closed (93 %)", below 50 % the state it mostly ran in ("Slave in manual (closed 20 %)"), no known time "Cascade state unknown". The window share, the unknown share and the engine's 90 % pair rule are in the tooltip. Used by the loop header, Calculations' "Cascade closed" measure (now "share of the known time"), the KPI drill-down rows, Window Inspector and the Historical band marks. The engine cause CASCADE_NOT_CLOSED now reads "Closed too little to judge the pair" (it said "Cascade not closed" beside a header that said "Cascade closed"). **Overview:** a "Cascade open" card after the ten cards (only when the scope has a measured cascade; opens its list), a "Device health" card (loops whose result device health changed or would change in the last 24 h, of the loops in scope with a device; only when a loop in scope has a linked device; opens "What health would change" in the same plant scope and period), and "N counted on the partner loop" in the monitored line (only when > 0; opens that list) |
| CHG-377 | Performance, cplm-api | Each loop's role and declared normal mode under its name ("Cascade slave · Normal mode Cascade", time in it in the tooltip); a role filter (Any role / Single loop / Cascade master / Cascade slave, with counts, `?role=`; only when a loop in the list is in a confirmed cascade); a loop counted on its partner reads "Counted on <partner>" (never "Excluded", never poor), has its own Result band and leaves "Needs attention", so the pair's problem shows once. Data: three keys on the existing `GET /fleet/heatmap` rows (`cascade` compact, `normalMode`, `normalModePct`; null keys left out, so standalone rows are unchanged) - no new read (`HeatmapLoopTypes.cs`, `FleetLatestSql.cs`) |
| CHG-378 | Loop Events | A pair episode shows "Cause LT_FIC10102 · affects LT_TIC10101" under its id, the same words when the list is filtered by the affected loop; the episode panel gains Cause and Affected rows (each loop shows that loop's episodes on the same page). Close reason COUNTED_ON_PARTNER reads "Closed · Counted on <partner>". The list is one server page, so a pair episode is listed once |
| CHG-379 | KPI drill-down, Window Inspector, Replay | KPI lists: the new KPIs (Cascade open, Counted on partner loop) in the KPI dropdown when the scope has them; a **Cascade** column on rows of cascade members (role, partner link, the closed-time words, normal mode with the time in it); a loop counted on its partner reads "Counted on <loop>"; the role exclusions read "waiting for the slave", "bypassed (master drives the valve)", "not controlling". Window Inspector and Evidence Replay read `GET loops/{id}/windows/cascade`: the cascade band draws the engine's state runs inside the window (round 1 drew one mark per window); Window Inspector gains the closed-time words and the partner's finding for the same window. A cplm-api without the endpoint keeps round 1's reading. "What health would change" takes the Overview's plant scope (a named pill that clears it) |

### Pages in this round and their files

| Page | Files |
|---|---|
| Overview | `overview/PairHealthCards.tsx` (new), `overview/OperatingPicture.tsx`, `kpi/kpiMeta.ts`, `kpi/kpiProof.ts`, `styles/cpm-overview.css` |
| KPI drill-down | `kpi/KpiPairCell.tsx` (new), `kpi/KpiRowsTable.tsx`, `kpi/fleetKpiView.ts`, `CpmKpiDrilldown.tsx`, `api/cpm/fleetKpis.ts` |
| Performance | `performance/perfLoopTypes.ts`, `PerfLoopTypeParts.tsx`, `usePerfLoopTypes.ts` (new), `api/cpm/heatmapLoopTypes.ts` (new), `CpmPerformance.tsx`, `GateMatrix.tsx`, `GateMatrixChecks.tsx`, `performance/GateMatrixGrid.tsx`, `MatrixToolbar.tsx`, `SelectedLoopBand.tsx` |
| Loop Events | `events/eventPair.ts`, `EventPairLine.tsx` (new), `events/EpisodeList.tsx`, `EpisodeFacts.tsx`, `eventsState.ts`, `api/cpmApi.ts` |
| Window Inspector / Replay | `pairEvidence/useCascadeWindow.ts` (new), `WindowPairFacts.tsx`, `ReplayPairLanes.tsx`, `looptypes/stateSegments.ts`, `api/cpm/looptypes.ts` |
| Shared wording | `looptypes/cascadeClosure.ts` (new), `cascadeWords.ts`, `LoopTypeParts.tsx`, `LoopStructureHeader.tsx`, `calc/pair/pairMeasures.ts`, `pairEvidence/pairWords.ts` |
| What health would change | `registry/instruments/health/HealthEffectsPage.tsx`, `healthWords.ts` |

### Behaviour to record in prod_decision.md (round 2a)

| Item | Decision |
|---|---|
| Closed time on screen | one rule everywhere: closed share of the known time; "Cascade closed" only at >= 95 % (the KPI limit); the engine's 90 % pair rule stays in the tooltip and the cause words |
| Device health card | last 24 h of "what health would change" rows in the Overview's plant scope, of the loops with a device link in force; hidden when no loop in scope has a link |
| Counted on partner | never shown as poor, excluded or not assessable; Performance's "Needs attention" leaves it out (the pair's problem shows on the loop it is counted on) |
| cpm-30 | run outside the evidence-prune window; a failed concurrent index build is repaired by a re-run (no longer reported OK) |

### Phase 5 extension points (ratio / split range / override / feedforward)

- Closed time: `cascadeClosure` is cascade-only; a Phase 5 kind with a state of its own adds its rule beside it, not inside it.
- Roles: `RoleBadge` / `roleInLine` / `kindWord` take new kinds by word; Performance's role filter maps a member of another
  confirmed kind to "other" (`performance/perfLoopTypes.ts` `ROLE_FILTERS`, `loopTypeLine`), shown under Any role only.
- KPI lists: `KpiPairCell` reads the row's `pair` (cascade today); a new kind's block would add a sibling key and cell.
- Loop Events: `events/eventPair.ts` words the `pair` block by `cause`; new causes fall back to the code until worded.

### Tests and lab (round 2a), 19 Dec 2026

- **Lab SQL:** `cpm-30` on the lab `traverse_cplm`: apply (first run hit `lock_timeout` on the concurrent index and left it
  INVALID - the defect fixed in CHG-375), re-apply, rollback (`phase 4 columns left: 0 | affected index: dropped`), apply,
  re-apply: all OK, index valid. The repair was then proven on a deliberately invalid index of that name: dropped and rebuilt.
- **Lab cplm-api:** image tagged `docker-cplm-api:pre-6b2` (rollback; `:pre-6b` kept), rebuilt from this branch, healthy
  through the gateway.
- **dotnet (lab DB, `CPLM_TEST_DB` on 5436):** LoopTypesP4DbTests 2, FleetKpiDailyTests 8, FleetKpiEndpointTests 5,
  KpiConsistencyTests 6, CascadePairStoreTests 4, InstrumentStoreDbTests 3, InstrumentHealthH2DbTests 3 = 31 passed, 0 failed;
  new HealthEffectScopeDbTests 2 (+ H2 3) = 5 passed; HeatmapLoopTypesTests + FleetHeatmapSqlShapeTests 12 passed.
- **Frontend:** `tsc --noEmit` clean; eslint `--max-warnings 0` on every changed file clean; vitest on the new and changed
  test files and the touched pages' tests: 1388 of 1390 in the wide run, the two were `CpmCalculations.pair` (expectation
  updated to the known-time share, 7/7 after) and `InstrumentsTab` (timing under load; 6/6 alone); events 102/102,
  performance 45/45; `npm run build` passes.

- **Browser round (lab, Vite 5174 -> gateway 8081, admin; superadmin for the two SuperAdmin pages), no console errors:**
  Overview (Cascade open 1, Device health 2, "1 counted on the partner loop"; the pair's problem listed once), KPI lists
  Cascade open and Counted on partner loop, What health would change in the Overview's scope, Performance (role filter,
  role line, counted-on band), Loop Events (cause and affected loop, "Closed · Counted on the partner loop"), Window
  Inspector and Evidence Replay (state runs from `windows/cascade`), Loop Explorer header, Calculations "Cascade closed",
  Investigation; Day, Night and 390 px. SuperAdmin: Gate Configuration "Settings per role" renders read only (both role
  cards + pair limits); Data Sources PRM status shown on a temporary MQTT_PRM source on the test broker ("Connected",
  counters 0; the source was deleted after - the lab has no PRM source of its own). Use `localhost:5174` in the browser:
  the auth service refuses the `127.0.0.1:5174` origin (login returns 500).
- **Fixed from the browser round:** a counted-on loop's Measured cell said "Excluded: counted on partner" beside its
  verdict (now the verdict once, `kpiProof.ts`); the Cascade open list repeated the closed time in the Cascade cell (shown
  in Measured only); the Loop Events row filtered by the affected loop read "Affected by <its own loop>" (now the same
  "Cause … · affects …" line under both loops); `EXCLUDED_COUNTED_ON_PARTNER` read "Excluded" in window pickers (now
  "Counted on the partner loop", `vocabulary.ts`); the window's state shares now say "Of the window:" so 92 % of the window
  and 94 % of the known time read apart; the verdict flag `CASCADE_NOT_CLOSED` read "Cascade not closed" in
  Investigation's "What is still unconfirmed" (now the cause's words, `explorer/summary/summaryText.ts`).
- **Seeded for the screenshots, all removed after** (marker `seed6b2`; LT_ loops and structures kept): 38 gate rows with
  cascade objects for LT_TIC10101 / LT_FIC10102 (12h + 24h, windows ending 19 Dec 00:45..02:45 UTC, plus two copied onto
  the real 18 Dec 15:00 window so Window Inspector lists it), 2 episodes (an open pair episode on LT_FIC10102, a closed
  COUNTED_ON_PARTNER one on LT_TIC10101), 3 devices (LT_TT10101, LT_FT10102 in F, LT_FV10102 in M) with states and 3 links,
  8 health-effect rows. Unseed left 0 of each; no KPI daily row was computed while seeded.

### Still open after round 2a

- Overview's Recent events panel does not show the pair line (it lists loop + finding only); Performance's gate dialog still
  words a counted-on loop's raw diagnosis.
- The device-health card's list is a sub-page of Instruments: its back link goes to Instruments (browser Back returns to
  the Overview).

## Phase 6B round 2b: Phase 5 loop types in the UI (CHG-380..389)

Plan sections 5.1 / 5.2 for ratio, split range, override and feedforward, on the Phase 5 APIs (branch `feat/loop-types-p5`,
CHG-357/358: readiness, member signals, structure settings, the engine's `structure` object). Built on
`feat/loop-types-6b2b` without Phase 5 merged in: **frontend only** (ams-frontend). No side drawers; existing pages only gained
items; nothing moved or was removed; every filter stays. Cascade screens and requests are unchanged (their tests pass as before).

**Images: ams-frontend only.** It needs a cplm-api with Phase 5 (CHG-357/358) for readiness, member signals and settings; an
older cplm-api answers 404 there and the screens show the readiness as not available (the forms still save).
**Backend ask (not built here, frontend-only rule):** the gate reads must pass the stored `structure` object through, as they do
`cascade` (`GateMatrixCascade.AddTo`, 3 lines; patch kept beside the seed script). Without it the parts marked (S) below stay
hidden; the membership-driven parts work today. System Response needs nothing (the event result is passed through whole).

| CHG | Where | What changed |
|---|---|---|
| CHG-380 | (shared) | Clients and hooks: `GET structures/{id}/readiness`, `POST structures/readiness` (a draft, nothing saved), `GET structures/member-signals`; `parameters` (structure settings) on the structure request; readiness keys sit under the structures key, so every structure change refreshes them |
| CHG-381 | Add / Change structure dialog, loop form Structure tab | All five kinds with their members: ratio loop + optional wild flow loop; split-range **Controller** + optional valve A / valve B loops (the controller or both valve loops); two or more competing loops ("+ Add competing loop"); corrected loop + optional feedforward input loop. A settings block per kind (ratio and very low wild flow; four split points and the band at the split; which output the selector takes), checked as cplm-api checks them, only filled keys sent. Live readiness under the fields ("Ready to confirm" / "! Not ready to confirm", one line per item, optional items muted). Admin: "Save" when ready, "Save as waiting" (with "Not ready: N missing") when not; Engineer: "Send for confirmation". The "confirmed in a later version" wording is gone |
| CHG-382 | Structure page, Structures list | Structure page: a "Ready to confirm" section ("Signals and settings" once confirmed) - each met item says where its value comes from, each missing item its sentence and "Open <loop> signals" (the loop's Edit loop on Signals); a "Settings" section; Confirm disabled with "Not ready: N missing" (a 409 still shows cplm-api's sentence). Structures list: under the status of a waiting ratio / split range / override / feedforward row, "Ready" or "! N missing" with the sentences in the tooltip |
| CHG-383 | Loop form Signals tab, Review | A "Structure signals" part when the loop is in a Phase 5 structure (or one is drafted): the extra signals of its role (ratio loop: wild flow, ratio set point; split controller: valve B position; competing loop: selected; corrected loop: feedforward part, feedforward on / off), each a path field ("Not mapped", "+ add as …", "Needed unless …" with its ?). Saved as the tags `WILD_FLOW`, `RATIO_SP`, `VP_B`, `SEL`, `FF`, `FF_ON`; an edit always sends stored ones back (before, an edit would have dropped them). Changes and All settings list them |
| CHG-384 | Loop header, shared | Badge and partner links for every kind (tested per kind); a state chip from the newest 12 h result (S): "Selected 82 %", "Valve B: stuck", "Ratio error high", "Feedforward 42 % of the output"; "Not selected" is muted, never a fault. Words for every Phase 5 code in one file (`looptypes/structureTypeWords.ts`) |
| CHG-385 | Loop Explorer · Relationships | A block named by its kind for a confirmed Phase 5 member: every member with role and normal mode (each opens its own Relationships); the newest figures (S): ratio sources, ratio error, set point link, very-low-wild-flow share; split time per side, crossings per hour, one line per valve; selected share and selector; feedforward share of the output, quiet share, effort factor |
| CHG-386 | Performance | Role filter gains Ratio loop / Split-range controller / Competing loop (override) / Corrected loop (feedforward) (`?role=ratio|split|override|ff`), each listed only when a loop in the list has it, with counts. Wild flow, valve and feedforward input loops stay under Single loop (the engine judges them on their own); their line under the name still names the role |
| CHG-387 | KPI drill-down, words everywhere | KPI lists: a Structure column when a row is a Phase 5 member (kind · role, the other loops as links, the state chip from a row `structure` key when sent); membership from the one structure list. `EXCLUDED_NOT_SELECTED` reads "Not selected: judged while selected" everywhere (fleet reason "not selected (judged while selected)"), never a fault. `SELECTED:<loop>`, the valve flags, the Phase 5 masks and the missing-signal reasons in words. Loop Events: episodes carry no flags and Phase 5 adds no pair cause code (CauseRules changed only cascade rules, CHG-275), so the diagnosis words are the change |
| CHG-388 | Workbench, Window Inspector | "Not applicable for this role" for Phase 5 roles with the kind's reason (a ratio loop's set point checks, an override candidate's limits / error); masks "Not checked: not selected long enough", "Not checked: the feedforward moved", "Not checked: both valves worked in the window"; a split-range controller (role MASTER) is no longer read as a cascade master. Window Inspector: the window's figures block (S) |
| CHG-389 | System Response | A block under an event's result from its `structure` stamp: kind and role, model and input, valve side (each side has its own model; split points in the tooltip), selected share and selector, feedforward moved or steady with its range, missing-signal words, mode at start -> end. Censor reasons "Crossed the split point", "At the split point", "Not selected", "The feedforward moved" wherever the cascade ones are worded |

### Files (round 2b)

| Area | Files (under `src/frontend-ob/src/`) |
|---|---|
| Shared | `api/cpm/structures.ts`, `api/cpm/looptypes.ts` (`CpmStructureResult`, `CpmResponseStructure`), `api/cpm/gates.ts`, `api/cpm/fleetKpis.ts`, `hooks/useLoopTypes.ts`, `hooks/useLoopRelations.ts` (`typed` membership), `components/Cpm/looptypes/structureTypeWords.ts` (new), `StructureParts.tsx` (new), `structureFigures.ts` (new), `LoopStructureHeader.tsx`, `looptypes6b.css`, `components/Cpm/vocabulary.ts` |
| Registry | `registry/structures/structureDraft.ts`, `structureSettings.ts` (new), `StructureFields.tsx`, `StructureSettingsFields.tsx` (new), `ReadinessList.tsx` (new), `useDraftReadinessOf.ts` (new), `StructureFormDialog.tsx`, `StructurePage.tsx`, `StructuresTab.tsx`, `structureWords.ts`, `structureCsv.ts`, `StructureImportDialog.tsx`, `registry/looptypes/looptypes.css`; `registry/wizard/StructureTab.tsx`, `useLoopTypesEdit.ts`, `SavedStructureNote.tsx`, `memberSignals.ts` (new), `StructureSignalsPart.tsx` (new), `SignalsTab.tsx`, `wizardForm.ts`, `changeSummary.ts`, `ReviewStep.tsx`, `components/Cpm/AddLoopWizard.tsx` |
| Pages | `explorer/pair/PairView.tsx`; `performance/perfLoopTypes.ts`, `PerfLoopTypeParts.tsx`, `usePerfLoopTypes.ts`; `kpi/KpiStructureCell.tsx` (new), `KpiRowsTable.tsx`, `fleetKpiView.ts`, `CpmKpiDrilldown.tsx`; `pairEvidence/pairWords.ts`, `PairParts.tsx`, `WindowPairFacts.tsx`, `evidence/GateEvidenceWorkspace.tsx`; `response/cascade/StructureEventBlock.tsx` (new), `cascadeResponseWords.ts`, `response/EventPanes.tsx` |

### Behaviour to record in prod_decision.md (round 2b)

| Item | Decision |
|---|---|
| Confirming a Phase 5 structure | readiness decides (cplm-api CHG-357): the screen shows what is missing in cplm-api's own sentences; an Admin's not-ready structure is saved as waiting |
| Member signals | declared per loop on the Signals tab as optional tags; never required; an edit keeps them |
| Override "not selected" | never a fault, never "Excluded" in words: "Not selected: judged while selected" (counted as not judged) |
| Performance roles | only the judged role of each kind has its own filter; wild flow / valve / feedforward input loops count as single loops |

### Tests (round 2b), 19 Dec 2026

- vitest on the touched areas (registry, LoopRegistry, looptypes, kpi, CpmKpiDrilldown, performance, CpmPerformance,
  pairEvidence, explorer, response, evidence, events, vocabulary, GateMatrix): 166 files, 1188 / 1188 pass. New test files:
  `structurePhase5.test.ts` 8, `StructureFormDialog.test.tsx` 2, `LoopFormPhase5.test.tsx` 3, `structureParts.test.tsx` 8,
  `KpiStructureCell.test.tsx` 3, `StructureEventBlock.test.tsx` 4; extended: StructuresPages, structureLogic, wizardForm,
  AddLoopWizard / LoopFormStructure / LoopRegistry mocks, perfLoopTypes, PairView, pairWords, WindowPairFacts, CpmKpiDrilldown.
  Phase 5 responses are mocked from the p5 DTO shapes (readiness, member-signals, `structure` objects of design 5.1).
- `tsc --noEmit` clean; eslint `--max-warnings 0` on the 65 changed or new ts/tsx files clean; `npm run build` passes.
- **No browser round yet** (the lab cplm-api has no Phase 5). Seed for it (marker `seed6b2b`, SQL with its unseed, not run):
  member-signal tags on LT_FIC10403 / LT_FIC10601 / LT_TIC10501, gate rows with `structure` objects for the five Phase 5 LT_
  loops, four System Response events with the stamp. Run after the merge and the lab rebuild; apply the gate pass-through first.

### Limits (round 2b)

- Readiness on the Structures list: cplm-api has no list read of readiness, so one cached `GET structures/{id}/readiness` per
  waiting Phase 5 row of the shown page (at most 25). Backend ask: readiness on the list read.
- The form takes one wild flow loop and one feedforward input loop (cplm-api allows more); a stored structure with two loops in
  one of those roles opens Change with an empty form. The CSV import stays two loops per row (split-range rows read controller,
  valve A); valve B, a third competing loop and the settings are added with Change.
- Readiness in the loop form is asked only for a registered loop (a new loop is not in the registry yet).
- Not built: per-side labels on System Response Models (the models list has no side key); Phase 5 measures in Calculations
  (pair measures stay cascade-only); a split valve finding naming the valve on a Loop Events episode (episodes carry no flags).
  Performance's Result filter keeps EXCLUDED_NOT_SELECTED in the "Excluded" band (the band word is shared by every loop).
- A loop that is both a cascade member and a Phase 5 member shows both blocks.

## Phase 3: System Response for cascades (CHG-290..296)

Design: [loop-types-phase3-design.md](loop-types-phase3-design.md). Images: Flink jar, cplm-api. SQL: `76_cplm_cascade_response.sql`
/ `scripts/cpm-28-cascade-response.sql` (+ rollback; also in `migration/schema/03-traverse_cplm.sql`). No new Kafka topic
or consumer group (the pair record rides the response results topic). No UI change (Phase 6).

### Phase 3 at the plant

| Step | Detail |
|---|---|
| SQL | `cpm-28-cascade-response.sql` before the cplm-api swap (PRE_SWAP, idempotent); creates `analytics.cascade_response_pair` and its index. cplm-api also ensures it at start-up. Rollback: `cpm-28-cascade-response.rollback.sql` (drops the table; the per-event `cascade` objects stay in the stored G12 payloads, harmless) |
| Flink | Response job: resubmit **without state** (as always); new uids `cplm-response-partner-fanout`, `cplm-response-cascade-pair`. Long / Fusion: stop with savepoint, start from it (POJO evolution of `Membership`) |
| Check | For a confirmed cascade: master events show path SLAVE_SP_TO_PV and a `cascade` object; `GET /api/v1/cpm/structures/{id}/response` returns pair records once both loops have a model; standalone loops' response events unchanged (compare event ids before / after for a few loops: ids are deterministic) |
| Expect | Most plant cascades will first show NOT_RESOLVABLE (INNER_MODEL_MISSING / OUTER_MODEL_MISSING) until set-point steps give models; the Long job keeps the integral-time proxy meanwhile |
| Load | More response events per cascade (the slave now also in CAS, the master while closed), each with a G12 fit; one extra peer copy per member sample and a partner track (<= 64 samples) per member. Watch the Response job's fit time against its 20 s wall-clock budget (BUDGET_EXCEEDED censors) for the first days |
| Rollback | previous jar (Response fresh, Long / Fusion from the pre-swap savepoint), previous cplm-api, then the rollback SQL |

### Tests run on the build machine (Phase 3)

18 Dec 2026, targeted only (Docker `maven:3.9-eclipse-temurin-11`, `surefire:test -Dtest=<list>` on the compiled tree;
dotnet `--filter`). The build machine was short of memory (lab + another agent's build): two runs were killed by the
out-of-memory killer, so the list ran in three batches with `-Xmx900m`.

| Run | Classes | Result |
|---|---|---|
| Flink, new Phase 3 tests | CascadeResponseRulesTest 5, SpeedRatioTest 7, CascadeInputsTest 5, CascadeResponseLiveTest 4, PairModelSpeedRatioTest 4, LoopTypesPhase3StateTest 5, LoopTypesPhase3ParityTest 2 | 32 run, 0 failures |
| Flink, System Response over the changed code | ResponseCaptureModesTest 9, ResponseCaptureEvaluatorTest 15, CaptureStateMachineTest 6, ClosedLoopPemEstimatorTest 7, CplmResponseAnalysisJobTest 6, EventGuardsCaptureTest 11, ResponseCaptureTuningTest 7, CensoredStepReopenTest 2, G12ResultTest 3, ModelFamilyDeclaredTest 6, ResponseFitBudgetTest 3, ResponseIntegratingServoTest 2, ResponseNoiseBandTest 3, ResponsePredictionBandTest 7, ResponseTuningEvaluatorTest 8, ResponseUniformGridTest 3, LiveEvidenceEmissionTest 2 | 100 run, 0 failures |
| Flink, Phase 1 / 2 regression (structure, Long, Fusion) | LoopTypesPhase2ParityTest 4, PairEvaluatorTest 8, CauseRulesTest 4, PairAttributionTest 5, CascadeStateTest 6, RoleApplicabilityTest 5, CascadeFusionTest 8, CplmLoopStructureSampleTest 5, CplmLoopStructureParserTest 8, ModeVocabularyContractTest 4 (with `contracts/` mounted), LongMarkCalculatorTest 2 (frozen Long digest), FusionStepTest 2 (frozen Fusion digest) | 61 run, 0 failures |
| cplm-api | CascadePairRecordTests 15, CascadePairRoutingTests 9, CascadePairEnvelopeTests 5, CascadePairViewTests 16; regression StructureEnvelopeTests 8, BackfillResponseTopicTests + BackfillResponseStoreTests 6 | 59 passed |

Parity (standalone loop, 4 h, servo steps + a manual output step, G12 fit budget lifted): the base code (3a2137b4, built
separately with the same test) and the Phase 3 code give the same digests - live results `74fbb103...`, live evidence
`33d38123...`, replay `45ce19af...` (7 results, 204 evidence records) - and their dumped records are equal one by one
(only `fit_ms`, wall-clock, differs). A first recording with the default 20 s wall-clock budget was wrong: this
scenario's fits take up to 15 s on the loaded build machine and one overran in that run (BUDGET_EXCEEDED, 198 evidence
records); the test now lifts the budget, as `RecalcPeerReuseTest` does.

Not run here (left for the lab or a quiet build machine): the golden-day recalculation equality tests
`RecalcPeerReuseTest`, `RecalcResponseTest`, `RecalcResponseWindowTest` - they exercise `BoundedResponseReplay` on
non-cascade loops (the path the parity test proves byte-identical), but each takes over an hour here and the first full
run was killed by the out-of-memory killer while in them.

### Tests still to run when the lab is up (Phase 3)

- cplm-api `CascadePairStoreTests` (4, Integration trait, lab Postgres on 5436): upsert, newest-wins envelope republish,
  retention keeps the newest per structure, endpoint over real rows
- Test plant (`loop-types-test-plant.md`, column "after Phase 3"): `cascade-closed` (outer + inner events, pair record,
  ratio well above 3), `cascade-open` (CASCADE_NOT_CLOSED, no master events while open), `cascade-slave-man`,
  `cascade-master-man` (slave CASCADE_SP_STEP, no master events), `cascade-speed-close` (ratio <= 3 from the models,
  cause TOO_CLOSE_IN_SPEED on the Long side with basis MODEL), `standalone-sp-step` (event ids identical to the Phase 2 jar)
- Savepoint drill: Long / Fusion savepoints from the plant v2.10.3 jar and from the Phase 2 jar restore into this jar
- Envelope round trip: a pair record changes both members' `cplm.loop.structure` `speedRatio`, and the next Long window's
  pair assessment shows `speed_ratio_basis: MODEL`
- Load: Response job state per cascade member (`PartnerTrack` <= 64 samples) and the extra peer copy per member sample

## Lab fixes after Phase 2 and H2 (CHG-274, CHG-275, CHG-308, CHG-309)

Built 19 Dec 2026 on `feat/loop-types-fix` (from a94e7eab). Images: Flink jar, cplm-api (embedded contract copy only). No
SQL, no new topic; one new consumer group `<response group>-health-in` (CHG-308). Standalone loops unchanged (proofs below).

| CHG | Lab finding (18 Dec) | Fix |
|---|---|---|
| CHG-274 | Sticking slave valve gave NO_PAIR_PROBLEM: the slave shape check ran only while the slave SP was quiet >= 90 %, and a closed cascade's slave SP is quiet 0.7 % of the time; the test plant's valve model also never let VP lag OP by more than its band | Slave valve shape (G7-G9, G14 and cause rule 3) judged while the slave controls - cascade closed or SP quiet >= 90 % (`WHILE_CLOSED_OR_SP_QUIET`, `slave_valve_mask_share`); effort keeps the SP-quiet mask; a long record from before keeps the old rule. Test plant: two-parameter stick-slip (`stiction(..., jump=)`; `cascade-slave-sticky` = sticks 8 %, jumps 3 %: VP lags OP > 5 pp ~1/3 of the time) |
| CHG-275 | Badly tuned master gave SLAVE_LIMITED_OR_NOT_FOLLOWING (its swing held the slave at a limit 14 % of the time; rule 5 comes before rule 7) | `MasterSwing`: the master output (= slave SP) cycles in the slave's period band and moves >= `master_swing_min_pp` (10 pp) over one cycle; limit time and follow error during the swing are not the slave's (rule 5 reads only the rest, `follow_outside_calm_share`); limit time during the swing >= 5 % of closed = MASTER_TUNING_OR_DISTURBANCE (rule 7b). New pair fields `slave_limited_swing_share`, `master_swing_period_s`, `master_swing_share` |
| CHG-308 / 309 | (H2 design section 9, waiting for Phase 3) | `ResponseHealthGate` in the live Response job (health context joined, `ResponseHealthProcess`) and in response recalculation (`BoundedResponseReplay.withHealth`, `RecalcResponse.replay(..., health, ...)`) |

### Tests (build machine, 19 Dec 2026, targeted, Docker Maven `-Dtest=<list>`, dotnet `--filter`)

| Run | Result |
|---|---|
| Structure / fusion batch: CascadeLabScenariosTest 4 (new), CauseRulesTest 5 (+1), PairEvaluatorTest 9, CascadeFusionTest 9 (+1), RoleApplicabilityTest 5, PairAttributionTest 5, CascadeStateTest 6, PairModelSpeedRatioTest 4, H2StructureHealthTest 5, LoopTypesPhase2ParityTest 4, H2WatchParityTest 3, LongMarkCalculatorTest 2 (frozen Long digest), FusionStepTest 2 (frozen Fusion digest) | 63 run, 1 failure: a test expectation (mask share 0.9997, not 1.0: the first instant has no partner sample yet); fixed, see the rerun |
| ResponseHealthGateTest (new) | 5 run, 4 pass (no health, healthy ENFORCE, WATCH with the note removed and a 10 s fault under ENFORCE all equal the frozen Phase 3 standalone digests - results and evidence; the judge unit test). 1 failure in the test: it compared one record byte for byte including the wall-clock `fit_ms`; now compared by the digest that drops it, see the rerun |
| Response / recalculation batch + rerun: CascadeLabScenariosTest 4, LoopTypesPhase3ParityTest 2 (frozen Phase 3 digests through the refactored one-input operator and the replay), CascadeResponseLiveTest 4, CplmResponseAnalysisJobTest 6, ResponseCaptureModesTest 9, ResponseCaptureEvaluatorTest 15, ResponseCaptureTuningTest 7, CaptureStateMachineTest 6, G12ResultTest 3, LoopTypesPhase3StateTest 5, EventGuardsCaptureTest 11, CensoredStepReopenTest 2, CplmBackfillRecalcJobTest 9 | 83 run, 0 failures |
| ResponseHealthGateTest rerun of the failed method (`enforcedFunctionCheckCensorsTheEventAndTheReplayAgrees`) | 1 run, 0 failures (ENFORCE with a 200 s function check: exactly the event over it censored HEALTH_INELIGIBLE with `PV_TRANSMITTER_FUNCTION_CHECK:TT-1`, no watch note, the event before it unchanged, the replay decides the same events) |
| Test plant offline (`python -m unittest test_lt_plant`) | 9 run, OK (new: the sticky slave valve lags its output > 5 pp for > 10 % of 30 min; the old model never did - max 3.9 pp) |
| cplm-api `RoleDefaultsTests` | 19 passed (new `master_swing_min_pp` value, slave VALVE_SHAPE rule, byte-identical embedded copy). Three endpoint tests had been failing since Phase 3 (the test host did not register `CascadePairStore`); the host now registers it |

Red first: on the Phase 2 rules the same scenarios gave slave shape NOT_EVALUATED (SP quiet 0 %) and, for the lab's
master (PB 5, Ti 25: an 80 s swing, no master PV period in the TIC band), SLAVE_LIMITED_OR_NOT_FOLLOWING (limited 21 %,
not following 90 %) - recorded with the diagnostic run of the same simulator before the rule change. After: shape
evaluated (mask 1.0), MASTER_TUNING_OR_DISTURBANCE counted on the master (lab master and a slow 400 s master), the slave
at its limit stays SLAVE_LIMITED_OR_NOT_FOLLOWING, the healthy pair is never blamed on the slave.

### Left for the lab (CHG-274 / 275 / 308)

- Re-run `cascade-slave-sticky` and `cascade-master-tuning` (`loop-types-test-plant.md`): expect SLAVE_VALVE (VP does not
  follow) and MASTER_TUNING_OR_DISTURBANCE counted on the master; `cascade-slave-at-limit` still SLAVE_LIMITED.
- A sticking slave valve WITHOUT a positioner reading: the shape check now runs in a closed cascade, but on the Java copy
  of the test plant the standalone shape engine found no shape (NO_SHAPE: the slave's cycle is not regular enough at a
  5 s grid while the master moves its SP). Such a pair stays NOT_DECIDED; for the SME: is a VP-less sticking inner valve
  expected to be found?
- Response + health: link a PV device of a lab loop, set it to C (calibration) during a set-point step: WATCH gives
  `health_watch_note`, ENFORCE (one lab unit) gives HEALTH_INELIGIBLE with `health_exclusions`; the consumer group
  `<response group>-health-in` appears; Response job resubmitted without state.
- Owner questions: (1) master swing uses the slave's period band and 10 pp - right threshold? (2) the response model
  block uses the 10 % material share of F or C over the event (a shorter fault is only the H2 short-fault note).

## Phase 4: KPIs, events, recalculation, replay (CHG-340..354)

Design: [loop-types-phase4-design.md](loop-types-phase4-design.md) (API shapes for Phase 6B in its section 6). Branch
`feat/loop-types-p4` (from a94e7eab). Images: cplm-api, Flink jar. SQL: `78_cplm_loop_types_phase4.sql` /
`scripts/cpm-30-loop-types-phase4.sql` (+ rollback; also in `migration/schema/03-traverse_cplm.sql`). No new Kafka
topic, Flink job, operator uid or consumer group; no Flink state change. No UI change (Phase 6B).

| CHG | What | Services |
|---|---|---|
| CHG-340 | KPI "in normal mode" by the loop's own declared normal mode (AUT rule kept for loops without one); role exclusions WAITING_FOR_SLAVE / BYPASSED / NOT_CONTROLLING as own "not assessable" reasons; KPI rule version 3 | cplm-api |
| CHG-341 | New KPI "Cascade open": once per cascade (slave row), closed share of known time < 0.95 (`Cpm:Kpi:CascadeClosedMin`); daily columns; drill-down with the closed-of-known value | cplm-api, SQL 78 / cpm-30 |
| CHG-342 | One problem per pair in every KPI count: a loop marked EXCLUDED_COUNTED_ON_PARTNER is assessed, counted on the partner (bar segment, figure, `assessed.countedOnPartner`) | cplm-api |
| CHG-343 | Pair events: cause loop, affected loops, partner, structure on the event frame; one frame per pair problem (close reason COUNTED_ON_PARTNER); a loop's list also shows pair frames where it is affected | cplm-api, SQL 78 / cpm-30 |
| CHG-344 | Recalculation (backfill) stamps each sample with the structure valid at its time and adds the partner's historian samples as the live fan-out did - recalculated windows equal live ones | Flink jar |
| CHG-345 | Structure periods (max(valid_from, confirmed_at) .. valid_to; speed-ratio cuts) sent with every recalculation (`--structures-b64`, `--context-loops-b64`) and on-demand request (`structures`, `context_loops`) | cplm-api |
| CHG-346 | System Response recalculation with the partner's samples: masters get their outer events back, slaves the partner's mode | Flink jar |
| CHG-347 | On-demand evaluation (Window Inspector) and historical replay / rebuild judge a cascade member with the partner's samples and the structure of the time | Flink jar |
| CHG-348 | Pair record `state_segments` (runs of closed / open / unknown, at most 288) | Flink jar |
| CHG-349 | `GET /api/v1/cpm/loops/{loopId}/windows/cascade` (structure valid then, partner's window, state segments) | cplm-api |
| CHG-350 | Role, partner, cascade state and cause in the gate matrix and exports | cplm-api |
| CHG-351..354 | Reserved for lab fixes | - |

### Phase 4 at the plant

| Step | Detail |
|---|---|
| SQL | `cpm-30-loop-types-phase4.sql` **before** the cplm-api swap (online, idempotent, `lock_timeout` 10 s, index built CONCURRENTLY); prints `cpm-30 OK \| kpi_daily cascade columns: 4 of 4 \| event_frames pair columns: 5 of 5 \| affected index: idx_cplm_event_frames_affected`. cplm-api re-creates the event-frame columns at start-up but not the KPI daily columns. Rollback: roll cplm-api back first, then `cpm-30-loop-types-phase4.rollback.sql` |
| Swap | cplm-api and the Flink jar. Long / Fusion: stop with savepoint, start from it (no state change). Response: fresh as always. Backfill / replay / on-demand jobs pick up the new jar at their next submission |
| After | The KPI daily job re-stores the kept days once (rule version 3: up to 14 days x 2 window kinds) on its next pass - expect one longer pass. Run one gap backfill over a confirmed cascade and compare a recalculated window with the live one (`GET loops/{id}/windows/cascade` for both loops) |
| Check | `GET fleet/kpis` shows `cascade-open` only when the scope has a measured cascade; standalone KPI counts unchanged (compare a scope with no cascade before / after the swap); events of a cascade pair appear once with `pair.thisLoopRole` |
| Rollback | previous cplm-api and jar (Long / Fusion from the pre-swap savepoint), then the rollback SQL. Stored results keep `state_segments` on their pair records (ignored by the old code) |

### Behaviour to record in prod_decision.md (Phase 4)

| Item | Decision |
|---|---|
| Normal mode KPI | a loop with a declared normal mode is "in normal mode" by that mode (slave CAS, master AUT); others keep the AUT rule |
| Cascade open KPI | counted once per cascade on the slave row; open = closed < 95 % of the known time (unknown time left out); setting `Cpm:Kpi:CascadeClosedMin` |
| One problem per pair | the engine's attribution is the only source; the other loop is assessed and shown "counted on partner", never counted twice |
| Pair events | one frame per pair problem, on the counted loop; cause loop and affected loops stored; the affected loop's list shows it too |
| Structure in recalculation | in force from max(valid_from, confirmed_at) to valid_to (retired without valid_to: retired_at); members, normal mode and engineering scales as they are now (no history) |
| Partner data in recalculation | the partner's historian samples, while the loop's structure named that partner (Long) / while the partner's structure named the loop (Response) - as live |
| On-demand / replay | pair context only when cplm-api sends structures; the result is not claimed equal to live (own window grid) |
| Evidence reconstruction | not extended (stored results already carry the pair record) |
| Standalone loops | KPIs, events, recalculated rows and response events unchanged |

### Tests run on the build machine (Phase 4), 19 Dec 2026

Targeted only. Flink: Docker `maven:3.9-eclipse-temurin-11`, `-Dtest=<list>`, `-Xmx900m`, under the shared Maven lock;
cplm-api: dotnet `--filter`.

| Run | Classes | Result |
|---|---|---|
| Flink, new Phase 4 tests | `LoopTypesPhase4RecalcParityTest` 2 (cascade pair, structure confirmed 18 h into the data: every 12 h / 24 h recalculated row equals the live row through all live operators - state, gates, cause, pair record and state segments - but for the lineage; a recalculation that takes the structure from the range start differs; a standalone loop gets no pair inputs), `LoopTypesPhase4ResponseParityTest` 2 (master outer events and slave events of the response recalculation with the partner equal the live Response job's, but for lineage and emitted_at_ms; without the partner the master's events differ; standalone replay unchanged by the new overload), `StructureTimelineTest` 5 (periods, registry fallback with validFrom, bad input, pair context copies / record / state segments round trip), `OnDemandPairTest` 2 (request `structures` / `context_loops`, partner read from the context device, pair record with segments; no structures = the old result) | 11 run, 0 failures (first run: 2 test-code faults - a `StringBuilder.append(JsonNode)` overload and the by-design `emitted_at_ms` - fixed, re-run green) |
| Flink, frozen digests and regression | `LongMarkCalculatorTest` 2, `FusionStepTest` 2, `LoopTypesPhase2ParityTest` 4, `LoopTypesPhase3ParityTest` 2 (digests `74fbb103...`, `33d38123...`, `45ce19af...` unchanged), `H2WatchParityTest` 3, `PairEvaluatorTest` 9, `CascadeFusionTest` 8, `CascadeResponseLiveTest` 4, `OnDemandEvaluationTest` 4, `EvaluationRequestTest` 6, `CplmHistoricalReplayJobTest` 5 | 49 run, 0 failures |
| cplm-api | `LoopTypesP4KpiTests`, `LoopTypesP4EventTests`, `StructureTimelineTests` | 37 / 37 passed; regression over the touched areas: 73 / 73 passed in classes without a database |

Not run here (each takes over an hour on the loaded build machine; they cover standalone loops, which the new code leaves
on the old path when no structure is listed): `CplmBackfillRecalcJobTest`, `RecalcPeerReuseTest`, `RecalcResponseTest`,
`RecalcResponseWindowTest`, `RecalcEvidenceTest`.

### Pending the lab (Phase 4)

| Test | Expect |
|---|---|
| `cpm-30`: apply, re-apply, rollback, apply (as postgres) | `cpm-30 OK`, 4 of 4, 5 of 5, affected index |
| cplm-api DB tests `LoopTypesP4DbTests` (2) and the DB-bound KPI / event classes (`FleetKpiDailyTests`, `FleetKpiEndpointTests`, `KpiConsistencyTests`; 62 tests that need `CPLM_TEST_DB`) | pass on the lab database (port 5436) |
| Gap backfill over a confirmed lab cascade | recalculated windows of both members equal the live rows (compare `GET loops/{id}/windows/cascade` before / after); master response events recalculated with path SLAVE_SP_TO_PV |
| Window Inspector / historical replay of a cascade member | pair record with `state_segments`; the partner read from its own device |
| KPI pages over a scope with a cascade | `cascade-open` figure and drill-down; counted-on-partner loop assessed, not "not assessable"; standalone scope unchanged |
| Loop Events | a pair problem appears once, found from both loops, `thisLoopRole` CAUSE / AFFECTED |
| KPI daily re-store | one longer daily pass after the swap (rule version 3), no error |

## Phase 5: ratio, split range, override, feedforward (CHG-355..366)

Design: [loop-types-phase5-design.md](loop-types-phase5-design.md). Images: Flink jar, cplm-api, ingestion-service. SQL:
`79_cplm_member_signal_roles.sql` / `scripts/cpm-31-member-signal-roles.sql` (+ rollback; also in
`migration/schema/03-traverse_cplm.sql`). No new Kafka topic or consumer group. No UI change (Phase 6B reads the shapes
in the design, section 5). The plant's extra DCS signals are **not available yet** (owner, 19 Dec): everything was built
and tested on the lab test plant's simulated signals; the plant names are mapped at go-live through configuration.

### Phase 5 at the plant

| Step | Detail |
|---|---|
| SQL | `cpm-31-member-signal-roles.sql` before the cplm-api swap (PRE_SWAP, idempotent): replaces the `cpm.loop_tag_map` role CHECK with one that adds WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON. cplm-api also widens it at start-up when it can. Rollback: `cpm-31-member-signal-roles.rollback.sql` (deletes tag rows with the six roles, restores the nine-role CHECK) |
| Images | Swap ingestion-service and cplm-api; Flink jar: Long / Fusion from the savepoint (POJO evolution of `Membership`), Response **without state** (new state `responseTypeContext`, `responseSideHoldout`; with the lab fixes also `responseHealth` and the second input, CHG-308) |
| Without signals | Nothing changes: no `param_roles` entry = the leaves still dead-letter as UNKNOWN_PARAMETER; unconfirmed / signal-less structures are judged as today |
| Go-live, per signal | 1. DCS engineer names the leaves. 2. Add them to the data source `param_roles` (e.g. `{"<valve B leaf>":"vp_b","<selected leaf>":"sel","<FF leaf>":"ff"}`). 3. Declare the tag on the judged loop in the Loop Registry (role VP_B / SEL / FF / FF_ON / WILD_FLOW / RATIO_SP). 4. Create the structure with its settings, check readiness, confirm. 5. Re-publish the members' evidence |
| Check | `GET /api/v1/cpm/structures/{id}/readiness` says ready; the next Long window of the judged loop has `structure.signal_state` OK; standalone and cascade results unchanged |
| Rollback | previous jar (Response fresh, Long / Fusion from the pre-swap savepoint), previous cplm-api and ingestion-service, then the rollback SQL. Confirmed Phase 5 structures stay in the tables; the previous services ignore their settings and judge the loops as before |

### Which plant loops get which configuration

From [plant-loop-structure-review.md](plant-loop-structure-review.md) (158-row list, 18 Dec). All proposals for the DCS
engineer to confirm.

| Loops | Structure | Configuration |
|---|---|---|
| 21 SPLIT controllers: FIC30303, LIC10704, LIC30102, PIC80150, PIC10703, PIC10323, PIC10320, PIC10201C, PIC10201B, PIC10101, PIC40202, PIC40201, PIC30307, PIC30108, PIC30102, PIC20603, PIC20406, PIC20204, TIC10503, TIC10403, TIC50302 | SPLIT_RANGE, the controller as MASTER | the four split points per controller (from the DCS split blocks); valve B position leaf -> `vp_b` (VP stays valve A); VALVE_A / VALVE_B member loops only where the valves are blocks of their own |
| TIC10102 (CAS-SPLIT) | cascade C1 slave **and** SPLIT_RANGE MASTER | as above; the cascade rules apply first; System Response follows the cascade path only (design Q6) |
| FIC30303_TSW, P_HIC40201, P_HIC40202 (marked SPLIT) | none | a tracking switch and two manual loaders, not loops (review section 5) |
| C1-C4 cascades | CASCADE (Phase 1-3) | not Phase 5 |
| 14 slaves with no master: FIC10405, FIC10406, FIC10505, FIC10506 (H2), FIC10403, FIC10404, FIC10503 (C4), FIC10513, FIC10710, FIC50201, FIC60210, LIC20402, PIC30325, PIC30104 | RATIO candidates for the H2 / C4 feeds (RATIO_SLAVE), only when the DCS engineer confirms a ratio block (review question 2) | the ethylene feed loop as WILD_FLOW member (or a `wild_flow` leaf), the ratio SP leaf -> `ratio_sp` or the `ratio` setting; normal mode CAS (already set) |
| Override / feedforward | none identified in the list | nothing until the DCS engineer names a selector or an FF block |

### Tests run on the build machine (Phase 5)

19 Dec 2026, targeted only (Docker `maven:3.9-eclipse-temurin-11`, `-Dtest=<list>`, `-Xmx900m`, one Maven run at a time
under the shared lock; dotnet `--filter`). Nothing run against the lab.

| Run | Classes | Result |
|---|---|---|
| Flink, new Phase 5 tests | RatioRulesTest 5 (follows, no ratio error at very low wild flow, wrong ratio + signal over setting, nothing without inputs, G3 re-judged above the limit), SplitRangeRulesTest 6 (split point not a limit, sides, stuck valve B, no points = NOT_CONFIGURED), OverrideRulesTest 4 (not selected never a fault), FeedforwardRulesTest 3 (FF part removed), Phase5FusionTest 6 (verdict hooks per type), LoopTypesPhase5InputsTest 6 (tuple member signals, settings parse, fan-out, savepoint restore of `Membership`, round trip, Long end to end) | 30 run, 0 failures |
| Flink, contract + Phase 1 / 2 regression and parity | RoleApplicabilityTest 7, CascadeFusionTest 8, PairEvaluatorTest 9, CplmLoopStructureParserTest 8, CplmLoopStructureSampleTest 5, LongMarkCalculatorTest 2 (frozen Long digest), FusionStepTest 2 (frozen Fusion digest), LoopTypesPhase2ParityTest 4, H2WatchParityTest 3 | 48 run, 0 failures |
| Flink, System Response (CHG-365) + Phase 3 parity | TypeResponseTest 10, TypeResponseSplitTest 3 (one model per side, crossing censored, replay = live), LoopTypesPhase3ParityTest 2, LoopTypesPhase3StateTest 5, CascadeResponseLiveTest 4, CascadeInputsTest 5, CascadeResponseRulesTest 5, G12ResultTest 3, CplmResponseAnalysisJobTest 6, CaptureStateMachineTest 6 | 49 run, 0 failures |
| ingestion-service | MemberSignalTests + MemberSignalGoldenTests (mapping by `param_roles`, unmapped = dead letter, roles{} entry, no gating) 14; regression LoopJoiner / LoopParameterMapper / DataSourceValidation / golden 42 (the CHG-356 build also ran a wider regression: 97) | 56 passed |
| cplm-api | StructureReadinessTests, StructurePhase5RulesTests, StructurePhase5EnvelopeTests, MemberSignalRolesTests, ControlStructureRulesTests, RoleDefaultsTests, StructureEnvelopeTests | 106 passed |

Parity: standalone and cascade output unchanged. The frozen Long / Fusion digests and the H2 watch digests are equal; the
Phase 3 parity digests are the Phase 2 recording (live results `74fbb103...`, evidence `33d38123...`, replay
`45ce19af...`). The ratio-slave variants of the Phase 2 / 3 parity tests now differ only by the new `structure` object
(asserted present, then compared without it), as designed.

Not run here: cplm-api `ControlStructureStoreTests` (Integration trait, needs the lab Postgres) and the golden-day
recalculation tests (over an hour each on this machine; the Response path they use is the one the parity test proves).

### Tests still to run when the lab is up (Phase 5)

- `cpm-31` on the lab `traverse_cplm`: apply, re-apply, rollback, apply; cplm-api `ControlStructureStoreTests`
  (Integration trait, lab Postgres on 5436) including the Phase 5 readiness reads
- Data source `param_roles` `{"VPB":"vp_b","SEL":"sel","FF":"ff"}` on the lab gateway source, then `lt_setup.py`
  (declares VP_B / SEL / FF, split points; all five LT structures confirmed) and `lt_sim.py --extra-signals`
- Test plant scenarios, column "after Phase 5" of [loop-types-test-plant.md](loop-types-test-plant.md): ratio (low wild
  flow, ratio error), split range (cycling over the split, valve B stuck), override constraint (flow loop
  EXCLUDED_NOT_SELECTED while pressure selected), feedforward (FF part removed from effort); response events per side
- Savepoint drill: Long / Fusion savepoints from the v2.10.3 jar and the Phase 3 jar restore into this jar

## Merge of Phase 5 and the lab fixes into Phase 4 (19 Dec 2026)

`feat/loop-types-p5` (9a8b5cbb: Phase 5 + CHG-274/275/308/309) merged into `feat/loop-types` (Phases 1-4, H1, H2, 6A,
6B rounds 1 and 2a). No new CHG. Conflicts were in the response recalculation and replay only; both behaviours are kept:

| Where | Combined behaviour |
|---|---|
| `RecalcResponse.replay` | One full overload takes the partner's samples (CHG-346) **and** the instrument health (CHG-309); the older overloads delegate to it (no partner = empty list, no health = null), so every caller keeps its old result |
| `RecalcLoopFn` | Response recalculation passes the partner feed and the loop's health timeline together |
| `BoundedResponseReplay` | Keeps the partner track (CHG-346, used on the cascade path), the type context and side holdouts (CHG-365) and the health gate (CHG-309) before each sample and on each result; the cascade path wins over the type path, as live |
| SQL | `migration/schema/03-traverse_cplm.sql`: 78 (Phase 4 / cpm-30) then 79 (Phase 5 / cpm-31) |

Known limit (unchanged by the merge): recalculation adds partner samples for cascade pairs only; ratio / split range /
override / feedforward loops are recalculated as standalone (member signals are not historized; CHG-366).

Tests after the merge (targeted, Docker Maven `-Dtest=<list>`, dotnet `--filter`):

| Run | Result |
|---|---|
| Flink: Phase 4 tests + frozen digests (`LoopTypesPhase4RecalcParityTest` 2, `LoopTypesPhase4ResponseParityTest` 2, `StructureTimelineTest` 5, `OnDemandPairTest` 2, `LongMarkCalculatorTest` 2, `FusionStepTest` 2, `LoopTypesPhase2ParityTest` 4, `LoopTypesPhase3ParityTest` 2, `H2WatchParityTest` 3, `ResponseHealthGateTest` 5) | 29 run, 0 failures; digests unchanged |
| Flink: Phase 5 + live response (`RatioRulesTest` 5, `SplitRangeRulesTest` 6, `OverrideRulesTest` 4, `FeedforwardRulesTest` 3, `Phase5FusionTest` 6, `LoopTypesPhase5InputsTest` 6, `TypeResponseTest` 10, `TypeResponseSplitTest` 3, `CplmResponseAnalysisJobTest` 6, `CascadeResponseLiveTest` 4) | 53 run, 0 failures |
| Flink: lab fixes + regression (`CascadeLabScenariosTest` 4, `CauseRulesTest` 5, `PairEvaluatorTest` 9, `RoleApplicabilityTest` 7, `CascadeFusionTest` 9, `PairAttributionTest` 5, `CplmLoopStructureParserTest` 8, `OnDemandEvaluationTest` 4, `EvaluationRequestTest` 6, `CplmHistoricalReplayJobTest` 5) | 62 run, 0 failures |
| Flink: recalculation (`CplmBackfillRecalcJobTest` 9, `RecalcResponseTest` 4, `RecalcResponseWindowTest` 6) | 19 run, 0 failures |
| cplm-api (16 classes: role defaults, structures, readiness, Phase 5 rules / envelope, member-signal roles, gate matrix, Phase 4 KPI / events / timeline, heatmap, departure, repairs) | 182 passed; 1 needs the lab database (`HeatmapLoopTypesTests.The_heatmap_sql_runs_on_the_lab_database`, no `CPLM_TEST_DB` on the build machine) |
| ingestion-service (`MemberSignal`, `LoopJoiner`, `LoopParameterMapper`, `DataSourceValidation`) | 54 passed (MemberSignal alone 14) |

## R02 fixes - workstream D (CHG-420..426)

SME review R02 items M5, M6, M7, M9, M12, L6, L7. Branch `feat/loop-types-r02d`. Schema: `database/scripts/80_cplm_loop_types_r02.sql`
(fresh install), `scripts/cpm-32-loop-types-r02.sql` + `.rollback.sql` (live plant, online, `lock_timeout` 10 s, idempotent;
no index), appended to `migration/schema/03-traverse_cplm.sql`; cplm-api also self-heals both columns at start-up.

| CHG | Item | What changed |
|---|---|---|
| CHG-420 | M5 (#45, E15, R02 15.2, D10, T34) | Normal mode and cascade closed share are judged as **closed when required, over the required-and-known time**. New optional per-loop **required duty** (`cpm.loop_registry.required_duty`: `{"kind":"ALWAYS"}` or `{"kind":"EXCEPT_MODES","exceptModes":["AUT"]}`), set with `GET/PUT /api/v1/cpm/loops/{loopId}/required-duty` (view: `analytics.view`, set: `cpm.manage`, audited `CPM_LOOP_REQUIRED_DUTY_SET`), published on `cplm.loop.structure` as `requiredDuty` (only when declared). The engine writes `normal_mode_detail` (known share, unknown share, residence in every mode, duty, required share, unknown-of-required share). **While no duty is declared (D10 pending) there is no compliance verdict**: the KPI shows the known mode time, `measured=false`; a cascade is not counted "open"; no required-known time = unavailable (null), never 0 or 100 %. KPI rule version 3 -> 4 (the kept KPI days re-store once). |
| CHG-421 | M6 + L6 (#48, R02 15.1, T39) | Persistence counts **disjoint windows**: the per-kind family history keeps each window's interval, and a prior window votes only if it does not overlap the current one or an earlier vote (a 12 h window marked every 15 min was 48 overlapping votes). A re-fired / duplicate window replaces its own entry (no extra vote). Recalculation warms up long enough to see the same votes: cplm-api's plan reads from the first mark - 24 h - (P - 1) x 24 h (72 h for P = 3; was 24 h + P x 15 min), so live and recalculated windows agree; a recalculated window's `coverage_from_ms` is the later of the read start and the loop's first sample (as live after a fresh start). |
| CHG-422 | M7 (#50, #51, R02 16, T37, T41, T43, T44) | Episodes: a finding counted on the cascade partner keeps the episode **open, linked** (`linked_loop_id`) instead of closing it; a valve (final element) episode recovers only when the window moved the command (`op_travel` >= 2 % points) - no movement keeps it open; a disproved claim (structural disqualifier `NOT_APPLICABLE_FOR_ROLE`, or any `CORRECTED_*` reason, e.g. a verified split gap) closes as **`DIAGNOSIS_CORRECTED`**; replacing / ending the OP or VP device link closes the loop's open valve episodes as **`DEVICE_REPLACED` / `DEVICE_DECOMMISSIONED`**, never `RECOVERED`. Unavailable evaluation keeps the episode open (unchanged, now tested). |
| CHG-423 | M9 (R02 17, 17.1) | Each gate result carries `eligibility`: for every gate that was not evaluated, `{status, reason}` with status `NOT_APPLICABLE` / `INVALID_INPUT` / `INSUFFICIENT_DATA` / `UNKNOWN_CONTEXT` / `INSUFFICIENT_EXCITATION` (absent = `EVALUATED`). Existing keys unchanged. Metrics of a gate that did not run are now **null, not 0** (G5-G11 shape metrics, periods). |
| CHG-424 | M12 (#46, E16, T35) | Time-weighted statistics for **irregular updates** (acquisition mode RBE / SAMPLE_HOLD): each sample holds until the next sample or the window end; AUTO share, MAE, RMSE and good-error share are weighted by hold time, and the result says `stat_basis: "TIME"` with `observed_time_s` (unobserved time before the first sample is not counted). E16: time mean 25, sample mean 20. **Periodic data (the 5 s historian grid) is untouched** - identical numbers, proven by the unchanged short-window and long-mark frozen digests. |
| CHG-425 | L6 (R02 15.5, T39) | With no open episode, a fault verdict for a window that ended at or before the loop's newest close (duplicate delivery, re-fired or replayed window) opens nothing. Gate results already upsert on (loop, kind, window end, source, bundle hash): a refire replaces its row. |
| CHG-426 | L7 (#22, T46) | A cascade master's gate result says `op_travel_meaning: "SLAVE_DEMAND_MOVEMENT"`: its OP is the slave's set point, so its travel is the demand it sends, not valve movement. |

**`travel_per_day` (L7):** the total travel of the OP **command** (sum of absolute OP changes, % points), not measured stem
travel; the window's `op_travel` is scaled to a 24 h day (`op_travel` x 86 400 / window seconds) so windows of any length
compare - a normalisation, not an accumulation over the calendar day. On a cascade master it is slave-demand movement.

**Deploy notes**
- Persistence re-accumulates after the Flink swap: history entries written before it carry no window interval and are dropped,
  so SUSPECTED / CONFIRMED need two disjoint 12 h windows again (about 24 h) before a repeated verdict counts as persistent.
- The gate result digest changes (intended): additive `eligibility`, null metrics of gates that did not run, disjoint persistence.
- Replay / recalculation reads the structure timeline without the required duty: recalculated windows show the known mode
  time and no compliance verdict (live windows have it).
- Backfill recalculation reads about 3x more historian data per job (72 h warm-up instead of 24 h 45 min) and computes the
  warm-up marks (not emitted); plan for it in the plant-scale recalculation time (D10). A warm-up that crosses a bundle
  deployment is computed under the segment's bundle (as before, now over a longer span).
- A backfill episode rebuild applies the new episode rules to the rebuilt range (valve recovery needs movement there too).
- Hold validity for irregular data is the next sample / the window end; a per-loop declared hold validity is not in the loop
  model (adding a profile field would change every bundle hash). G0 completeness for RBE data stays grid-based.

Tests (targeted; Docker Maven `-Dtest=<list>`, dotnet `--filter`):

| Run | Result |
|---|---|
| Flink: new + directly affected classes (31 classes incl. `NormalModeDutyTest` 7, `TimeWeightsTest` 4, `PersistenceHistoryTest` 5, `R02WorkstreamDFusionTest` 6, `CplmLoopDynamicsAwareTest` 22, `CascadeFusionTest` 9, `GateArtifactsTest` 16, `Phase5FusionTest` 6, `CplmBackfillRecalcJobTest` 9, `LoopTypesPhase4RecalcParityTest` 2, `RecalcEvidenceTest` 5) | 193 run, 4 failures (recalculated vs live persistence warm-up x 3, structure eligibility x 1) - fixed |
| Flink: the failed classes + the changed test class | 28 run, 0 failures |
| Flink, not run here (slow parity / frozen digests, run once on the merged branch) | `FusionStepTest` (digest expected to change: additive `eligibility`, null metrics, disjoint persistence - re-freeze there), `LongMarkCalculatorTest`, `LoopTypesPhase2ParityTest` (edited: strips `normal_mode_detail`), Phase 3 / 4 response parity, `H2WatchParityTest`, `ShortWindowParityTest` |
| cplm-api (R02 workstream D, Phase 4 KPI / events, event-frame lifecycle, verdict keys, backfill, structure timeline, envelopes) | all unit tests pass; 62 backfill / KPI tests need the lab database (`CPLM_TEST_DB`), not run |
| `cpm-32` + rollback | run twice each on a throwaway Postgres 16 container (not the lab): idempotent, OK lines |

## R02 fixes - workstream A (CHG-390..398)

SME review R02 items H1, H5 (+ L1), H6, M1, M2, M3, H9, L2 and L3 on the cascade pair engine (`cplm/structure`). Standalone
loops are unchanged. No SQL. No new contract keys: only the meaning texts of `speed_ratio_good`, `speed_ratio_preferred`,
`speed_ratio_poor_max` and `link_tolerance_pct_of_span` changed (both copies of `loop-roles/v1.json` stay byte-identical).
All new pair-record JSON keys are written only when they have a value, so a record from before R02 reads as before.

| CHG | Item | What changed |
|---|---|---|
| CHG-390 | H1 (T38) | An instrument fault inhibits only the checks that use that signal (`inhibited_checks`). Bad master PV: the master is excluded for its transmitter, the slave's own findings stay and carry the flag `PAIR_UPSTREAM_DEMAND_NOT_VALID` (observation `UPSTREAM_DEMAND_NOT_VALID`). A partner finding that does not use the failed signal stays as a second issue (`independent_cause`, `independent_cause_loop_id`, flag `PAIR_INDEPENDENT_ISSUE`), for example a slave valve fault while the master PV is bad. Bad slave PV: the master's finding is still counted on the partner. `instrument_loop_ids` lists every failed loop. The same rules run again at fusion with the device states (`CauseRules.applyHealth`). |
| CHG-391 | H5, L1 | Slave in RCAS = new state `SUPERVISORY_SP` (set point from a computer): no closed-pair claim, the master is not judged. No substring classification in cascade modes: a value with no exact vocabulary word is UNKNOWN with the reason `MODE_NOT_IN_VOCABULARY` and is listed raw in `unmapped_modes`; the four gateway codes never produce RCAS / PRD / TRK / O/S. Standalone mode classification (`ModeVocabulary.classify`) is unchanged. L1: compound precedence is NOT changed; it waits for the plant's CENTUM function-block manual (D01). |
| CHG-392 | H6 (T09-T11) | A shape alone (geometry / FFT / ACF family, or an unqualified stiction score) gives `slave_shape_state` = `SHAPE_FOUND`, the observation `VALVE_SUSPECTED` and a candidate hypothesis `SLAVE_VALVE` - never the pair cause SLAVE_VALVE. The pair valve cause needs valid valve-position evidence (`VP_NOT_FOLLOWING`) or stiction-qualified multi-evidence (`STICTION_QUALIFIED`). |
| CHG-393 | H6 (E18) | Regression fixture: the healthy fixed-SP PI loop of R02 pages 11-12 (normalised area 0.5554) gives no confirmed stiction standalone and no SLAVE_VALVE on the pair. |
| CHG-394 | M1 (E19, T08, T48) | The speed ratio carries `speed_estimation_method` (IDENTIFIED_MODEL / TI_PROXY / UNAVAILABLE), `speed_evidence_authority` (CONFIRMING / PROVISIONAL / NONE), `speed_model_quality`, `speed_threshold_policy` and `speed_unavailable_reason`. Only an identified model with both models VALIDATED confirms TOO_CLOSE_IN_SPEED; a Ti proxy or a CANDIDATE / unstated model is a candidate only. Missing / zero Ti, Ti >= 10000 s (disabled) or a 50x Ti jump (unit ambiguity) = UNAVAILABLE, not a fault. Bands: POOR <= 3.0 < ACCEPTABLE < 4.0 <= GOOD; >= 10.0 preferred. cplm-api now sends the existing `inner_model_state` / `outer_model_state` columns on the envelope (`innerModelState` / `outerModelState`, only when known). |
| CHG-395 | M2 (E02, T07) | "Not following" and "slave at a limit" are observations (`SLAVE_NOT_FOLLOWING`, `SLAVE_AT_LIMIT`) with candidate explanations (supply / capacity, upstream demand, valve, slave tuning). The cause code `SLAVE_LIMITED_OR_NOT_FOLLOWING` is kept for the UI, with `unresolved` = true; its label is now `SLAVE_AT_LIMIT_OR_NOT_FOLLOWING`. The follow check can use the model residual (PV - predicted PV) through `ReferenceResponse`, with the service error kept (`follow_basis`, `follow_model_residual_share`). Pending D14: no SP-to-PV inner model is produced today (the Response job's inner model is OP-to-PV), so the basis stays SERVICE_ERROR. |
| CHG-396 | M3 (T38) | First-rule-wins replaced by eligible evidence -> `hypotheses` (cause, loop, SUPPORTED / CANDIDATE, supporting and contradicting evidence), `observations` and an explicit `unresolved`. A primary cause is kept only when evidence supports it; otherwise the existing code stays for compatibility with `unresolved` = true, or NOT_DECIDED. Existing fields are unchanged. |
| CHG-397 | H9 (T33) | Pair dynamics (cycle period, who leads, master swing period, slave shape, speed proxy, follow) use only eligible instants (CLOSED, slave and master good quality) and read one homogeneous segment, never pieces glued together. New fields: `eligible_duration_s`, `eligible_segments`, `dynamics_segment_s`, `excluded_durations_s` by reason (STATE_<state>, SLAVE_INPUT_INVALID, MASTER_INPUT_INVALID, DATA_GAP). Link and limit checks keep every closed instant, so transition samples stay available. A fully eligible window reads exactly as before. |
| CHG-398 | L2 (E01, T06), L3 | The link check applies declared transforms (CASCADE membership settings `linkBias`, `linkRateLimit`; none when absent) and a mismatch is `UNEXPLAINED_DEMAND_MISMATCH` (not a scaling fault). L3: `PositionerLag.mismatch` (tolerance in time, default 10 s) for workstream B to call from `PairMeasures.vp()`; `vp()` is not changed here. |

Open items for other workstreams:

- UI: words for `SUPERVISORY_SP`, `UNEXPLAINED_DEMAND_MISMATCH`, `STICTION_QUALIFIED`, the label `SLAVE_AT_LIMIT_OR_NOT_FOLLOWING`, the flags `PAIR_PARTNER_INSTRUMENT`, `PAIR_UPSTREAM_DEMAND_NOT_VALID`, `PAIR_INDEPENDENT_ISSUE`, and the new fields `hypotheses`, `unresolved`, `observations`, `inhibited_checks`, `speed_*`, `excluded_durations_s`.
- cplm-api: CASCADE settings (`linkBias`, `linkRateLimit`) are read by the engine but not sent yet; until then the link check uses no transform.
- Workstream B: wire `PositionerLag` into `PairMeasures.vp()`.
- D14: a qualified SP-to-PV inner model for the M2 model residual.

Tests (fast test protocol, targeted; the slow parity / frozen-digest classes run once on the merged branch):

| Run | Result |
|---|---|
| Flink: new R02 tests (`R02CauseHypothesesTest` 10, `R02PairDynamicsTest` 8, `R02SpeedEvidenceTest` 4, `R02ModeStateTest` 4, `R02HealthyPiShapeTest` 3) and affected unit tests (`CascadeFusionTest` 9, `CplmLoopStructureParserTest` 8, `H2StructureHealthTest` 5, `ModeVocabularyContractTest` 4, `OnDemandPairTest` 2, `CascadeResponseRulesTest` 5, `CascadeLabScenariosTest` 4, `CascadeStateTest` 6, `CauseRulesTest` 5, `PairAttributionTest` 5, `PairEvaluatorTest` 9, `PairModelSpeedRatioTest` 4, `RoleApplicabilityTest` 7, `StructureTimelineTest` 5) | 107 run, 1 failure (E18 asserted "no CONFIRMED_ anything"; the fixture really oscillates, so CONFIRMED_OSCILLATION is right; the assertion is now "no confirmed stiction"); `R02HealthyPiShapeTest` rerun alone: 3 run, 0 failures |
| cplm-api (`CascadePairEnvelopeTests`, `StructureTimelineTests`, `RoleDefaultsTests`) | 41 passed |

Expected frozen digests: `LongMarkCalculatorTest` and `FusionStepTest` hold no cascade fixture (unchanged expected); `LoopTypesPhase2ParityTest` / `LoopTypesPhase3ParityTest` / `LoopTypesPhase4ResponseParityTest` compare standalone or partner-less loops (unchanged expected; the mode change touches structured loops only, through `CompoundMode`); `LoopTypesPhase4RecalcParityTest` compares a recalculated cascade window with the live one (both sides get the new pair fields, so equal expected); `H2WatchParityTest` has no cascade (unchanged expected).

## R02 fixes - workstream B

SME review R02, items H2, H3, H7, M4, M8, M10, M11 and L4, plus the L3 positioner-lag tolerance in the valve-position
check. Branch `feat/loop-types-r02b`. No SQL.

| CHG | Item | What changed |
|---|---|---|
| CHG-400 | H2 (#29, E12, T24) | A valve position counts only when it passes the quality and hold-age check (`vpEligible`) and the positioner is not known INVALID. A bad travel sensor or failed positioner gives the valve state `FEEDBACK_FAULT` (flag `POSITION_FEEDBACK_FAULT`, plain recommendation "not a sticking valve"), never STUCK / VP_NOT_FOLLOWING and never a silent "no finding". Positioner health comes read-only from `HealthEffects.pairInput(...).positioner(...)` (FusionStep calls `TypeAttribution.applyHealth`). |
| CHG-401 | H3 (#30, T16, D06) | One branch-map helper (`structure/BranchMap`) gives each valve its own command u_j = f_j(parent OP). Used by the cascade pair VP check (`PairMeasures.vp`), G14 (`VpTrackingMath`, split loops only) and the split rules. A split loop whose VP is not confirmed to a branch (`vpBranch` setting, D06) gets no branch: the VP checks say `VP_BRANCH_UNCONFIRMED` / `NO_BRANCH_CONFIRMED`, one VP is never used for two valves. |
| CHG-402 | L3 (lag) | VP mismatch only when the position is outside the band of every command in the last `vp_lag_tolerance_s` (default 3 s: at a 5 s grid the check is as before; 10 s hid the lab sticking slave, CascadeLabScenariosTest). |
| CHG-403 | M4 (#24, #26, E03-E05, T12-T15) | Ratio settings `ratioBias`, `ratioBasis` (MASS/VOLUME/MOLAR), `ratioConversion` or `wildDensity` + `controlledDensity`, `ratioSpLow`/`ratioSpHigh`, `reverseFlow` (EXCLUDE/ALLOW). Expected SP = ratio x converted wild + bias, then the declared limit. Route residual, tracking error and achieved ratio are reported apart. Low wild flow gives `RATIO_NOT_EVALUABLE_LOW_WILD_FLOW`; reverse flow `RATIO_NOT_EVALUABLE_REVERSE_FLOW`. No declared basis and bias (D07) = `basisState NOT_DECLARED`, no ratio claim. |
| CHG-404 | M10 (#28, E06-E08, T16-T19) | Split range: optional `aAvailable`/`bAvailable`, a `branches` list (2-8 valves), demanded travel per branch, OVERLAP and GAP as their own regimes (no per-branch blame in overlap), capacity limitation at the transition only when a branch is unavailable (`SPLIT_CAPACITY_LIMITED`). A window held in the designed gap (E07/T17) adds `stiction:CORRECTED_SPLIT_GAP` / `geometry:CORRECTED_SPLIT_GAP` to the family disqualifiers, so a prior stiction episode closes as DIAGNOSIS_CORRECTED (T43). Response events in overlap are censored `SPLIT_OVERLAP`; splits with more than two valves `SPLIT_MORE_THAN_TWO_VALVES`. |
| CHG-405 | H7 (#31, E11, T22, T23) | Override: the shared valve is judged once (actuator owner = first candidate by loop id) against the applied selected command, whichever controller is selected; switching windows keep that evidence; no tuning blame on an unselected controller; an unselected controller's bad transmitter stays visible (`OVERRIDE_UNSELECTED_PV_INVALID`). Unknown selection (D08) = controller checks not available. |
| CHG-406 | M11 (#23, E09, E10, T20, T21) | Feedforward: clipped output samples are left out of the FF effort split (`FF_OUTPUT_CLIPPED`); total OP travel and valve travel are reported; a bad FF transmitter while FF still acts gives `FF_INPUT_INVALID_WHILE_ACTIVE`. |
| CHG-407 | settings | cplm-api `StructureSettings` + new `StructureSettingsReader` validate the new keys (densities as a pair, low < high, a list or the a/b points, not both); readiness: split valve-position items optional, own VP counts only with `vpBranch`. Contract `loop-roles/v1.json` (+ the cplm-api copy): new settings keys, type defaults `vp_lag_tolerance_s` 3 s, `selector_chatter_switches_per_hour` 6. |
| CHG-408 | M8 (#1, T40) | Every structure membership of a loop is judged (primary first, the rest in `others`); flags and exclusions of all of them apply. Missing partner context = `INSUFFICIENT_STRUCTURE_CONTEXT` on the structure object (not a result flag, so a loop without member signals keeps every other byte), local measurements still shown; instrument-fault flags of an unjudged structure stay visible. |
| CHG-409 | L4 (#32) | Selector switch count, switches per hour, min / mean dwell per window; `OVERRIDE_SELECTOR_CHATTER` above the chatter limit. |

Expected changes at the plant after the release:

- Split-range loops without a `vpBranch` setting lose their own-VP and G14 VP evidence until the branch is confirmed (D06).
- Ratio loops without `ratioBasis` and `ratioBias` show "basis not declared" instead of a ratio verdict (D07).
- Override fan-out now sends the actuator owner its other candidates' samples.

Standalone loops: results unchanged (frozen digests, see the test table in the commit report).

## R02 fixes - workstream C (CHG-410..414)

Instrument health after SME review R02 (items H4, H8, H10, 12.4 and the health-record L-items). Loops without linked
devices produce the same results as before (frozen digests unchanged).

| CHG | Item | What changed |
|---|---|---|
| CHG-410 | H4 (#34, T25, T27) | NE107 C (function check or simulation) on the PV a calculation uses now removes that time like F/bad: the window is excluded (`EXCLUDED_INSTRUMENT_HEALTH`), the response event is censored (`PV_FUNCTION_CHECK:<device>`), no tuning or model learning. This applies in WATCH mode too: WATCH only holds back the new policy (positioner, LIMITED, pair causes), it no longer lets unusable or simulated PV data through (R02 12.3). A function check on a function the loop does not use leaves the signal eligible. The DCS simulation bit is not available (D11), so every health result says `simulation_coverage: NOT_VERIFIED` instead of assuming no simulation |
| CHG-411 | H10 (exact diagnostic) | The device interval keeps the PRM code, category and fault text (`describe()` = `code (category): text`); reasons say "not usable", never "failed transmitter" |
| CHG-412 | H8 (#40, T30-T32) + L-items | Freshness is judged at the event time (the observation valid then), not at today's wall clock, so a replay or recalculation never turns history stale. Observation time (PRM `ts_start`, corrected) and receipt time (gateway) are stored apart, with source id and mapping version. A retained or replayed message with no newer verification never refreshes or improves a state, while one that may say anything worse (impact, completeness, the source's collection state, a diagnostic) always goes through. A late correction is VERIFIED only until its own expiry and STALE after it. An unchanged state with confirmed observations is not stale. A late event of a replaced device stays in the old device's interval. PRM is change-only and has no heartbeat, sequence or boot id (D12), so health lanes carry `freshness_basis: CHANGE_ONLY`; the instrument API adds `LastObservedAt`, `FreshnessBasis` and `ObservationAgeSeconds` (age only for the live screen) |
| CHG-413 | H10 (#33, T26) | All active conditions on a device are kept (`conditions`, worst first); none erases another. M alone on a usable PV stays advisory and never hides an independent bad |
| CHG-414 | H10 + R02 12.4 | F/bad or C on a required signal removes that interval (any time, no 50 % share rule). New `HealthMask` (excluded spans with condition, reason, device, diagnostics; eligible / unknown time; `usableAt(t)`), exposed as `PairHealthInput.measurementMask(loop, start, end)` / `positionerMask(...)` and `HealthLanes.mask(lane, start, end)`; `measurement()` / `positioner()` now honour the asked span and report VALID only with no bad time. The window's PV intervals travel in `health_lanes.window.pv_mask` |

Behaviour changes for loops with linked devices (intended): WATCH with PV F/C now excludes; a short PV fault now
excludes its window or censors its response event (before: below 50 % it was a note); C excludes; any positioner F
blocks under ENFORCE. The Long job has no health stream, so a window holding any masked PV time is excluded as a whole
and the exact intervals are in `pv_mask` for KPIs that count time.

No SQL, no contract keys. Pending plant data: D11 (DCS simulation bit) and D12 (PRM heartbeat / boot id).

Tests (targeted, Docker Maven `-Dtest=<list>`, dotnet `--filter`):

| Run | Result |
|---|---|
| Flink round 1 (`R02InstrumentHealthTest` 7, `R02TemporalHealthTest` 2, `DeviceStateMachineTest` 12, `HealthEligibilityPolicyTest` 13, `H2FusionEffectsTest` 8, `H2StructureHealthTest` 5, `H2TimelineTest` 10, `H2DeviceStateTest` 7, `H2StateCompatibilityTest` 3, `FusionHealthLanesTest` 5, `GateArtifactsTest` 16, `LiveEvidenceEmissionTest` 2, frozen digests `FusionStepTest` 2, `LoopTypesPhase2ParityTest` 4, `LoopTypesPhase3ParityTest` 2, `LoopTypesPhase4RecalcParityTest` 2, `LoopTypesPhase4ResponseParityTest` 2, `H2WatchParityTest` 4) | 106 run, 1 failure (`H2WatchParityTest.aSwitchStepInsideTheScenario...`: its scenario used a failed PV, which WATCH now excludes by design; the scenario now uses PV OK + positioner F, so the test again checks only the mode switch. The coordinator reruns it on the merged branch); every frozen digest unchanged |
| Flink round 2 (`ResponseHealthGateTest` 6, `DeviceStateMachineTest` 14 incl. 2 review-fix tests, `H2DeviceStateTest` 7, `H2StateCompatibilityTest` 3, `R02TemporalHealthTest` 2, `R02InstrumentHealthTest` 7) | 39 run, 1 failure (T30 retained copy: strict copy-equality let an improving retained message through after expiry; the duplicate rule became "drop only what is never worse") |
| Flink round 3 (failed class + classes using the state machine: `DeviceStateMachineTest`, `H2DeviceStateTest`, `H2StateCompatibilityTest`, `R02TemporalHealthTest`, `R02InstrumentHealthTest`) | 33 run, 0 failures |
| cplm-api (`InstrumentFreshnessViewTests` 3, `PrmStateRuleTests` 9) | 12 passed |

## R02 fixes - workstream E (CHG-415..419)

The last engine round of SME review R02: the "not supported" marking for #42 (the calculation itself stays deferred),
the "absent is not zero" leftovers, cascade link settings end to end, cleanups and the health mask in the time KPIs.
Branch `feat/loop-types-r02e`. Loops without the new settings produce the same results as before.

| CHG | Item | What changed |
|---|---|---|
| CHG-415 | L5 / #42 marking (R02 13, 18) | New loop class per loop: `measurementKind` (DIRECT default, VOTED_2OO3, MEDIAN_SELECTED, COMPENSATED) and `operationClass` (CONTINUOUS default, BATCH_RECIPE), stored in the new column `cpm.loop_registry.loop_class` (cpm-33), set by `PUT /api/v1/cpm/loops/{loopId}/loop-class`, carried in the structure envelope only when not the default. A CASCADE structure may declare `cascadeLevels` (2-6); above 2 = MULTI_STAGE_CASCADE on every member. The engine (`structure/SupportScope`) marks the checks that need the method NOT_SUPPORTED: a voted / median / compensated PV = G3 G4 G5 G6 G7 G8 G9 G11 G12 G13 G15; multi-stage cascade = G1 G3 G12 G13 G15; batch recipe = G1 G2 G2r G3 G12 G13 G15. Those gates are NOT_EVALUATED with `eligibility.<gate> = {status: NOT_SUPPORTED, reason: MEASUREMENT_KIND_NOT_SUPPORTED:<kind> / LOOP_CLASS_NOT_SUPPORTED:<class>}`, their metrics and scores are null, and G15 not supported gives the diagnosis `EXCLUDED_NOT_SUPPORTED` (no verdict, no episode, KPI "not assessable" with reason NOT_SUPPORTED). Applied in live, recalculation and on-demand evaluation alike |
| CHG-416 | absent is not zero (R02 17.1) | G5/G6/G7/G9/G10/G11 count fields (`acf_*_count`, `fft_peak_bin`, `fft_max_bin`, `spectral_entropy_bin_count`, `cycle_samples`, `completed_cycles`, `valid_cycles`, `corner_score_*`, `valid_turning_angles`, `sat_limit_dwell_*`, `freeze_run_samples`, `pv_quantization_count`, `spike_count`) are null when their gate did not run. ShortFeature / LongDiag `fromJson` remember which metric keys were missing or null (`AbsentMetrics`), and the fused result publishes those null instead of the in-memory 0 |
| CHG-417 | cascade link settings | Contract `settings.CASCADE` = `linkBias` (number), `linkRateLimit` (> 0), `cascadeLevels` (2-6), in both copies. cplm-api `StructureSettings` / `StructureSettingsReader` validate them; the envelope now carries CASCADE settings (before: never). The recalculation timeline now carries each structure's settings and the loop class too, like the live envelope (it carried none before, so Phase 5 settings were missing in recalculated windows) |
| CHG-418 | cleanups | `structure/PositionerLag.java` (10 s, unused) removed; the one lag check is `BranchMap.outsideWithLag` (`vp_lag_tolerance_s`, default 3 s); PairMeasures javadoc fixed. Contract `member_signals.vp_b` text: the controller's own VP counts for the valve the `vpBranch` setting names. No static final constant changed |
| CHG-419 | health mask in time KPIs | cplm-api `FleetKpiClassifier` (rule version 5): a window excluded for instrument health feeds no time-share KPI (auto / manual / normal-mode residence, saturation, cascade closed share). Every window holding masked PV time is already excluded as a whole by the engine, so this removes the masked time from the KPI time counts. The daily KPIs re-store themselves (rule version change) |

SQL: `scripts/cpm-33-loop-class.sql` (+ rollback), `database/scripts/81_cplm_loop_class.sql`, `migration/schema/03-traverse_cplm.sql`.
A column is needed because a voted / compensated PV is mostly a standalone loop with no structure to hold it, and the
engineering JSON feeds the profile hash. Online, `ADD COLUMN IF NOT EXISTS`, no backfill.

Not built in this round:

- Per-sample subtraction of `pv_mask` inside the Short and Long jobs (auto / manual / normal-mode time, good-error time,
  saturation dwell, observed time, travel). These jobs have no health stream; Fusion has only the window aggregates; doing it
  only in the bounded paths would break live / recalculation parity. Today the whole window is excluded instead.
- Short-feature KPI reads per loop (`Data/KpiSql.cs`) carry no health; they are not masked.
- The System Response job still captures events on a declared voted-PV loop (G12 is marked NOT_SUPPORTED in the result);
  follow-up: censor capture when `SupportScope.reasons(loopStructure)` is set.
- `EvidenceReconstruction` does not apply SupportScope.
- The recalculation timeline uses the structure's current settings and the loop's current class for every segment.

UI (follow-up): edit the loop class (`GET/PUT /api/v1/cpm/loops/{loopId}/loop-class`, body
`{"measurementKind": "...", "operationClass": "..."}`, the view returns DIRECT / CONTINUOUS when nothing is declared); add
the CASCADE settings `linkBias`, `linkRateLimit`, `cascadeLevels` to the structure settings form; show `NOT_SUPPORTED`
eligibility with its reason, the diagnosis `EXCLUDED_NOT_SUPPORTED`, and null metrics as "not calculated".

Tests (targeted, Docker Maven `-Dtest=<list>`, dotnet `--filter`):

| Run | Result |
|---|---|
| Flink run 1 (`R02WorkstreamETest` 8 new, `R02PairDynamicsTest` 8, `BranchMapTest` 5, `CplmLoopStructureParserTest` 8, `CplmLoopStructureSampleTest` 5, `RoleApplicabilityTest` 7, `ModeVocabularyContractTest` 4, `R02WorkstreamDFusionTest` 6, `CascadeFusionTest` 9, `Phase5FusionTest` 6, `OnDemandEvaluationTest` 4, `FusionWarmupCopyTest` 3, `GateArtifactsTest` 16, frozen digests `FusionStepTest` 2, `LongMarkCalculatorTest` 2, `ShortWindowParityTest` 4) | 97 run, 1 failure: the `FusionStepTest` digest (see below); `LongMarkCalculatorTest` and `ShortWindowParityTest` digests unchanged |
| Flink run 2 (`FusionStepTest`, re-frozen) | 2 run, 0 failures |
| cplm-api (`R02WorkstreamETests`, `StructurePhase5EnvelopeTests`, `MemberSignalRolesTests`, `StructureSettingsR02Tests`, `LoopTypesP4KpiTests`, `FleetKpiClassifierTests`, `StructureEnvelopeTests`, `RoleDefaultsTests`, `R02WorkstreamDTests`, `CascadePairEnvelopeTests`) | 162 passed |
| cplm-api after the recalculation-timeline change (`R02WorkstreamETests`, `StructureTimelineTests`) | 20 passed |

`FusionStepTest` digest: the base (workstreams A-D merged) already gave `9205c312...` (workstream D's expected change,
not yet re-frozen); this branch gives `4b43c66a...`. The only difference this round adds: the G9 counts
(`corner_score_raw`, `corner_score_qualified`, `valid_turning_angles`) in all 10 verdicts and the G7 counts
(`cycle_samples`, `completed_cycles`, `valid_cycles`) in one verdict are now null; their gate was NOT_EVALUATED in each of
those windows (checked on a dump of the 10 verdicts), so the old 0 meant "not counted".

## R02 fixes - follow-ups of workstreams D and E (CHG-399)

Three small items workstreams E and D left open. Branch `feat/loop-types-r02f`. Loops without a loop class declaration, a
multi-stage cascade or a required duty produce the same results as before. No SQL, no contract key, no new topic or state.

| Item | What changed |
|---|---|
| System Response on a loop declared not supported (R02 18) | `SupportScope.g12Reason(loopStructure)`: the first declared reason that covers G12 (every reason does: voted / median / compensated PV, batch recipe, cascade with `cascadeLevels` > 2). `ResponseCapture.onSample` reads it from each sample's structure (nothing kept in state, so no savepoint change): no new event opens on such a loop, and an event open when the declaration arrives is censored **`LOOP_NOT_SUPPORTED:<reason>`** (e.g. `LOOP_NOT_SUPPORTED:MEASUREMENT_KIND_NOT_SUPPORTED:VOTED_2OO3`) and emitted as CENSORED - never estimated, never a holdout, so no model, no tuning advice. One rule for the live Response job and the response recalculation (both go through `ResponseCapture`), standalone, cascade and Phase 5 paths alike |
| Evidence reconstruction and the bounded windows apply SupportScope | `EvidenceReconstruction` (fused tier G13 / G14 / G15) marks the fused result with the loop's reasons before writing the artifacts, as `FusionStep` does, so a reconstructed G15 decision record equals the live one (`EXCLUDED_NOT_SUPPORTED`). The reasons come from the run's `--structures-b64` segment when cplm-api listed the loop (the replay job now passes it to the reconstruction), else from the registry's current envelope. The short and long tiers are not marked live either and stay as they were. Found on the way: `WindowEvaluation` (on-demand evaluation, historical replay) read the reasons only from samples stamped with a structure, which a **standalone** declared loop (the usual voted-PV case) never has there; it now falls back to the registry's envelope when the run has no structure context |
| Required duty in recalculation (R02 15.2 / D10) | cplm-api `StructureTimelineReader` reads `required_duty` with the registry row and `StructureTimeline.Build` puts it on each segment exactly as the live envelope does (`requiredDuty` after `normalMode`, only when declared and readable), so a recalculated / replayed / on-demand window of a structure member gets the same `normal_mode_detail` verdict and CASCADE_NOT_CLOSED judgement as live. Standalone loops already had it (they read the registry envelope). Engine: `StructureTimeline` kept the duty but dropped the loop class when it removed a membership that was not valid yet; it keeps both now |

Limits (unchanged, as workstream E noted): the recalculation timeline uses the loop's current required duty and loop class
for every segment (no history of either). Response recalculation warm-up samples carry no structure (an event opened there
is censored at read-from; its t0 is before the range, so it is not sent).

UI (follow-up): a censor reason word for `LOOP_NOT_SUPPORTED:<reason>` in the System Response event views (`evidence/verdictCopy.ts`).

Tests (targeted, Docker Maven `-Dtest=<list>`, dotnet `--filter`):

| Run | Result |
|---|---|
| Flink run 1 (`R02SupportFollowUpsTest` 8 new, `R02WorkstreamETest` 8, `EvidenceReconstructionTest` 3, `OnDemandEvaluationTest` 4, `FusionWarmupCopyTest` 3, `LoopTypesPhase4RecalcParityTest` 2, `CascadeResponseLiveTest` 4, `CaptureStateMachineTest` 6, `ResponseCaptureModesTest` 9) | 47 run, 0 failures; the forked VM then died (memory) inside `ResponseHealthGateTest`, a frozen-digest simulation (over 1 h here), so it, `TypeResponseTest` (also digest) and `StructureTimelineTest` did not run |
| Flink run 2 (`StructureTimelineTest`) | 5 run, 0 failures |
| Not run here (frozen digests, for the lead's merged-branch run) | `ResponseHealthGateTest`, `TypeResponseTest`: their loops declare nothing, the new code is one null check there |
| cplm-api (`R02SupportFollowUpsTests` 3 new, `R02WorkstreamETests`, `StructureTimelineTests`) | 23 passed |

Digests: none expected to change - no frozen fixture declares a loop class, a multi-stage cascade or a required duty, and
`FusionStep` is untouched.

Follow-up run (lead, merged branch): `ResponseHealthGateTest` 6 + `TypeResponseTest` 10 run, 0 failures (container
`-m 3500m`, `-Xmx2000m`; the default 1200m heap is too small for those two simulations).

## R02 fixes - API pass-through, loop class screen, KPI masking (CHG-427..429)

| CHG | Service | What changed |
|---|---|---|
| CHG-427 | cplm-api | `GateMatrixCascade` passes the new R02 result fields to the screens: `eligibility`, `normalModeDetail`, `statBasis` + `observedTimeS`, `opTravelMeaning`, `healthLanes` (only when configured), and `unresolved` in the compact fields. Each key appears only when the engine wrote a non-empty value, so a standalone loop's response is unchanged |
| CHG-428 | frontend | Edit loop → Structure tab: **Loop class** row ("Standard", or e.g. "Compensated measurement, Batch / recipe") with a Change dialog (Measurement and Operation dropdowns, one "?" each). Cascade structure form: **Cascade levels** (whole number 2-6), shown on the structure page. Saves through `PUT /api/v1/cpm/loops/{loopId}/loop-class` (workstream E) |
| CHG-429 | cplm-api | KPI reads leave out windows excluded for an unusable measurement (`PvHealthMask`, `KpiSql` short masked), so time-based KPIs match the engine's exclusions. No KPI rule version change |

## Lab browser round fixes and tooling (20 Dec 2026)

| Item | What changed |
|---|---|
| Browser fixes (frontend) | KPI table width; partner list reads "with A, B"; required-duty dialog and pill widths; cascade mode words use the same words as the required-duty dialog; the extra "Normal modes are set in each loop's form" note removed from the structure form; System Response shows "Loop not supported yet" for `LOOP_NOT_SUPPORTED:*` |
| Lab switch scripts | `scripts/sim/looptypes/lab-engine-switch.ps1` and `scripts/flink-upgrade-job.ps1`: a harmless JVM warning on stderr ("Unknown module: jdk.compiler") no longer aborts the script in Windows PowerShell 5.1 |
| Test fix | `LoopTypesP4DbTests`: cascade probes declare a required duty and expect no normal-mode verdict without a measured required-time share (the R02 rule) |
| Lab scenario scripts | `lt_batch.py` (many scenarios in one run on renamed copies), `lt_verify results`, ratio basis MASS, R02 expected texts, new `cascade-sp-steps` scenario |

Lab data source (lab only, not a release step): the lab MQTT loop source maps the Phase 5 leaves
`{"VPB":"vp_b","SEL":"sel","FF":"ff"}` in `param_roles`. At the plant, the same mapping is added only when the DCS
publishes those leaves (DCS inputs pending).

### Lab run 5 (20 Dec 2026): override and feedforward with the member signals mapped

Lab data source `param_roles` += `{"VPB":"vp_b","SEL":"sel","FF":"ff"}`; `lt_batch.py run LT=override-normal+ff-step
LTN=override-constraint+ff-off-step --minutes 35 --extra-signals` (88,200 messages). Long 4 h records at the 03:45Z mark:

| Scenario | Result | Expected | |
|---|---|---|---|
| override-normal (LT) | flow loop selected, judged (`actuator_state` VP_FOLLOWS); pressure loop `own_exclusion` NOT_SELECTED | pressure loop not judged | PASS |
| override-constraint (LTN) | selector switched once (`OVERRIDE_SWITCHED`); pressure loop selected 97 %, judged; flow loop NOT_SELECTED (selected 3 %) | flow loop not judged while not selected | PASS |
| ff-step (LT) | `FF_DRIVES_OUTPUT`, feedforward explains 97 % of the output movement, feedback effort factor 0.18 | no excessive effort for the feedforward move | PASS |
| ff-off-step (LTN) | feedforward quiet 100 %, explains 0 %, effort judged on the whole output (factor 1.0) | judged as a feedback loop | PASS |

Signal share is 1.0 on the LTN copies (registered for this run) and partial on the main LT loops (their 4 h window
started before the signals were mapped). Fused verdicts read "not enough data" for these short runs, as expected.

## R02 lab follow-ups - cascade servo test (CHG-440, CHG-441)

Lab run 20 Dec, scenario `cascade-sp-steps` (copy loops LTA_TIC10101 / LTA_FIC10102, master set point stepped every 8 min).
Branch `feat/loop-types-r02h`. Engine only (Flink); no SQL, no contract key, no new topic or state field.

| CHG | Finding | What changed |
|---|---|---|
| CHG-440 | The pair's outer model read tau 7199.99 s (the 7200 s bound), dead time 108 s, gain -99. Every master event was an INPUT_TEST: a feedback move of the master's OP while the cascade was closed (master in automatic), fitted with the open-loop output-error method, and each one, while open, hid the master's set-point steps, so no outer event was ever a servo step | A closed master opens **set-point events only** (`RoleInput.referenceOnly`, set by `CascadeResponseRules` for the master; `ResponseCapture.detect` skips the applied-input detector): its set-point steps are SERVO_STEP events on SLAVE_SP_TO_PV, fitted with the closed-loop method (PEM), as SME table 2.3 asks. `EstimatorRegistry`: an input test on a closed master is not legal (`CASCADE_MASTER_OP_IS_FEEDBACK_WHILE_CLOSED`, no estimator). `ResponseEvaluator`, every loop: a best fit with a parameter against its bound (`boundsHit`, the estimator's existing flag) publishes **no model** - subgate D `MODEL_NOT_IDENTIFIED` / `PARAMETER_AT_BOUND`, the rejected fit kept in `rejected_model` and the candidate evidence, model state NONE, so it never reaches the pair stage. Slave and standalone capture rules unchanged |
| CHG-441 | The set-point steps read as both loops cycling with the same period: cause MASTER_TUNING_OR_DISTURBANCE | The cascade cycle checks (each loop's cycle period, who leads, the master's output swing period) read the dynamics segment's longest run with the **master set point steady** (`MasterSpSteady`: no move beyond `sp_quiet_band_pct_of_span` of the master's span within `sp_quiet_hold_s`, the pair's existing quiet-SP rule). A window whose master set point never moves reads exactly the segment it read before, so a real oscillation on a constant set point is found with the same figures |

Lab expectation after redeploy: master events SERVO_STEP (no INPUT_TEST on LTA_TIC10101), an outer model near the plant's
(tau about 90 s plus the slave's lag, gain about -0.6 degC/%) or no model, never a pinned value; the pair cause no longer
MASTER_TUNING_OR_DISTURBANCE from the steps. Existing pinned outer models stay in the database until a new pair record
replaces them.

Frozen digests that may move (the lead's merged-branch run): fixtures where an output-error fit sits against a bound now
publish no model (Response parity / recalculation digests); cascade fixtures whose master set point steps (LoopSim cascade,
Phase 2 / 3 parity) read their cycle checks on the steady run. A fixture with a constant master set point and no bound hit
is unchanged.

## R02 lab follow-ups - inner model and input tests (CHG-442, CHG-443)

Follow-up to CHG-440 / CHG-441 (same lab scenario `cascade-sp-steps`). Branch `feat/loop-types-r02i`. Engine only (Flink);
no SQL, no contract key, no new topic or state field, no frontend change (the new event type and legality code read through
the existing generic labels).

| CHG | Finding | What changed |
|---|---|---|
| CHG-442 | The pair read `INNER_MODEL_MISSING`, so the speed ratio never resolved. The slave (LTA_FIC10102, CAS) takes its set point from the master, which writes it all the time: each slave CASCADE_SP_STEP was superseded by the next master move (NR-007 rule), again and again, so every slave event closed CENSORED and was never fitted | A slave in CAS / RCAS (`RoleInput.remoteReference`; the ratio slave in CAS too, documented "as a cascade slave") keeps a clean step as today. When a further set-point move arrives while its step event is open, the step event is still censored SUPERSEDED_BY_EVENT, but the next event is a **ROUTINE_IDENTIFICATION window from the same first step** (spec §2.4: "sufficiently exciting operating data using an eligible closed-loop estimator"), carrying the whole input sequence. The window is never superseded; it closes COMPLETE when the PV settles or after `routineWindowS` (default 600 s, job argument `--g12-routine-window-s`, in the settings hash only when not 600), and is fitted with the closed-loop method (PEM, or the integrating PEM) against the slave's own valve path. A slave whose set point never steps opens nothing (the pair keeps INNER_MODEL_MISSING); a window without reference excitation gets `NO_EXCITATION` / `NO_REFERENCE_EXCITATION`, no model; a fit at a bound stays MODEL_NOT_IDENTIFIED (CHG-440). Master and standalone capture unchanged. Files: `RoutineWindow` (new), `ResponseCapture` (settle helpers moved verbatim to `CaptureSettle` to stay under 500 lines), `ResponseJobConfig` |
| CHG-443 | A standalone loop in automatic opened INPUT_TEST events on its own OP moves - its controller's feedback, not an experiment - and fitted them open loop (output-error). Since CHG-440 a stuck fit there read "model not identified", but the events were still wrong | The master rule generalised to every loop. Every capture mode is closed loop (manual words never capture, owner decision 22 Nov item 1 "no capture in Manual" kept; an **unknown mode captures nothing**, i.e. it is treated as not open), so **no loop opens an INPUT_TEST** (`ResponseCapture.detect` runs the applied-input detector only under the rollback switch) and an INPUT_TEST the capture made is **not legal** (`EstimatorRegistry` `OP_IS_FEEDBACK_WHILE_CLOSED` on OP / VP paths; a master keeps `CASCADE_MASTER_OP_IS_FEEDBACK_WHILE_CLOSED`; an approved exogenous test record, path EXOGENOUS_TEST, stays legal). Set-point events (SERVO_STEP, CASCADE_SP_STEP, RAMP_TRACKING, routine windows) are unchanged. Rollback switch: job argument `--response-closed-loop-input-tests true` (Response job; the recalculation forwards it) restores the previous behaviour byte for byte (deliberately outside the settings hash) |

**Owner decision conflict (CHG-443):** `system-response-owner-decisions.md` item 1 (22 Nov) says the events from the
controller's own output moves in Auto are **kept**, "the only source of models today". CHG-443 reverses that on the lab
follow-up request of 20 Dec. Effect: a loop whose set point never moves gets no System Response model any more. The owner
should confirm; until then the rollback switch gives the old behaviour without a new jar.

**Tests:** new `CascadeSlaveRoutineWindowTest` (5: a slave with a moving set point gets a window and an inner model, K 1 /
tau 10 / theta 2 recovered, the speed ratio resolves; the same signal on a standalone loop keeps the supersede rule; a clean
step stays a CASCADE_SP_STEP; no excitation = no event and no model; the window length is outside the default hash) and
`StandaloneInputTestRuleTest` (7: no input test in AUT, nothing in MAN / unknown / IMAN / ROUT, the set-point step stays the
event, input test on feedback not legal, the switch reaches the recalculation, the frozen standalone scenario under both
rules). One Maven batch of 28 classes: 153 tests, 1 failure (the `RecalcResponseTest` control below), then the two edited
classes again.

**Frozen results:** none moved. `LoopTypesPhase3ParityTest` (and `ResponseHealthGateTest`, `LoopTypesPhase4ResponseParityTest`,
`LoopTypesPhase4RecalcParityTest`, `TypeResponseTest`, `TypeResponseSplitTest`, `CascadeResponseLiveTest`) pass with their
recorded digests: the frozen standalone scenario's only output step is made in MAN, where nothing is captured, and all its
seven events are set-point steps in AUT. Unit tests whose subject is an AUT output step (`ResponseCaptureEvaluatorTest`,
`ResponseNoiseBandTest`, `ResponseTuningEvaluatorTest`, `CensoredStepReopenTest`) run under the rollback switch;
`CascadeMasterOuterModelTest`'s standalone control now sees the SERVO_STEP at 400 s instead of the INPUT_TEST at 370 s.
`RecalcResponseTest` (CHG-235 warm-up control) relied on an AUT output step inside an open capture becoming a fresh input
event in a replay without warm-up; by default that cannot happen any more (now asserted), so the control runs under the switch.

### Behaviour to record in prod_decision.md (CHG-442 / CHG-443)

| Item | Decision |
|---|---|
| Input tests | No loop opens an INPUT_TEST on its controller's own output moves (every capture mode is automatic = closed loop). System Response models come only from set-point events (servo steps, cascade set-point steps, ramps) and slave routine windows. **Standalone loops that had models only from output moves in AUT get none from now on** (their stored models stay until replaced) |
| Unknown mode | Not open loop: no capture at all (as before), so no input test |
| Switch | `--response-closed-loop-input-tests` on the Response job submit (the recalculation forwards it). Default **true** (owner decision 20 Dec, below): the previous release's rule, same hashes and ids. `false` = the strict rule in the row above |
| Cascade slave | A slave in CAS / RCAS whose set point keeps moving gets a ROUTINE_IDENTIFICATION window (600 s, `--g12-routine-window-s`) from its first step, fitted closed loop: this is the inner model of the pair and the speed ratio. A clean step that settles stays a CASCADE_SP_STEP |
| Swap | Response job resubmitted without state, as always; no other job affected |

**Owner decision 20 Dec 2026 (CHG-443 default):** keep decision 22 Nov item 1. The release default is
`--response-closed-loop-input-tests true`: a standalone loop in automatic still gets models from its controller's output
moves, as in v2.10.x, so standalone System Response results do not change. The strict closed-loop rule above is available
with `--response-closed-loop-input-tests false` (job argument, outside the settings hash; put it on the recalculation's
arguments too). Independent of the switch: a cascade master, and a slave on a remote set point (CAS / RCAS), open
set-point events only (CHG-440 / CHG-442), and a fit at a parameter bound is "model not identified" (CHG-440).

## Long marks lost after restores on the lab (CHG-444)

Branch `feat/loop-types-r02j`. Engine only (Flink, Long job); no SQL, no contract key, no new topic. One new keyed state
(`cplm-memory-horizon-ms`, restores empty from an older savepoint) and one new metric (`lateMarkRecalcs`).

**What the lab showed (19-20 Dec, read from the topics and the JobManager log).** Only the test feed was on the input
topic (runs 22:28-23:03, 23:25-23:56, 00:01-00:18, 00:21-00:25, 03:13-03:48 UTC). The Long job failed at 22:34:55
(ZooKeeper leadership loss) and was restored 15 times from checkpoint 1724, taken at 22:26:56 - before the feed began -
until it ran again at 23:05:22. Each restart read the whole feed again as a backlog. Result for the 22:45 and 23:00 marks:
LTH..LTJ (new loops) complete; LTA..LTG (loops that already had a timer in the checkpoint) no record, LTB_FIC10102
only 23:00; the LT_ loops a 24 h record only, without the feed's samples. The 23:15 mark was complete everywhere.
Nothing was lost in Kafka: the sink is at-least-once and the 23:45 / 03:15 repeats are its replays.

**Cause.** Flink's Kafka source creates a partition's watermark output only when that partition delivers its first
record. After a restore with a backlog, the partitions read first move the job's clock to their newest sample; the
partitions not read yet hold nothing back. A loop on a later partition has its restored mark timer fire on a memory
without the backlog (a partial record, or none under 32 samples), the timer chain skips ahead to the clock, and the
loop's samples arrive late: they joined the memory, but no mark was calculated again for them
(`CplmLongDiagnosticsStreamJob` `processElement`: a timer only when the sample's mark is past the pending one;
`onTimer`: the skip-ahead). Loops without a restored timer register theirs on arrival and come out complete.

**Fix.** A late live sample (own or a peer's copy) whose mark has already been due and is not the pending chain timer
schedules that mark again (`LongLateMarks`, a timer 1 ms before the mark, one per loop and mark). The re-calculation
emits the slices that are complete in memory (window start at or after the memory's horizon), never moves the timer
chain, and writes evidence only for a plant-boundary window. The API keeps the last record per loop, kind and window
end (upsert), so the complete record replaces the partial one. An in-order feed has no late sample: its output is
unchanged (frozen `LongMarkCalculatorTest` digest).

Not changed, by design: when a loop sends nothing for a while and the clock then jumps (the lab's bursty feed: 23:30
for LTH..LTJ, 00:15 for the loops silent from 00:00, 00:45-03:00 for all), the chain skips the marks of that silent time
(the CPU guard of the skip-ahead). At the plant every loop sends continuously, so this happens only in a real feed outage.

**Plant procedure.** The one Long restore by savepoint stays as planned; with this jar, marks calculated during the
catch-up are corrected when the late samples arrive. Expect some repeated records for the marks of the catch-up hour.

**Plant check after the restore** (cplm database), once the job runs again and has caught up:

```sql
SELECT window_end, count(DISTINCT loop_id) AS loops, round(avg(sample_count)) AS avg_samples
FROM analytics.cplm_long_feature_results
WHERE window_kind = '4h' AND window_end >= now() - interval '6 hours'
GROUP BY window_end ORDER BY window_end;
```

Every 15-minute mark from before the stop to now has about the same loop count and average sample count; a mark with
fewer loops, or a lower average right after the restore, is a lost or partial mark (report it with the time).

**Tests (Docker Maven, one run, 20 Dec):** `LongRestoreLateMarksTest` 4 (new: the lab restore replayed with snapshot /
restore - with the re-calculation switched off the late loop's 22:45 mark is lost and its 22:30 record lacks its
backlog, as on the lab; with it every mark of both loops equals the direct calculation; an in-order feed emits each
mark once; the timer rules), `LongMarkCalculatorTest` 2 (frozen digest unchanged), `LongWarmupCoverageTest` 6,
`LongBackfillCatchUpTest` 8, `LongBackfillProfileTest` 3, `LongBoundaryEmissionTest` 3, `LiveEvidenceEmissionTest` 2,
`LongJobTopologyTest` 8, `LongCheckpointingTest` 1: "Tests run: 37, Failures: 0, Errors: 0, Skipped: 0". The other
frozen digests (Phase 3 parity, H2 watch, Fusion step) do not run the Long operator and cannot move.

### Lab run 6 (20 Dec 2026): cascade set-point steps on the merged jar a33252b2 (CHG-440..444)

`lt_batch.py run LTA=cascade-sp-steps --minutes 45` (master set point stepped every 8 min, simulated outer time constant ~90 s).

| Check | Result | |
|---|---|---|
| Master captures set-point steps only (CHG-440) | 3 SERVO_STEP events on SLAVE_SP_TO_PV, no input test | PASS |
| Outer model no longer pinned at the bound (CHG-440) | time constant 461 s, dead time 317 s: not pinned, but far from the plant (~90 s, dead time 15-40 s offline) | OPEN |
| Slave gets models from its moving set point (CHG-442) | 5 ROUTINE_IDENTIFICATION windows COMPLETE, 3 with a candidate model | PASS |
| Inner model plausible | dead time 582 s on a 600 s window (the dead-time search edge), time constant 35 s; path VP_TO_PV; the fast flow loop reads slower than the master | OPEN |
| Speed ratio | 1.17-1.26 "Poor" (provisional, from the two models above): wrong because the models are wrong | OPEN |
| Steps not read as cycling (CHG-441) | pair cause NO_PAIR_PROBLEM (before: MASTER_TUNING_OR_DISTURBANCE) | PASS |
| Long marks during the run (CHG-444) | 11:15, 11:30, 11:45 present for both loops at 12 h / 24 h, 4 h from 11:30 (first 4 h slice below the minimum samples), each once | PASS |

## R02 lab follow-ups - closed-loop fit ranking (CHG-445)

Lab run 6 follow-up (wrong outer and inner model values). Branch `feat/loop-types-r02k`. Engine only (Flink, System Response
estimation package); no SQL, no contract key, no new topic or state field, no job argument, method versions unchanged.

**Cause (proved by replaying the lab's own samples from `traverse.cpa.loop.samples.v1` through the estimator: the replay gives
the published values to the last digit, e.g. master gain -31.40 / dead time 316.51 s / tau 461.29 s).** The closed-loop
prediction-error fit (`ClosedLoopPemEstimator`, and the same code in `ClosedLoopIntegratingEstimator`) fits every candidate
dead time `nk` on the samples its regressors reach, from `nk + 3`, and ranked the candidates on that fit's sum of squared
one-step errors. A longer dead time sums fewer errors, so the candidate near the end of the event won whatever the data
said: master servo steps 296-526 s dead time on events of 210-435 s (gains -4.6 to -31; plant -0.6); slave routine windows
550-602 s on 600 s windows (gains -50 to +9; plant +1.9). Not the cause: input / output choice, scaling or sign (the same
fit ranked correctly gives the plant's sign and gain), the 600 s dead-time limit or the 2.5 s grid.

| Change | What |
|---|---|
| Ranking on one sample range | Each dead time's fit is unchanged; the candidates are now ranked on the same samples (from the 3rd, where the zero-delay fit starts; the input before the record is its first, pre-support value), and the ambiguity check uses the same score. For a zero delay the score is its objective (`DelaySearch`) |
| Search edge | A best dead time on the last delay searched (the dead-time limit, or the last one the event can fit), or a time constant at the declared maximum, is marked at its bound: "model not identified" / PARAMETER_AT_BOUND, as CHG-440 does for the open-loop fit |
| First-order form | A first-order fit whose two input terms deliver more of the gain in the first grid step than a first-order lag can (by more than a quarter of the gain), or start against the gain, has a zero that cancels its pole: the response arrives within one sample and the pole is the disturbance's. It is no FOPDT. When the best fit is of that kind and no first-order fit scores within the ambiguity tolerance (5 %) of it, the event gets no model: `RESPONSE_FASTER_THAN_SAMPLES` (or `NOT_FIRST_ORDER_FORM`) |

**Run 6 replayed offline (before -> after, FOPDT gain / dead time / tau):**

| Event | Before | After |
|---|---|---|
| Master servo 11:16:55 | -11.5 / 296 s / 266 s | -0.75 / 17.5 s / 132 s |
| Master servo 11:24:55 (the pair's outer model) | -31.4 / 317 s / 461 s | -0.47 / 10 s / 76 s |
| Master servo 11:32:55 | -4.6 / 526 s / 403 s | -0.99 / 7.5 s / 157 s |
| Slave windows 11:13 .. 11:52 (five) | 332-602 s dead time, tau 35-2994 s | no model, RESPONSE_FASTER_THAN_SAMPLES (the 3 s flow lag read every 5 s, with master-driven slow excitation, is not identifiable) |

**What the lab should show after redeploy (same scenario):** master SERVO_STEP models with gain about -0.5 to -1.0 degC/%,
dead time under 20 s, tau about 75-160 s; slave ROUTINE_IDENTIFICATION windows COMPLETE without a model (subgate D
NOT_ESTIMATED, reason RESPONSE_FASTER_THAN_SAMPLES); the pair speed ratio NOT_RESOLVABLE / INNER_MODEL_MISSING instead of
the wrong 1.17-1.26 "Poor". Inner models already stored stay in the database until replaced.

**Frozen results:** the frozen standalone scenario (`LoopTypesPhase3ParityTest`, seven servo steps fitted with this
estimator) keeps its recorded digests (live 74fbb103..., evidence 33d38123..., replay 45ce19af...): its best fits have short
dead times, are not on the search edge and are of first-order form, so ranking on the common range picks the same candidates.
No frozen result moved.

**Tests (Docker Maven, one run, 20 Dec):** new `ClosedLoopDelayRankingTest` 6 (the lab's master servo step and slave routine
window as fixtures, `src/test/resources/cplm/response/run6-*.csv`: outer model near the plant, slave window not identified;
a 600 s delay search still finds a 10 s dead time; a best delay on the last searched delay is at its bound; the bound and
first-order-form rules), `ClosedLoopPemEstimatorTest` 7, `FitDeadlineTest` 5, `ResponseIntegratingServoTest` 2,
`ResponseUniformGridTest` 3, `ResponsePredictionBandTest` 7, `ResponseCaptureEvaluatorTest` 15, `CascadeMasterOuterModelTest` 3,
`CascadeSlaveRoutineWindowTest` 5, `CascadeResponseLiveTest` 4, `StandaloneInputTestRuleTest` 7, `ResponseHealthGateTest` 6,
`TypeResponseTest` 10, `TypeResponseSplitTest` 3, `LoopTypesPhase4ResponseParityTest` 2, `LoopTypesPhase3ParityTest` 2:
"Tests run: 87, Failures: 0, Errors: 0, Skipped: 0".

## R02 lab follow-up - the cascade pair stage refuses edge and mixed models (CHG-446)

Follow-up to lab run 6 (`cascade-sp-steps`). Branch `feat/loop-types-r02l`. Engine (Flink, pair stage of the Response job)
plus four reason words in the frontend (`cascadeWords.ts`); no SQL, no contract key, no new topic. Two new fields on the
pair-stage POJO state (`PairModelNote.pathId`, `fasterThanSamples`; the Response job starts without state, as always).

**Finding.** The slave's events and routine windows were on path VP_TO_PV and fitted with the closed-loop method
(`PEM_REQUIRED_FOR_CLOSED_LOOP`): that is the documented inner model (`loop-types-phase3-design.md` 2.3: the slave's own
output, VP where usable, to its PV; 2.6: effective time = dead time + lags of that model). The path is right; the values
were not: inner dead time 582.5 s on a 605 s window, outer 316.5 s on a 235 s window. The offline replay of the run traced
both to the PEM delay scan picking the last delay (CHG-445). The pair stage then divided the two edge models and published
POOR 1.26: it combined whatever it held, of any kind and at any dead time.

| Rule (`SpeedRatio`) | As built |
|---|---|
| Like with like | The inner model must be the slave's own process (`OP_TO_PV`, `VP_TO_PV` or an approved test `EXOGENOUS_TEST`), the outer one the master against the slave set point (`SLAVE_SP_TO_PV`); any other kind, or a note without a path: NOT_RESOLVABLE `INNER_MODEL_KIND_MISMATCH` / `OUTER_MODEL_KIND_MISMATCH` (R02 G04: never mix model kinds under one ratio) |
| No edge models | A model whose dead time is half its event window or more is no identified model: NOT_RESOLVABLE `INNER_MODEL_NOT_IDENTIFIED` / `OUTER_MODEL_NOT_IDENTIFIED`, no number. The lab's record would have read `INNER_MODEL_NOT_IDENTIFIED` |
| Faster than the samples | A slave event that ends with no model because its response is faster than its samples (CHG-445 reason `RESPONSE_FASTER_THAN_SAMPLES`, uncensored) now reaches the pair stage as a note without parameters: NOT_RESOLVABLE `SAMPLES_TOO_SLOW` with `ratio_lower_bound` = outer effective time / (3 x the slave event's sample grid), the bound a model shorter than 3 samples already gives, instead of `INNER_MODEL_MISSING`. The same on the master gives SAMPLES_TOO_SLOW without a bound |
| Record | Each model in the pair record carries its `path_id`; a note without a model carries `faster_than_samples: true` |
| Unchanged | Capture paths of every loop (slave, master, standalone, ratio slave); the existing order (inner missing, outer missing, effective time, samples too slow) and the bands |

**Lab expectation after the swap** (with CHG-445): the slave's windows end with no model, `RESPONSE_FASTER_THAN_SAMPLES`
(true dead time + lag about 3.7 s on a 5 s grid), so the pair reads NOT_RESOLVABLE `SAMPLES_TOO_SLOW` with
`ratio_lower_bound` = outer / 15 s (about 6-11 for an outer effective time of 85-165 s; true ratio about 28), the Long job
keeps its proxy for the band. Without CHG-445 the pair reads `..._MODEL_NOT_IDENTIFIED` instead of a false POOR.
The stored POOR record stays until the next pair record replaces it.

**Tests (Docker Maven, 20 Dec):** new `PairModelKindTest` 6 (the run-6 edge models give `INNER_MODEL_NOT_IDENTIFIED`,
not POOR; corrected models give the lower bound 7; only the documented kinds combine; the half-window edge; a too-fast slave
gives `SAMPLES_TOO_SLOW` with the bound and a too-fast master none; only an uncensored `RESPONSE_FASTER_THAN_SAMPLES` result
becomes a note without a model; the note carries the path). Run 1, before the lower-bound rule: `LoopTypesPhase3StateTest` 5,
`PairModelKindTest` 4, `SpeedRatioTest` 7 (helper notes now carry their paths), `CascadeResponseLiveTest` 4,
`CascadeSlaveRoutineWindowTest` 5 (its outer stub names its path): "Tests run: 25, Failures: 0, Errors: 0, Skipped: 0". Run 2,
the changed pair-stage classes: `LoopTypesPhase3StateTest` 5, `PairModelKindTest` 6, `SpeedRatioTest` 7: "Tests run: 18,
Failures: 0, Errors: 0, Skipped: 0". No frozen digest covers the pair record; capture and fit are unchanged, so the Phase 3 /
Phase 4 parity digests cannot move.

### Lab run 7 (20 Dec 2026): cascade set-point steps on jar 3dc23b86 (CHG-445, CHG-446)

`lt_batch.py run LTA=cascade-sp-steps --minutes 45`; Response and On-Demand started fresh on the new jar.

| Check | Result | |
|---|---|---|
| Slave windows give no edge model (CHG-445) | windows COMPLETE, no fitted model, `faster_than_samples` true (the 1 s flow loop is faster than the sample spacing) | PASS |
| No false "Poor" speed ratio (CHG-446) | pair NOT_RESOLVABLE; no ratio shown | PASS |
| Outer model near the simulator (CHG-445) | not produced: steps at 16:50 and 16:58 UTC CENSORED SUPERSEDED_BY_EVENT (the PV did not settle within the 8 min step spacing), 17:06 CENSORED CASCADE_NOT_CLOSED (feed ending) | NOT VERIFIED LIVE |

The outer-model fix is shown by the replay of the run 6 lab samples through the compiled estimator
(`ClosedLoopDelayRankingTest`, fixture `run6-master-servo-step.csv`): gain -0.47 to -0.99, dead time 7.5-17.5 s, time constant
76-157 s, against the simulator's -0.60 / 17 s / 88 s. The lab scenario's random master load disturbance (~2.25 degC, 300 s)
is the likely reason the live steps did not settle; a smaller or seeded disturbance for this scenario would make a 30 min run
repeatable (lab script only, not done).

### Lab run 8 (20 Dec 2026): the same scenario with a calmer load, 30 min, jar 3dc23b86

`cascade-sp-steps` now calms the random load on both cascade loops at the start (`calm(tag, 0.3)`, was 1.5 / 0.8 % of span;
the simulator seed was already fixed, so the run is repeatable) and runs 30 min. Lab script only.

| Check | Result | |
|---|---|---|
| Outer model near the simulator (CHG-445) | 3 master SERVO_STEP events COMPLETE with a candidate model; latest: dead time 17.5 s, time constant 111 s (simulator 17 s / 88 s) | PASS |
| Inner model | one routine window: dead time 0.3 s, time constant 4.7 s on a 5 s sample grid (simulator 0.75 s / 2.9 s); the other windows give no model | PASS |
| Speed ratio (CHG-446) | NOT_RESOLVABLE, reason SAMPLES_TOO_SLOW, ratio at least 8.6 (true ratio ~28); no false "Poor" | PASS |
| No step cut off as "cascade not closed" | none in run 8 | PASS |

Run 7's third step (CASCADE_NOT_CLOSED) was not caused by the data: the samples topic shows the slave in CAS and the master in
AUT for the whole window, every 5 s, no gap. The master's key judges the cascade from the slave copies received so far
(`PartnerTrack`, no partner sample within 30 s = not closed); the two loops sit in different Kafka partitions (12 and 0), so
when the job reads one partition ahead of the other (catching up after its fresh start, as in run 7) an open master event is
censored although the cascade never opened. Open release risk: the release starts the Response job fresh at the plant.

## R02 lab follow-up - partner mode held while catching up (CHG-447)

**Cause (lab run 7, 20 Dec 2026).** A cascade master's open set-point step was censored CASCADE_NOT_CLOSED although the
cascade never opened (samples topic: slave LTA_FIC10102 in CAS, master LTA_TIC10101 in AUT, every 5 s, no gap). The master's
key learns the slave's mode only from partner copies (`CascadePartnerFanout` -> `PartnerTrack`). `PartnerTrack.modeAt` gives
null when no slave sample at or before the instant is within 30 s (`RoleDefaults.PARTNER_MAX_AGE_S`); `CascadeResponseRules`
then read "not CLOSED", the master's `RoleInput` had `capture = false`, and `ResponseCapture.onSample` (`role.cascadeLeave`
-> `machine.onCascadeNotClosed`) censored the open event. The two loops sit in different Kafka partitions (12 and 0), so this
happens whenever the job reads the master's partition more than 30 s (event time) ahead of the slave's - typical while
catching up after a fresh start or a restart, which the release does at the plant. Run 8 (caught up) had no such censor.

**Change (Response job only).**

| Case | Before | Now |
|---|---|---|
| Master event open, no slave sample within 30 s | not CLOSED: censored CASCADE_NOT_CLOSED | the last known slave mode holds (the newest slave sample kept, whatever its age, else the mode the event opened under): the event stays open |
| Master event open, slave seen not closed (AUT, MAN, RCAS, ...) | censored CASCADE_NOT_CLOSED | the same |
| Slave copy arriving AFTER the master's own samples of that time, showing not closed inside the open event | never judged (the master had moved on) | kept on the master's context; the master's next own sample censors the event CASCADE_NOT_CLOSED at the copy's instant, if still open |
| No slave sample within 30 s at the master's step | no event | the same (unknown at open = no event) |

- `PartnerTrack.lastModeAt` (newest kept sample, no age limit); `CascadeResponseStep` holds the mode for an open master event,
  counts held samples, and `onPartnerSample` / `lateCensor` handle the late copy; `ResponseCapture.onCascadeNotClosed(atS)`;
  the live operator's partner branch and `BoundedResponseReplay.onPartner` call `onPartnerSample` (in-order replay: no-op).
- `CascadeResponseContext` (keyed POJO state) gains `heldSamples`, `lastOwnTsMs`, `lateNotClosedTsMs`, `lateNotClosedMode`:
  added fields, restored as 0 / null by POJO schema evolution.
- **Closed share:** a held sample counts as closed when the held state is CLOSED (the slave was last seen in CAS and nothing
  showed it leave). So that the share stays honest, an event with held samples carries `partner_held_samples` (count) and
  `partner_held_at_end` in its `cascade` stamp; an event without any has neither key (stamps of in-time runs unchanged).
- A set-point move that supersedes the held event (the same set-point chain, `ResponseCapture.supersedeOnChange`) opens the
  merged event under the held state; a fresh event (detector) never opens on a held sample.
- **Bound:** no new timeout. A slave that truly goes silent cannot hold an event open beyond the existing rules: settle
  (COMPLETE), the master's own source gap (`maxGapS` 60 s, SOURCE_GAP) or the capture maximum (`maxCaptureS` 4 h, CAPTURE_MAX).
  A held event can therefore complete with the slave silent; `partner_held_samples` shows it.
- Unchanged: the slave side, the standalone path, the settings hash and configuration, the Long job's `PairTimeline`.
- Late copies are handled for instants up to the master's newest own sample. A copy newer than that is read by the next own
  sample as before (within 30 s), or held if older - its not-closed mode still censors because `lastModeAt` returns it.

**Frozen digests.** None can move: the parity fixtures deliver the partner every second in time (no held sample, no late
copy, no new stamp key); the no-partner bounded path still opens no master event. Not rerun here (lead runs them once).

**Tests** (one Maven run, targeted): Tests run: 27, Failures: 0, Errors: 0, Skipped: 0, BUILD SUCCESS.

| Class | Tests |
|---|---|
| `CascadePartnerCatchUpTest` (new): 60 s without slave samples inside the open event - not censored, same events / ends as in time, 31 held samples named, closed share 1.0; slave seen in AUT after the gap - censored CASCADE_NOT_CLOSED at 700.1 s; slave 60 s behind - the first event completes as in time, the 2400 s step opens no event; late AUT copy - censored at its instant (700.000 s); `onPartnerSample` keeps only a late not-closed copy inside the event (earliest), never on the slave side | 5 |
| `CascadeResponseLiveTest` | 4 |
| `CascadeMasterOuterModelTest` | 3 |
| `CascadeInputsTest` | 5 |
| `CascadeResponseRulesTest` | 5 |
| `LoopTypesPhase3StateTest` | 5 |

### Lab run 9 (21 Dec 2026): catch-up after a fresh start, jar 5e91d73e (CHG-447 merged, 3f82071a)

On-Demand restarted on the new jar. The Response job was stopped, `cascade-sp-steps` (30 min, calmed load) started, and the
Response job started fresh at minute 14 from its own reader group (`traverse-cpa-flink-cplm-response`), so it caught up a
14 min backlog of every lab loop, two master steps included - the plant restart case.

| Check | Result | |
|---|---|---|
| No step cut off as "cascade not closed" (CHG-447) | none | PASS |
| Live master step after the catch-up (21:18 UTC) | COMPLETE, path SLAVE_SP_TO_PV, candidate model | PASS |
| Backlog master steps (21:02, 21:10 UTC) | handled as a standalone loop: 21:02 COMPLETE on OP_TO_PV, 21:10 CENSORED CONTEXT_CHANGED | FINDING (below) |

**Finding (pre-existing since CHG-261, not caused by CHG-447):** the samples carry no structure; every job attaches it (and
the loop's resolved profile) in the shared profile broadcast join (`CplmParameterSetBroadcastSupport.SampleProfileBroadcastFn`)
from the loop-settings stream. A freshly started job reads backlog samples before that stream has arrived, so for the first
minutes every loop is standalone with default settings; when the structure arrives an open cascade event is censored
CONTEXT_CHANGED. Affects only jobs started without state (Response, Instrument Context, On-Demand) and only their catch-up
window. Open: fix in the shared join (hold samples until the settings stream is read) or record as a known limitation -
owner decision.

Frozen-result classes once on the merged branch (3f82071a), one Maven run: `LoopTypesPhase3ParityTest` 2 (live digest
74fbb103, unchanged), `LoopTypesPhase4ResponseParityTest` 2, `ResponseHealthGateTest` 6, `StandaloneInputTestRuleTest` 7,
`TypeResponseSplitTest` 3, `TypeResponseTest` 10: "Tests run: 30, Failures: 0, Errors: 0, Skipped: 0", BUILD SUCCESS.


## Plant restore rehearsal (CHG-448)

Branch `feat/loop-types-r02o` (from 1bfce416). Plant scripts and run sheet only; no engine code, no SQL, no jar rebuild.

**Script change.** `migration/flink-stop-with-savepoint.sh` takes `short` and `condition` next to `long` and `fusion`, and `all`
(= long short condition fusion, in that order; a job named twice stops once). It prints / appends `RESUME_SHORT_FROM` and
`RESUME_CONDITION_FROM` like the two known lines. No job word = `long fusion`, unchanged for existing callers.
`migration/04b-submit-flink-jobs.sh` restores Short from `RESUME_SHORT_FROM` and Condition from `RESUME_CONDITION_FROM` with the
same `-s` path, the same uids and the same per-job arguments as before (both checked against `scripts/ensure_flink_jobs.py` and
`lab-engine-switch.ps1`; the new jar reads no new argument for these two jobs). No `--allowNonRestoredState` for Short or Condition
(optional `RESUME_SHORT_ALLOW_NON_RESTORED` / `RESUME_CONDITION_ALLOW_NON_RESTORED`, not needed: the rehearsal restored without
them). Fusion keeps its flag (uid-less Kafka sources, unchanged rule); Long unchanged. Both scripts pass `bash -n`;
`stub-04b.sh` with all four `RESUME_*` set shows the four restores. Run sheet `loop-types-plant-commands.md` steps 4, 7, 8, 9, 13,
15, A0, R1 and `flink-savepoint-procedure.md` section 1 updated (step 7 = `... --out $B/flink-resume.env all`).

**Condition at the plant.** Exists: `CplmConditionStreamJob` is in the plant jar (v2.10.1, `8ba5d201`, source `c435f895`) with
the same keyed uid `cplm-condition-detect`; neither its job class nor `ConditionDetector` changed up to 1bfce416. Short's job
class, `CplmIngestPipeline` and the sink uids did not change either (only POJO fields were added to the sample).

**Rehearsal (lab, 21 Dec 2026, UTC).** Plant jar sha256 `8ba5d201c5875458` (verified), final jar md5 `5e91d73e` (sha256
`60df9ad8`, built from 3f82071a; `git diff 3f82071a 1bfce416 -- src/flink` empty). Lab supervisor stopped throughout.

| # | Step | Result |
|---|---|---|
| 0 | Back-out savepoints of the running loop-types Short / Long / Condition / Fusion (`... all`, the new script) | 4 x OK in 68 s (05:16) |
| 1 | Plant jar copied to `/opt/flink/usrlib/ams-flink-plant-v2.10.1.jar`; the four jobs started fresh with the plant's own 04b (`git show 6b2b8873:migration/04b-...`) | 4 submitted 05:18-05:21; capability rows `8ba5d201c5875458 / c435f895` |
| 2 | Feed `lt_batch.py run LTA=cascade-sp-steps LT=standalone-sp-step` from 05:22 (4 loops, 5 s) | Long marks 05:30, 05:45 per loop; Short and Fusion output |
| 3 | Stop with savepoint (`... all`, the new script) | 4 x OK, 7 s each (05:52) |
| 4 | Restore on the final jar with the release's 04b, the four `RESUME_*` set | 4 x "restored from ... and completed a checkpoint", exit 0; capability rows `60df9ad8f96c9c7e / 3f82071a` |

Lab only: on a fresh start the first Long marks waited ~30 min (05:49): the lab feeds 4 loops onto a 16-partition topic. At the
plant every partition carries samples.

**Per-job restore** (all PASS; strict, no `--allowNonRestoredState` except Fusion's standing rule):

| Job | Savepoint (plant jar) | Restored | First checkpoint after submit |
|---|---|---|---|
| Short Feature | `savepoint-998000-d6c0847c8e25` (1.3 MB) | PASS | 81 s |
| Long Diagnostics | `savepoint-828d35-70f5f6f13b80` (2.4 MB) | PASS | 186 s (5 min interval) |
| Condition | `savepoint-64f89f-7a4df4230ccd` (436 KB) | PASS | 36 s |
| Gate Fusion | `savepoint-7abeb8-4b1aaedaa800` (456 KB) | PASS, no state skipped | 64 s |

JobManager / TaskManager logs from the stop on: no `StateMigrationException`, `Cannot map`, "incompatible" or restore failure;
only the known JMX `InstanceAlreadyExists` warnings and one RPC to the stopped job's JobMaster. Times are small because the state
was 30 min old; the plant's Long restore stays 15-45 min (full buffer).

**Mark continuity** (`traverse.cpa.clpm.feature.long.v1`, read without committing offsets; every fed loop, 4h / 12h / 24h alike):
05:30 n=90, 05:45 n=270 (plant jar), swap 05:52-05:59, 06:00 n=450/451 (final jar) - each mark once, no gap, and the 06:00 count
is the restored buffer plus 15 min of samples (270 + 180), so the buffer came through the restore. Short: 188 records in the 15 min
before the stop, 132 after (newest 06:02:59). Fusion gate results: the 06:00 mark fused for every loop after the restore.
Condition emitted no event before or after (the feed has no condition); its restore is proven by the checkpoint.

**Lab end state.** All 9 jobs RUNNING; Short / Long / Condition / Fusion on the final jar (5e91d73e), Response / On-Demand /
Instrument Context / RBE / Analysis untouched. The plant jar copy was removed from usrlib; `ams-flink-1.0-SNAPSHOT.pre-looptypes.jar`
untouched. Back-out savepoints of the pre-rehearsal loop-types jobs (a33252b2), kept: Long `savepoint-fc8b9d-9c8e29f2f51f`, Short
`savepoint-f63985-1ce57af1e2bf`, Condition `savepoint-09d500-8cdd0c6a4999`, Fusion `savepoint-0e508b-485e5657e0e1`.

**Blockers.** None.

### Lab containers on the final code (21 Dec 2026)

Images built from 6093554d with the branch's compose file and the lab env file: `cplm-api` (code identical to its 19 Dec image,
build cached), `traverse-ingestion-service` and `ams-frontend` rebuilt; the three containers recreated (frontend rollback tag
`docker-ams-frontend:pre-lt-final`). All three healthy; gateway and API reads 200 (structures, cascade pair response, response
events, instruments); :3000 serves the loop-class screen; a 2 min `cascade-closed` feed reached the samples topic through the new
ingestion service (modes CAS / AUT as sent). The ingestion service's first loop-list fetch failed while cplm-api was still
starting and the next fetches succeeded (start-order noise, no action). The lab has no instruments imported (0 rows), so the
instrument screens show their empty state there. All 9 Flink jobs run the final jar 5e91d73e.

## Owner UI review 21 Dec - registry, structures, instruments (CHG-449 .. CHG-452, frontend only)

Plan and owner decisions: `docs/next-release/ui-cleanup-plan.md`.

| CHG | Page | What changed |
|---|---|---|
| 449 | App-wide | Buttons 32 px / 12 px side padding (Designer canvas and runtime unchanged); dialog inputs 32 px with width caps; a disabled control's reason is hover text |
| 450 | Loop Registry, Instruments | Registry: tabs top right, How to read removed, columns Loop / Type / Structure / Ready. Instruments: KPI cards at the Overview size, Export CSV / Health settings / Health effects / Import buttons, columns Device / Type / State / Linked loop / Last report, device page without ids and repeats |
| 451 | Loop page, Add / Edit loop | Loop page: one head line, Edit on each card, Structure card, Device column with Link device (`?link=PV` / `?link=VP`), fix links in Ready for analysis. Dialog: Edit opens every tab with Update loop on each, one Signals table without Copy or device boxes, Structure tab = Normal mode + membership links, Enter manually removed from plant location |
| 453 | App-wide, Instruments, Edit loop | Buttons inside tables, cards and side panels 28 px at label width (a Change in a fact row no longer stretches); every filter row 32 px (Loop Events was 40); Health settings / Health effects / Import top right of Instruments; a long signal path shows its end until edited |
| 452 | Structures | Columns Name / Type / Status / From; formula "?" only; role-only labels; End |

Owner decisions: instrument links only on the loop page; structure Change / End / Confirm only on the structure page; smaller
inputs in every dialog. The "?" stays only beside critical formulas (structure KPIs, the Signals table's Ranges).

Tests: changed files only - one vitest run over the registry folder on the merged branch (33 files, 263 tests, pass), `tsc`
clean, eslint clean on the changed files.
