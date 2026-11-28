# Data-gap backfill: the lab drill

How we test backfill in the lab as it will happen at the plant: the live link drops, the OT side keeps recording, and we
fill the hole from the OT side.

## The idea: one simulator, two outputs, the same values

At the plant, the DCS feeds both the live MQTT path and the OT historian (IoTDB). In the lab, one **OT twin** process
plays the DCS:

```
                  ┌──► MQTT (lab broker, port 1886, topic OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item})
  OT twin ────────┤        └─► ingestion ─► Kafka ─► Flink ─► cplm-api        (our live path)
  (loop models)   └──► lab IoTDB test DB  root.otsim.cpa.<Unit>.<Loop>.<PARAM>   (stands in for the plant OT IoTDB)
```

- **Same values both ways.** Each value is a function of seed, loop and time, so history written for the past and a
  live run started later join without a jump.
- **Plant format.** PV every ~1.5 s with the plant's 4-6 s jitter. SP, OP and MODE are stored on change. MODE is a
  number. There is no quality. Timestamps are in ms.
- **Realistic loops.**
  - Flow, pressure, temperature and level behave differently (fast, medium, slow with dead time, integrating).
  - Operators move setpoints and switch AUTO/MAN/CAS.
  - A few loops misbehave: oscillating, sluggish, a sticky valve, a frozen sensor.
- **Controls.**
  - `cut`: stop the MQTT output for some loops or all of them. The OT output keeps going.
  - `restore`.
  - `buffer`: keep the cut messages and flush them on restore with their original times, like a gateway's
    store-and-forward.
  - `ot-hole`: the OT side misses a part as well.
- **OT source in the lab.** Add an IoTDB data source on the Data sources screen:
  - path `root.otsim.cpa.**.{loop}` (the lab OT user may read only `root.otsim`; at the plant it is `root.traverse.ua.cpa.**.{loop}`);
  - value and quality fields empty;
  - ms;
  - Quality when missing = GOOD.

These are the plant settings. Only the address and the root differ.

## Drills (run in this order)

| # | What we do | What must happen | Plan scenario |
|---|---|---|---|
| D0 | Start the twin live for the drill loops. Write the OT history for the lab's own 2-day downtime. | Live values flow; the OT DB holds the downtime | setup |
| D1 | **Past gap.** Manual backfill of the 2-day downtime from the Backfill panel | Historian filled hour by hour to the OT count; 12 h / 24 h windows of those days recalculated; 2 plant days of KPIs stored again; run DONE | S3, S4 |
| D2 | **Live cut.** Cut all drill loops for 90 min, then restore | The gap appears on Pipeline Health; the automatic backfill (lab only) loads it once the OT side is ready; windows that showed "Not enough data" now show a real result, with a revision kept; gate dialog says "Recalculated" | S1, S17 |
| D3 | **Gateway replay.** Cut for 60 min in `buffer` mode, then restore with live resuming first and the old messages flushed behind it | The old messages go to the backfill path, never the live topic; the late run loads after 10 quiet minutes and recalculates | S16 |
| D3b | **In-order replay** (observation only). Cut 60 min in `buffer` mode; on restore flush the old messages first, in time order, before live resumes | Recorded, not pass/fail: an in-order flush passes the per-signal late check and goes live (the deferred case in prod_decision rule 9); note whether Flink keeps or drops them | S16 |
| D4 | **OT side incomplete.** Cut 150 min with a 90-min `ot-hole` in the middle; backfill; then write the missing 90 min to the OT DB and backfill again | First run: nothing invented, windows under 95 % stay "Not enough data". Second run: complete | S9, S10 |
| D5 | **One loop.** Cut one loop for 90 min while the others run | Only that loop is loaded and recalculated | S8 |
| D6 | **Restarts.** During a backfill, restart ingestion-service, then the Flink TaskManager during the recalculation | Resumes after its cursor, no duplicates; recalculation repeated with the same result | S12, S13 |
| D7 | **Link still down.** Start a backfill of an older range while a cut is still active | Historian and recalculation fill; no live marks fire from backfill data | S21 |
| D8 | **Equality** (after ≥ 12 h of clean live twin, best overnight). RECALCULATE_ALL over a period live processed completely | Every recalculated window equals the live one; a second run changes nothing | golden check on lab data |
| D9 | **Limits** (API, fast). Manual range > 7 days, > 13 days old, > 90 days, overlap with data we hold, ns timestamps, a bundle deployed inside the range | Manual > 7 days refused 400 (only automatic gaps split into queued runs) / historian only "too old" / refused 400 / only missing points / right times / two segments | S5, S6, S7, S11, S14, S15 |

**Every drill also checks:**
- nothing marked historical on the live topic;
- the Short and Response jobs are unaffected;
- no second live row for any window;
- the backfill counters on `/health`;
- free disk space.

**Why a 90-minute cut:** a window is "complete" at 95 % coverage. A 90-minute hole leaves a 12 h window at 87.5 % and a
24 h window at 93.75 %, so both visibly change from "Not enough data" to a result after the backfill. A 30-minute
hole would not show.

**Timing:**
- D0-D1: about 1 h.
- D2-D7: about 1.5-2 h each, real time. They run one after another, about 8 h in all.
- D8: overnight.
- D9: minutes.

**Lab-only settings:**
- automatic gap backfill switched on for D2 (at the plant it stays off until you sign decision A14);
- the twin's loops replace the old loop simulator while the drill runs.

**Results** go to `docs/next-release/data-gap-backfill-test-results.md`: one row per drill, pass or fail, with
evidence.
