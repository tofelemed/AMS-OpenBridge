# Loop types and instrument health: owner guide

What the loop-types release adds to CPA, how it judges each kind of loop, where you set it up, and where you read the
results. Written for the Marun plant (Yokogawa CENTUM). Each fact appears once; the sections link to each other.

| Section | Read it when |
|---|---|
| [1. What is new](#1-what-is-new) | You want the list |
| [2. How it works](#2-how-it-works) | You want to know how a loop of each type is judged |
| [3. Where to configure what](#3-where-to-configure-what) | You set up loops, structures or devices |
| [4. Which page shows what](#4-which-page-shows-what) | You read results |
| [5. What the words mean](#5-what-the-words-mean) | A word on screen is unclear |
| [6. Waiting for plant data](#6-waiting-for-plant-data-and-what-comes-later) | You plan the DCS engineer's work |
| [7. First-day checklist](#7-first-day-checklist-for-the-plant-loops) | You set up the 158 plant loops |

---

## 1. What is new

| Area | What you get | Where you set it |
|---|---|---|
| **Cascade** (master / slave) | The pair is judged as a pair. The two loops' modes decide whether the cascade is closed. Each loop gets only the checks that fit its role. A problem in the pair is counted once, on the loop that causes it | Loop Registry › Structures |
| **Ratio** | The ratio loop is judged as a follower of its moving set point. The ratio error is judged only when the ratio basis and bias are set | Loop Registry › Structures |
| **Split range** | One controller drives 2 valves (A and B), or a list of 2 to 8 valves. Each valve is judged on its own part of the output. The split point is never counted as a limit | Loop Registry › Structures |
| **Override / selector** | A competing controller is judged only while the selector takes its output. "Not selected" is never a fault | Loop Registry › Structures |
| **Feedforward** | Effort is judged without the feedforward part of the output | Loop Registry › Structures |
| **Operating modes** | One list of mode words for the whole app. Remote cascade (RCAS) counts as automatic. Tracking (TRK), Primary direct (PRD) and Out of service (O/S) count as not automatic. A mode word the app does not know reads "Cascade state unknown", never a guess | Nothing to set |
| **Normal mode** | Each loop is judged against its own normal mode (for example a slave runs in Cascade, not Automatic) | Edit loop › Structure |
| **Normal mode required** | Says when the loop must be in its normal mode: always, or always except in approved modes. Until it is set, the time in each mode is shown without a verdict | Edit loop › Structure |
| **Loop class** | Marks loops whose measurement is voted (2 of 3), median-selected or compensated, and batch / recipe loops. Their checks show "Not supported yet" instead of a wrong verdict | Edit loop › Structure |
| **Instrument health** | The plant's field devices (from the Instrumental device list) are linked to loop signals. Live NAMUR NE107 states arrive from the PRM feed. A failing or tested transmitter keeps its bad data out of the results | Loop Registry › Instruments, Edit loop › Signals |
| **Device health in results** | Per site and per unit: "Watch only" (shown, results unchanged) or "Use in results" | Instruments › Settings and history |
| **SME review R02 corrections** | No firm cause without evidence ("Not decided — possible causes: …"). A valve shape alone is never "sticking". The speed ratio says how it was estimated. Unusable valve feedback is never read as a sticking valve. A figure that was not calculated shows "—", never 0. Episodes close as "Diagnosis corrected" or "Device replaced" when that is what happened, never as "recovered" | Nothing to set |
| **System Response** (CHG-399) | No new response event starts and no model is learned on a loop marked "Not supported yet"; an event already open is closed with the reason "Loop not supported yet". Rebuilt evidence and recalculated windows follow the same marking, and the recalculation now uses Normal mode required too | Nothing to set |

Single loops (no structure, no device link, standard class) give the same results as before.

---

## 2. How it works

### 2.1 Data flow

```mermaid
flowchart LR
  subgraph DCS["CENTUM DCS"]
    T1["Loop tags<br/>PV, SP, OP, mode, valve position"]
    T2["Extra structure signals<br/>wild flow, valve B position,<br/>selected, feedforward part"]
  end
  subgraph PRM["Yokogawa PRM"]
    H1["Device states NE107<br/>F / C / S / M, hourly, on change"]
  end
  subgraph CPA["CPA"]
    R["Loop Registry<br/>loops, signals, normal mode,<br/>required, loop class"]
    S["Structures<br/>cascade, ratio, split range,<br/>override, feedforward + settings"]
    I["Instruments<br/>device list + links to loop signals"]
    A["Analysis<br/>12 h / 24 h windows, checks by role,<br/>cause, one problem per pair"]
    M["Health mask<br/>not-usable PV time left out"]
  end
  P["Pages<br/>Overview, Performance, Loop Explorer,<br/>Investigation, Calculations, System Response, ..."]
  T1 --> A
  T2 --> A
  R --> A
  S --> A
  H1 --> I --> M --> A
  A --> P
```

- Loop tags feed the analysis as before. The extra structure signals feed it once the DCS engineer has named them.
- The registry, the structures and the device links tell the analysis what each loop is and what it depends on.
- PRM device states pass through the device links. A transmitter that is not usable, or is in function check, has that
  time left out of the loop's results.

### 2.2 How a loop of each type is judged

| Loop (role) | Partner it reads | What is checked | What is not judged, and why |
|---|---|---|---|
| Single loop | none | All checks, as before | — |
| **Cascade master** | its slave (both modes, the slave's set point) | Control error and oscillation only while the cascade is closed. The response model is built from the slave's set point to the master's PV, only while closed | Valve checks and actuator effort: it moves no valve. Its output is the slave's set point, so its output travel reads "Slave demand movement" |
| **Cascade slave** | its master | Tracking of its moving set point. Effort only while the set point is quiet. Valve shape while it controls (closed, or set point quiet). Pair measures (Calculations). Set-point steps from the master are captured as response events | Set point activity: the set point moves by design |
| Cascade pair | both | Pair judged only when closed ≥ 90 % of the window. Cause from evidence: instrument, slave valve, slave cycles, slave at a limit or not following, too close in speed, master tuning or disturbance | Master partner data older than 30 s = state unknown, no pair claim. A member not controlling for > 30 % of the window reads "Waiting for the slave", "Bypassed" or "Not controlling", never "in manual" |
| **Ratio loop** | wild flow (its loop or a signal), ratio (signal or setting) | Judged as a follower of its set point. Ratio error, set point link, very-low-wild-flow share | Ratio error when the basis or bias is not set, when the wild flow is very low, or when it flows backwards (unless "Reverse wild flow: Judged") |
| **Split-range controller** | valve B position, or valve loops | Each valve against its own share of the output. Time per side, crossings per hour, overlap and gap as their own states. "Capacity limited at the split" only when a valve is set unavailable. One response model per side | The split point is never a limit. Whole-output valve shape only when one valve held ≥ 90 % of the window. Its own valve position is not used until "Valve position measures" names the valve |
| **Competing loop** (override) | the other competing loops, "Selected" signal | Judged only while selected. Selected 70–90 % of the window: only the control error, on the selected time. The shared valve is judged once. Selector switching too often (above 6 per hour) is flagged | Selected < 70 % of the window: "Not selected: judged while selected", never a fault. Unknown selection: controller checks not available. A bad transmitter on an unselected loop stays visible |
| **Corrected loop** (feedforward) | feedforward part, feedforward on / off | Effort on the feedback part when the feedforward explains ≥ 30 % of the output movement. Valve shape while the feedforward is quiet | Output samples at a limit are left out of the effort split. A bad feedforward transmitter while it acts is flagged |
| Wild flow, valve, feedforward input loops | — | Judged as single loops | — |
| Any member without its structure signals | — | Judged as a single loop: "Signals missing: judged as a single loop" or "Not set up: judged as a single loop" | Structure checks |

A loop in more than one structure (for example TIC10102: cascade slave and split-range controller) is judged in each one.

### 2.3 Cascade state: the slave's mode decides

```mermaid
flowchart TB
  A{"Data from both loops<br/>in the last 30 s?"} -- no --> U["Cascade state unknown"]
  A -- yes --> B{"Slave mode"}
  B -- "Cascade" --> C{"Master mode"}
  B -- "Remote cascade" --> SUP["Set point from supervisory control<br/>(pair not judged)"]
  B -- "Automatic" --> O["Cascade open"]
  B -- "Manual" --> OM["Slave in manual"]
  B -- "Primary direct" --> PD["Master drives the valve"]
  B -- "Init. manual / Tracking / O/S" --> SN["Slave not controlling"]
  B -- "word not in the list" --> U
  C -- "Automatic / Cascade" --> CL["Cascade closed"]
  C -- "Manual" --> MM["Master in manual"]
  C -- "Init. manual / Tracking / O/S" --> MN["Master not controlling"]
```

The Marun gateway sends only Automatic, Manual, Cascade and Initialization manual today, so Remote cascade, Primary direct,
Tracking and O/S states do not appear yet (see D02 in section 6).

**Closed time on screen**, one rule everywhere (share of the time the state was known):

| Closed share | Shown as |
|---|---|
| ≥ 95 % | Cascade closed |
| 50–95 % | Mostly closed (93 %) |
| < 50 % | The state it mostly ran in, for example "Slave in manual (closed 20 %)" |
| nothing known | Cascade state unknown |

### 2.4 What a device state does

Each device is linked to one loop signal for a period (PV device, valve positioner, or a spare / compensation /
dependency device).

| NE107 state | On the PV transmitter | On the valve positioner |
|---|---|---|
| **F** Failure | That time is left out: the window has no result ("No result: measurement not usable"), the response event is not used. **Also in Watch only** | Use in results: no valve finding ("No valve finding: positioner not usable") |
| **C** Function check | Same as F; no model is learned from it. **Also in Watch only** | Use in results: result limited |
| **S** Out of specification | Use in results: result limited | Use in results: result limited |
| **M** Maintenance request | Note only, never blocks | Note only |
| No comm | Last real state kept, with a "No comm" mark | Same |
| Never reported | "Not checked", never shown as healthy | Same |

- A function check on a part of the device the loop does not use leaves the signal usable.
- Every active condition of a device is kept; none hides another.
- A valve position with bad quality, or a positioner that is not usable, reads "Position feedback not usable — not a
  sticking valve".
- Cascade: a failed slave transmitter is counted on the slave; the master reads "Limited by the partner's device".
  With a bad master PV, the slave's own findings stay, marked "Master measurement not usable: the demand this loop
  follows is not valid".
- Watch only: everything else in the table is recorded as "Would apply" on "What health would change", and results stay
  as they are.

---

## 3. Where to configure what

### 3.1 Map of the set-up screens

```mermaid
flowchart LR
  LR["Loop Registry"] --> T1["Loops tab<br/>Structure column, Loop structure filter"]
  LR --> T2["Structures tab<br/>Add structure, Import CSV, Export CSV"]
  LR --> T3["Instruments tab<br/>Import device list, to-do tiles"]
  T1 --> LP["Loop page<br/>Edit loop, Resend to analysis"]
  LP --> W["Edit loop dialog<br/>Identity · Classification · Structure · Signals · Review"]
  T2 --> SP["Structure page<br/>Confirm, Reject, Change, End structure"]
  T3 --> DP["Device page<br/>state, links, End link"]
  T3 --> HM["Device health in results<br/>(Settings and history)"]
  HM --> HE["What health would change"]
  AD["Administration › Data sources"] --> PRM["PRM source and its status"]
```

### 3.2 Register a loop and its signals

Loop Registry › **Add loop** (new) or a loop's page › **Edit loop**.

| Step | Tab | Field | What to enter |
|---|---|---|---|
| 1 | Identity, Classification | (as before) | Tag, location, loop type |
| 2 | Signals | PV · Process variable, SP · Setpoint, OP · Controller output, MODE · Controller mode, VP · Valve position | The signal paths (derived from location and tag; edit to override) |
| 3 | Signals | **Structure signals** (appears only for a loop in a ratio, split range, override or feedforward structure, or one drafted on the Structure tab) | One path per extra signal. Empty = "Not mapped". The "+ add as …" button fills the usual path |
| 4 | Review | Changes | Normal mode, new structure and linked devices are listed. Save |

**Structure signals** (each has a ? with its meaning; the button fills a path ending in the suffix shown):

| On screen | Path ends in | Carried by | Needed |
|---|---|---|---|
| Wild flow | `.wild_flow` | Ratio loop | Unless the wild flow has its own loop in the structure |
| Ratio set point | `.ratio_sp` | Ratio loop | Unless the ratio is entered in the structure |
| Valve B position | `.vp_b` | Split-range controller | Unless valve B has its own loop in the structure. Valve A is the loop's own VP |
| Selected | `.sel` | Each competing loop | Always (1 while the selector takes this output, else 0) |
| Feedforward part | `.ff` | Corrected loop | Always (in % of the output) |
| Feedforward on / off | `.ff_on` | Corrected loop | Optional (missing = on) |

The DCS name of each extra signal must also be added to the loop data source's signal mapping by the administrator at
go-live (shown read-only under Administration › Data sources as "Param roles overlay"). Until then the loop is judged as
a single loop.

### 3.3 Normal mode, Normal mode required, Loop class

Edit loop › **Structure** tab, top row.

| Field | Choices | Saved | Notes |
|---|---|---|---|
| **Normal mode** | Not set · Automatic · Cascade · Remote cascade · Manual | With the loop | A slave with no master in the registry and normal mode Cascade shows: "No master loop in the registry: the set point comes from elsewhere in the control system." |
| **Normal mode required** › Change | Required: Not set · Always · Always, except in approved modes. Approved modes (tick at least one): Out of service, Initialization manual, Tracking, Manual, Automatic, Cascade, Primary direct, Remote cascade, Remote output, Supervisory | At once (dialog Save) | Shown only for a registered loop. Time in approved modes is not counted against the loop |
| **Loop class** › Change | Measurement: Standard · Voted (2 of 3) · Median-selected · Compensated. Operation: Continuous · Batch / recipe | At once (dialog Save) | Shown only for a registered loop. Anything but Standard + Continuous gives "Not supported yet" (below) |

**Effect of Normal mode required** (on the "in normal mode" figure and the "Cascade open" figure):

| Normal mode | Normal mode required | Result |
|---|---|---|
| Not set | — | Automatic or Cascade time counts as normal, as before |
| Set | Not set | Time in each mode shown, **no verdict**; a cascade is not counted as open |
| Set | Always / Always, except … | Verdict on the required time with a known mode (target ≥ 95 %). Unknown-mode time is shown apart, never as 0 or 100 % |

**What "Not supported yet" covers** (results show "Not supported yet" in these checks; there is no verdict, no
episode, and the KPIs count the loop as not assessable):

| Loop class | Checks marked "Not supported yet" | Still shown |
|---|---|---|
| Voted, median-selected or compensated measurement | Base performance, actuator effort, oscillation and spectral, stiction shape, Horch oddness, phase geometry, sensor health, step-test evidence, disturbance context, diagnosis band | Data quality, mode / service, setpoint activity, operating region, valve / saturation, valve-position confirmation |
| Batch / recipe | Mode / service, setpoint activity, operating region, base performance, step-test evidence, disturbance context, diagnosis band | The other checks |
| Cascade with more than 2 levels ("Cascade levels" > 2) | Mode / service, base performance, step-test evidence, disturbance context, diagnosis band, on every member | The other checks |

System Response captures no events and learns no model on these loops (CHG-399).

### 3.4 Create a structure

Loop Registry › Structures › **Add structure**, or Edit loop › Structure › **+ Add structure** (then "This loop" picks the
loop's role).

| Field | Notes |
|---|---|
| Structure | Cascade · Ratio · Split range · Override · Feedforward |
| Loops (per kind, below) | Only active loops not already chosen in another field |
| Slave output drives | Cascade and feedforward: Control valve · Variable-speed drive |
| Valid from | The day the plant started to run this way (not in the future) |
| Note (optional) | Why the change |
| Settings | Per kind, below. Each field has a ?; a value the server would refuse is said beside it |
| Ready to confirm | Live list under the form for ratio, split range, override and feedforward: each item met (and where its value comes from) or missing (with "Open <loop> signals"). A cascade is always ready |

**Loops per kind**

| Kind | Fields |
|---|---|
| Cascade | Master loop (outer) · Slave loop (inner) |
| Ratio | Ratio loop · Wild flow loop (optional) |
| Split range | Controller · Valve A loop (optional) · Valve B loop (optional). The controller, or both valve loops |
| Override | Competing loop · Competing loop · "+ Add competing loop" for more |
| Feedforward | Corrected loop · Feedforward input loop (optional) |

**Settings per kind** (empty = not declared, unless a default is shown)

| Kind | Field | Meaning |
|---|---|---|
| Cascade | Link bias | Added to the master's output on its way to the slave's set point (slave unit) |
| | Link rate limit (per s) | The fastest the slave's set point may follow the master (slave unit per second) |
| | Cascade levels | 2 to 6, empty = 2. More than 2 = "Not supported yet" |
| Ratio | Ratio | Used when no ratio set point signal arrives |
| | Ratio basis | Mass · Volume · Molar. The ratio is judged only when basis **and** bias are set |
| | Bias | Added to ratio × wild flow (controlled flow unit) |
| | Conversion factor — or — Wild flow density + Controlled flow density (kg/m³) | Turns the wild flow into the controlled flow's unit. One or the other; both densities or neither |
| | Set point low limit / Set point high limit | The range the ratio can give |
| | Very low wild flow | Below it no ratio error is judged. Empty: 5 % of the wild flow range |
| | Reverse wild flow | Left out (default) · Judged |
| Split range | Valves | Valve A and valve B — or — List of valves |
| | Band at the split | Output this close to the split point (pp) is on neither side. Empty: 2 |
| | Valve position measures | Which valve the loop's own valve position measures. "Not confirmed" = it is not used |
| | Valve A closed at / fully open at / available, same for valve B | Controller output (%) at each end; available No = bypassed or out of service |
| | List of valves | Per row: Valve (name), Closed at (%), Fully open at (%), Available. "+ Add valve" up to 8, Remove down to 2 |
| Override | Selector takes | The lower output · The higher output (recorded only) |
| Feedforward | — | No settings |

**Import structures** (Structures › Import CSV): one row per structure with the columns
structure, first_loop, second_loop, slave_output, valid_from, note ("Download template" gives an example). Each row is
shown as new, unchanged or refused, with the reason. A row holds two loops; add valve B, a third competing loop and the
settings afterwards with Change.

**After saving**

| Who | Button | Result |
|---|---|---|
| Admin / SuperAdmin, structure ready | Save | Confirmed and in use at once |
| Admin / SuperAdmin, not ready | Save as waiting ("Not ready: N missing") | Waits until the missing items arrive, then Confirm |
| Engineer | Send for confirmation | Waits for a second person |

```mermaid
sequenceDiagram
  participant E as Engineer
  participant S as Structures tab
  participant P as Second person (or Admin)
  E->>S: Add structure, Send for confirmation
  S-->>S: "N structures wait for a second person" notice, Show them
  P->>S: Open the structure page
  alt ready (cascade always is)
    P->>S: Confirm
    S-->>S: Confirmed, used from Valid from
  else wrong
    P->>S: Reject (reason required)
  end
```

- **Change** on a confirmed structure ends the current one on the new start day and saves the new one.
- **End structure** (date + reason): no second person needed; the loops go back to single-loop judging.
- A structure ends by itself when one of its loops is retired or deleted.
- After confirming a structure, press **Resend to analysis** on each member loop's page so both loops' settings reach
  the analysis together.

### 3.5 Instruments and device health

| Task | Where | Steps |
|---|---|---|
| Load the device list | Loop Registry › Instruments › **Import device list** | File (the Instrumental export, CSV, ≤ 5 MB) › Review (counts New / Changed / Unchanged / Decommissioned / Refused, nothing changes yet) › Apply. Devices are never deleted; a device missing from a later file is kept and marked |
| Connect the live feed | Administration › Data sources › add, profile "PRM (MQTT Gateway)" | Same broker as the loop samples, a read-only user, topic for device diagnostics. The source panel then shows Connected, messages, refused and "Repeats dropped" |
| Link a device to a loop signal | Edit loop › Signals: **Instrument** under PV; **Valve positioner** under VP (under OP when VP is not mapped) | Suggested devices come first. Change, End link, "+ Add another device" (Spare, Compensation, Dependency). A replacement ends the old link and keeps its history |
| Find gaps | Instruments tab tiles | Loops without a device (each with "Link devices") · Never reported · Tags not in the list |
| Look at one device | Instruments › a row | State now, since, last report, last fault with cause and what to do, linked loops, state history |
| Switch health into results | Instruments › "Device health in results: Watch only" › **Settings and history** › Change (whole site or a unit) | Choices: Watch only · Use in results · Follow the site (units). Before 14 days of watching, tick "I confirm the shorter watch". Note. Every change is in History |
| See what health changes | Settings and history › Show, or the Overview's Device health card | "What health would change": per window, Applied or Would apply, filters for unit, loop, period |

Plan: run 2 weeks in **Watch only**, review "What health would change" with the SME, then switch unit by unit.

### 3.6 Who may change what

| Action | Engineer (manage loops permission) | Admin / SuperAdmin | Without the permission |
|---|---|---|---|
| Normal mode, Normal mode required, Loop class | Yes | Yes | Change disabled ("Needs the cpm.manage permission") |
| Add or change a structure | Waits for a second person | Saved at once (when ready) | Disabled |
| Confirm / Reject a structure | Not one they proposed or last changed ("Another person must confirm it") | Yes, alone | Disabled |
| End a structure | Yes, alone | Yes | Disabled |
| Import device list, link devices | No ("Only an administrator can link devices") | Yes | No |
| Device health in results | No ("Only an Admin or SuperAdmin can change this") | Yes | No |
| Settings per role (Gate Configuration) | Read only, needs Gate Configuration access | Read only | — |

---

## 4. Which page shows what

Nothing was moved or removed on any page; these items were added. A page shows a part only where the loop or the scope
has it.

| Page | Single loop | Cascade member | Ratio / split range / override / feedforward member |
|---|---|---|---|
| **Every loop page** (header) | — | Type · role, "with <partner>" (opens the partner on the same page), the cascade state chip | Kind · role, partner links, a chip: "Selected 82 %", "Valve B: stuck", "Ratio error high", "Feedforward 42 % of the output", "Not selected" (muted) |
| **Overview** | — | "Cascade open" card (only when the scope has a measured cascade). "N counted on the partner loop" in the monitored line | — |
| Overview (devices) | "Device health" card: loops whose result device health changed, or would change, in the last 24 h (only when a loop in scope has a linked device) | Same | Same |
| **KPI drill-down** (click a KPI card) | Windows with not-usable PV time no longer feed the time figures (auto, manual, normal mode, at a limit) | New KPIs Cascade open and Counted on partner loop. A **Cascade** column: role, partner, closed time, normal mode. "Counted on <loop>"; "waiting for the slave", "bypassed (master drives the valve)", "not controlling" | A **Structure** column: kind · role, the other loops, the state chip |
| **Performance** | — | Role and normal mode under the name ("Cascade slave · Normal mode Cascade"). Role filter (Any role / Single loop / Cascade master / Cascade slave). "Counted on <partner>": own Result band, out of "Needs attention" | Role filter adds Ratio loop / Split-range controller / Competing loop (override) / Corrected loop (feedforward) |
| **Loop Explorer › Summary** | Normal mode card tooltip: required, known and unknown time, time per mode. "Weighted by time" note for irregular data. Short windows with not-usable PV time are left out of the loop's KPI figures | Master: the OP travel card reads **"Slave demand movement"** | — |
| **Loop Explorer › Relationships** | — | **Pair** block: both loops with role and normal mode, who leads, "Last 24 h" cascade state band | A block named by its kind: every member, ratio sources and error, time per side and crossings, one line per valve, selected share, feedforward share and effort |
| **Loop Explorer › Signals** | **Device** line under PV / VP: NE107 code and word, "No comm", "Not checked" | Same | Same |
| **Calculations** | Figures not calculated show **"—"** with the reason in the tooltip; "Not supported yet" for an unsupported loop class | Category **Pair measures**: Cascade closed, Link check, Slave follows, Speed ratio (with method), Slave at a limit, Cycles, Who leads, Slave valve follows, Slave valve shape, usable time and time left out | Pair measures stay cascade-only |
| **Investigation** | — | Cause line "In the cascade: …", naming the loop; "Not decided — possible causes: …"; "Also: …" for a second, separate issue; every loop with an instrument fault | Structure reasons in words |
| **Evidence Workbench** | "—" and "Not supported yet" as in Calculations | Checks that do not apply: **"Not applicable for this role"** | Same, with the kind's reason; "Not checked: not selected long enough", "Not checked: the feedforward moved", "Not checked: both valves worked in the window" |
| **Window Inspector** | Devices band; **PV left out** band | Cascade block: state band and shares ("Of the window: …"), closed-time words, the partner's finding for the same window, "Partner signals" link to Trend | The window's structure figures |
| **Evidence Replay** | States band (devices); PV left out | The partner's trend under the loop's trend with the same cursor; States band (cascade + devices) | — |
| **Historical** | One lane per linked device; **PV left out** lane | Cascade lane | — |
| **Trend** | — | "Add <partner> signals" adds the partner's PV / SP / OP as dotted pens | — |
| **System Response** | Health reasons: "PV transmitter in function check (<tag>)", "PV measurement not usable". No new event on a "Not supported yet" loop; an open one closes as "Loop not supported yet" | **Model pair** card (inner and outer model, speed ratio or why not). Event "Set-point step from the master"; reason "Cascade opened" | A block under each event: kind, role, valve side, selected share, feedforward moved or steady. Reasons "Crossed the split point", "At the split point", "Not selected", "The feedforward moved", "Both valves open together", "More than two valves" |
| **Loop Events** | Close reasons "Diagnosis corrected", "Device replaced", "Device taken out of service"; a valve episode closes as recovered only when the valve moved | "Cause <loop> · affects <loop>" under both loops; "Closed · Counted on <partner>"; "Linked to <loop>" (episode stays open when the finding moves to the partner) | — |
| **Loop Registry** | Loops tab: **Structure** column ("Single loop") and **Loop structure** filter | "Cascade · master with TIC10102", "! To confirm" | Same; on Structures, "Ready" or "! N missing" under a waiting row |
| **Gate Configuration** | — | **Settings per role** (read only), and a role line on the loop's own Gate Configuration page | — |

---

## 5. What the words mean

**Cascade states**

| Word | Meaning |
|---|---|
| Cascade closed | The slave follows the master's output as its set point |
| Cascade open | The slave runs on its own set point; the master waits |
| Slave in manual | The slave is in manual; the master waits |
| Master in manual | The slave follows the operator's value |
| Master not controlling / Slave not controlling | Initialization manual, tracking or out of service |
| Master drives the valve | Primary direct: the slave is bypassed |
| Set point from supervisory control | Slave in Remote cascade: set point from a computer, pair not judged (muted, not a fault) |
| Cascade state unknown | No recent data from one loop, or a mode word not in the list (tooltip: "Mode not recognised: …") |
| Closed too little to judge the pair | Closed < 90 % of the window, so no pair cause |

**Pair and structure findings**

| Word | Meaning |
|---|---|
| Counted on the partner loop | The pair's problem is counted once, on the other loop. Never poor, never excluded |
| Waiting for the slave · Bypassed (master drives the valve) · Not controlling | Why a cascade member was not judged in that window |
| Not decided — possible causes: … | The evidence does not single out one cause; candidates listed, each with its evidence in the tooltip |
| Not decided — slave at a limit or not following | An observation, not a cause (supply, demand, valve or tuning may explain it) |
| Demand does not match | The slave's set point does not match the master's output after the declared link bias and rate limit |
| Check link or scaling | Older wording of the same check |
| Valve shape seen, not confirmed | A shape alone; never "sticking" |
| Sticking confirmed by several checks | Several independent checks agree |
| Position feedback not usable — not a sticking valve | Bad valve-position signal or unusable positioner: an instrument issue, not stiction |
| Position not confirmed for this valve | Split range: "Valve position measures" is not set |
| Capacity limited at the split | A valve set unavailable limits the output |
| Both valves open together | Split-range overlap, a state of its own (no blame per valve) |
| Taken out of the split | Valve set "Available: No" |
| The selector switches too often | Override selector chatter (above 6 switches per hour) |
| Not selected: judged while selected | Override: the other controller was selected most of the window. Not a fault |
| Ratio basis not set | No ratio basis or bias: no ratio error judged; the loop's own tracking still counts |
| Not judged: wild flow very low / reversed | Ratio not judged in that time |
| Signals missing / Not set up: judged as a single loop | The structure's extra signals did not arrive, or are not set up |
| Not enough data to judge this structure | Signals or settings the structure needs did not arrive |
| Slave demand movement | A cascade master's output travel: the demand it sends, not valve movement |
| Speed ratio: Good / Acceptable / Too close / Not resolvable | ≥ 4 good (≥ 10 preferred), 3–4 acceptable, ≤ 3 too close |
| From the response models / Estimated from the integral times | How the speed ratio was made. An estimate from integral times is an indication only and cannot confirm a cause |

**Health and calculation words**

| Word | Meaning |
|---|---|
| Not usable | Device failure or bad measurement: the time is left out. Never worded "failed transmitter" |
| Function check | Calibration, test or simulation (NE107 C): left out like "not usable", no model learning |
| PV left out | The band of PV time left out of the calculations; tooltip names the device and its exact PRM text |
| Changes only | The device reports only when its state changes, so a long time since its last report is not "stale" |
| No comm | No message from the device; the last real state is kept beside the mark |
| Not checked | The device never reported, or no device is linked. Never healthy |
| from file | State taken from the device list file; no live message yet |
| Simulation not verified | The DCS does not send its simulation flag yet |
| Watch only / Use in results | Device health shown and recorded / device health changes results |
| Would apply / Applied | On "What health would change" |
| — | Not calculated; the tooltip says why (Not applicable, Input not usable, Not enough data, Context not known, Not enough movement) |
| Not supported yet | The loop's class or cascade depth is not built in this release |
| Not applicable for this role | The check does not fit the loop's role in its structure |
| Weighted by time | Values arrive irregularly, so each holds until the next one |

**Episode close reasons**: "Recovered" (a fault-free result; for a valve, one in which the valve moved) · "Diagnosis
corrected" (a later check showed the finding did not apply) · "Device replaced" · "Device taken out of service" ·
"Closed · Counted on <partner>". The last three are never recoveries.

---

## 6. Waiting for plant data, and what comes later

Nothing waits on these to ship. Until each arrives, the app shows the reduced result below, never a guess.

| # | Needed from the plant / DCS | Meanwhile the app |
|---|---|---|
| D01 | Compound-mode meanings from the licensed CENTUM function-block manual | Keeps its current order for compound modes; any word not in its list = "Cascade state unknown" |
| D02 | Whether the gateway can send Remote cascade, Primary direct, Tracking, O/S | Sees only Automatic, Manual, Cascade, Initialization manual; those other states never appear |
| D03 | Confirm cascades C1–C4 | Judges the loops as single loops until the structures are created and confirmed |
| D04 | Where the 14 slaves without a master get their set point (ratio block, APC) | Judges them as single loops with normal mode Cascade; no pair; ratio only once confirmed |
| D05 | Split points, valve B position tag, availability, overlap / gap for the split loops | Judges the controller on its whole output ("Split points not entered" / "Not set up") |
| D06 | Which valve TIC10102's valve position measures | "Valve position measures: Not confirmed": that position is not used |
| D07 | Ratio feeds: ratio and bias source, basis, units, low-flow limit | "Ratio basis not set": no ratio error |
| D08 | Override: the "selected" signal | Controller checks not available ("Not checked: the selector's choice is not known") |
| D09 | Feedforward: the feedforward term and its on / off flag | Nothing to judge (no feedforward found in the list) |
| D10 | Which loops must be in cascade, and when | "Normal mode required: Not set": time in each mode without a verdict; no "Cascade open" count |
| D11 | Which DCS status marks simulation / function check on a PV | Health results say "Simulation not verified" |
| D12 | PRM heartbeat / restart marker | Treats PRM as changes-only: an unchanged state is not stale |
| D13 | Positioner fallback configuration | Positioner health from PRM only; unusable position = feedback fault, never "stuck" |
| D14 | Speed method (ours to document) | Speed ratio from integral times is an indication only; "not following" uses the control error, as no set-point-to-PV slave model exists yet |

**Deferred to a later release (owner, 19 Dec): #42 voted / median / compensated measurement calculation.** This release
only marks such loops "Not supported yet" (section 3.3). The real calculation (source rejection, remaining-source rule,
compensation formula) comes once the plant names the loops and their configured algorithm.

**Expect after go-live**

| What | Why |
|---|---|
| Suspected / confirmed findings rebuild over about 24 h | Repeats now count only separate (non-overlapping) 12 h windows |
| One longer KPI pass the first day | The kept KPI days are recalculated once under the new rules |
| Most cascades first show speed ratio "Not resolvable: No slave model yet / No master model yet" | Models come from set-point steps; the integral-time estimate is used meanwhile |
| Split loops lose own-valve-position evidence until "Valve position measures" is set | One position is never used for two valves |
| Watch only now leaves out PV time in F or C on linked loops | Bad or tested measurements are never used, whatever the switch says |

---

## 7. First-day checklist for the plant loops

Source: the plant loop list of 18 Dec 2026 (158 rows, [plant-loop-structure-list.tsv](plant-loop-structure-list.tsv)).
Pairs are proposals for the DCS engineer to confirm ([plant-loop-structure-review.md](plant-loop-structure-review.md)).

| Template | Rows | What to configure |
|---|---|---|
| Standalone | 111 | Nothing new is required. Optional: Normal mode (usually Automatic); Normal mode required once D10 is answered; link the PV device and the valve positioner. 13 rows are not loops (8 "Ramp active" flags SIC…RMP / _RAMP, manual loaders I_HIC20110A/B/C, tracking switches S-HIC51103_TSW, S-HIC51303_TSW): leave them out. Batch dosing FQIC loops, if registered: Loop class › Operation Batch / recipe (to confirm) |
| CAS master | 5 | LIC30101, TIC10101, TIC20601, TIC30304, TIC30309. Normal mode (as the DCS engineer says), then a Cascade structure per confirmed pair |
| CAS slave | 16 | Normal mode **Cascade**. The 4 proposed pairs: C1 TIC10101 → TIC10102, C2 TIC20601 → LIC20601, C3 LIC30101 → FIC30102, C4 TIC30309 → TIC30306 (TIC30304 has no slave found). The 14 slaves with no master (FIC10405, FIC10406, FIC10505, FIC10506, FIC10403, FIC10404, FIC10503, FIC10513, FIC10710, FIC50201, FIC60210, LIC20402, PIC30325, PIC30104) stay single loops; a Ratio structure only where the DCS engineer confirms a ratio block |
| CAS "??" | 1 | FIC60210SVSET: the block that writes FIC60210's set point, not a loop |
| SPLIT | 24 | 21 controllers: a Split range structure each, the controller as Controller, the split points (or the list of valves), "Valve position measures", the Valve B position signal. FIC30303_TSW, P_HIC40201, P_HIC40202 are not loops: leave them out |
| CAS-SPLIT | 1 | TIC10102: Normal mode Cascade; slave in C1 **and** controller of a Split range structure; "Valve position measures" after D06 |

**Order for each confirmed structure**

| Step | Where |
|---|---|
| 1. Normal mode on each member | Edit loop › Structure |
| 2. Normal mode required (when D10 is answered) | Edit loop › Structure › Change |
| 3. Extra signals (split, ratio, override, feedforward) mapped by the administrator, then declared | Edit loop › Signals › Structure signals |
| 4. Structure with its settings; check "Ready to confirm" | Loop Registry › Structures › Add structure |
| 5. Confirm (second person, or an Admin) | Structure page |
| 6. Resend to analysis on each member | Loop page |
| 7. Import the device list, link PV devices and positioners | Instruments, Edit loop › Signals |
| 8. Two weeks Watch only, then Use in results unit by unit | Instruments › Settings and history |
