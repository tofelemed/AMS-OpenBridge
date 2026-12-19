# Loop types + instrument health: release notes (collected while building)

One release at the end (owner, 18 Dec 2026). Items are added phase by phase; they become the runbook, `changes_tracker.md`
and `prod_decision.md` entries at release time.

## Order of steps at the plant

| # | Step | From |
|---|---|---|
| 1 | Run `scripts/cpm-26-control-structures.sql` **before** swapping cplm-api (rollback: `cpm-26-control-structures.rollback.sql`) | Phase 1 |
| 2 | Run `scripts/cpm-27-instruments.sql` **before** swapping cplm-api (rollback: `cpm-27-instruments.rollback.sql`); it prints cpm-27 OK with tables 5 of 5 and both link constraints | H1 |
| 2b | Run `scripts/cpm-28-cascade-response.sql` **before** swapping cplm-api (rollback: `cpm-28-cascade-response.rollback.sql`); it creates `analytics.cascade_response_pair` (empty) | Phase 3 |
| 2c | Run `scripts/cpm-31-member-signal-roles.sql` **before** swapping cplm-api (rollback: `cpm-31-member-signal-roles.rollback.sql`); it widens the `cpm.loop_tag_map` role CHECK by the six member-signal roles | Phase 5 |
| 3 | Swap cplm-api and ingestion-service (PRM adapter); nothing subscribes to PRM until step 6 | Phase 1, H1 |
| 4 | **Bulk re-publish evidence for all loops**, so typed links, `cplm.loop.structure` and the B3 value reach the engine at once | Phase 1 |
| 5 | Swap the Flink jar: stop the Long and Fusion jobs **with a savepoint**, start them from it (no state change needs a fresh start) | Phase 2 |
| 5b | Same jar swap: resubmit the System Response job **without state** (as always for that job); it now has two new operators (`cplm-response-partner-fanout`, `cplm-response-cascade-pair`) and (CHG-308) reads the instrument-health context topic with the new consumer group `<response group>-health-in` (source `cplm-response-health-source`). Long / Fusion still restore from their savepoints (POJO evolution of `Membership`) | Phase 3, CHG-308 |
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
| Recalculation (P3) | Response recalculation of a cascade master gives no outer events and no pair record (no partner history until Phase 4.3); slave events are recalculated with the partner mode UNKNOWN |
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
