# Loop types Phase 1: structure foundation (design)

Part of [loop-types-implementation-plan.md](loop-types-implementation-plan.md), Phase 1. Branch `feat/loop-types`
(from v2.10.3, 9310496e). CHG range reserved: CHG-260..299. Status: **built 18 Dec 2026** (CHG-260..263), unit tests pass, lab tests pending; see loop-types-release-notes.md.

**Phase 1 changes no judgement.** A loop's results stay exactly as today. The engine receives the structure data and
keeps it on the sample, but no gate, verdict, KPI or System Response reads it until Phase 2.

## 1. Data model (cplm-api, database `traverse_cplm`, schema `cpm`)

| Table | Columns |
|---|---|
| `cpm.control_structure` | `structure_id` uuid PK · `kind` CASCADE / RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD · `name` · `status` PROPOSED / CONFIRMED / RETIRED · `valid_from`, `valid_to` (null = open) · `parameters` jsonb · `note` · created / confirmed / retired by + at |
| `cpm.control_structure_member` | `structure_id` FK · `loop_id` FK to `cpm.loop_registry` · `role` MASTER / SLAVE / RATIO_SLAVE / WILD_FLOW / VALVE_A / VALVE_B / CANDIDATE / FF_INPUT · `output_drives` VALVE / VFD / SLAVE_SP (nullable) · `parameters` jsonb (scale low / high, bias, split low / high) |
| `cpm.control_structure_history` | one row per change: structure id, action (PROPOSE / CONFIRM / EDIT / RETIRE / REJECT), before / after jsonb, by, at |
| `cpm.loop_registry.normal_mode` | new nullable column: AUT / CAS / RCAS / MAN. Null = today's rule |

`cpm.loop_link` stays as it is (PEER, UPSTREAM_OF and asset-model links).

## 2. Rules

| Rule | Check |
|---|---|
| Cascade shape | exactly one MASTER and one SLAVE loop, different loops |
| One master per slave | a loop is SLAVE in at most one active confirmed cascade |
| No circles | no chain of active confirmed cascades returns to its start |
| Members | registered, not retired |
| Dates | `valid_from` ≤ `valid_to`; ending a structure sets `valid_to`, rows are never deleted |
| Approval | Admin / SuperAdmin: saved as CONFIRMED. Engineer: saved as PROPOSED; a **different** user (Engineer or higher) confirms or rejects |
| Kinds | all kinds can be proposed; only CASCADE can be confirmed in this release step. The others need their member signals (Phase 5): 409 with a plain reason |

## 3. To the engine (no new topic, job or consumer group)

Inside the existing per-loop metadata envelope (`PublishEvidenceBatchAsync`, topic keyed by loop):

- `cplm.loop.evidence` keeps `peers` unchanged and **adds** `links`: `[{"loopId","relType","direction":"OUT"|"IN"}]` (repair B2: the type is no longer lost).
- **New** parameter `cplm.loop.structure`, sent for **every** loop (an explicit empty value when it has none):

```json
{"version":1,"normalMode":"CAS",
 "memberships":[{"structureId":"…","kind":"CASCADE","role":"SLAVE","outputDrives":"VALVE",
                 "validFrom":"2026-12-18T00:00:00Z","partners":[{"loopId":"TIC10403","role":"MASTER"}]}]}
```

Only CONFIRMED structures whose period covers now are sent. Every change re-publishes **all** members, including a loop
that leaves a structure.

Engine side: the value is parsed and kept on the sample (with `copy()` and `peerCopy()`), **not** in the loop profile
or any hash that forms a run id, so no loop's runs restart. Restore from the last savepoint must keep working.

## 4. One mode vocabulary

One file, `contracts/mode-vocabulary/v1.json`, lists every mode word and its class:

| Class | Words (examples) | Counts as automatic (as today) |
|---|---|---|
| AUTOMATIC | AUT, AUTO, AUTOMATIC, NORMAL | yes |
| CASCADE | CAS, CASC, CASCADE, RSP | yes |
| REMOTE_CASCADE | RCAS (new) | yes |
| SUPERVISORY | DDC, SUP, SUPERVISORY | yes |
| MANUAL | MAN, MANUAL, M, LO, LOCAL, OFF, ROUT | no |
| INITIALIZATION_MANUAL | IMAN | no |
| TRACKING | TRK (new), TRACK | no |
| PRIMARY_DIRECT | PRD (new) | no |
| OUT_OF_SERVICE | O/S, OOS (new) | no |

The five copies (Flink sample and System Response config, ingestion, two frontend places) are tested against this file.
**Every word recognised today keeps its present automatic / not-automatic answer.** The plant maps its numbers to AUT, MAN,
CAS and IMAN only, so the new words change nothing there until a code is mapped to them (DCS input 0.3, asked at Phase 2).

## 5. Repairs in this phase

| # | Repair |
|---|---|
| B1 | Editing a loop on screen no longer deletes extra signal roles; a re-import no longer clears the asset link; two rows of one role no longer break the loop list |
| B2 | Link type kept to the engine (section 3) |
| B3 | A loop whose output drives a slave set point is no longer "valve position missing" (all copies of the rule) |
| B8 | Shelved loops leave the priority list; the shelved count is real |
| B9 | The output-limit gate reaches the 12 h / 24 h KPI history |

## 6. Release items (collected for the one release)

- SQL: fresh install `database/scripts/74_cplm_control_structures.sql`; live plant `scripts/cpm-26-control-structures.sql` with rollback; also the service's start-up schema.
- Images: cplm-api, ingestion-service (vocabulary), Flink jar, ams-frontend.
- No new Kafka topic, Flink job or consumer group.
