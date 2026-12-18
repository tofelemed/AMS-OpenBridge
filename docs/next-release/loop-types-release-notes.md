# Loop types + instrument health: release notes (collected while building)

One release at the end (owner, 18 Dec 2026). Items are added phase by phase; they become the runbook, `changes_tracker.md`
and `prod_decision.md` entries at release time.

## Order of steps at the plant

| # | Step | From |
|---|---|---|
| 1 | Run `scripts/cpm-26-control-structures.sql` **before** swapping cplm-api (rollback: `cpm-26-control-structures.rollback.sql`) | Phase 1 |
| 2 | Swap cplm-api | Phase 1 |
| 3 | **Bulk re-publish evidence for all loops**, so typed links, `cplm.loop.structure` and the B3 value reach the engine at once | Phase 1 |
| 4 | Run `scripts/cpm-27-instruments.sql` **before** swapping cplm-api (rollback: `cpm-27-instruments.rollback.sql`); it prints cpm-27 OK with tables 5 of 5 and both link constraints | H1 |
| 5 | Swap ingestion-service (PRM adapter) with cplm-api; nothing subscribes to PRM until step 6 | H1 |
| 6 | PRM subscription, see "H1 at the plant" below | H1 |
| 7 | Import the Instrumental device export: dry run, read the counts, then apply (Admin / SuperAdmin) | H1 |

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

## Changes so far

| CHG | Phase | What | Services |
|---|---|---|---|
| CHG-260 | 1 | One mode vocabulary (`contracts/mode-vocabulary/v1.json`), five copies tested against it; RCAS automatic; TRK, PRD, O/S, OOS known as not automatic | Flink jar, ingestion-service, ams-frontend |
| CHG-261 | 1 | Engine keeps `cplm.loop.structure` and typed links on the sample (not read for judgement); no hash or run id moves; savepoint restore proven | Flink jar |
| CHG-262 | 1 | Control structures: tables, rules, approval, API, envelope attribute, typed links, automatic end when a member loop is retired or deleted | cplm-api, SQL 74 / cpm-26 |
| CHG-263 | 1 | Repairs B1 (registry edit / re-import / duplicate role), B3 (slave-SP loops not "valve missing"), B8 (shelved loops out of the priority list), B9 (G10 in 12 h / 24 h history) | cplm-api, ams-frontend |

## Tests still to run when the lab is up (Phase 1)

- cplm-api database tests: `ControlStructureStoreTests` (8), `FleetPriorityShelfStateTests`
- Frontend: vitest on `wizardForm.test.ts`, `optionalInputs.test.ts`, `modeVocabulary.test.ts`; eslint; `npm run build`
- End to end: create, confirm and retire a cascade through the API, and see `cplm.loop.structure` on the metadata topic and on the engine's samples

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
- **Pending the lab** (database): cplm-api `InstrumentStoreDbTests` (3): import apply + re-import + history, link
  replacement + overlap refusal + coverage, PRM record through the mirror (state, duplicate, comm loss).
- **Pending the lab** (end to end): MQTT_PRM source on the lab EMQX, publish sample PRM rows (code 20, 50, 30, then F,
  unknown tag, bad category) and check `/stats`, the DLQ, `cpm.instrument_state` and the Instruments endpoints; confirm
  the Flink Instrument Context job only writes device intervals (no loop context, no verdict change).
