# Loop types H1: instrument catalogue, links and the PRM feed (design)

Part of [loop-types-implementation-plan.md](loop-types-implementation-plan.md), section 4, Phase H1. Branch
`feat/loop-types-h1` (from bd5d626a). CHG-280..285. Status: **built 18 Dec 2026**, unit tests pass, database and end-to-end
tests pending the lab (see [loop-types-release-notes.md](loop-types-release-notes.md)). Backend only; the screens come in
Phase 6 (plan 5.1) and use the endpoints below.

## In plain words

- CPA gets **its own list of field devices** (transmitters and valve positioners), loaded from the device list Instrumental
  exports. The file is read as it is; only 11 of its columns are used. Loading shows first what would change
  (new / changed / unchanged / decommissioned / refused, with the reason), then applies it. A device is never deleted: if a
  later file no longer lists it, it is kept and marked.
- Each loop signal (PV, valve position, ...) can be **linked to a device**, with a kind (main device, valve positioner,
  spare, compensation, dependency) and the date it was installed. Replacing a device ends the old link on the day the new
  one starts, so history stays right.
- CPA **suggests** the devices for a loop from the tag number (FIC10409 → FT10409 for PV, FV10409 for the valve). Nothing is
  linked until a person confirms.
- CPA **reads the same PRM messages Instrumental reads**, from the same broker, with its own read-only user. Each device
  shows its last state (OK, F, C, S, M). "No communication" keeps the last real state and adds a "No comm" mark; it is
  never counted as a failure, and a real failure right after it is never hidden. Devices that never reported show
  "not checked". Tags PRM sends that are not in the list are shown separately, never dropped.
- A **coverage list** tells the instrument engineer what is left: loops without a device and devices that never reported.
- **No result changes.** The engine does not use any of this until H2 switches health on (after two weeks of watching).

## 1. Where it lives

```mermaid
flowchart LR
  PRM[PRM exporter + relay] -->|"prm/data/&lt;relay&gt;/device_diagnostics"| B[EMQX broker]
  B -->|read-only user, MQTT_PRM data source| ING[ingestion-service<br/>PRM adapter CHG-284]
  ING -->|contract-v1 STATE_SNAPSHOT + gateway.prm| K[(traverse.cpa.instrument.health.v1)]
  ING -->|refused rows| DLQ[(traverse.ingestion.health-dlq)]
  K --> MIR[cplm-api health mirror<br/>existing consumer]
  MIR --> LED[(cpm.instrument_health_observation<br/>ledger, existing)]
  MIR --> ST[(cpm.instrument_state<br/>new)]
  K --> FL[Flink Instrument Context job<br/>existing, H2 hook]
  CSV[Instrumental device export] -->|dry run, apply| API[cplm-api /api/v1/cpm/instruments]
  API --> CAT[(cpm.instrument, _history, _import, _link)]
```

| Decision | Why |
|---|---|
| The PRM adapter is the ingestion-service subscriber for the **MQTT_PRM** profile that was already registered (`prm/data/#`, "provisioned with the phase-2 subscriber") | ingestion owns every broker subscription, data-source entry, credentials, status counters and DLQ; a bad PRM feed cannot stall loop samples (own subscriber, own channel) |
| It writes the **existing** health topic in the **existing** contract-v1 shape | the engine's health chain (`CplmInstrumentContextJob`) and cplm-api's mirror consumer already read it: no new topic, consumer group or Flink job; the raw PRM fields ride in `gateway.prm` (the strict contract has no room for them) |
| cplm-api keeps the device state | it has the catalogue (unknown tags) and the database (state survives restarts); the mirror writes the ledger row and the state in one transaction, so a redelivery changes nothing |
| Links get their **own table** (`cpm.instrument_link`), not `cpm.signal_device_binding_history` | the old table is the engine's input (every write to it is published as `cplm.loop.binding`), so writing there would switch health on in the engine now; it also cannot hold link kinds or several devices per signal. H2 projects the links to the engine behind the watch-only switch |
| Writes: Admin / SuperAdmin directly | the plan asks for no second person on instruments (Phase 1's two-person rule is for structures); open question O-1 |

## 2. Data (database `traverse_cplm`, schema `cpm`; SQL 75_ / cpm-27, self-healed by cplm-api)

| Table | Content |
|---|---|
| `instrument` | key `tag_key` (tag without spaces, upper case; the PRM match rule) · `tag_name` as written · `device_id` (Instrumental's id, reference only) · `device_type_code`, `manufacturer_name`, `model_number`, `protocol`, `area_id`, `unit_id`, `lifecycle_status` · `imported_health` + `imported_health_at` · `in_last_import` · created / updated by + at |
| `instrument_import` | one row per apply: file name, SHA-256, counts, who, when |
| `instrument_history` | one row per change: ADD / CHANGE / DECOMMISSION / NOT_IN_FILE, fields `{from, to}`, import id, who, when |
| `instrument_link` | loop, signal role, tag key, kind PRIMARY / VALVE_POSITIONER / REDUNDANT / COMPENSATION / DEPENDENCY, `[valid_from, valid_to)`, origin USER / SUGGESTION, note, created / ended by + at. Exclusion constraints: one PRIMARY and one VALVE_POSITIONER per signal at a time; never the same device twice on a signal |
| `instrument_state` | per tag key (in the list or not): state OK/F/C/S/M, since, source PRM / IMPORT, `last_real_at`, `no_comm` + since, last fault code / description / cause / remedy, last event id, relay, PRM tag and type, first seen, last received, message count |

## 3. Rules

| Rule | Detail |
|---|---|
| Import columns | the 11 of plan 4.2; others ignored and listed. No `tag_name` column = refused. A column the file lacks keeps the stored value; a blank cell clears it |
| Rejected rows | no tag; tag with characters other than letters, digits, `. _ : -` or longer than 64; same tag twice (the later row) |
| Decommissioned | a row saying DECOMMISSIONED on a device that was not: outcome DECOMMISSIONED; the device stays and cannot be linked |
| Starting state | `current_device_health` (OK / GOOD / NORMAL, F / FAILURE, C / CHECK FUNCTION, S / OUT OF SPECIFICATION, M / MAINTENANCE REQUIRED) at `last_health_update` (no offset = UTC); an unknown word is a warning, not a refusal. Shown as "from import" until the first live PRM row; never overwrites a live state |
| Link kinds | default VALVE_POSITIONER for VP, PRIMARY otherwise; VALVE_POSITIONER only on VP or OP; start not in the future; a new PRIMARY / VALVE_POSITIONER ends the open one at the new start (it must start later); closed history is never cut |
| Suggestions | tags compared on letters + number (separators and an `FF` suffix dropped): PV = `<var>T` / `<var>IT` of a fitting type, valve = `<var>V` / `<var>CV` of a positioner (or unknown) type; twin A / B valves both offered and marked (split-range hint); decommissioned and already-linked devices left out |
| Dropdown | not decommissioned, type fits (positioner only for valve kinds, transmitters elsewhere, unknown type fits all), search by tag, the loop's suggestions first |
| PRM time | `ts_start` digits minus the `ts_start_offset` setting (+03:30); missing → export time, flagged `TS_START_MISSING` |
| PRM decision | code in `comm_loss_codes` (30) → comm loss, no state; code in `failure_codes` (50) → F; else `ne107_category` (OK/F/C/S/M, else refused) |
| PRM state | the last real change holds (no stale rule). Comm loss keeps the last real state + "No comm". A real row is compared with the last **real** row only, so an F right after a comm loss always shows; a real row at or after the comm-loss time clears the mark. An older row changes nothing (ledger only). Duplicates: `event_id` in ingestion (bounded memory) and the ledger key in cplm-api |
| Coverage | active loops with no open PRIMARY on PV, or no open VALVE_POSITIONER when the loop has a valve (VP applicability EXPECTED); devices not decommissioned with no PRM row ever (linked first); unknown tags |

## 4. Endpoints (cplm-api, through the gateway)

Reads need `analytics.view`; writes need `cpm.manage` **and** the Admin or SuperAdmin role (403 with a plain sentence
otherwise). Errors: 422 INSTRUMENT_INVALID, 409 INSTRUMENT_CONFLICT, 404 NOT_FOUND, 403 INSTRUMENT_FORBIDDEN. Every write is
audited (`CPM_INSTRUMENTS_IMPORTED`, `CPM_INSTRUMENT_LINKED`, `CPM_INSTRUMENT_LINK_ENDED`).

| Method + path (`/api/v1/cpm/instruments`...) | Use (screen in plan 5.1) |
|---|---|
| `GET ?area=&unit=&state=&type=&linked=&q=&limit=&offset=` | Instruments page list; `state` = OK, F, C, S, M, NO_COMM, NOT_CHECKED |
| `GET /{tag}` | device detail: state, open links, every link it had |
| `GET /{tag}/history` | catalogue changes |
| `GET /{tag}/health-history?limit=` | PRM rows received (state, comm loss, fault text) |
| `POST /import/dry-run`, `POST /import/apply` | Import CSV: body `text/csv` (optional header `X-File-Name`) or multipart `file`; 5 MB, 20 000 rows |
| `GET /coverage`, `GET /unknown-tags` | to-do list; "not in the list" view |
| `GET /options?loopId=&signalRole=&kind=&q=&limit=` | Instrument dropdown in the loop form |
| `GET /loops/{loopId}/links?includeEnded=`, `GET /loops/{loopId}/suggestions` | loop form, Signals section |
| `POST /loops/{loopId}/links` `{signalRole, tagName, kind, validFrom, note, fromSuggestion}` | link (or confirm a suggestion); answer `{link, ended}` |
| `POST /links/{linkId}/end` `{validTo, note}` | end a link |

## 5. Ingestion: the MQTT_PRM data source

Created on the Data Sources screen like any MQTT source: broker URL of the existing EMQX, CPA's **read-only** broker user
and password (stored encrypted in `ingestion.data_source_configs`, never in a file), topic `prm/data/+/device_diagnostics`,
QoS 1. Optional `profile_config.prm` (all defaults fit Marun):

```json
{"prm": {"tenant_id": "default", "site_id": "default", "source_id": "prm", "comm_loss_codes": ["30"],
         "failure_codes": ["50"], "ts_start_offset": "+03:30", "scan_interval_s": 86400, "max_message_bytes": 65536}}
```

Refused messages go to `traverse.ingestion.health-dlq` with a reason: TOPIC_SHAPE, TOO_LARGE, NOT_JSON, SCHEMA_INVALID,
TAG_INVALID. `/stats` shows received / forwarded / duplicates / dlq for the source.

The record on `traverse.cpa.instrument.health.v1` (key = tag key): `observation` is a contract-v1 STATE_SNAPSHOT
(`producer_id` `cpa-prm-adapter`, `source_id` `prm`, `device_id` = tag key, `observation_id` = `event_id`, epoch 1,
`sequence` = arrival ms × 10 + (comm loss ? 0 : 1), `observed_at` = corrected `ts_start`, `verification_kind`
UPSTREAM_DATABASE_POLL). A real row is a complete snapshot with flags `[state]` (none for OK), impact F → INVALID, C / S →
DEGRADED, OK / M → VALID, one diagnostic with the fault text. A comm-loss row is an **incomplete** snapshot, no flags,
collection OFFLINE, impact UNKNOWN: the engine keeps the last flags on an incomplete state. `gateway.prm` carries the raw
fields (relay, tag, event id, fault code / texts, category, severity, type, model, times, `comm_loss`, `state`).

## 6. Hooks for H2 (not done in H1)

| # | Hook |
|---|---|
| 1 | **Bindings.** The engine sees health per loop only through `cplm.loop.binding` (from `cpm.signal_device_binding_history`). H2 publishes the open PRIMARY / VALVE_POSITIONER links of `cpm.instrument_link` (device id = `tag_key`, source `prm`; kind added to the attribute for the other kinds), behind the watch-only switch (H2.4) |
| 2 | **No stale rule.** `DeviceStateMachine` closes a VERIFIED interval after max(3 × `scan_interval_s`, site minimum); with 86 400 s (the contract maximum) a silent PRM device turns STALE after 3 days in the engine only. H2 turns freshness off for `producer_id = cpa-prm-adapter` (the owner's rule) |
| 3 | **Order.** The engine orders by arrival (`sequence`); cplm-api orders real rows by corrected `ts_start`. H2.1 ("a late correction must not overwrite the live state") should use the cplm-api rule (`PrmStateRule`) |
| 4 | **Restart.** The plant keeps the health topic 3 days (topics.txt), not the 30 days the job comment assumes; `cpm.instrument_state` is the durable last state H2 can seed from |
| 5 | **First row a comm loss.** The engine ignores an incomplete snapshot before the first complete one, so such a device has no engine state = "not checked", as in cplm-api |

## 7. Open questions for the owner

| # | Question | Built as |
|---|---|---|
| O-1 | Who may import and link: only Admin / SuperAdmin, or also Engineers (directly, or with a second person)? | Admin / SuperAdmin only |
| O-2 | The six real `device_type_code` values of the export | matched by words: positioner / valve, flow, press, temp, level; anything else fits every signal |
| O-3 | Time zone of `last_health_update`, and the words used in `current_device_health` | no offset = UTC; OK/GOOD/NORMAL, F/FAILURE, C/CHECK FUNCTION, S/OUT OF SPEC, M/MAINTENANCE; others = warning |
| O-4 | Codes 20 and 40: is the exporter's `ne107_category` always right for them? | yes, used as sent |
| O-5 | Only `event_type` "Patrol Result", or every event type? | every type |
| O-6 | In H2, should the links replace `cpm.signal_device_binding_history` (empty at the plant) or feed it? | H2 decision |
