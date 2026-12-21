# Loop types and instrument health: what we need from the DCS engineer and the SME

Marun plant, CENTUM. None of this blocks the release. Until an item is answered, CPA shows the loop as "pending" or "not
supported" and never guesses. Priority 1 = needed to switch the feature on for real plant loops.

Loop list: **MPC-HD-RegulatoryLoopList-CPA-R04.xlsx** (sent with this sheet). Sheet *All Loops* (158 loops) is the list CPA
uses today; every loop named below is from it. Sheets *Critical-Sohrab* and *Crtical-Anser* are answered in section 5.

## 1. New values to send from the DCS

| # | Value | For which loops | Why | Priority |
|---|---|---|---|---|
| 1.1 | Valve B position | Split-range loops (list in 2.3) | Each valve is checked on its own (sticking, saturation) | 1 |
| 1.2 | Mode codes RCAS, PRD, TRK and O/S | All loops (today only 1 AUT, 2 MAN, 3 CAS, 4 IMAN arrive) | Supervisory set points and tracking loops are invisible without them | 2 |
| 1.3 | Wild flow and ratio set point | The hydrogen and butene ratio feeds, if 2.2 says "ratio block" | Checks that the feed follows ratio x wild flow | 2 |
| 1.4 | Selected-controller flag | Any override (selector) loops: which are there? | The shared valve is judged once; the unselected controller is not blamed | 3 |
| 1.5 | Feedforward part of the output, and feedforward on/off | Any feedforward loops: which are there? | Effort is judged on the feedback part only | 3 |
| 1.6 | PV simulated / under function check status | All loops, if the DCS has it | Simulated time gets no KPI credit and teaches no model | 3 |

For each value: the DCS tag or item name, unit, and update rate.

## 2. Loop information

| # | What we need | Loops | Priority |
|---|---|---|---|
| 2.1 | Confirm the cascade pairs, master → slave: **C1** TIC10101 → TIC10102, **C2** TIC20601 → LIC20601, **C3** LIC30101 → FIC30102 (the list says Standalone), **C4** TIC30309 → TIC30306 (TIC30304 also listed as its master). Which loop does TIC30304 drive? | C1-C4, TIC30304 | 1 |
| 2.2 | Where does each "slave without master" get its set point: ratio block, analyser, APC, or operator? The block name is enough | FIC10405, FIC10406, FIC10505, FIC10506, FIC10403, FIC10404, FIC10503, FIC10513, FIC10710, FIC50201, FIC60210, LIC20402, PIC30325, PIC30104 | 1 |
| 2.3 | Split range: the split points (where valve A and valve B start and end), overlap or gap, bypass, and which valve the existing valve position belongs to. Is TIC10102's valve position valve A? | FIC30303, LIC10704, LIC30102, PIC80150, PIC10703, PIC10323, PIC10320, PIC10201C, PIC10201B, PIC10101, PIC40202, PIC40201, PIC30307, PIC30108, PIC30102, PIC20603, PIC20406, PIC20204, TIC10503, TIC10403, TIC10102, TIC50302 | 1 |
| 2.4 | Required mode: which loops must be in CAS (or AUT) and when (always, or except in named modes such as start-up) | All loops | 1 |
| 2.5 | Ratio feeds: ratio and bias source, mass or volume basis, units and densities, ratio limits, low wild-flow limit | The ratio feeds from 2.2 | 2 |
| 2.6 | Confirm these are not control loops: tracking switches FIC30303_TSW, S-HIC51103_TSW, S-HIC51303_TSW; ramp flags SIC2xxxxRMP / _RAMP; manual loaders I_HIC20110A/B/C, P_HIC40201, P_HIC40202; FIC60210SVSET (writes FIC60210's set point) | As listed | 2 |
| 2.7 | Loop list check: are these 34 CPA loops still in service? FIC00701, FIC30201-30203, FIC30303_WR, FIC30603, LIC80101, PIC10201A, PIC10407_2, PIC10411-10413, PIC10511-10513, PIC20203, PIC30601, PIC30611, PIC40102, PIC40108, PIC51309, PIC80142B, TIC00705, TIC20305, TIC20405, TIC30104, TIC30107, TIC30109, TIC30110, TIC30401, TIC30604, TIC31001-31003. Add these 13? FQIC10103, FQIC10104, FQIC10304, FQIC40302, FQIC50102C (batch dosing: when does a batch start and end?), IIC20101A/B/C, SIC20303, SIC20511, SIC20521, SIC20531, PIC50306, PIC60251 | As listed | 2 |
| 2.8 | Tag fixes in the plant list: FIC10303А and I_HIC20110в contain Cyrillic letters; unit "FIELD DEVICES HD" (PIC00551, PIC00521, PIC00605, PIC00609, PIC00620) is not a plant unit; no description for FIC30303, LIC50303, LIC30320, PIC30322, PIC30323, TIC30320, TIC30325 | As listed | 2 |
| 2.9 | Priority: align *All Loops* with the critical sheets. Example: Sohrab ranks reactor temperature A, but TIC10403 / TIC10503 are C in *All Loops*. CPA uses one priority per loop | All loops, section 5 | 1 |
| 2.10 | Ranges: LRV / URV / unit for IIC20101A, IIC20101B, IIC20101C (empty in *Crtical-Anser*), and the unit name for PIC00605 | As listed | 2 |
| 2.11 | Voted (2 of 3), median or compensated PVs: which loops, and the configured algorithm (rejection tests, fallback, compensation formula) | Any | Next release |

## 3. Instrument health (PRM and the Instrumental export)

| # | What we need | Priority |
|---|---|---|
| 3.1 | PRM patrol schedule (how often each device is checked) | 1 |
| 3.2 | Can the exporter send a heartbeat each export cycle, and a periodic full snapshot of all devices? Today it sends changes only, so a silent device looks the same as a healthy one | 1 |
| 3.3 | The `device_type_code` values used in the export | 2 |
| 3.4 | Time zone of `last_health_update`, and the exact health words used | 2 |
| 3.5 | PRM codes 20 and 40: is the exporter's NE107 letter always right for them? | 2 |
| 3.6 | Only "Patrol Result" events, or every event type? | 2 |
| 3.7 | Which positioners have a travel-sensor fallback, and what do they report when they fall back? | 3 |

## 4. SME confirmations (method)

| # | Question | Today |
|---|---|---|
| 4.1 | CENTUM mode order: where do RCAS and ROUT stand against MAN / AUT / CAS? | O/S > IMAN > TRK > MAN > AUT > CAS > PRD > RCAS > ROUT |
| 4.2 | Cascade speed ratio: accept "same-kind identified models only, and a lower bound when the slave is faster than the 5 s samples"? | As described |
| 4.3 | "Master output swing" threshold: 10 percentage points per cycle? | 10 |
| 4.4 | Should a sticking slave valve be found when the slave has no valve position reading? | Only "valve suspected", never the cause |

## 5. Critical loops (sheets *Critical-Sohrab* and *Crtical-Anser*)

*Critical-Sohrab* names functions, not loops. Our reading of *All Loops* is below: please confirm or correct the loop numbers
and, for a cascade, the master and the slave. "Not in the list" = add it to *All Loops* or say which loop does it.

| Priority | Function | Loops in *All Loops* (our reading) |
|---|---|---|
| A | Reactor temperature | TIC10403 (50R-1021), TIC10503 (50R-1022), TIC10603 (50R-1023); split range, priority C in the list |
| A | Reactor pressure | Not in the list. FIC10513 (waste gas 50R-1022) is a cascade slave: is its master the reactor pressure controller? |
| A | Hydrogen flow | FIC10405, FIC10406 (50R-1021); FIC10505, FIC10506 (50R-1022) |
| A | Hydrogen / ethylene ratio | Not in the list: the master of the hydrogen loops above? (question 2.2) |
| A | Catalyst feed | FIC10301, FIC10302 |
| A | Co-catalyst feed | FIC10303А, FIC10303B (activator) |
| A | Comonomer flow | FIC10403, FIC10404 (50R-1021); FIC10503, FIC10504 (50R-1022) (butene) |
| A | Comonomer / ethylene ratio | Not in the list: the master of the butene loops above? (question 2.2) |
| A | Ethylene feed | FIC10409 (50R-1021), FIC10509 (50R-1022) |
| A | Production rate | Not in the list |
| B | Recycle gas flow, recycle gas temperature | Not in the list |
| B | Reactor cooling water temperature, flow | Not in the list |
| B | Flash tank pressure, level | PIC10703 (50D-1021)? Level: not in the list |
| B | Degassing vessel pressure, level | PIC20204, LIC20202 (50D-2011)? |
| B | Extruder melt temperature | Not in the list (TIC51406 heating medium, TIC51402 cooling water are D) |
| B | Extruder melt pressure | PIC51208 (polymer pressure)? |

*Crtical-Anser*: all 13 loops are in *All Loops* with the same priority. We will check its ranges and units against the ones CPA holds; only
question 2.10 is open.

