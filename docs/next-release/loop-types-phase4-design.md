# Loop types Phase 4: KPIs, events, recalculation, replay (CHG-340..354)

Branch `feat/loop-types-p4` (from a94e7eab = Phases 1-3, H1, H2, 6A). Backend only (cplm-api, Flink jar, SQL); the
screens come with Phase 6B and read the API shapes in section 6. Plan: `loop-types-implementation-plan.md`, Phase 4 table
and section 8 (parity matrix).

## 1. In plain words

- **KPIs** judge a cascade member against its **own** normal mode (a slave is "normal" in CAS, a master in AUT), count a
  pair's problem **once** (on the loop the engine counted it on), and add one new KPI, **Cascade open**: how many measured
  cascades were closed less than 95 % of their known time. Every KPI keeps its drill-down to the loops and values behind it.
- **Loop Events**: an event of a cascade pair names its **cause loop** and its **affected loops**. The pair's problem is
  one event, shown once - filtered by either loop it is found, and it says which role the loop played.
- **Recalculation (data-gap backfill)** of a cascade member now reads the **partner's samples** from the historian and
  uses the **structure that was valid at that time** (confirmed from / ended at), so a recalculated window equals the live
  one: state, gates, cause and the pair record. The System Response recalculation gets the partner too, so a master's
  outer events come back.
- **Window Inspector (on-demand evaluation), historical replay / rebuild and Calculations** show the partner's data and the
  cascade state over the window (state segments: closed / open / unknown runs).
- **Exports and reports** carry the loop's role and partner.
- **Standalone loops are unchanged** everywhere: same KPIs, same events, same recalculated rows (proven by the frozen
  digests and new parity checks, section 7).

## 2. What changes, per item

| Item | Where | Change |
|---|---|---|
| 4.1 normal mode | cplm-api KPI | "Time in normal mode" uses the loop's declared normal mode (`normal_mode` / `normal_mode_pct` of the result, Phase 2) when declared; loops without a declaration keep today's AUT rule. Role exclusions (WAITING_FOR_SLAVE, BYPASSED, NOT_CONTROLLING) are "not assessable" reasons of their own. RuleVersion 3 |
| 4.1 Cascade open | cplm-api KPI | New figure `cascade-open`, counted once per cascade on the slave row: measured = the slave's result has a pair record with known time; open = closed share of known time < 0.95 (`Cpm:Kpi:CascadeClosedMin`). Daily table gets `cascade_measured`, `cascade_open`, `cascade_structure_id`, `cascade_role` |
| 4.1 one problem per pair | cplm-api KPI | The loop the engine marked EXCLUDED_COUNTED_ON_PARTNER is **assessed** (outcome CountedOnPartner), not "not assessable" and not "poor": the problem is counted on the partner. Bar segment `bar-counted-on-partner`, figure `counted-on-partner` (only when > 0) |
| 4.2 pair events | cplm-api events | An event frame of a cascade member stores `structure_id`, `pair_cause`, `cause_loop_id`, `affected_loop_ids`, `partner_loop_id`. The partner whose problem is counted on the other loop does not open its own frame for it (close reason COUNTED_ON_PARTNER). Loop filters also return pair frames where the loop is affected |
| 4.3 time-valid structure | cplm-api + Flink | cplm-api builds each member's structure periods (section 4) and sends them with every recalculation (`--structures-b64`, `--context-loops-b64`); Flink stamps every sample with the structure of its time and copies the partner's samples while the loop's structure named that partner |
| 4.3 partner samples | Flink recalculation | `RecalcWalk` adds the partner copies to the window buffer as the live peer fan-out did; `RecalcPartnerFeed` feeds the partner's samples to the System Response replay (`BoundedResponseReplay.onPartner`) as the live response fan-out did |
| 4.4 replay / inspector | Flink + cplm-api | `PairContext` gives a single-window evaluation the structure of its time and the partner's samples (on-demand request `structures` / `context_loops`; historical replay `--structures-b64` / `--context-loops-b64`, historian source only). The pair record now carries `state_segments` |
| 4.4 cascade window API | cplm-api | `GET /api/v1/cpm/loops/{loopId}/windows/cascade` returns the structure valid then, the partner's result of the same window and the state segments |
| 4.5 exports | cplm-api | Gate matrix / export rows carry `cascade` (role, partner, state, cause, counted-on) and normal mode |

## 3. Decisions (open questions, option chosen)

| # | Question | Options | Chosen, why |
|---|---|---|---|
| D1 | Where does "one problem per pair" come from for KPIs and events? | (a) the engine's pair attribution (EXCLUDED_COUNTED_ON_PARTNER, `counted_on_loop_id`); (b) a second rule in cplm-api (same family on both loops of a structure) | **(a)**. One source of truth; the SME note puts the counting rule in the engine (Phase 2 CHG-270). cplm-api only follows it |
| D2 | Is a loop "counted on partner" assessed or not assessable? | assessed / not assessable / poor | **Assessed** (own outcome). It was judged; its problem is reported on the partner. Not assessable would hide judged loops; poor would count the problem twice |
| D3 | Cascade open: which row, which threshold, which time? | per member / per cascade; closed of all time / of known time | **Once per cascade, on the slave row** (the slave's mode decides the state, Phase 2); **closed share of known time < 0.95**, unknown time left out (no partner data is not "open"). Threshold a setting (`Cpm:Kpi:CascadeClosedMin`, default 0.95) |
| D4 | When is a structure "valid at that time"? | (a) valid_from..valid_to; (b) confirmed_at..retired_at (when the engine knew); (c) max(valid_from, confirmed_at)..valid_to | **(c)**. The engine only had the structure once confirmed and published; a back-dated valid_from cannot change what live judged. A RETIRED structure without valid_to ends at retired_at. This is what makes recalculated = live |
| D5 | Members, normal mode, engineering scales: history? | keep history / current | **Current** (no history table exists). Limit: a member or normal-mode change inside a recalculated range is applied from the period start. Rare; recorded |
| D6 | Speed ratio in the timeline | current / as published | **As published**: a period is cut where the stored pair record changed state, value (0.1) or reason - the envelope republish live saw |
| D7 | Recalculation without `--structures-b64` (older cplm-api, or a loop not listed) | no partner / registry's current structure | **Registry's current structure, minus memberships whose validFrom is after the instant**; partners from it. Standalone loops: nothing changes |
| D8 | Order of partner and own samples at the same instant in the response replay | partner first / own first | **Partner samples at or before the own sample's time first**. Live order at equal times is not fixed (two keys, one topic); the partner track reads "mode at or before, <= 30 s", so this only matters at the same millisecond |
| D9 | On-demand / historical replay: use the registry when cplm-api sends no structures? | yes / no | **No**: pair context only when cplm-api sends structures (parity by construction: an older request is evaluated exactly as before) |
| D10 | Evidence reconstruction (CplmEvidenceReconstructionJob) | extend / leave | **Leave** (limit): it rebuilds evidence artefacts of stored verdicts; the pair record is on the stored result already |
| D11 | On-demand result equal to live? | claim / do not claim | **Not claimed**. The single-window path materialises the window on its own grid (as before Phase 4); only the backfill walk is proven equal to live (section 7). The on-demand pair record uses the same evaluator and rules |
| D12 | KPI history days computed before Phase 4 | recompute / leave | **Recompute once** via RuleVersion 3 (the daily job recomputes kept days whose rule version is older; up to 14 days x 2 windows) |

## 4. Structure periods (cplm-api `StructureTimeline`, Flink `structure/StructureTimeline`)

- A structure is in force from **max(valid_from, confirmed_at)** to **valid_to** (RETIRED without valid_to: to retired_at).
- For every loop of the run and each of its partners, cplm-api sends the periods that overlap the range:
  `[{"loop_id","from_ms","to_ms"(null = open),"structure":"<the exact cplm.loop.structure envelope value>"}]`.
  A cut is made where the speed ratio state, value (0.1) or reason changed.
- Partners outside the run go to `--context-loops-b64` `[{"loop_id","site","loop_type","iotdb_device","grid_seconds","asset_uuid"}]`
  so Flink reads their historian device and stamps what live tuples carry (site, asset, grid).
- Ranges: backfill [read-from - 4 h response warm-up, last mark); historical replay [from, to) (historian source only);
  on-demand [from_ms, to_ms) as request arrays `structures` / `context_loops` (only when non-empty).
- Flink: a listed loop takes the period covering the instant, parsed exactly as the live profile join parses the envelope
  (typed links from the registry evidence, member scales from `cplm.loop.engineering`); an instant no period covers is
  links only. A loop not listed uses the registry's current envelope (D7).

## 5. How recalculated = live (Long / Fusion / Response)

1. Every own sample is stamped with the structure of its time (live: the profile join stamps the envelope in force).
2. A partner sample is copied into the loop's window buffer while the loop's structure **at that sample's time** names
   that partner (live: the peer fan-out copies by the current envelope, CHG-271); the copy carries the partner's own
   structure of that time.
3. The window's pair record is built by the same `PairEvaluator` (newest own sample's structure decides the role), then
   the same fusion (`HealthVerdict.applyToPair`, `PairAttribution`). No second implementation.
4. System Response: partner samples are fed to the replay's partner track before the own sample at or after their time;
   a partner sample counts while the **partner's** structure names this loop (the response fan-out routes by the sample's
   own structure, CascadePartnerFanout).

No new Kafka topic, Flink job, operator uid or consumer group. No Flink state changes (the pair record's new fields ride
results only): Long / Fusion restore from savepoints; the Response job starts fresh as always.

## 6. API shapes for the UI (Phase 6B)

All under `/api/v1/cpm`. New keys appear only where the loop is a cascade member or the count is > 0; standalone
responses are unchanged.

**GET fleet/kpis** - new figures: `cascade-open` (label "Cascade open", denominator "measured cascades", only when the
scope has a measured cascade) and `counted-on-partner` ("Counted on partner loop", only when > 0); bar segment
`bar-counted-on-partner`; `assessed.countedOnPartner` (only when > 0); `notAssessableByReason` may hold
`WAITING_FOR_SLAVE`, `BYPASSED`, `NOT_CONTROLLING`; the normal-mode rule text gains a sentence only when a loop with a
declared normal mode is in scope.

**GET fleet/kpis/loops?kpi=...** (the drill-down) - new kpi keys `cascade-open`, `counted-on-partner`,
`bar-counted-on-partner` (unknown keys: 400 with `allowed`). For `cascade-open` the deciding value is
`{label: "Time closed (of known time)", value: closedOfKnown, threshold: 0.95, unit: "fraction", comparator: "<"}`.
Rows of cascade members end with:

```json
"pair": { "structureId": "uuid", "role": "MASTER|SLAVE", "partnerLoopId": "FIC-502", "dominantState": "CLOSED",
          "closedShare": 0.91, "openShare": 0.04, "unknownShare": 0.05, "closedOfKnown": 0.958,
          "problemExists": true, "cause": "SLAVE_LIMITED", "causeLoopId": "FIC-502", "affectedLoopId": "TIC-501",
          "countedOnLoopId": "FIC-502", "countedHere": false, "ownDiagnosis": "OSCILLATION", "ownExclusion": "EXCLUDED_COUNTED_ON_PARTNER",
          "normalMode": "CAS", "normalModePct": 0.97 }
```

**GET events, events/page, events/{id}** - a loop filter also returns pair frames where the loop is in
`affected_loop_ids`; rows of pair frames get

```json
"pair": { "structureId": "uuid", "cause": "SLAVE_LIMITED", "causeLoopId": "FIC-502",
          "affectedLoopIds": ["TIC-501"], "partnerLoopId": "TIC-501", "thisLoopRole": "CAUSE|AFFECTED" }
```

and the close reason `COUNTED_ON_PARTNER` exists. With a scope filter, a pair frame is shown when its counted loop is in scope.

**GET loops/{loopId}/windows/cascade?windowKind=12h&windowEnd=<ISO>** (new; 400 without windowEnd, 404
`{error: "LOOP_NOT_FOUND"}`) - for Replay, the Window Inspector and Calculations:

```json
{ "loopId": "TIC-501", "windowKind": "12h", "windowStart": "...", "windowEnd": "...",
  "reason": null,                     // or NOT_A_CASCADE_MEMBER | NO_WINDOW | NO_PAIR_RESULT
  "role": "MASTER",
  "structure": { "structureId": "uuid", "kind": "CASCADE", "name": "...", "status": "ACTIVE", "validFrom": "...", "validTo": null,
                 "members": [ { "loopId": "TIC-501", "role": "MASTER", "outputDrives": "SLAVE_SP", "displayName": "..." },
                              { "loopId": "FIC-502", "role": "SLAVE", "outputDrives": "VALVE", "displayName": "..." } ] },
  "partner": { "loopId": "FIC-502", "displayName": "...", "windowEnd": "...", "diagnosis": "...", "ownExclusion": null,
               "normalMode": "CAS", "normalModePct": 0.97 },
  "cascade": { ...the result's pair record verbatim, snake_case... },
  "stateSegments": [ { "from_ms": 0, "to_ms": 0, "state": "CLOSED" } ], "stateSegmentsTruncated": false,
  "normalMode": "AUT", "normalModePct": 1.0 }
```

The structure is the one valid at the window end (section 4 rule). The partner's signals for the trend come from the
existing historian endpoints with the partner's loop id.

**Pair record (`cascade` on gate results, on-demand and replay results)** - new keys `state_segments`
`[{from_ms, to_ms, state}]` (runs of one state, at most 288; the shares stay exact) and `state_segments_truncated`.

**Gate matrix / exports** - rows of cascade members carry
`cascade {structureId, role, partnerLoopId, dominantState, closedShare, cause, causeLoopId, affectedLoopId, countedOnLoopId, ownDiagnosis, ownExclusion}`
and `normalMode` / `normalModePct` (only when present).

## 7. Parity (section 8 of the plan)

| Path | Standalone loop | Cascade member |
|---|---|---|
| Live Long / Fusion | unchanged (frozen `LongMarkCalculatorTest`, `FusionStepTest` digests; `LoopTypesPhase2ParityTest`, `H2WatchParityTest`) | unchanged by Phase 4 except the new `state_segments` on the pair record |
| Live Response | unchanged (`LoopTypesPhase3ParityTest` digests) | unchanged |
| Backfill recalculation | unchanged: no structure timeline, no partner read (`aStandaloneLoopGetsNoPairInputs`) | **equal to live** (`LoopTypesPhase4RecalcParityTest`: every 12 h / 24 h row, structure confirmed mid-data; a recalculation ignoring the structure's start differs) |
| Response recalculation | unchanged (`aStandaloneLoopIsUnchanged`) | **equal to live** for master and slave (`LoopTypesPhase4ResponseParityTest`) |
| On-demand / historical replay | unchanged (no `structures` = old path, `OnDemandPairTest`) | pair record with partner data and segments (not claimed equal to live, D11) |
| KPIs / events | unchanged rows and counts (cplm-api `LoopTypesP4KpiTests`, `LoopTypesP4EventTests` standalone cases) | rules of 4.1 / 4.2 |

## 8. Limits

- Members, normal mode and engineering scales are taken as they are now (D5).
- Evidence reconstruction is not extended (D10).
- The on-demand / replay window is not claimed equal to live (D11).
- A recalculation of a loop whose partner has no historian rows in the range gives the pair record UNKNOWN for that
  time, as live would with no partner tuples.

## 9. Changes

| CHG | What | Where |
|---|---|---|
| CHG-340 | KPI "in normal mode" per the loop's own normal mode; role exclusion reasons; RuleVersion 3 | cplm-api |
| CHG-341 | KPI Cascade open (once per cascade, slave row, closed of known < 0.95) + daily columns + drill-down | cplm-api, SQL |
| CHG-342 | One problem per pair in every KPI count (CountedOnPartner, bar segment, figure) | cplm-api |
| CHG-343 | Pair events: cause loop, affected loops, one frame per pair problem, loop filter by affected loop | cplm-api, SQL |
| CHG-344 | Flink recalculation: structure valid at each instant + partner samples in the window buffer | Flink jar |
| CHG-345 | cplm-api structure periods, `--structures-b64` / `--context-loops-b64`, on-demand `structures` / `context_loops` | cplm-api |
| CHG-346 | Response recalculation with the partner's samples | Flink jar |
| CHG-347 | Pair context for on-demand evaluation and historical replay / rebuild | Flink jar |
| CHG-348 | Pair record state segments | Flink jar |
| CHG-349 | `GET loops/{id}/windows/cascade` | cplm-api |
| CHG-350 | Role and partner in gate matrix / exports | cplm-api |
| CHG-351..354 | Reserved for lab fixes | - |

SQL: `database/scripts/78_cplm_loop_types_phase4.sql`, `scripts/cpm-30-loop-types-phase4.sql` (+ `.rollback.sql`), the
same DDL appended to `migration/schema/03-traverse_cplm.sql`. cplm-api also creates the event-frame columns and index at
start-up (not the daily KPI columns: run cpm-30 before the swap).
