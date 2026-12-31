# KPIs when data stops: keep the last result or not

Code read: `D:/HMI_Project_Usama/AMS-open-ingestion` at `ea850c48` (later commit `c1737a1f` touches ingestion only).
Nothing was run, built, tested or changed. Every statement with file:line was read in the code. Assumptions are marked **[A]**.

Short paths: `API/` = `src/services/cplm-api/`, `FE/` = `src/frontend-ob/src/components/Cpm/`, `FL/` = `src/flink/src/main/java/com/ams/flink/cplm/`.

**As built (CHG-455, 31 December 2026), two differences from this analysis:**
- "Were delivering" means a result within **two** window lengths, not one. With one, the first loop to recover after a long gap would empty the page again.
- The text shows **only when the results are more than 60 minutes old**, left of "How to read" (owner, 31 December; replaces answer 5). A lost connection is said once, by the strip at the top.

## 1. Short answer

**The idea is right for the fleet KPIs, with one change: show the last complete picture of the whole plant at one time, not the last result of each loop.** One text beside the 12 h / 24 h switch then gives the true time of every number.

- **Fleet KPIs** (Overview cards, KPI list, Performance tiles, "Loops requiring review"): keep the last complete picture.
- **"Not assessable", "Stale", "Never evaluated"**: always as of now. They are the only cards that tell the user that data has stopped.
- **One loop's results**: already kept today, with their time. Nothing to add except the same words.
- **PV, SP, OP, mode**: never keep an old value as if it were live. The Overview does this today and it should be fixed.
- **Trends**: show the gap. **Open events**: keep as they are; the counts are stored facts.

**Why the KPIs are 0 today:** a result older than 60 minutes no longer counts. When all loops pass that age, the seven performance cards count nothing and show 0. This is a false zero: the results are still in the database for 14 days.

**Size:** 2 steps. Frontend about 16 files; cplm-api 5 files and 1 new; 4 existing endpoints; no database change, no Flink change, no new setting.

## 2. What happens today

"Real" = the number is true. "False" = the screen says something that is not known.

### Overview

| Item | Source | Time limit | Shown when nothing is fresh | Verdict |
|---|---|---|---|---|
| Performing acceptably, Oscillating, Suspected valve problem, Excessive effort | `GET fleet/kpis`; `API/Data/FleetKpiSql.cs:68-75` | 60 min, `FleetKpiModels.cs:9` | **0** | False |
| In auto mode, In manual mode, Saturated | same | 60 min, `FleetKpiClassifier.cs:69-76` | **0**; on hover "0 % of 0 loops with a measured mode" | False |
| Not assessable | same | needs a fresh row | 0 in a full stop; all loops just after a gap | Real |
| Stale; Never evaluated | same | over 60 min; none | Stale = all loops, amber; Never evaluated unchanged | Real |
| Cascade open | same, `FleetKpiClassifier.cs:182-187` | 60 min | card disappears | False |
| Device health | `GET instruments/health-effects`, last 24 h, `FE/overview/PairHealthCards.tsx:32-44` | 24 h | falls to 0 after 24 h **[A]** | False |
| Loops requiring review | `GET fleet/rankings?orderBy=priority`, `API/Data/FleetPrioritySql.cs:56` | 12 h or 24 h | rows stay 12 / 24 h, then **"No current findings"** (`FE/overview/PriorityQueue.tsx:63`) | False: reads as all clear |
| PV / SP / OP / MODE of the chosen loop | live values, `FE/overview/LoopFocus.tsx:44-57` | none | **last value, no age, no mark** | False: looks live |
| Trend of the chosen loop | historian, 8 h | 8 h | gap, then "No PV, SP or OP samples stored" (`:65-68`) | Real |
| Recent events | stored episodes, `FE/overview/RecentEvents.tsx:31` | none | unchanged | Real |

### KPI list (opens from a card)

| Item | Source | Shown when nothing is fresh |
|---|---|---|
| Figure | same as the card | "0 of 0 assessed loops · **0 %**" (`FE/CpmKpiDrilldown.tsx:118-121`) |
| Loop list | `GET fleet/kpis/loops` | "No loop is in this KPI" (`:182`) |
| Trend | `GET fleet/kpis/trend` | "no data" for shares of assessed loops; "Performing acceptably" draws a false **0 %** bar, because its base is monitored loops (`FE/kpi/kpiTrend.ts:27`, `FleetKpiClassifier.cs:209`) |

### Performance

| Item | Source | Time limit | Shown when nothing is fresh |
|---|---|---|---|
| Good-error time, Median error | `fleet/kpis` | 60 min | "—" · "no assessed loop" (`FE/performanceHeadline.ts:54-65`) |
| Periodic diagnosis | same | 60 min | **0** · "no assessed loop" (`:73-74`): false |
| Diagnostic capability | `fleet/summary`, registry data | none | unchanged, real |
| Gate summary, gate table | `GET fleet/heatmap`, `API/Data/FleetLatestSql.cs:144-194` | **none** | keeps each loop's last result |
| Line above the table | `newestResultAt` | 60 min | "Stale · Newest fused window emitted 3.0 h ago (…)" (`FE/CpmPerformance.tsx:235-237`): technical words |
| Empty sentences | page | | "No gate is holding back any loop" (`GateRollup.tsx:26`), "Every evaluated loop passed its gates" (`GateMatrix.tsx:136`): false all clear when windows are incomplete |

### One loop, and the other pages

| Page | Today when nothing is fresh |
|---|---|
| Loop Explorer, Summary | keeps the last result at any age; "window ended 30 Dec · 14:15", or its age once older than one window (`FE/explorer/summary/LoopSummaryRow.tsx:52,63,72`). KPI cards show "—" for a missing value, never 0 |
| Loop Explorer, signals | correct: live up to 10 min (`FE/FacetPill.tsx:43`), then "last received … ago", "from historian", "last stored …" (`useSignalValues.ts:31-65`) |
| Calculations | the result stays 14 days, but the values behind it only 24 to 48 h; after that "Not calculated · no result is stored for this window" (`FE/calc/useCalcValues.ts:55`) |
| Historical, Investigation, Replay | the user picks a time range or window; each result shows its own time. Not affected |
| Loop Events, System Response | stored facts, not affected. Fast conditions already say "Open · stale" after 10 min (`FE/events/conditionRows.ts:18,69`) |
| Pipeline Health | "Last fused verdict" tile shows the true age (`pipeline/PipelineTiles.tsx:86-99`) |

**Main finding:** the same stored results are judged by three clocks: 60 minutes (cards), one window length (review list), none (gate table, loop pages). After two hours without data the Overview says 0 problems while Performance and the review list still show them.

## 3. Why the numbers fall to 0

### The path, from database to screen

1. The query reads each loop's newest result **without** an age limit (`FleetKpiSql.cs:68-75`). The result is found.
2. `FleetKpiClassifier.cs:66` marks it fresh only when it is at most 3600 s old.
3. `FleetKpiClassifier.cs:85`: `if (!fresh) return Make(KpiState.Stale)`. No finding, no mode, no saturation is kept.
4. `FleetKpiClassifier.cs:197-202`: every count is 0; the number of assessed and measured loops is also 0.
5. `FE/overview/OperatingPicture.tsx:32` prints the count: **0**.
6. `FE/kpi/fleetKpiView.ts:21-22` turns "0 of 0" into **0 %** instead of "no value".

**How to recognise it:** the "Stale" card then shows the number of all loops. If "Not assessable" shows it instead, data is back but incomplete (case 8).

The age is measured from the end of the window, not from the moment of calculation. So **late data has the same effect as no data**. If ingestion is more than 60 minutes behind, all KPIs are 0 although everything is running. **[A]** This fits the ingestion delay at Marun on 30 December; it was not checked on the plant.

### Each failure case

| # | Case | New results? | Screen after 60 min |
|---|---|---|---|
| 1 | OT feed stopped | none: no new samples, so no window closes | seven cards 0, Stale = all |
| 2 | Ingestion down or far behind | none, or only old ones | same |
| 3, 4 | Kafka down; Flink jobs stopped | none | same |
| 5 | cplm-api consumer stopped | calculated, but not stored; stored later when it restarts, within the Kafka retention **[A]** | same until it catches up |
| 6 | cplm-api or database unreachable | unknown | numbers already on screen stay, plus an error card; the review list empties although its rows are still held (`PriorityQueue.tsx:60`). After a reload: no cards at all, "Loading…" and errors. A banner says "Cannot reach the API" in technical words (`shared/ConnectivityBanner.tsx:21-28`) |
| 7 | One loop or unit without data, rest runs | the loop's windows become incomplete after 36 min (12 h) or 72 min (24 h) missing, then stop | correct today: that loop moves to "Not assessable", later "Stale"; the rest is current |
| 8 | Data is back after a gap | yes, but incomplete for up to 11.4 h (12 h) or 22.8 h (24 h), `docs/next-release/data-gap-backfill.md:102-103` | **seven cards still 0**, Not assessable = all. Automatic gap filling shortens this |
| 9 | New loop | none | correct: "Never evaluated" |
| 10 | Planned Flink restart | marked as refilling | already solved by CHG-226: last result kept, "Last stored result · …" |

**Real zero:** loops were assessed and none had the problem. **False zero:** no loop was assessed. The server already sends the number that separates them (`states.assessed` and each card's denominator). The screen does not use it.

**Checked, no problem:** an incomplete window stores its missing values as empty, not as 0 (`FL/CplmGateResult.java:19-25`, `FL/CplmGateFusionEngine.java:139-148`). The false zeros come only from counting.

### How each KPI treats a loop without a fresh result

- Performing acceptably: not counted, but **still in the base** (monitored loops). The share falls.
- Oscillating, valve, effort, auto, manual, saturated, Good-error, Median error, Periodic: left out of the count **and** the base. The share stays true for the others; with no loop left it is "0 of 0".

This is right when a few loops are missing. It only fails when nearly all are.

## 4. Options compared

| Option | For | Against |
|---|---|---|
| **a. Last result of each loop** | simple idea; cards never empty | **Mixes times in one percentage**: loop A from now, loop B from yesterday. One text cannot give one true time. A loop dead for days stays "performing acceptably" and nobody sees it |
| **b. Last complete picture at one time** | one time for all numbers; count = list; the server can already calculate the picture for any past time (`FleetKpiSnapshot.cs:29-39`) and list its loops (`CpmFleetKpiController.cs:96-126`) | needs a rule for "complete"; the picture must not hide the stop |
| **c. Dash with a reason** | honest, very small change | no numbers during a stop: this is what looks unprofessional |
| **d. Different rule per kind** | each kind of information gets the right treatment | needs one clear table (section 5) |

**Recommended: d, with b for the fleet KPIs and c where no result exists.**

Not recommended as a shortcut: raising the 60-minute limit in the settings (`Cpm:Kpi:FreshSeconds`). It needs no code, but it is option a with no time shown, and the daily KPI history uses the same setting (`FleetKpiDailyJob.cs:38`), so old results would be saved as that day's results.

## 5. Recommended behaviour

### The rule for the fleet KPIs

1. **Current** = the loop has a result at most 60 minutes old that had enough data. Manual mode and other exclusions count as current; they are real answers.
2. If at least **half** of the loops that were delivering results are current, show the present picture, exactly as today.
3. If not, show the whole picture as it was at the last time when half of them were current. "Were delivering" = had a result within one window length (12 or 24 h) before the newest result. A loop that stopped weeks ago does not hold the picture back.
4. The rule applies to the chosen site, area or unit. If one unit stops, the plant view stays current and shows that unit's loops as Stale; the unit's own view shows its last picture and time.

The rule also covers case 8: the KPIs do not fall back to 0 when the data returns.

### Per kind of information

| Information | Normal | Data stopped, or incomplete after a gap | Never calculated |
|---|---|---|---|
| Seven performance cards + Cascade open + list | now | last complete picture | "—" |
| Not assessable, Stale, Never evaluated + list | now | **now** | now |
| Performance: Good-error, Median error, Periodic | now | last complete picture | "—" (Periodic too) |
| Loops requiring review | now | the list of the same picture; never "No current findings" | "No result available" |
| Gate table and summary | each loop's last result | unchanged | unchanged |
| One loop: result and KPI cards | last result | last result (as today) | "—" (as today) |
| Calculations | last result | last result; after 24 to 48 h "—" | "—" |
| KPI trend | daily | **"no data" for a day when no loop could be assessed**; today's bar = the card | no data |
| Signal trends | live | gap | gap |
| PV / SP / OP / mode | live | live up to 10 min, then "—" on the Overview; Loop Explorer keeps its "last received … ago" | "—" |
| Open events, episodes, conditions | stored | unchanged; missing data never closes an event (`API/Services/EventFrameLifecycle.cs`) | none |
| Device health | last 24 h | "—" when no result in the last 24 h | hidden, as today |

### The text beside the 12 h / 24 h switch

Plant time, in the format the app already uses (`FE/blocks/whenText.ts`). No tooltip, no helper text.

| Situation | Exact text | Look |
|---|---|---|
| Normal | `Last calculated 31 Dec · 14:15` | muted |
| Last picture shown, or older than 60 min | `Last calculated 30 Dec · 14:15` | amber |
| No result for this window (never, or older than 14 days) | `No result available` | muted |
| Service unreachable, numbers still on screen | `Last calculated 30 Dec · 14:15` | amber |
| Service unreachable, nothing on screen | `No connection` | amber |

- The time is the end of the 12 h / 24 h window, the same time shown in the lists.
- "Never" and "removed after 14 days" share one text because the stored results cannot tell them apart.
- When the service is unreachable the existing banner already says it once at the top. Only its words should change: **"No connection. The values shown are the last ones received."**

**Where:** left of the switch on Overview (`CpmOverview.tsx:94`), KPI list (`CpmKpiDrilldown.tsx:126`), Performance (`CpmPerformance.tsx:209`), Loop Explorer (`CpmExplorer.tsx:83`, the loop's own time). Not on Historical, Investigation and Replay: every result there already has its time.

**To avoid saying it twice:** on Performance it replaces "Stale · Newest fused window emitted …" (the Pipeline Health link stays). On Loop Explorer it replaces "window ended …" in the summary line. "Last stored result · …" (CHG-226) stays only on single rows whose time differs from the page's time.

### How old is too old

| Age | Behaviour |
|---|---|
| up to 60 min | normal |
| over 60 min | numbers stay, text amber, Stale card shows the loops |
| over one window (12 / 24 h) | numbers stay but lose their green and amber colour: the window they describe no longer touches the present |
| over 14 days | results are deleted (`GATE_RESULTS`, 14 days at Marun): "—" and "No result available" |

## 6. Where to change it

### Step 1: screen only (makes the display honest)

| File in `FE/` | Change |
|---|---|
| new `LastCalculated.tsx` + style | the text; data from `verdictFreshness.ts:19`, already available |
| `CpmOverview`, `CpmKpiDrilldown`, `CpmPerformance`, `CpmExplorer` | place it beside the switch |
| `explorer/summary/LoopSummaryRow` | remove the repeated time |
| `kpi/fleetKpiView`, `overview/OperatingPicture`, `performanceHeadline` | "0 of 0" becomes "—" |
| `kpi/kpiTrend` | "no data" when no loop was assessed |
| `overview/PriorityQueue` | keep rows on a failed refresh; correct empty text |
| `overview/LoopFocus` | "—" for values older than 10 min |
| `GateRollup`, `GateMatrix` | no "all passed" when nothing was evaluated |
| `shared/ConnectivityBanner` | plain words |

15 files, no server change. After this step the cards show "—" with the time instead of 0.

### Step 2: server (keeps the numbers)

| File in `API/` | Change |
|---|---|
| new small rule class in `Services/Kpi/` | finds the picture time from data already read: `FleetKpiSql.cs:90-98` returns each loop's last result with enough data |
| `Services/Kpi/FleetKpiSnapshot.cs` | returns now, or the last picture |
| `Controllers/CpmFleetKpiController.cs` | uses it for the cards, the list and today's trend bar, so **count = list**; two new fields: picture time, and whether it is the last picture |
| `Data/FleetPrioritySql.cs`, `Data/RefillSql.cs`, `Controllers/CpmFleetController.cs` | the review list as of the same time (today it uses `now()`) |

- **Endpoints:** `fleet/kpis`, `fleet/kpis/loops`, `fleet/kpis/trend` (today only), `fleet/rankings?orderBy=priority`. No new endpoint.
- **Database, Flink, gates, thresholds:** no change. Frontend: the two fields in `api/cpm/fleetKpis.ts`.
- **Why the server:** count and list must come from one calculation. In the browser they could differ, and a reload would lose the numbers.
- **Tests:** about 3 cplm-api and 6 frontend test files.

### Read cost at 77 to 200 loops

One request today calculates the picture twice: now, and 24 hours earlier (`CpmFleetKpiController.cs:53-56`). No screen uses the second one any more (CHG-155 removed "change since yesterday"; only a test mentions it). Dropping it pays for the last picture:

- normal running: one calculation instead of two;
- during a stop: two, as today, and the past one is kept in memory 10 min (`:273-282`).

The query shape stays the same, one index read per loop. The CHG-226 slowdown came from reading `payload` over many rows; this change adds no such read. **[A]** Not measured. Measure all four endpoints at 200 loops before release.

### What must not change

- `FleetKpiClassifier.Classify` and its `RuleVersion`: a change would recalculate the saved KPI history.
- The daily KPI job. A day without data must be saved as such, not as a copy of the day before.
- `newestResultAt`: Pipeline Health uses it for the true age.

### Risks

| Risk | Answer |
|---|---|
| Users trust old numbers, or a stop is hidden | amber time; the three "could not be judged" cards never use the old picture; colours removed after one window |
| Cards no longer add up (performance from 14:15, Stale from now) | intended; the "State" lists in the KPI list stay within one picture |
| One loop still running while all others are out for over 12 h | the page returns to the present picture (mostly 0, Stale = the rest). Rare |
| The source repeats old values with new times | results stay "fresh" and read "Not assessable · sensor fault". Not covered; this is a real signal fault |
| Changes an earlier decision | CHG-226 kept real data gaps visible as "Not assessable" on purpose (`prod_decision.md:431`). They stay visible on that card, but no longer empty the others |

## 7. Decisions for the owner

| # | Question | Recommended |
|---|---|---|
| 1 | One picture at one time, or each loop's last result? | One picture |
| 2 | Keep the last picture also after data returns, until windows are complete (up to 11.4 h / 22.8 h)? This changes the CHG-226 decision | Yes |
| 3 | When to switch: fewer than half of the loops current, or none at all? | Fewer than half |
| 4 | "Not assessable", "Stale", "Never evaluated" always as of now? | Yes |
| 5 | Show the text always, or only when old? | Always: muted when current, amber when old |
| 6 | Remove the colours after one window length (12 / 24 h)? | Yes |
| 7 | Overview PV / SP / OP / mode become "—" after 10 min? | Yes, for safety |
| 8 | One release, or step 1 first? | One release. Step 1 alone replaces 0 with "—" |

**Not verified:** which page and card the user saw as 0, the present state of the plant, and read times. One look at the "Stale" and "Not assessable" cards tells which case it is.
