# CENTUM mode logic used by CPA (instead of waiting for DCS inputs)

Owner decision 18 Dec 2026: use the **standard Yokogawa CENTUM VP block-mode logic** for structured loops. The DCS
engineer's lists stay welcome as confirmation, but no phase waits for them. Meanings follow the standard CENTUM
function-block behaviour; the site's licensed manuals remain the reference if a plant setting differs.

## 1. CENTUM block modes

| Mode | Meaning | CPA class | Counts as automatic |
|---|---|---|---|
| O/S | Out of service: the block does not run | OUT_OF_SERVICE | no |
| IMAN | Initialization manual: the output is held / initialised because the block below is not accepting it (for a cascade master: the slave is not in CAS) | INITIALIZATION_MANUAL | no |
| TRK | Tracking: the output follows a tracking signal | TRACKING | no |
| MAN | Manual: the operator sets the output | MANUAL | no |
| AUT | Automatic: the controller acts on its own (local) set point | AUTOMATIC | yes |
| CAS | Cascade: the set point comes from the block above (the master) | CASCADE | yes |
| PRD | Primary direct: the master's output passes straight through this block to the valve; this block does not control | PRIMARY_DIRECT | no |
| RCAS | Remote cascade: the set point comes from a computer / APC | REMOTE_CASCADE | yes |
| ROUT | Remote output: the output comes from a computer / APC | MANUAL (as today) | no |

**Compound modes.** CENTUM can show two modes at once, for example "IMAN (AUT)": the operator set AUT, but the block
actually runs in IMAN. The **actual** mode is the one that decides behaviour; the order of precedence is
O/S > IMAN > TRK > MAN > AUT > CAS > PRD > RCAS > ROUT (the first one present wins).

## 2. How a cascade behaves in CENTUM (standard)

```mermaid
stateDiagram-v2
  [*] --> Closed: slave in CAS
  Closed --> Open: slave leaves CAS (AUT, MAN, ...)
  Open --> Closed: operator puts slave back in CAS
  note right of Open: master drops to IMAN by itself and its output tracks the slave set point (bumpless return)
```

1. The master's output is wired to the slave's set point. The slave in **CAS** takes it; the cascade is **closed**.
2. When the slave leaves CAS (AUT, MAN, TRK, O/S), CENTUM puts the master into **IMAN automatically**, and the master's
   output tracks the slave's set point so the return is bumpless. The cascade is **open**.
3. When the slave returns to CAS, the master goes back to the mode it was set to (AUT or CAS).
4. With the slave in **PRD**, the master's output goes straight to the valve: the master is the only controller.
5. **Scaling standard:** the master's output range equals the slave's set-point range, which is the slave's PV range.
   So the master's output range is taken from the slave's registered PV range (DCS input 0.4 is not needed).

## 3. The rule CPA applies

**The slave's mode decides open or closed.** The master's mode only tells whether the master itself is in manual.
This is robust to how the gateway reports compound modes: if it sends the master's set mode (AUT) instead of the actual
IMAN, the slave's mode still gives the right answer.

| Slave mode | Master mode | Cascade state |
|---|---|---|
| CAS or RCAS | AUT, CAS or RCAS | **Closed** |
| CAS or RCAS | MAN | **Master in manual** (slave follows the operator's value) |
| CAS or RCAS | IMAN, TRK, O/S | **Master not controlling** |
| AUT | any (normally IMAN) | **Open**: slave on its own set point |
| MAN | any (normally IMAN) | **Open, slave in manual**: one problem, the slave's |
| PRD | any | **Primary direct**: master judged as a valve loop, slave not judged |
| IMAN, TRK, O/S | any | **Slave not controlling**: neither loop judged, reason shown |
| no data / unknown word | any | **Unknown**: no pair claim |

Normal mode by role: **slave = CAS**, master = its registered normal mode (AUT unless set otherwise).

## 4. Codes from the gateway

The gateway sends numbers, mapped to words in each data source's mode map (Data Sources page). Today: 1 AUT, 2 MAN,
3 CAS, 4 IMAN. This is enough for cascades: slave 3 = closed, slave 1 or 2 = open, master 4 = waiting for the slave.

If the gateway later sends other numbers, they are added to the mode map (no code change). A number that is not in the
map reads "unknown": no pair claim, never a false finding. The ingestion check already warns about unmapped values.

## 5. What still needs the plant

| Item | Why it cannot come from the standard | When it is needed |
|---|---|---|
| Which loops are cascades (master, slave) | plant design, not a standard. CPA can **suggest** pairs from data (a loop whose set point follows another loop's output) for an engineer to confirm | before structures are entered at the plant |
| Phase 5 extra signals (wild flow, valve B, selector, FF) | the gateway must publish them | Phase 5 go-live |
