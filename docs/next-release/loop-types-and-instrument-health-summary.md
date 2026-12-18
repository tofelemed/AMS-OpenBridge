# Loop types and instrument health: where we are, what it takes

Short version of the full analysis [loop-types-and-instrument-health.md](loop-types-and-instrument-health.md) (25 Nov 2026),
re-checked against the code live at Marun today (**v2.10.3**, 17 Dec 2026). Nothing in this document has been built.

## 1. In one minute

| Topic | Today | To make it real |
|---|---|---|
| **Standalone loops** | Fully working: ingestion, gates G0-G15, verdicts, KPIs, screens | - |
| **Other loop types** (cascade, ratio, split range, override, feedforward) | The type can be **stored** on a loop, but **nothing uses it**. Every loop is judged as a single loop driving one valve | Structure model, mode logic, gate rules per role, pair analysis, KPI rule 3, a few screen changes |
| **Instrument health** | The whole chain is **built and running at Marun, but empty**: no publisher, no data source, no device linked | Fix 5 engine faults, add a link screen / import, then connect Instrumental |

> **Do not register a cascade pair today.** The link type is dropped on the way to the engine, so the partner becomes an
> "interacting loop" and a healthy cascade looks like a disturbance. A slave in CAS also fails the set-point and error gates.

## 2. Other loop types

### 2.1 What happens to a loop today, end to end

```mermaid
flowchart LR
  OT[OT gateway<br/>MQTT PV SP OP MODE VP] --> ING[ingestion-service<br/>joiner, 5 s grid]
  ING --> K[(Kafka samples)]
  REG[Loop registry<br/>topology, command_path,<br/>loop_link] -->|metadata envelope| FL
  K --> FL[Flink<br/>Short / Long / Fusion / Response]
  FL --> G[Gates G0-G15<br/>+ verdict]
  G --> API[cplm-api<br/>results, KPIs, events]
  API --> UI[Screens]

  REG -. "topology / command_path:<br/>parsed, never used" .-> FL
  REG -. "link type dropped:<br/>every link = G13 peer" .-> FL
```

| Layer | Already there | Missing or wrong |
|---|---|---|
| Registry | `topology` (8 values) and `command_path` (valve / VFD / slave SP), editable in the wizard | Who belongs to whom, normal mode per loop, scaling, dates and history |
| Links | `cpm.loop_link` has cascade types (filled only from the asset model) | Type dropped before the engine; no screen, CSV or checks (two masters, circles) |
| Modes | AUT, MAN, CAS, IMAN mapped | RCAS, PRD, TRK, O/S unknown, so they count as "not automatic"; five copies of the list |
| Ingestion | Any extra signal reaches Kafka by configuration | Engine reads only PV, SP, OP, MODE, VP (+ P, I, D); no second valve, wild flow, selector, FF input |
| Engine | The Long job **already receives the partner's samples** in the same windows (best base to build on) | Cascade state, pair analysis, "caused by the other loop"; G13 coherence is always 1.0 for most loop types |
| System Response | Event names for cascade exist | `setCommandPath` has no caller: every master is modelled as a valve loop; captures AUT only |
| KPIs, events | Safe with new reasons as plain text | One loop at a time everywhere: one problem on a pair is counted twice |
| Screens | Structure words, linked-loops card, N/A gate mark | Partner link in the loop header, pair view, link editor, output unit (7 places print "%") |

### 2.2 How a cascade should be judged

```mermaid
flowchart TB
  M[Master TIC<br/>output = slave SP] -->|SP| S[Slave FIC<br/>output = valve]
  S --> V[Valve]
  V --> P((Process))
  P -->|flow| S
  P -->|temperature| M
```

| Master mode | Slave mode | State | Judge the master | Judge the slave |
|---|---|---|---|---|
| AUT / CAS / RCAS | CAS / RCAS | **Closed** | yes | yes, as a follower of a moving SP |
| IMAN | AUT or MAN | **Open** | no: "waiting for slave" | as a single loop, or manual (one problem: the slave's) |
| MAN | CAS | Master in manual | manual | yes |
| any | PRD | Master drives the valve directly | as a valve loop | no, bypassed |
| any | IMAN / TRK / O/S | Slave not controlling | no | no, with the reason |

**Who is the cause** (first rule that fits): bad measurement → instrument · cascade open → no pair claim · valve evidence on the slave → slave valve ·
slave at a limit or not following → slave · loops too close in speed (ratio ≤ 3) → structure · slave follows well, both cycle → master tuning or disturbance.

### 2.3 Gates: what changes per role

**Off** = not applicable (status and score both off). No new gate number: the pair result goes inside G13's evidence.

| Gate | Cascade master | Cascade slave | Ratio | Split range | Override | Feedforward |
|---|---|---|---|---|---|---|
| G1 Mode | IMAN = waiting | normal = CAS | normal = CAS | keep | selected / not | keep |
| G2 Set point | keep | **Off** | **Off** | keep | keep | keep |
| G2r / G10 Region, limit | slave SP range | keep | keep | per valve, split point | not a fault when not selected | keep |
| G3 Error | only while closed | follow measure | follow + ratio error | keep | only while selected | keep |
| G4 Effort | "demand", not valve wear | minus SP-driven part | same | per valve | only while selected | minus FF part |
| G5 / G6 Oscillation | + who is the cause | + control error | same | + split-point flag | only while selected | + source |
| G7-G9 Valve shape, G14 | **Off** | only while SP quiet | same | per valve | only while selected | only while FF quiet |
| G12 System Response | outer model | inner model | inner model | one model per side | only while selected | FF as input |
| G13 Interaction | directed pair, not "peer" | same | wild-flow link | sibling valve | sibling controller | disturbance link |
| G15 Verdict | new causes, one problem per pair | same | same | same | same | same |

### 2.4 Changes from ingestion to screens

| # | Layer | Change | Size |
|---|---|---|---|
| 1 | cplm-api + DB | New `cpm.control_structure` + `..._member` (kind, role, dates, scaling, audit); normal mode per loop; rules: one master per slave, no circles | L |
| 2 | Registry → engine | New attribute `cplm.loop.structure` **inside the existing metadata envelope**: no new topic, job or consumer group | S |
| 3 | Ingestion | One shared mode list incl. RCAS / PRD / TRK / O/S; extra signals (second valve, wild flow, selector, FF) as **member signals** | S-M / L |
| 4 | Flink | Cascade state per window; gate applicability by role; cause rules; mode mask for G5-G13; G13 repair (8+ segments); partner data in replay | 6 × M + L |
| 5 | System Response | Trim job memory **first**; use `command_path`; store mode on events; inner model, then outer model | S → L |
| 6 | KPIs, events | KPI rule 3: "in its own normal mode", one problem per pair, new KPI "Cascade open"; event link table (cause / affected) | M |
| 7 | Screens | Partner link in the loop header (covers 9 pages), pair view in Loop Explorer › Relationships, link editor in the registry. Owner sees a sample first | M |
| 8 | Gate Configuration | Defaults per structure (e.g. `FLOW_FAST__CASCADE_SLAVE`). **Now possible**: settings survive a Flink restart since v2.10.1 (F2) | S |

**Unchanged:** alarms, HMI designer, display, notification, audit, historian-bff, gateway.

### 2.5 Plan

| Phase | Result | Days | Needs |
|---|---|---|---|
| 0 Inputs | Decisions D1-D6, plant table P1-P3, a simulated pair on the lab | 4-6 | owner, DCS engineer |
| 1 Repairs (useful today) | Link type kept, mode words, master not "valve missing", shelved loops out of the priority queue, G10 in KPI history, registry edit no longer deletes extra roles | 14-20 | nothing |
| **2 Cascade: say nothing wrong** | Open cascade visible, no false valve / manual findings, one problem per pair | 30-45 | P1, P2 |
| 3 Name the cause | "caused by the slave valve" | 25-35 | loops really in CAS |
| 4 Tune the pair | Inner / outer model, speed ratio | 25-40 | P3, P5, faster samples |
| 5 Other structures | Ratio, then split range, override, feedforward | 35-55 | extra signals (P4) |

Phase 2 alone is worth a release. **No plant loop ran in CAS in the 30 days to 22 Nov**, so the DCS engineer must first confirm which loops are cascades (open request O7).

## 3. Instrument health

### 3.1 The chain and how far it is

```mermaid
flowchart LR
  IN[Instrumental<br/>device diagnostics] -- "MQTT, contract v1" --> BR[Broker]
  BR --> ING[ingestion-service<br/>data source INSTRUMENTAL_HEALTH]
  ING --> K[(traverse.cpa.instrument.health.v1)]
  K --> J[Flink<br/>Instrument Context job]
  J --> F[Gate Fusion<br/>health lanes]
  BIND[Device ↔ loop links<br/>cpm.signal_device_binding_history] --> J
  F --> API[cplm-api + screens]

  classDef missing fill:#fdd,stroke:#c33;
  class IN,BIND missing;
```

| Step | Built | At Marun |
|---|---|---|
| Instrumental publisher | **No** (only our simulator) | nothing sent |
| Broker, topic access | yes | not set up; open request I2 names the PI archiver's broker |
| ingestion reader (`INSTRUMENTAL_HEALTH` source) | yes | no source configured |
| Kafka topics, DLQ | yes | exist |
| Flink Instrument Context job | yes | running (1 of the 8 jobs), empty |
| Fusion lanes, storage, API | yes | running, empty |
| Device-to-loop links | API only | **0 links**; no screen, no import |
| Screens | one text line, PV lanes, filter | detail panel removed in CHG-158 |

**Done: about 70 % of the plumbing. Pending: the source, the links, and 5 engine faults.**

### 3.2 Do we need an MQTT topic? Yes, from Instrumental

| Topic | Retained | Content |
|---|---|---|
| `traverse/instrumental/v1/{tenant}/{site}/devices/{device_id}/state` | yes | full current state (NE107 flags F / C / S / M, measurement impact, diagnostics) |
| `traverse/instrumental/v1/{tenant}/{site}/devices/{device_id}/events` | no | each change, with the full new state |
| `traverse/instrumental/v1/{tenant}/{site}/sources/{source_id}/availability` | yes | ONLINE / OFFLINE / DEGRADED (last-will) |

- Contract: [instrumental-health-contract.md](instrumental-health-contract.md), schemas in `contracts/instrumental-health/v1/`. CPA only reads; it never commands.
- **Quicker interim source:** the gateway sends CENTUM's **PV data status** (BAD, IOP, NCOM, CAL ...) next to PV; a small bridge turns it into contract messages.
  This gives "measurement valid / not valid" only, no valve health or early warnings.

### 3.3 How to map an instrument to a loop

**One link = one loop signal + one device + a validity period.**

```mermaid
flowchart LR
  FT[FT-10409<br/>flow transmitter] -->|PV| L[FIC10409]
  FV[FV-10409<br/>valve positioner] -->|VP, or OP if no travel| L
  TT[TT-10302] -->|PV| L2[FIC10302]
  TT -->|PV of a 2nd loop| L3[TIC10302]
```

| Rule | Why |
|---|---|
| Key = the **device id Instrumental publishes**; tag, serial, HART id only as checks | never match by text |
| A replaced transmitter = a **new link** from its install date | history stays right |
| One device may serve several loops (two links) | works today |
| Our link carries the variable map (Instrumental does not need to know our loops) | today an unknown variable name reads as healthy |

**Today (API only):** create the `INSTRUMENTAL_HEALTH` data source → `POST /api/v1/cpm/loops/{loop}/instrument-bindings`
`{signalRole, deviceId, installationId, sourceId, validFrom}` → check with `GET .../instrument-health`.
The instrument engineer fills one worksheet row per device and loop signal (full column list in section 8.8 of the full analysis).

### 3.4 What a device state does to a loop (proposed, needs D8-D10)

| State | PV transmitter | Valve positioner |
|---|---|---|
| F failure / not valid | no verdict, cause "instrument" | valve gates off, no valve finding |
| C function check | limited while it lasts | limited |
| S out of spec | limited, named | limited |
| M maintenance | note only | note only |
| Stale / unknown / offline / no link | limited or "not checked", **never shown healthy** | same |

### 3.5 Must be fixed before the first real device

| # | Fault |
|---|---|
| H1 | A failed positioner changes nothing (while "out of spec" gives a caution) |
| H2 | Flags of all diagnostics are pooled: a device failure plus another message can read **healthy** |
| H3 | An unknown variable name reads "independent", so a failure passes as healthy |
| H4 | After a device is replaced, the old device's fault can stay on the loop |
| H5 | A late correction overwrites the live state |

### 3.6 Plan

| Step | Content | Days | Waits for |
|---|---|---|---|
| 1 | Owner decisions D7-D11; correct the contract, send it for signature | 2-3 | owner |
| 2 | Fix H1-H5 + the next-in-line list, with a "watch only" switch | 15-20 | nothing |
| 3 | Link kinds, API list / CSV import / coverage report, link dialog in Registry, detail panel as a dialog | 8-12 | nothing |
| 4 | Lab proof with the simulator (≈10 devices, 2 sources) | 3-4 | - |
| 5 | Plant: broker user, data source, worksheet, dry-run import, **2 weeks watch only**, then enforce unit by unit | 2 weeks+ | Instrumental publisher, instrument engineer |

Steps 1-4 can start now. Health dependencies for cascades (slave transmitter failed → master "limited") need loop-types phase 2.

## 4. Decisions and inputs needed

| # | For | Decision | Recommended |
|---|---|---|---|
| D1 | Loop types | What first | Cascade, then ratio; others when the extra signals exist |
| D2 | Loop types | Normal mode per loop (slave = CAS) | Yes; changes the 22 Nov "AUT or CAS = auto" rule |
| D3 | Loop types | One problem per pair on the Overview | Yes |
| D5 | Both | Who links loops and devices | Engineer links, a second person confirms; Admin / SuperAdmin alone |
| D7 | Health | First source | DCS status word now, Instrumental as the full source |
| D8 | Health | Watch 2 weeks before it excludes windows | Yes |
| D9 | Health | Calibration (C) | Limit, do not exclude a 12 h window |
| D10 | Health | Slave transmitter failed | Master "limited", not excluded |

| # | From | What |
|---|---|---|
| P1 | DCS engineer | Control structure table: loop, kind, master, slave, what the output drives (open request O7) |
| P2 | DCS / gateway | All MODE codes, and what is sent while a cascade is open |
| P3 | DCS engineer | Output scale and limits of each master |
| P7 | Instrument engineer | Device list and the filled worksheet |
| P8 | Instrumental owner | Contract approval, ids, a publisher |
| P9 | Gateway | Which status words arrive with a bad PV |

## 5. Release notes for whoever builds it

- Every release keeps Flink restart-safe: structure goes on the sample, not in the loop profile, so other loops' run ids do not move.
- Next free SQL numbers (17 Dec): fresh install `database/scripts/74_…`, live plant `scripts/cpm-26-…`.
- No new Kafka topic, Flink job or consumer group for loop types. Health uses the topics that already exist.
- Plant deploys use `deploy.sh --prod --skip-migration` (current runbook rule); schema changes ship as `cpm-NN` steps.
- `changes_tracker.md` and `prod_decision.md` get the normal modes, KPI rule 3 and its start date, health watch / enforce dates.
