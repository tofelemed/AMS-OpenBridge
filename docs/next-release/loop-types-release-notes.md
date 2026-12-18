# Loop types + instrument health: release notes (collected while building)

One release at the end (owner, 18 Dec 2026). Items are added phase by phase; they become the runbook, `changes_tracker.md`
and `prod_decision.md` entries at release time.

## Order of steps at the plant

| # | Step | From |
|---|---|---|
| 1 | Run `scripts/cpm-26-control-structures.sql` **before** swapping cplm-api (rollback: `cpm-26-control-structures.rollback.sql`) | Phase 1 |
| 2 | Run `scripts/cpm-27-instruments.sql` **before** swapping cplm-api (rollback: `cpm-27-instruments.rollback.sql`); it prints cpm-27 OK with tables 5 of 5 and both link constraints | H1 |
| 3 | Swap cplm-api and ingestion-service (PRM adapter); nothing subscribes to PRM until step 6 | Phase 1, H1 |
| 4 | **Bulk re-publish evidence for all loops**, so typed links, `cplm.loop.structure` and the B3 value reach the engine at once | Phase 1 |
| 5 | Swap the Flink jar: stop the Long and Fusion jobs **with a savepoint**, start them from it (no state change needs a fresh start) | Phase 2 |
| 6 | PRM subscription, see "H1 at the plant" below | H1 |
| 7 | Import the Instrumental device export: dry run, read the counts, then apply (Admin / SuperAdmin) | H1 |
| 8 | After a cascade is confirmed, re-publish that pair's evidence (both loops), so the structure and the engineering ranges reach the fan-out and the Long job together | Phase 2 |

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
| Role checks (P2) | Master: valve (G7-G9, G14) and effort (G4) N/A; control error (G3) on closed periods; oscillation only when closed >= 90 %. Slave: set point (G2) N/A; valve shape and effort only when its SP is quiet >= 90 % |
| Normal mode (P2) | A loop with a declared normal mode publishes `normal_mode` / `normal_mode_pct` and the note NOT_IN_NORMAL_MODE; G1 unchanged |
| One problem per pair (P2) | The pair's problem is counted on one loop; the other shows EXCLUDED_COUNTED_ON_PARTNER (own diagnosis kept); a clear counted loop gets DETECTED_<label> at the lowest band |
| Pair thresholds (P2) | 22 values in `contracts/loop-roles/v1.json` (read-only, GET /api/v1/cpm/structures/role-defaults); not Gate Configuration properties, so the catalogue hash does not move |
| Standalone loops (P2) | Byte-identical results (verdicts, gates, hashes, run ids); proven by the frozen Long and Fusion digests and the parity test |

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
| CHG-274..279 | 2 | Reserved for lab fixes | - |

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
