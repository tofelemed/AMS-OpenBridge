# Loop types + instrument health: release notes (collected while building)

One release at the end (owner, 18 Dec 2026). Items are added phase by phase; they become the runbook, `changes_tracker.md`
and `prod_decision.md` entries at release time.

## Order of steps at the plant

| # | Step | From |
|---|---|---|
| 1 | Run `scripts/cpm-26-control-structures.sql` **before** swapping cplm-api (rollback: `cpm-26-control-structures.rollback.sql`) | Phase 1 |
| 2 | Swap cplm-api | Phase 1 |
| 3 | **Bulk re-publish evidence for all loops**, so typed links, `cplm.loop.structure` and the B3 value reach the engine at once | Phase 1 |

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
