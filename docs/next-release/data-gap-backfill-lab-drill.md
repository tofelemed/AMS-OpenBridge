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

**Harness rules from the first lab drills (task 6.1h):**
- **D1 KPI check.** After DONE the harness waits up to `Cpm:KpiDaily:SettleMinutes` + `Cpm:KpiDaily:IntervalMinutes` + 5 min
  (plant 60 + 60 + 5 = 125 min; fast 2 + 5 + 5 = 12 min; `--kpi-timeout-min` overrides). It judges only the plant days that
  ended before the run's DONE time, on cplm-api's plant clock (`Cpm:PlantTimeZone`, `Cpm:PlantDayStart`, read from the
  container, not midnight). Each such day must be stored again after DONE with no invalidation left. The plant day still
  running is INFO ("waits for its normal store"), never FAIL. A range with no ended plant day gives INCOMPLETE.
- **D1 re-check.** `run_drill.py --drill D1 --recheck <backfill-id>` judges an existing run again, starts nothing, and
  writes a row "re-check of run <id> (run started <time>)". D1 only; the live checks of the original drill are not repeated.
- **D9 overlap.** The window is the newest 3-h window ending at least 15 min ago, within 7 days, in which our historian
  already holds at least 98 % of the expected tuples for every drill loop. None gives INCOMPLETE ("precondition: no held
  window"), never FAIL. So D9's overlap case needs D1 first, or 3 h 15 min of live twin. `onOt > 0` stays the positive control.
- **D9 too old.** The OT history is written from the start of the tested hour's UTC day, so the SP and MODE seeds exist; the
  harness checks the seeds before it judges "historian filled" (no seed gives INCOMPLETE).
- **D9 ns case.** Without `--ns-source` the result is INFO ("not applicable in this lab: IoTDB timestamp precision is per
  instance and the lab IoTDB is ms; covered by unit tests OtHistorySourceTests and IotDbTimeGuardTests"). INFO does not block
  PASS. With `--ns-source` the case runs as before.
- **Gap register precondition.** Before the first cut of D2, D2+, D3, D3b, D4, D5, D6 and D7 the harness reads
  `GET /api/ingestion/gaps` and `/health` `gaps`. An OPEN source-wide row of the drill loops' live source, a
  `gaps.sourceWide` entry, or an OPEN, WAITING or LOADING row of a drill loop gives INCOMPLETE with the row ids and the
  command `POST /api/ingestion/gaps/{id}/dismiss`. The harness never dismisses anything itself: review the rows, dismiss
  them, run again.
- **Twin health.** An OT write failure the twin retried is INFO when every minute of the drill window holds an OT PV point
  for every drill loop (minutes inside a deliberate `ot-hole` excepted). FAIL only on an OT minute hole, the twin not
  running, or MQTT down.
- **Cut and restore times** are the times the twin applied them (`control-history.jsonl`, up to about 2 s after the command);
  a missing entry falls back to the command time and the evidence says so.
- **Drill loops** are only loops whose OT device node equals the loop id (`safe_node(loop) == loop`: no `DEMO-*`). The twin
  warns at start for each loop it writes under another node name ("ingestion cannot find it on the OT side").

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

## Fast profile (lab only, about 3.5 h)

The drills above are the `full` profile (plant timings, about 8 h). The `fast` profile proves the same things in about
3.5 h. It needs lab-only timing overrides: `scripts/otsim/drill-fast.override.yml`, applied to ingestion-service and
cplm-api (its header has the command and every key). Then run `ot_twin.py republish`.

The harness reads the values the running services use and prints them. Every results row records the profile and those
values. `--profile fast` refuses to start on services without the fast timings.

| Key | Plant | Fast | What it shortens |
|---|---|---|---|
| `Gaps:AutoEnabled` | false | true | automatic backfill (lab only) |
| `Gaps:OpenAfterMinutes` | 10 | 2 | silence before a gap opens |
| `Gaps:CheckEveryMinutes` | 15 | 1 | scheduler pass; OT ready = 95 % or unchanged over two checks |
| `LateRouting:QuietMinutes` | 10 | 2 | late run loaded after the quiet time |
| `LateRouting:FlushSeconds` | 60 | 10 | late samples published every N s |
| `Backfill:VerifyPollSeconds` | 10 | 5 | historian re-read while verifying |
| `Backfill:MaxSamplesPerSecond` | 5000 | 50 | slower loads, so D6 can restart ingestion mid-load |
| `Cplm:Backfill:PollSeconds` | 30 | 10 | recalculation monitor reads Flink every N s |
| `Cpm:KpiDaily:IntervalMinutes` | 60 | 5 | KPI daily pass |
| `Cpm:KpiDaily:SettleMinutes` | 60 | 2 | re-stored KPI day wait |

`Gaps:AutoStartShare` (0.95) and `Gaps:BackfillOpenGaps` (false) stay as they are. No setting changes these code
constants:
- a backfill range must end at least 10 minutes ago, for manual runs and for the automatic start of a closed gap, so
  every drill waits 10 minutes after its restore;
- the recalculation leaves a missing mark of the last 30 minutes to the live job;
- the gate marks come every 15 minutes.

**Fast drills:**

| # | Fast form |
|---|---|
| D2+ | **D2, D7 and D6 in one run, three result rows.** |
| | 1. A 10-min cut makes D7's older range. Its gaps are dismissed at once, so no automatic run can take that range: the scheduler joins only ready gaps of one source at most 1 h apart, and a dismissed gap is never ready. |
| | 2. One 80-min cut for D2. 72 min is the minimum for both the 12 h window and the 24 h window to fall below 95 %; 80 min leaves 8 min of margin (12 h: 88.9 %, 24 h: 94.4 %). |
| | 3. 40 min into that cut (every 12 h window over the cut is below 95 % by then), D7 backfills the older range by hand while the link is down. D6 restarts ingestion-service while that run loads, and the Flink TaskManager while it recalculates. Only the D6 row allows Flink restarts; D2 and D7 are judged against a fresh Flink baseline taken after D6's restart has settled. |
| | 4. D7 and D6 are checked before the restore. After the restore, D2's automatic run must start at or after D7's range end, and every window over the gap must flip from "Not enough data" to a result. |
| D3 | 10-min buffered cut, live resumes first. The cut's gaps are dismissed, so the late path alone loads it. |
| D3b | 10-min buffered cut, in-order flush, observation only. |
| D4 | 20-min cut with a 10-min OT hole in the middle. "Nothing invented" and "the second run completes" are proven from historian counts per minute, not from window completeness. |
| | Every cut shorter than 60 min (D3, D4, D5, D7) is checked per minute: each minute must hold exactly the points ingestion's joiner makes from the OT samples stored for that minute (the newest sample at each 5-s grid boundary, a boundary with nothing new skipped). A twin 4-6 s PV gap therefore costs no false failure. One point either way is allowed only on the two edge minutes, where live and backfilled points meet. The grid is each loop's own, read from the data-source settings as ingestion reads it. Recorded but not judged: in D3 the minute holding restore minus the live door's skew (later samples went live), and a minute that starts within 1 s after the cut start. D5's other loops get live data only, so they must stay unchanged through the backfill. |
| D5 | One loop, 10-min cut. |
| D8 | Unchanged. It runs unattended once 12 h of clean live twin exist; the harness refuses an earlier start and prints the earliest start time. `--clean-since` is checked against the data: no backfill run, no gap of the drill loops and no twin cut, restore, OT hole or restart since then, else INCOMPLETE. It compares only windows that live wrote and no earlier backfill replaced. |

**Order:** D1 first (on the plant timings; the harness refuses D1 on the fast timings, where its load would take about 2 h),
then D9 (D9 after D1, or at any time once our historian holds a 3-h window at 98 %), then apply the override, then
D2+ → D3 → D3b → D4 → D5, then D8 when ready:
`run-backfill-drill.ps1 --profile fast --drill all --clean-since <time>`.

**Expected time:**

| Drill | Time |
|---|---|
| D2+ | 110-115 min (10 + 1 + 80 min of cuts, then the 10-min end age and the automatic run) |
| D3 | about 20 min |
| D3b | about 16 min |
| D4 | about 45 min |
| D5 | about 27 min |
| **Total** | **about 3.5 h** |

The 10-min end age per drill (four times) and the 80-min D2 cut are the floor. A service value the harness cannot read is recorded as UNKNOWN, and `--profile fast` then refuses to start.
