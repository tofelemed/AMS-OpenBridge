# Plant loop list — structure review

Source: the plant loop list sent by the owner on 18 Dec 2026, 158 rows. The rows are saved in
[plant-loop-structure-list.tsv](plant-loop-structure-list.tsv). This list is plan item 0.2. It names
each loop's type and role, but not which loop drives which, so the pairs below are proposals for the
DCS engineer to confirm.

## 1. What the list says

| Template | Role | Rows |
|---|---|---|
| Standalone | — | 111 |
| SPLIT | — | 24 |
| CAS | Slave | 16 |
| CAS | Master | 5 |
| CAS | ?? | 1 (FIC60210SVSET) |
| CAS-SPLIT | Slave | 1 (TIC10102) |

There are 5 masters and 17 slaves. So at least 12 slaves take their setpoint from something that is
not in the list.

## 2. Proposed cascade pairs (to be confirmed)

| # | Master | Slave | Why we think so | Confidence |
|---|---|---|---|---|
| C1 | TIC10101 Temperature 50R-1011 | TIC10102 Heat system 50R-1011 (CAS-SPLIT) | Same vessel; the slave is the split heating/cooling loop | High |
| C2 | TIC20601 Cold hexane from 50E-2041 | LIC20601 Level 50E-2041 | Same chiller; temperature setting the refrigerant level is the usual design | High |
| C3 | LIC30101 Level 50D-3011 | FIC30102 MLL from 50D-3011 | Same drum, outflow. But the list marks FIC30102 Standalone | Medium |
| C4 | TIC30309 Level 50E-3021 | TIC30306 Level 50E-3021 | Same equipment; two masters (TIC30304, TIC30309) for one slave | Low |
| C5 | TIC30304 Manual control 50P-3021 | ? | No slave found in the list | — |

## 3. Slaves with no master in the list

FIC10405, FIC10406, FIC10505, FIC10506 (hydrogen), FIC10403, FIC10404, FIC10503 (butene),
FIC10513, FIC10710, FIC50201, FIC60210, LIC20402, PIC30325, PIC30104.

In an HDPE reactor, hydrogen and butene feeds normally get their setpoint from a ratio or analyser
block (H2/C2, C4/C2), not from another PID loop. CPA handles these without a master:

- **Normal mode = CAS.** The slave is judged as a single loop. "In CAS" counts as normal operation,
  and AUT or MAN counts as off-normal (the operator took the setpoint over).
- **No pair judgement** (closed or open, master-or-slave cause) until a master loop is known.

This needs no new data. The normal mode is set per loop in the Loop Registry (Phase 1, already built).

FIC60210SVSET ("Set SV from Homogenize") looks like the block that writes FIC60210's setpoint, not a
loop. We'll treat it as FIC60210's setpoint source until told otherwise.

## 4. Split range (24 loops + TIC10102)

Each one is a single controller whose output is split over two valves. CPA judges the controller as
usual. Checks per valve (stiction or saturation on valve B) need each valve's position signal
(Phase 5 signals). Until then the loop is marked "split range" and the valve checks use the
controller output only.

## 5. Rows that are not feedback loops

| Rows | What they are | Proposed handling |
|---|---|---|
| FIC30303_TSW, S-HIC51103_TSW, S-HIC51303_TSW | Tracking switches | Not loops; leave out |
| SIC20303RMP / _RAMP, SIC20511RMP / _RAMP, SIC20521RMP / _RAMP, SIC20531RMP / _RAMP (8) | "Ramp active" flags | Not loops; at most an "SP ramping" signal for SIC2xxxx later |
| I_HIC20110A/B/C, P_HIC40201, P_HIC40202 | Manual loaders (HIC, no measurement) | Not loops; leave out |
| FIC60210SVSET | Setpoint writer | See section 3 |

## 6. Compared with CPA's loop list

This compares the list with the repo's import file `scripts/fixtures/hdpe-all-loops.csv` (161 loops).
The plant's live registry changed on 16 Nov, so it still needs checking against the plant.

- **In the plant list, not in CPA (13 real controllers):** FQIC10103, FQIC10104, FQIC10304,
  FQIC40302, FQIC50102C (batch dosing), IIC20101A/B/C, SIC20303, SIC20511, SIC20521, SIC20531,
  PIC50306, PIC60251. Batch dosing (FQIC) loops stop at the end of each batch, so they would need a
  "batch" setting before their KPIs mean anything.
- **In CPA, not in the plant list (34):** FIC00701, FIC30201, FIC30202, FIC30203, FIC30303_WR,
  FIC30603, LIC80101, PIC10201A, PIC10407_2, PIC10411, PIC10412, PIC10413, PIC10511, PIC10512,
  PIC10513, PIC20203, PIC30601, PIC30611, PIC40102, PIC40108, PIC51309, PIC80142B, TIC00705,
  TIC20305, TIC20405, TIC30104, TIC30107, TIC30109, TIC30110, TIC30401, TIC30604, TIC31001,
  TIC31002, TIC31003.

## 7. Tag problems in the list

- `FIC10303А` uses a Cyrillic "А" (U+0410), and `I_HIC20110в` uses a Cyrillic "в" (U+0432). They
  look like FIC10303A and I_HIC20110B but won't match any tag. The plant import must replace them.
- Unit "FIELD DEVICES HD" (PIC00551, PIC00521, PIC00605, PIC00609, PIC00620) is not a plant unit.
- Seven rows have no description (FIC30303, LIC50303, LIC30320, PIC30322, PIC30323, TIC30320, TIC30325).

## 8. Questions for the DCS engineer (short)

1. Confirm C1–C4. For C3: is FIC30102 the slave of LIC30101 (the list says Standalone)?
2. What gives the setpoint to the 14 slaves in section 3: a ratio block, an analyser, or a loop?
   Only the name of the block is needed.
3. TIC30304: which loop does it drive?
4. Are the 34 CPA-only loops (section 6) still in service?
