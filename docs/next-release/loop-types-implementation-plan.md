# Loop types and instrument health: implementation plan

Plan for making every part of CPA treat **cascade, ratio, split range, override and feedforward** loops as correctly as it
treats standalone loops today, and for **instrument health** with a device catalogue, CSV import and loop mapping.
Logic background: [loop-types-and-instrument-health-sme-logic.md](loop-types-and-instrument-health-sme-logic.md) (for SME
confirmation). Technical background: [loop-types-and-instrument-health.md](loop-types-and-instrument-health.md).

Status 18 Dec 2026: plan only, nothing built. **Everything ships in one release** (owner, 18 Dec). The Instrumental device
export and the PRM MQTT payload are received and mapped in section 4, with the owner's answers (18 Dec).

---

## 1. The rule every phase is measured against

> **Whatever CPA does for a standalone loop, it must do correctly for every other loop type, in every module.**

This means one parity matrix (section 8) and one simulated test plant (section 7). A phase is done only when its rows
of the matrix pass on the lab for every loop type it covers.

```mermaid
flowchart LR
  P0[Phase 0<br/>Inputs and test plant] --> P1[Phase 1<br/>Structure foundation]
  P1 --> P2[Phase 2<br/>Gates and verdict]
  P2 --> P3[Phase 3<br/>System Response]
  P3 --> P4[Phase 4<br/>KPIs, events,<br/>recalculation, replay]
  P1 --> H1[Phase H1<br/>Instrument catalogue,<br/>links, PRM feed]
  H1 --> H2[Phase H2<br/>Health in the engine]
  P2 --> H2
  P4 --> P5[Phase 5<br/>Ratio, split range,<br/>override, feedforward]
  H2 --> P6
  P5 --> P6[Phase 6<br/>UI on every page]
  P6 --> P7[Phase 7<br/>Parity proof and<br/>plant watch]
```

Backend first (phases 1-5 and H1-H2), then the UI (phase 6), then proof (phase 7). Each backend phase is proven on the lab
with the parity tests and API checks, so the UI is built on logic that is already right.

---

## 2. Phase 0: inputs, decisions and the test plant (4-6 days)

| # | Item | From |
|---|---|---|
| 0.1 | SME marks the checklist in the SME logic note (L1-L12, H1-H8) | SME |
| 0.2 | Structure list: received 18 Dec (158 rows, plant-loop-structure-list.tsv); roles given, partners missing; review + proposed pairs in plant-loop-structure-review.md | DCS engineer (confirm pairs) |
| 0.3 | ~~All mode codes the gateway sends~~ Settled 18 Dec: CENTUM standard modes (see loop-types-centum-mode-logic.md); a new gateway number only needs a mode-map entry | Owner decision |
| 0.4 | ~~Output range of every master~~ Settled 18 Dec: CENTUM standard, master output range = slave SP range | Owner decision |
| 0.5 | Instrumental CSV export format (first-time device load) | **received 18 Dec**, section 4.2 |
| 0.6 | PRM MQTT topic and payload schema | **received and answered 18 Dec**, section 4.3 |
| 0.7 | Decisions: who may create structures and links (proposal: engineer creates, second person confirms; Admin / SuperAdmin alone) | owner |
| 0.8 | **Simulated test plant on the lab**: one loop of each type plus standalone, with scripted scenarios (section 7), and a PRM message simulator | us |

Nothing in phases 1-5 waits for 0.2-0.4 except the go-live. The lab test plant replaces plant data until then.

---

## 3. Backend phases (loop types)

### Phase 1: structure foundation (14-20 days)

The application learns **what a loop belongs to**. No judging changes yet, except the repairs.

| # | Work | Result |
|---|---|---|
| 1.1 | **Control structures**: a structure (kind: cascade, ratio, split range, override, feedforward) with members (role: master, slave, ratio slave, wild flow, valve A / B, selected candidate, FF input), normal mode per member, what the output drives, output scaling, valid from / to, audit | one place that says how loops belong together |
| 1.2 | Validation: one master per slave, no circles, a loop in at most one cascade at a time, members must be registered loops | no impossible structure can be saved |
| 1.3 | **One shared mode vocabulary** incl. RCAS, PRD, TRK, O/S, IMAN; each mode mapped to "automatic / cascade / manual / not controlling / unknown" | the same mode means the same thing in every module |
| 1.4 | Structure and normal mode **travel with each sample** to the engine (inside the existing loop description, no new topic or job) | the engine always knows the loop's role at that time |
| 1.5 | **Repairs useful today**: keep the link type all the way to the engine; a master is no longer "valve missing"; shelved loops out of the priority list; editing a loop no longer drops extra signal roles | fewer false findings on any loop with a partner |
| 1.6 | API: create / edit / end / list structures, import from CSV, history | the UI in phase 6 has everything it needs |

**Proof:** API tests; a standalone loop gives the same results as before (no change for 100 % of today's loops).

### Phase 2: gates and verdict by role (30-45 days)

| # | Work | Result |
|---|---|---|
| 2.1 | **Cascade state per window**: closed / open / master in manual / primary direct / slave not controlling / unknown, from both modes | the state the SME table defines |
| 2.2 | **Judge against the loop's own normal mode** (slave = CAS) | no false "not in automatic" on slaves |
| 2.3 | **Check applicability by role** (SME note, table 2.3): e.g. valve checks off on a master, set-point checks off on a slave; shown as "not applicable", never pass or fail | no false valve, set-point or manual findings |
| 2.4 | Mode mask: oscillation, error and valve checks use only the periods the role says count (e.g. only while closed, only while selected) | numbers computed on the right periods |
| 2.5 | Pair measures: cascade closed %, link check, slave follows, speed ratio, slave limited, who leads | the evidence for the cause rules |
| 2.6 | **Cause rules** in the SME order; the interaction check becomes a directed pair (cause / affected) | "caused by the slave valve", "master tuning", "too close in speed" |
| 2.7 | **One problem per pair** in the verdict | no double counting |
| 2.8 | Gate Configuration: default settings per role (e.g. fast flow loop as cascade slave) | thresholds that suit each role |

**Proof:** every cascade scenario of section 7 gives the expected state, checks and cause.

### Phase 3: System Response (25-40 days)

| # | Work | Result |
|---|---|---|
| 3.1 | Use "what the output drives": a master is modelled against the slave SP, not a valve | correct models for masters |
| 3.2 | Store the modes of both loops on every response event | events can be judged per cascade state |
| 3.3 | **Inner model** (slave) first, then **outer model** (master, only while closed) | response figures for both loops of a pair |
| 3.4 | Speed ratio from the two models; "not resolvable" when samples are too slow | tuning advice for the pair |
| 3.5 | Split range: one model per side; feedforward: FF as a second input (with phase 5) | response for the other types |

### Phase 4: KPIs, events, recalculation, replay (20-30 days)

| # | Work | Result |
|---|---|---|
| 4.1 | KPI "in normal mode" per loop's own normal mode; new KPI **Cascade open**; one problem per pair in all counts; every KPI keeps its drill-down to loops and values | KPIs that match the logic |
| 4.2 | Loop Events: an event has a cause loop and affected loops; a pair event appears once | one event per real problem |
| 4.3 | **Data gap backfill and recalculation** use the structure valid at that time and the partner's samples | recalculated windows equal live ones |
| 4.4 | Replay, Window Inspector, Calculations and the historical rebuild show the partner's data and the cascade state | every past window can be checked |
| 4.5 | Reports and exports carry the loop's role and partner | exports match the screens |

### Phase 5: ratio, split range, override, feedforward (35-55 days)

| # | Work | Needs |
|---|---|---|
| 5.1 | Extra signals as **member signals** through ingestion: wild flow, ratio SP, valve B position, split points, selected controller, FF signal | the gateway sends them (plant input) |
| 5.2 | Ratio: follow + ratio error, no ratio error at very low wild flow | 5.1 |
| 5.3 | Split range: checks per valve, split point is not a limit | 5.1 |
| 5.4 | Override: judge only while selected; not-selected is never a fault | 5.1 |
| 5.5 | Feedforward: effort and oscillation minus the FF part | 5.1 |
| 5.6 | Phases 3 and 4 extended to these types | - |

Order: ratio first (most like a cascade), then the others as their signals become available.

---

## 4. Instrument health: PRM feed and the Instrumental device list

### 4.1 Decision: CPA reads the same PRM MQTT feed that Instrumental reads

```mermaid
flowchart LR
  PRM[Yokogawa PRM<br/>patrol results] --> EXP[Exporter + relay]
  EXP -->|"prm/data/&lt;relay&gt;/device_diagnostics"| B[MQTT broker]
  B --> INS[Instrumental]
  B -->|read-only subscriber| CPA[CPA<br/>PRM adapter]
  CSV[Instrumental device export<br/>CSV] -->|first load, then refreshes| CPA
```

| Why it is better | |
|---|---|
| No dependency on Instrumental | Instrumental needs no new publisher; if it stops, CPA still gets health |
| Consistent with Instrumental | both read the same patrol results, with the same time correction and the same NE107 category |
| Faster to go live | the feed exists today; the work is on our side only |

CPA only reads (subscription `prm/data/+/device_diagnostics`, its own read-only broker user). A small **PRM adapter** in
ingestion turns each message into CPA's internal health format, so the engine does not care where health comes from.

### 4.2 The device export: what we keep

The export has 538 devices and 36 columns. **Only 11 are used**; the import reads the file exactly as Instrumental
exports it and ignores the other columns, so nobody has to edit it.

| Column kept | Used for | In the export (18 Dec) |
|---|---|---|
| `tag_name` | **the key**: PRM messages are matched to devices by tag, exactly as Instrumental does | 538, all unique |
| `device_id` | Instrumental's id, kept as a reference so both systems can be cross-checked | 538, unique |
| `device_type_code` | what the device can be linked to: transmitter → PV (or a dependency), Valve Positioner → valve position | 6 types: valve positioner 147, pressure 135, temperature 135, flow 71, level, 1 safety transmitter |
| `manufacturer_name`, `model_number` | shown on the Instruments page | filled |
| `protocol` | shown; HART or FF-H1 | 535 filled |
| `area_id`, `unit_id` | filters on the Instruments page; narrows the dropdown to the loop's unit | 60 rows "Unassigned" |
| `lifecycle_status` | DECOMMISSIONED devices are kept but cannot be chosen in the dropdown | 530 operational, 8 decommissioned |
| `current_device_health`, `last_health_update` | **starting state** at import, marked "from import" until the first live message | only 130 devices have a state; the other 408 show "not checked" |

Dropped: equipment number, IRDI class, serial number (all 223 filled values are `PENDING-…` placeholders), hardware and
firmware revision, network address, the five date columns (all empty), cost centre, criticality (always 3), status
(always ACTIVE), stale threshold (empty), stale flags, GPS, created / updated, functional
location (repeats area and unit), plant (always HDPE).

**Tag spelling is not uniform** (`FT-10302`, `LT_40101`, `TV10102-A`, an `FF` suffix on Fieldbus devices, `A` / `B` on twin
valves). Matching a PRM message to a device uses the tag **exactly** (case and spaces ignored). The dropdown only
*suggests* devices for a loop (e.g. FIC10409 → FT10409 for PV, FV10409 for the valve) and the user confirms; nothing is
linked by spelling alone. Twin valves such as `PV10320A` / `PV10320B` are also a useful hint of split-range loops.

### 4.3 The PRM message: how CPA reads it

**How the feed behaves** (answers from the Instrumental owner, 18 Dec): it sends **only changes**, at most one row per
device per hourly export. A device that does not change sends nothing. Same broker CPA already uses. The 408 devices
without a state have never reported.

| PRM field | CPA use |
|---|---|
| `data.tag_name` | finds the device in the catalogue. An unknown tag goes to a "not in the list" view, never dropped silently |
| `data.event_id` | duplicates removed (the same rule Instrumental uses) |
| `data.fault_code` | **decides communication loss**: code 30 = no communication, code 50 = device failure. The codes are a setting, not written into the program |
| `data.ne107_category` OK / F / C / S / M | the device state for every other code. OK = no active fault |
| `data.ts_start` | when the state started. Tehran local time labelled Z; CPA corrects it by 3 h 30 min, as Instrumental does |
| `fault_description`, `fault_cause`, `fault_remedy` | shown beside the finding |
| everything else | ignored (`active_flag` and `ts_end` are fixed placeholders) |

**Rules, kept simple:**

| Case | CPA rule |
|---|---|
| A device's state | the last change it reported holds until the next change (no "stale" rule; a silent device is unchanged) |
| Code 30, no communication | **same as Instrumental**: keep the last real state and add a "No comm" mark. No communication never counts as F, and never hides a real F that arrives soon after |
| Which device output is affected | the whole device |
| Measurement valid / not valid | F → not valid; C → not used for learning models, limited for the rest; S → limited; M → note only |
| After a CPA restart | the last state of every device is kept in CPA's own database, so nothing needs to be re-sent |
| Up to one hour of delay | a state is applied from its start time to windows still being calculated; results already stored are not recalculated |

**Later, not at the start:** a "stale" rule and a feed heartbeat need a periodic full snapshot and the PRM patrol
schedule, which do not exist today. They are added only if the exporter starts publishing them.

### Phase H1: instrument catalogue, links and the PRM feed (15-20 days)

| # | Work | Result |
|---|---|---|
| H1.1 | **Instrument catalogue** with the 11 columns of 4.2, keyed by tag, with history of changes | the list for the Instruments page and the dropdown |
| H1.2 | **CSV import** of the Instrumental export as it is: dry run first (new / changed / unchanged / decommissioned / rejected rows with reasons), then apply; re-import updates, never deletes silently | the first load and later refreshes |
| H1.3 | **Links** loop signal → device with kind (primary, valve positioner, redundant, compensation, dependency), valid from / to; a replaced device ends the old link and starts a new one | correct history after a replacement |
| H1.4 | **Suggestions** per loop from the tag number and device type, confirmed by the user | fast first mapping, no wrong links |
| H1.5 | **PRM adapter**: subscription on the existing broker, time correction, duplicate removal, code 30 / 50 handling, unknown-tag list; a data-source entry | live health from PRM, same states as Instrumental |
| H1.6 | Coverage list: loops without a device, devices never reported | a clear to-do list for the instrument engineer |

### Phase H2: health in the engine (15-20 days)

| # | Work | Result |
|---|---|---|
| H2.1 | **Fix the five known faults first**: a failed positioner must count; several diagnostics on one device must not cancel each other; an unknown device output must not read healthy; a replaced device's old fault must clear; a late correction must not overwrite the live state | no failed device ever reads healthy |
| H2.2 | Effects per state and per role (SME note 4.2-4.3), incl. structure dependencies: slave transmitter failed → master "limited" | health works for every loop type |
| H2.3 | Use the state **across the window**, not only the newest value | a short fault is weighed by its duration |
| H2.4 | **Watch-only switch**, site-wide and per unit | 2 weeks of watching before health changes results |
| H2.5 | Health also used by System Response, backfill recalculation, replay and the historical rebuild | the same answer everywhere |

---

## 5. Phase 6: the UI (most important; 25-35 days)

Owner rules hold: OpenBridge / Traverse look, current sizes, minimal plain text, each fact once, tooltips for detail.
**The owner sees a sample of each new screen first.** Existing pages only gain what is listed here.

### 5.1 New and changed screens in Loop Registry

| Screen | What it shows / does |
|---|---|
| **Loop form (add / edit), Structure section** | Loop type dropdown (standalone, cascade, ratio, split range, override, feedforward) → role (master / slave / ...) → partner loop dropdown → normal mode → what the output drives. Valid from. Saved for a second person to confirm, unless Admin / SuperAdmin |
| **Loop form, Signals section** | For each signal (PV, valve position or OP, and the extra signals of the type): an **Instrument dropdown** that searches the catalogue by tag; suggested device shown first, only devices of a fitting type and not decommissioned; the user confirms; valid from |
| **Instruments page** (a tab inside Loop Registry) | All devices: tag, type, manufacturer / model, protocol, area / unit, **linked loops and signals**, current state (NE107 icon + plain word, "No comm" mark), state since. Filters by area / unit, state, type, linked / not linked. Buttons: **Import CSV** (dry run → apply), export. Click a device → its links, state history and the last PRM fault text. A second list shows tags PRM sends that are not in the catalogue |
| **Structures view** (a tab inside Loop Registry) | All structures: kind, members, roles, normal modes, status (draft / confirmed / ended), CSV import for the structure list |
| Registry list | A type column and a partner link; filter by type |

### 5.2 Every other page

| Page | Change for structured loops |
|---|---|
| Loop header (shared by all loop pages) | Type and role badge; **partner link** to the other loop; cascade state now |
| Overview | One problem per pair; "Cascade open" KPI tile with drill-down; health KPI with drill-down |
| Performance | Normal mode per loop; role filter; pair counted once |
| Loop Events | Cause loop and affected loop on each event; pair events once |
| Loop Explorer | **Relationships: pair view** (both loops, cascade state band, who leads); device chips per signal |
| Historical | Cascade state and device state shown as bands over time |
| Investigation | Cause names the loop and the instrument; partner loop one click away |
| Evidence Workbench / Window Inspector | "Not applicable for this role" on checks; partner signals and cascade state in the window; device state for the window |
| Evidence Replay | Partner trend under the loop's trend; state bands |
| Calculations | Pair measures (closed %, follows, speed ratio) with their inputs |
| System Response | Inner / outer model for a pair; speed ratio |
| Gate Configuration | Settings per role; "applies to: cascade slaves" etc. |
| Trend | Add partner loop signals with one click |
| KPI drill-down | Each new KPI lists the loops and values behind it |
| Data Sources | PRM source entry and its status |

### 5.3 UI proof

One browser round at the end of the phase, on the changed pages only, in day and night and at 1440 / 1000 / 768 / 390 px,
using the lab test plant so every loop type appears on every page.

---

## 6. One release

Everything (phases 1-6 and H1-H2) ships in **one release**, owner decision 18 Dec. To keep that safe:

| Safeguard | Effect |
|---|---|
| A loop with no structure declared is judged exactly as today | standalone results do not move; checked on every loop before and after the engine swap |
| Health starts in **watch-only** | states and links are visible from day one; results change only when switched on, unit by unit, after 2 weeks |
| Ratio, split range, override and feedforward can only be saved once their extra signals are mapped | no half-configured structure can affect results |
| Structures and device links are confirmed by a second person (Admin / SuperAdmin alone) | no single wrong entry changes results |
| One engine swap, one schema step, one frontend | one deploy and one rollback point |

The usual path holds: lab proof, bundle only on the owner's yes, plant deploy with the current runbook rules, then
`changes_tracker.md` and `prod_decision.md` (normal modes, KPI rules and start dates, health watch-only and enforce dates,
the PRM time correction and the code 30 / 50 rule).

Rough size: about 6 months of work, less with backend and UI work run in parallel by subagents once phase 1 is in.
If the plant's extra signals for phase 5 are not available by then, those types ship ready and are switched on when the
signals arrive.

---

## 7. The lab test plant (built in phase 0, used by every phase)

Built: [loop-types-test-plant.md](loop-types-test-plant.md) (how to run it, the tag list, scenarios with expected results).

| Loop(s) | Scenario | Expected |
|---|---|---|
| Standalone | today's scenarios | results identical to today |
| Cascade TIC → FIC | closed, healthy | both judged; no findings |
| same | master in IMAN, slave AUT | open; master "waiting for slave"; slave "not in normal mode" |
| same | slave in MAN | one problem, the slave's |
| same | sticking slave valve | cause "slave valve"; master "affected"; counted once |
| same | master badly tuned, slave follows | cause "master tuning" |
| same | slave too slow (ratio ≤ 3) | cause "too close in speed" |
| same | slave PV transmitter failed | instrument; master "limited" |
| Ratio | wild flow near zero | no ratio-error finding |
| Split range | output at the split point | not "at limit"; per-valve valve checks |
| Override | loop not selected | no control, tuning or valve finding |
| Feedforward | FF step | no "excessive effort" |
| Devices (PRM simulator) | OK / F / C / S / M, code 30 then a real F, a duplicate `event_id`, an unknown tag, a device that never reports | effects as in the SME note; code 30 never counts as F; never-reported shows "not checked"; unknown tag listed |

Every scenario is checked on **every module** of section 8, by API, plus the UI round in phase 6.

---

## 8. Parity matrix (acceptance)

✓ = must work as for standalone, with the role rules; phase in brackets.

| Module | Cascade | Ratio | Split range | Override | Feedforward | Instrument health |
|---|---|---|---|---|---|---|
| Ingestion (modes, extra signals) | ✓ (1) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ PRM (H1) |
| Gates (applicability, masks) | ✓ (2) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| Cause and verdict | ✓ (2) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| Gate Configuration | ✓ (2) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | - |
| System Response | ✓ (3) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| KPIs and drill-downs | ✓ (4) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| Loop Events | ✓ (4) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| Backfill and recalculation | ✓ (4) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| Replay, Window Inspector, historical rebuild | ✓ (4) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (5) | ✓ (H2) |
| All screens | ✓ (6) | ✓ (6) | ✓ (6) | ✓ (6) | ✓ (6) | ✓ (6) |

---

## 9. What I need from you next

The PRM questions are answered (section 4.3). One small point to confirm:

| # | Point | Proposal |
|---|---|---|
| 1 | While a device has no communication (code 30), what does the loop see? | follow Instrumental: last real state + "No comm" mark; if Instrumental later switches to "Unknown", CPA follows |

Then:
1. The DCS engineer's structure list and mode codes (Phase 0, items 0.2-0.4).
2. Your go to start Phase 0 and Phase 1.
