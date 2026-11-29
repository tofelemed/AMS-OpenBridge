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
| D2 | **Live cut.** Cut all drill loops for 90 min, then restore | The gap appears on Pipeline Health; the automatic backfill loads it once the OT side is ready; windows that showed "Not enough data" now show a real result, with a revision kept; gate dialog says "Recalculated" | S1, S17 |
| D3 | **Gateway replay.** Cut for 60 min in `buffer` mode, then restore with live resuming first and the old messages flushed behind it | The old messages go to the backfill path, never the live topic; the late run loads after 10 quiet minutes and recalculates | S16 |
| D3b | **In-order replay** (observation only). Cut 60 min in `buffer` mode; on restore flush the old messages first, in time order, before live resumes | Recorded, not pass/fail: an in-order flush passes the per-signal late check and goes live (the deferred case in prod_decision rule 9); note whether Flink keeps or drops them | S16 |
| D4 | **OT side incomplete.** Cut 150 min with a 90-min `ot-hole` in the middle; backfill; then write the missing 90 min to the OT DB and backfill again | First run: nothing invented, windows under 95 % stay "Not enough data". Second run: complete | S9, S10 |
| D5 | **One loop.** Cut one loop for 90 min while the others run | Only that loop is loaded and recalculated | S8 |
| D6 | **Restarts.** During a backfill, restart ingestion-service, then the Flink TaskManager during the recalculation | Resumes after its cursor, no duplicates; recalculation repeated with the same result | S12, S13 |
| D7 | **Link still down.** Start a backfill of an older range while a cut is still active | Historian and recalculation fill; no live marks fire from backfill data | S21 |
| D8 | **Equality** (after ≥ 12 h of clean live twin, best overnight). RECALCULATE_ALL over a period live processed completely | Every recalculated window equals the live one; a second run changes nothing | golden check on lab data |
| D9 | **Limits** (API, fast). Manual range > 7 days, > 13 days old, > 90 days, overlap with data we hold, ns timestamps, a bundle deployed inside the range | Manual > 7 days refused 400 (only automatic gaps split into queued runs) / historian only "too old" / refused 400 / only missing points / right times / two segments | S5, S6, S7, S11, S14, S15 |
| D10 | **Plant scale** (plant timings only). One manual RECALCULATE_ALL run of about 160 other loops over about 3 days, the plant-wide-outage case: one job holds every loop (Marun has no bundles) | Run DONE; no recalculation part cancelled by `Cplm:Backfill:JobTimeoutMinutes` (180); historian at least 99 % of the grid; gate rows stamped = loops x marks x 2; no live Flink job restarts or suspends; free disk above 10 GB. The row gives the measured minutes per part, the per-loop cost and the 161-loop extrapolation | release risk (task 6.1i) |
| D11 | **The whole live source goes down** (fast profile, after D5). Cut ALL twin loops (drill loops and extras) for 20 min; one other loop keeps flowing | One source-wide row (loop_id NULL) opens in place of per-loop rows, closes on the restore; ONE automatic run covers every member; historian complete per minute; gate rows stamped for the marks over the gap | task 1.2f (source-wide gap) |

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

**Harness rules from D2+ and D9 on 29 Nov (task 6.3):**
- **Historian per hour.** An hour may hold 720 + J points, J = the junctions inside it (this session's cut and restore times and run range edges; events within 15 s are one junction), where backfilled grid points meet jittered live points; more fails and names the junctions.
- **Gap state after the run (D2).** The gap rows are polled until all are RECALCULATED (ingestion moves them on its next scheduler pass, not at DONE), for up to 4 x `Gaps:CheckEveryMinutes`, at least 120 s; the time it took is printed.
- **No live marks from backfill data (D7).** A live row counts only when its window ends at or after the cut start (D2+: D7's range start); an older one is INFO ("refinement of an older mark", the upsert bumps `created_at`).
- **Repeated recalculation (D6).** 0 windows revised is INCOMPLETE ("no revision to compare"), not FAIL.
- **Short and Response jobs (D2+, D6).** On every row of the session, D6's too, restarts inside the planned TaskManager restart's window (command until the jobs are RUNNING again, plus 2 min) do not count; any other restart fails with its time.
- **Kafka probe timeout.** A partition read or a `kafka-get-offsets` call that times out is run once more; a second timeout is INCOMPLETE naming the partition or topic, never FAIL; a historical sample read on another partition still fails.

**D10 plant scale (task 6.1i).**
- **Inputs.** `--scale-loops-csv <file>`: about 160 alnum loops that are not drill loops (every loop in the file is used;
  write it with `scripts/otsim/export-loops.sql`, minus the drill loops). They are the same loops the twin publishes live as
  extras (`--extra-live-loops` with every plain-id non-drill loop, about 179). `--range FROM TO`: about 3 days, ending at least
  10 min ago and BEFORE the twin restart that started the extras (their live data begins at the restart).
- **Refused, nothing written (INCOMPLETE):** the fast profile or fast load rate; a loop whose OT device node differs from the
  loop id; a scale loop that is a drill loop; a range over days already backfilled for the drill loops; a historian that holds
  1 % of the grid or more for any scale loop in the range; a CLOSED / WAITING / LOADING gap row of a scale loop (or of the whole
  source) overlapping the range (the automatic scheduler could start its own run for it: dismiss it first).
- **Steps.** OT history per loop-day with the twin's writer (the IoTDB old gen is read between batches: pause above 2.0 GB,
  INCOMPLETE above 2.5 GB; free disk at least 10 GB); a positive control on 10 loops (at least 95 % of the expected PV per
  hour; measured 2,370-2,393 against a limit of 2,160); the preview (`onOt`, `toLoad` recorded; a preview timeout gives INCOMPLETE); one MANUAL RECALCULATE_ALL run; a sample a minute into a CSV (run state,
  parts, TaskManager heap and GC, container memory, IoTDB old gen, disk, live-job restarts).
- **Stops (INCOMPLETE, the run is never cancelled):** IoTDB old gen above 2.5 GB, free disk under 10 GB, or the run still going
  after `--d10-run-timeout-min`.
- **Loop batches (task 6.1l).** D10 is a MANUAL run, so every loop is announced. Since 6.2d each recalculation chunk is cut into
  loop batches of at most `Cplm:Backfill:MaxLoopsPerJob`; the row gives the per-part loop counts and the limit read from the
  manifests, and the per-loop cost is computed over each part's own loop count (a least-squares line when the counts differ).
  `d10_monitor` writes `part/ofParts` of the run entry when present, else `chunk/ofChunks`.
- **Early projection.** Every 5 min the harness projects the running job's finish from the Flink sink records against the
  part's expected rows (loops x marks x 2). Past `Cplm:Backfill:JobTimeoutMinutes` it prints a warning with the number. It
  cancels nothing.
- **Timing.** History write about 1-2 h; the run 1.5-5.4 h (the open question D10 answers). Use `--dry-run` for the plan.

**D11 whole-source outage (fast profile, task 6.1i).** `Gaps:SourceWideShare` (0.9) of the source's loops silent within 5 min
makes a source-wide gap. The lab's live source has only the twin loops plus one other, so the per-loop drills (D2+, D3, D3b, D4,
D5) cut only the drill loops and need the twin's live extras: `ot_twin.py run ... --extra-live-loops 40` (40 more alnum loops of
the loops CSV, never drill loops, MQTT and OT as usual; the drill set and every check stay on the 10 drill loops). Before any
cut the harness counts the live source's loops that send data and hold no gap of their own; a planned cut of 90 % or more of
them gives INCOMPLETE. D11 wants the opposite (its cut must reach the share) and checks the per-minute historian of the drill
loops, the per-minute totals of the extras (at least the OT-derived count, one fewer on the two edge minutes), the gate rows
stamped for every member over the gap, and prints the run's loop list and gap ids. About 20 min of cut plus the 10-min end age
and the run. The source-wide run lists every loadable active loop of the source (OT device present), about 214 in the lab, but
**an automatic run announces for recalculation only the loops that loaded data** (87bc0b96: the loops that published a sample, plus
loops shared with an overlapping failed run; the register keeps the full list). Only about 50 lab loops have live OT data, so
about 50 are recalculated. **Recalculation jobs are split into loop batches** of at most `Cplm:Backfill:MaxLoopsPerJob` (default
20, task 6.2d): each batch is its own `analysis_run` with manifest `loop_ids` = the batch and `max_loops_per_job`. The harness
waits up to a ceiling computed from the newest D10 row (per-loop minutes x the twin's loops x parts x 1.5 + 30 min), else 4 h, and
prints elapsed against it every 5 min. Precondition: loadable loops without OT data are only an INFO line with the counts (they
are not recalculated); no loop with OT data, or an unreadable preview, is INCOMPLETE (an empty readiness sample never becomes
ready). An all-empty sample at the check gives INCOMPLETE "readiness sample held no OT data", not FAIL. Checks: "the detector's
members are a subset of the run's loops"; every part's `loop_ids` is within the announced loops (manifest `backfill_loop_ids`),
their union is the announced set, no part is over `max_loops_per_job`; every drill loop and extra is announced; loops of the run
with no historian point in the range are not announced (INFO when there is none). D11 takes 1-5 h.

**Why a 90-minute cut:** a window is "complete" at 95 % coverage. A 90-minute hole leaves a 12 h window at 87.5 % and a
24 h window at 93.75 %, so both visibly change from "Not enough data" to a result after the backfill. A 30-minute
hole would not show.

**Timing:**
- D0-D1: about 1 h.
- D2-D7: about 1.5-2 h each, real time. They run one after another, about 8 h in all.
- D8: overnight.
- D9: minutes.
- D10: about 3-7 h (history write, then one recalculation of 160 loops), plant timings.
- D11: about 1 h, fast profile.

**Lab-only settings:**
- automatic gap backfill: on at the plant since owner decision A14 (`Gaps__AutoEnabled: ${GAPS_AUTO_ENABLED:-true}` in the release compose), so the plant timings and the fast override both run with it on;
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
| `Gaps:AutoEnabled` | true | true | automatic backfill (on at the plant since A14; the override keeps it on) |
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
| | 3. 40 min into that cut (every 12 h window over the cut is below 95 % by then), D7 backfills the older range by hand while the link is down. D6 restarts ingestion-service while that run loads, and the Flink TaskManager while it recalculates. All three rows exclude only the restarts inside that planned restart's window (task 6.3 rule above). |
| | 4. D7 and D6 are checked before the restore. After the restore, D2's automatic run must start at or after D7's range end, and every window over the gap must flip from "Not enough data" to a result. |
| D3 | 10-min buffered cut, live resumes first. The cut's gaps are dismissed, so the late path alone loads it. |
| D3b | 10-min buffered cut, in-order flush, observation only. |
| D4 | 20-min cut with a 10-min OT hole in the middle. "Nothing invented" and "the second run completes" are proven from historian counts per minute, not from window completeness. |
| | Every cut shorter than 60 min (D3, D4, D5, D7) is checked per minute: each minute must hold exactly the points ingestion's joiner makes from the OT samples stored for that minute (the newest sample at each 5-s grid boundary, a boundary with nothing new skipped). A twin 4-6 s PV gap therefore costs no false failure. One point either way is allowed only on the two edge minutes, where live and backfilled points meet. The grid is each loop's own, read from the data-source settings as ingestion reads it. Recorded but not judged: in D3 the minute holding restore minus the live door's skew (later samples went live), and a minute that starts within 1 s after the cut start. D5's other loops get live data only, so they must stay unchanged through the backfill. |
| D5 | One loop, 10-min cut. |
| D8 | Unchanged. It runs unattended once 12 h of clean live twin exist; the harness refuses an earlier start and prints the earliest start time. `--clean-since` is checked against the data: no backfill run, no gap of the drill loops and no twin cut, restore, OT hole or restart since then, else INCOMPLETE. It compares only windows that live wrote and no earlier backfill replaced. |

**Order:**
0. Restart the twin ONCE with every plain-id non-drill loop as an extra (`--extra-live-loops 500`; about 179 loops, 3 min of
   start-up): every loadable loop then has live OT data, like the plant. D10's range must end before this restart.
1. D1 `--recheck` and D10, on the plant timings (the harness refuses D1 and D10 on the fast timings: D1's load would take about
   2 h, D10's days). The D10 scale loops are the extras. D9 after D1, or once our historian holds a 3-h window at 98 %.
2. Then the fast override.
3. Then D2+ → D3 → D3b → D4 → D5 → D11. (These cut only the drill loops; D11 cuts all twin loops.)
4. Remove the override.
5. D8, once 12 h are clean: `run-backfill-drill.ps1 --profile fast --drill all --clean-since <time>` runs steps 3 and 5 in one go.

**Expected time:**

| Drill | Time |
|---|---|
| D2+ | 110-115 min (10 + 1 + 80 min of cuts, then the 10-min end age and the automatic run) |
| D3 | about 20 min |
| D3b | about 16 min |
| D4 | about 45 min |
| D5 | about 27 min |
| D11 | about 45-60 min (20-min cut, the 10-min end age, the run) |
| **Total** | **about 4.5 h** (3.5 h without D11) |

The 10-min end age per drill (four times) and the 80-min D2 cut are the floor. A service value the harness cannot read is recorded as UNKNOWN, and `--profile fast` then refuses to start.
