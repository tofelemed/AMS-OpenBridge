# Loop types, modes and instrument health: the logic, for SME confirmation

**Purpose.** This note sets out the control logic the CPA application will follow when it judges loops that are not
standalone (cascade, ratio, split range, override, feedforward), and when it uses instrument health. It contains no
software detail. We ask the SME to confirm each statement, or correct it, using the checklist in section 6.

**Status (17 Dec 2026).** Standalone loops are judged today. Everything below is the proposed design; none of it is live.

---

## 1. How a loop is judged today (standalone)

```mermaid
flowchart LR
  SP[Set point] --> C[Controller]
  PV[Measurement PV] --> C
  C -->|Output OP| V[Valve]
  V --> P((Process))
  P --> PV
```

- Every loop is treated as **one controller driving one valve**.
- A loop is judged only while it is in its **normal mode (AUT)**. Time in MAN is reported as "not in automatic", not as a control fault.
- Each judging window looks at: the mode, set point behaviour, control error, controller effort, oscillation, valve behaviour
  (stiction / dead band / travel against output), response to set-point changes, and interaction with other loops.
- The result is one verdict per loop with its most likely cause.

This is correct for a standalone loop. It is **wrong for loops that are part of a structure**, as section 2 shows.

---

## 2. Loop structures and what changes for each

### 2.1 Cascade (master / slave)

```mermaid
flowchart LR
  MSP[Master SP] --> M[Master TIC]
  M -->|"master output = slave SP"| S[Slave FIC]
  S -->|slave output| V[Valve]
  V --> P((Process))
  P -->|flow| S
  P -->|temperature| M
```

- The **master** does not move a valve. Its output is the **set point of the slave**.
- The **slave** sees a set point that moves all the time. That is normal; it is not an operator change.
- Only the slave's output reaches a valve. A valve fault therefore belongs to the **slave**, and the master is only "affected".

**What the two modes together mean** (CENTUM mode words; meanings to be confirmed by the SME):

| Master mode | Slave mode | Cascade state | How we judge the master | How we judge the slave |
|---|---|---|---|---|
| AUT / CAS / RCAS | CAS / RCAS | **Closed** (normal) | yes | yes, as a loop that follows a moving set point |
| IMAN | AUT | **Open**: slave on its own set point | no: "waiting for slave" | as a standalone loop; flagged "not in normal mode" |
| IMAN | MAN | **Open** | no: "waiting for slave" | manual. **One problem, the slave's** |
| AUT (not IMAN) | AUT or MAN | **Open, unexpected** | no; ask to check the link, scaling or mode signal | as a standalone loop, or manual |
| MAN | CAS | **Master in manual** | manual | yes, follows the operator's value |
| any | PRD | **Primary direct**: the master drives the valve itself | as a valve loop | no, it is bypassed |
| any | IMAN / TRK / O/S | **Slave not controlling** | no: "waiting for slave" | no, with the reason |
| any | no data | **Unknown** | no pair claim | no pair claim |

Further rules:

- **Normal mode is per loop.** For a slave the normal mode is **CAS**, not AUT. "Time in normal mode" is measured against each loop's own normal mode.
- MAN together with a bad PV is an **instrument event** (the DCS drops the loop to MAN), not an operator choice.
- "Slave SP equals master output" does **not** prove the cascade is closed (it is also true while the slave initialises).
  The **modes decide** the state. The match is only used to check that the link and its scaling are right.

**What we measure for a pair** (defaults for the SME to approve):

| Measure | Meaning | Proposed default |
|---|---|---|
| Cascade closed | share of time both loops are in a closed state | 95 % target, as for normal mode |
| Link check | slave SP against the scaled master output while closed | more than 1 % of span apart = "check link or scaling" |
| Slave follows | how often slave PV is far from its moving SP, and how late it follows | more than 3 % of range = "not following" |
| Speed ratio | how much slower the master is than the slave | 4 or more good, 10 preferred, 3 or less poor |
| Slave limited | slave output or SP at its limit while closed | from the declared ranges |
| Who leads | which loop's movement comes first when both cycle | needs enough data; otherwise "not decided" |

**Who is the cause** (the first rule that fits is used):

1. Master or slave measurement not valid → **instrument**. No control claim.
2. Cascade not closed → no pair cause; only the state is shown.
3. Valve evidence on the slave (output against valve position, or valve shape while its SP is quiet) → **slave valve**; master "affected".
4. Slave also cycles in periods when it ran in AUT with a fixed SP → **slave**.
5. Slave at a limit, or not following → **slave capacity or tuning**; the master's error is the result.
6. Speed ratio 3 or less → **the two loops are too close in speed** (structure problem).
7. Slave follows well, both cycle with the same period → **master tuning, or an outside disturbance**.
8. Otherwise → **not decided**: counted once, both loops shown.

A moving set point is not proof that the slave valve is fine; sticking valves do occur in slaves. Rule 3 therefore needs its own evidence.

### 2.2 Other structures

| Structure | What is normal | What we must never report | Extra signals needed |
|---|---|---|---|
| **Ratio** | slave in CAS; SP = ratio × wild flow | "set point changed by operator"; ratio error at very low wild flow | wild flow, ratio set point |
| **Split range** | one output drives two valves; the gain differs on each side | one valve verdict for the whole output; "at limit" at the split point | position of valve B, split points, valve action |
| **Override / selector** | the loop not selected shows error and its output tracks the other | any tuning, oscillation or valve finding while not selected; "manual" | which controller is selected |
| **Feedforward** | output moves on purpose with the feedforward signal | "excessive effort" caused by the feedforward part | feedforward signal, on / off |

### 2.3 Which checks apply to which role

**Off** = not applicable: the check is not shown as passed or failed, and it does not affect the verdict.

| Check | Cascade master | Cascade slave | Ratio slave | Split range | Override | Feedforward |
|---|---|---|---|---|---|---|
| Mode | IMAN = waiting for slave | normal = CAS | normal = CAS | as today | selected / not selected | as today |
| Set point behaviour | as today | **Off** (SP moves by design) | **Off** | as today | as today | as today |
| Operating region / limits | the slave's SP range | as today | as today | per valve, split point not a limit | not a fault when not selected | as today |
| Control error | only while closed | how well it follows | follows + ratio error | as today | only while selected | as today |
| Controller effort | "demand" on the slave, not valve wear | minus the SP-driven part | same | per valve | only while selected | minus the feedforward part |
| Oscillation | + who is the cause | + control error | same | + split-point flag | only while selected | + source |
| Valve shape / stiction | **Off** (no valve) | only while SP is quiet | same | per valve | only while selected | only while feedforward is quiet |
| Response to SP changes | outer model | inner model | inner model | one model per side | only while selected | feedforward as an input |
| Interaction | directed pair, not just "a neighbour" | same | wild-flow link | sibling valve | sibling controller | disturbance link |
| Verdict | new causes; **one problem per pair** | same | same | same | same | same |

### 2.4 How the results are counted

- **One problem on a pair is counted once** on the Overview and in KPIs, with a cause loop and an affected loop.
- KPI "in normal mode" uses each loop's own normal mode (slave = CAS).
- A new KPI, **"Cascade open"**: the share of time a cascade that should be closed was open.

---

## 3. How we apply it in the app (logical order)

```mermaid
flowchart TB
  A[1. Plant declares the structure<br/>loop, kind, master, slave, normal mode, what the output drives] --> B
  B[2. Every sample carries both loops' modes] --> C
  C[3. Each window: decide the cascade state<br/>closed / open / master manual / primary direct / unknown] --> D
  D[4. Apply only the checks that fit each role] --> E
  E[5. Cause rules decide which loop owns the problem] --> F
  F[6. Count once, show both loops with a link to each other]
```

| Phase | What the plant will see | Needs from the plant |
|---|---|---|
| 0 Inputs | nothing yet | list of cascade / ratio loops, all mode codes, output ranges |
| 1 Repairs | fewer false findings on any loop that has a partner | nothing |
| **2 Cascade: say nothing wrong** | open cascade visible; no false valve or manual findings on masters and slaves; one problem per pair | structure list, mode codes |
| 3 Name the cause | "caused by the slave valve", "master tuning", "loops too close in speed" | loops that really run in CAS |
| 4 Tune the pair | inner / outer response, speed ratio | output ranges, faster samples |
| 5 Other structures | ratio, then split range, override, feedforward | the extra signals of section 2.2 |

Note: in the 30 days to 22 Nov no plant loop was seen running in CAS. The DCS engineer must first confirm which loops are cascades.

---

## 4. Instrument health

### 4.1 Why it matters

A control finding is only true if the **measurement** and the **valve feedback** are true. A failed transmitter can look
like an oscillating or badly tuned loop. Instrument health lets CPA say "**the instrument, not the control**".

### 4.2 Which device matters for which loop

**One link = one loop signal + one field device + the period it was installed.** A replaced transmitter is a new link
from its installation date, so history stays correct.

```mermaid
flowchart LR
  FT[FT-10409<br/>flow transmitter] -->|PV| L[FIC10409]
  FV[FV-10409<br/>valve positioner] -->|valve position| L
  TT[TT-10302] -->|PV| L2[TIC10302]
  TT -->|PV| L3[second loop using the same transmitter]
```

| Loop | Devices that matter | Effect of a failed device |
|---|---|---|
| Standalone | PV transmitter; valve positioner | PV failed: no verdict. Positioner failed: no valve finding, PV figures stay |
| Cascade master | own PV; slave PV and slave valve | slave PV failed: master **limited**, no tuning or cause claim |
| Cascade slave | own PV, own valve; master PV | master PV failed: the slave's SP is not trusted (note only) |
| Ratio | controlled flow, wild flow | wild flow failed: ratio figures off |
| Split range | PV, valve A, valve B | per valve |
| Override | every PV that can be selected | only the selected one counts |
| Feedforward | PV, feedforward transmitter | feedforward claims off |
| 2-out-of-3 / median | three transmitters | 1 bad = limited, 2 bad = not valid |
| Compensated flow | pressure / temperature transmitter | limited |

### 4.3 What each device state does (NAMUR NE107)

| Device state | On a PV transmitter | On a valve positioner |
|---|---|---|
| **F** Failure, or measurement not valid | window has no verdict; cause "instrument" | no valve finding; PV figures stay |
| **C** Function check (calibration, simulation) | limited while it lasts; not used to learn models | limited |
| **S** Out of specification | limited, named on the result | limited |
| **M** Maintenance required | note only, never blocks | note only |
| Stale / unknown / source offline | limited; **never shown as healthy** | same |
| No device linked | "not checked"; **never shown as healthy** | same |

Principles:

- A transmitter fault can **explain** PV behaviour; it never **confirms** a valve fault.
- A fault on a variable the loop does not use (for example a second output of the device) does not affect the loop.
- No arithmetic on flags: a state limits or blocks a check; it never adds or subtracts score.
- At go-live, health runs **2 weeks in watch-only** (shown, not used), then is switched on unit by unit.

---

## 5. Where the health data comes from: Kafka or MQTT

### 5.1 The two options

```mermaid
flowchart LR
  subgraph A["Option A: Instrumental writes to Kafka"]
    I1[Instrumental] -->|new Kafka producer service| K1[(Shared Kafka topic)]
    K1 --> C1[CPA]
  end
  subgraph B["Option B (recommended): Instrumental publishes on MQTT"]
    I2[Instrumental] -->|MQTT publish| M2[Plant MQTT broker]
    D2[DCS PV-status bridge<br/>or any other source] -->|same topic format| M2
    M2 --> C2[CPA]
  end
```

| | A: Instrumental → Kafka | **B: Instrumental → MQTT (recommended)** |
|---|---|---|
| Work on the Instrumental side | a Kafka producer service, Kafka credentials, schema handling | an MQTT publish, the normal way edge data already moves at the plant |
| Coupling | CPA depends on Instrumental's services and release cycle; a change there can stop CPA's input | loose: CPA depends only on an agreed **message format**, not on Instrumental's internals |
| Other sources | each new source needs its own Kafka service | anything that can publish MQTT can feed CPA (DCS status bridge, another vendor) |
| Current state after a restart | needs extra handling | **retained message**: CPA gets each device's last state at once |
| Source goes offline | must be inferred | **last-will message**: the broker announces OFFLINE automatically |
| Security | another client with write rights on the shared Kafka | broker users and topic rights; Instrumental can publish only its own topics |
| Fits what CPA already reads | no | yes: plant process values already reach CPA through MQTT |

**Recommendation: option B.** It keeps CPA independent of Instrumental. If Instrumental stops, CPA keeps calculating, and
health shows as "unknown / limited", never as healthy. CPA only **reads**. It never sends commands to Instrumental or the DCS,
and acknowledging a CPA finding never acknowledges a device alarm.

A quicker first source fits the same topic: the DCS **PV data status** (BAD, IOP, NCOM, CAL ...) sent beside each PV,
converted by a small bridge. It gives "measurement valid / not valid" only, with no valve health or early warnings. Instrumental adds those later.

### 5.2 Topics

| Topic | Kept by the broker (retained) | Content |
|---|---|---|
| `traverse/instrumental/v1/{tenant}/{site}/devices/{device_id}/state` | yes | the full current state of one device |
| `traverse/instrumental/v1/{tenant}/{site}/devices/{device_id}/events` | no | each change, with the full new state |
| `traverse/instrumental/v1/{tenant}/{site}/sources/{source_id}/availability` | yes | ONLINE / OFFLINE / DEGRADED (OFFLINE sent by last-will) |

### 5.3 The payload we expect (device state, shortened example)

```json
{
  "schema_version": "1.0",
  "message_kind": "STATE_SNAPSHOT",
  "observation_id": "6f1c0c1e-2b8e-4a51-9d7a-0e4f2a1b9c33",
  "tenant_id": "marun",
  "site_id": "hdpe",
  "producer_id": "instrumental-marun",
  "producer_epoch": 3,
  "sequence": 1842,
  "source_id": "prm-server-01",
  "device_id": "DEV-FT10409",
  "installation_id": "INST-2024-0117",
  "observed_at": "2026-12-17T08:14:05Z",
  "verified_at": "2026-12-17T08:15:00Z",
  "published_at": "2026-12-17T08:15:01Z",
  "state_revision": 57,
  "state_complete": true,
  "verification_kind": "DEVICE_DIRECT",
  "scan_interval_s": 60,
  "state": {
    "active_flags": ["S"],
    "native_status": "Out of specification",
    "collection_state": "VERIFIED",
    "measurement_impact": "DEGRADED",
    "diagnostics": [
      {
        "diagnostic_id": "DEV-FT10409-0093",
        "native_code": "SENSOR_DRIFT",
        "message": "Sensor drift beyond limit",
        "flags": ["S"],
        "affected_variable_ids": ["PV"],
        "measurement_impact": "DEGRADED",
        "first_observed_at": "2026-12-17T08:14:05Z",
        "cause": "Sensor ageing",
        "remedy": "Recalibrate",
        "source_record_ref": "prm:FT10409:0093"
      }
    ]
  }
}
```

What the fields mean, in plain words:

| Field | Meaning | Why CPA needs it |
|---|---|---|
| `device_id` (+ `installation_id`) | the physical device, not the tag | the link to the loop; a replaced device gets a new id |
| `observed_at` | when the state changed at the device | places the state in the right judging window |
| `verified_at` | when the device was last actually read, even if nothing changed | proves the state is fresh; without it the state is "unknown" |
| `scan_interval_s` | how often the device is read | after about 3 missed scans the state becomes "stale" |
| `sequence`, `producer_epoch` | message counter and restart counter of the publisher | detects lost messages and publisher restarts |
| `state_complete` | the publisher checked every diagnostic | only a complete state with no flags means "no active diagnostic" |
| `active_flags` | NE107 F / C / S / M, all active ones (never only the worst) | drives the effects in 4.3 |
| `measurement_impact` | VALID / INVALID / DEGRADED / UNKNOWN | stated by the source; CPA never guesses it from a priority |
| `affected_variable_ids` | which device outputs the diagnostic affects (empty = the whole device) | a fault on an unused output does not hit the loop |
| `cause`, `remedy`, `source_record_ref` | plain text, and a reference back to the device record | shown to the user next to the finding |

The **event** message is the same, plus what changed (raised / updated / cleared / resync / late correction).
The **availability** message carries the source, its status and the time.
Instrumental does **not** need to know CPA's loop names: CPA's own link table maps device → loop signal.

---

## 6. Confirmation checklist for the SME

Please mark each line **Agree**, **Disagree** or **Comment**.

| # | Statement | SME |
|---|---|---|
| L1 | A cascade's state is decided by the two modes (table 2.1), not by "slave SP equals master output" | |
| L2 | The CENTUM mode meanings in table 2.1 (CAS, RCAS, IMAN, PRD, TRK, O/S) are correct | |
| L3 | Normal mode is per loop; for a slave it is CAS | |
| L4 | A master has no valve: valve checks are off on a master | |
| L5 | A slave's moving SP is not an operator change: set-point checks are off on a slave | |
| L6 | While a cascade is open, no pair cause is claimed and the master is "waiting for slave" | |
| L7 | The cause rules in 2.1 and their order are right | |
| L8 | The pair defaults (95 % closed, 1 % link, 3 % follow, speed ratio 4 / 10 / 3) are acceptable | |
| L9 | One problem on a pair is counted once, with a cause loop and an affected loop | |
| L10 | The "never report" lines for ratio, split range, override and feedforward (2.2) are right | |
| L11 | The role table in 2.3 is right | |
| L12 | Order of work: cascade, then ratio, then the others when their extra signals exist | |
| H1 | One link = loop signal + device + installation period; a replaced device is a new link | |
| H2 | The device-per-loop table in 4.2 is right | |
| H3 | The effects of F / C / S / M in 4.3 are right (calibration limits, does not exclude) | |
| H4 | Stale, unknown or unlinked is never shown as healthy | |
| H5 | 2 weeks watch-only, then switch on unit by unit | |
| H6 | Health arrives over MQTT in the agreed format (option B), not directly from Instrumental into Kafka | |
| H7 | The DCS PV data status is an acceptable first source until Instrumental publishes | |
| H8 | The payload fields in 5.3 are what Instrumental can provide | |

**Inputs we also need:** the list of cascade / ratio loops (master, slave, what the output drives); all mode codes the
gateway sends and what is sent while a cascade is open; the output range of each master; the device list with one row per
device and loop signal; and which DCS status words arrive with a bad PV.
