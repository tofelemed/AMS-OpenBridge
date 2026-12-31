# Why the Overview cards show 0 while loops are "detected"

31 December 2026. Checked in the code of v2.11.1 (34f830b5) and against one screenshot of the live Overview (93 loops).
Analysis only: nothing was changed. The plant results in section 3 come from the queries in section 5, run on the plant on 31 December at 07:40 UTC.

## 1. Answer

It is not a counting bug. The cards count findings with a score of 75 or more, and at the moment the "2 of 3 windows" rule holds
all 27 such findings at 54, because data gaps leave only one complete window to count. The review list also shows weaker findings, and the page does not say so.

| Place | What it counts | Evidence score | How old a result may be |
|---|---|---|---|
| Cards Oscillating, Suspected valve problem, Excessive actuator effort | SUSPECTED and CONFIRMED | 75 or more | 60 minutes |
| Loops requiring review | also DETECTED and CLASSIFIED | 35 or more | 12 hours |

The limit of 75 for the cards was approved on 10 October 2026 (question Q2).
All six loops in the review list of the screenshot are "detected", so none of them belongs on a card.

## 2. The numbers in the screenshot

| | Loops |
|---|---|
| Monitored | 93 |
| Not assessable | 31 |
| Stale | 8 |
| Never evaluated | 8 |
| **Assessed** | **46** |
| of these: performing acceptably | 5 |
| of these: suspected or confirmed finding | 0 |
| of these: on no performance card | 41 |

Most of the 41 loops are "detected" (section 3 counts 32). The others have only a symptom, "no fault" with limited data, or a problem counted on the partner loop.

## 3. Why no loop reaches 75 (confirmed on the plant)

Since v2.11.0 (23 December, CHG-421, SME R02 item 15.1) a finding must appear in 2 of 3 separate 12 h windows within 36 hours.
Until then it is capped: "detected", priority Low, score 54 at most.

**Latest 12 h result per loop, 31 December 07:40 UTC**

| Result | Loops | Score 75 or more before the cap | Of these, held by the rule |
|---|---|---|---|
| Detected | 32 | 27 | 27 |
| Excluded | 30 | 0 | 0 |
| No call or no fault | 12 | 0 | 0 |
| Not enough data | 3 | 0 | 0 |

Of the 27, 16 are oscillation and 11 are excessive effort. Every finding has only 1 agreeing window.

**Why only one window.** A window with missing data is stored as "no finding", which counts against the finding
(`PersistenceHistory.agreeing`, `FusionStep.java:89`). How long a finding is held depends on the gap:

| Gap | Effect on the 12 h findings |
|---|---|
| Up to about 35 minutes in 12 hours | None: the window still counts as complete (95 %) |
| One gap up to 12 hours, good data before it | About 12 hours until a window is complete again; the window from before the gap still counts |
| Longer than 12 hours, or several gaps close together | About 24 hours of unbroken data: 12 for the first complete window and 12 more for a second one that does not overlap it |

The backfill repairs the windows, but not this memory of the live calculation: the gap stays in it as "no finding".
The two loops read hour by hour (LIC30320, LIC30608) had no complete window from at least 30 December 08:45 UTC until between 23:45 and 00:45 UTC.

**Plant day-end counts (12 h window)**

| Day | Assessed | Suspected or confirmed | Detected or classified |
|---|---|---|---|
| 15 Dec | 5 | 3 | 1 |
| 16 Dec | 30 | 22 | 2 |
| 18 Dec | 30 | 22 | 2 |
| 22 Dec | 13 | 3 | 6 |
| **23 Dec: the rule goes live** | 0 | 0 | 0 |
| 26 Dec | 42 | 0 | 27 |
| 27 Dec | 43 | 20 | 9 |
| 30 Dec | 46 | 0 | 34 |

On 17, 19, 20, 21, 23, 24, 25, 28 and 29 December no loop could be assessed at day end.
27 December shows that the rule works when the data is continuous.

**Forecast to check:** with no new gap, the cards should start to fill on 31 December between about 12:00 and 12:45 UTC (15:30 to 16:15 plant time).
Not all 27 must appear: the earlier window has to show the same kind of finding.

## 4. Defects found on the way

| # | Defect | Effect | Where | Fix belongs to |
|---|---|---|---|---|
| 1 | A finding without an open event is left out of the review list (`NOT (NULL)`) | The list is too short; 4 of 108 loops in the lab | `FleetPrioritySql` | cplm-api |
| 2 | "(1 window)" never counts up, because the support time moves with every result | The list always looks like a first finding | `EventFrameLifecycle.cs:305-318` | cplm-api |
| 3 | The effort score uses raw σOP/σPV, not the ratio scaled to the signal ranges | Wrong size, depending on the engineering units. On the plant 4 of the 11 effort findings would fall below 75 with the scaled value: PIC00521, PIC00610, PIC80141, PIC80143 | `FusionEvidence.java:65`, `ShortFeatureCalculator:316` | Flink, needs the SME |
| 4 | Oscillation regularity is 1.0 with only 1 or 2 period estimates, and there is no minimum amplitude or closed-valve check | Noise can look like an oscillation. LIC30320: valve range 0 %, at its limit 100 % of the time, detected with 66 at 06:45 UTC and "no call" with 18 at 07:30 | `OscillationMath:77-83` | Flink, needs the SME |
| 5 | A window with missing data counts as "does not agree" in the 2-of-3 rule | **The cause of the zeros:** a gap of more than 12 hours, or several gaps, holds the findings back for about 24 hours | `PersistenceHistory`, `FusionStep.java:89` | Flink, needs the SME |

`kpi_calculation_logic/KPI-AND-APPLICATION-LOGIC.md:179` still describes the rule before v2.11.0.

## 5. Queries for the plant (read-only)

**A. Is the 2-of-3 rule the cause?** Many rows with `score_before_cap` of 0.75 or more and `persist_ok` = false mean yes. (Result: 27 rows.)

```sql
SELECT DISTINCT ON (loop_id) loop_id, window_end, diagnosis, round(confidence::numeric,2) AS score,
 round((payload->>'family_score')::numeric,2) AS score_before_cap,
 payload->>'persistence_agree_count' AS agree, payload->>'persistence_satisfied' AS persist_ok,
 payload->>'acf_period_candidate_count' AS period_estimates,
 round((payload->>'effort_ratio')::numeric,2) AS raw_effort,
 round((payload->>'activity_ratio_norm')::numeric,2) AS norm_effort,
 round((payload->>'saturation_pct')::numeric,2) AS at_limit, round((payload->>'op_range_pct')::numeric,1) AS op_range
FROM analytics.cplm_gate_results
WHERE window_kind='12h' AND purpose='LIVE' AND window_end >= now()-interval '1 hour'
 AND diagnosis ~ '^(DETECTED|CLASSIFIED|SUSPECTED|CONFIRMED)_'
ORDER BY loop_id, window_end DESC, created_at DESC;
```

**B. Did the count fall after 23 December?**

```sql
SELECT day, count(*) FILTER (WHERE state='Assessed') AS assessed,
 count(*) FILTER (WHERE band IN ('SUSPECTED','CONFIRMED')) AS suspected_confirmed,
 count(*) FILTER (WHERE band IN ('DETECTED','CLASSIFIED')) AS detected_classified
FROM analytics.cplm_kpi_daily WHERE window_kind='12h' AND day >= date '2026-12-15'
GROUP BY day ORDER BY day;
```

Both read the `traverse_cplm` database.

## 6. What to do

| # | Problem | Fix | Part | Recommended |
|---|---|---|---|---|
| 1 | Data gaps: on 9 of 16 days no loop could be assessed at day end | Deploy v2.11.1, which removes one known cause; then find the cause of the remaining gaps, first 28 and 29 December | Plant | Yes, first |
| 2 | The cards hide "detected" findings | Keep the limit of 75, add a small "+N detected" that opens those loops | cplm-api, frontend | Yes, v2.12.0 |
| 3 | The review list leaves out findings without an open event | Correct the query | cplm-api | Yes, v2.12.0 |
| 4 | "(1 window)" never counts up | Count windows from the last counted one | cplm-api | Yes, v2.12.0 |
| 5 | The list keeps results for 12 hours, the cards for 60 minutes | Use 60 minutes for both | cplm-api | Yes, v2.12.0 |
| 6 | A window with missing data counts as "no" | Skip it and look back to the last complete windows; two must still agree | Flink | Yes, see section 8 |
| 7 | The effort score uses raw values | Use the value scaled to the signal range; the limit of 8 stays | Flink | Yes, see section 8 |
| 8 | Oscillation is scored from 1 or 2 periods, without a minimum size, and with a valve that does not move | Ask for enough periods and a moving valve | Flink | Yes, see section 8 |

**Not recommended**

| Idea | Why not |
|---|---|
| Count "detected" on the cards | Weak findings and noise become problems on the dashboard, and the history shifts |
| Take the 2-of-3 rule away | It is SME item 15.1 and keeps short disturbances out |
| Raise the setting "episode persistence" (G15) from 36 to 96 hours | It needs no new version, but then 2 of 8 windows are enough, also when the data is complete. Not tested |

## 7. Decision and result

Approved on 31 December. Points 2 to 8 are built and tested, for release v2.12.0 (CHG-456, CHG-457). Point 1 (v2.11.1) is in the same release.

**Old and new engine on the same lab data** (22 loops, 26 to 30 November). Findings of 75 or more on the cards:

| Situation | Now (v2.11.0) | v2.12.0 |
|---|---|---|
| Complete data, last result: oscillating / excessive effort | 4 / 8 | 3 / 5 |
| First three results after a gap of 14 hours | 0, 0, 0 | 3, 3, 2 |
| 22 hours after a second gap of 3 hours | 0 (19 "detected") | 9 (8 "detected") |

The last line is the situation of 31 December at the plant.

Added during the test: a valve that hardly moves, or stands at its limit, is no "sticking valve" either. Without this rule the same swing came out as a valve finding.

## 8. Recommended answers to the SME questions

| Question | Answer | Basis |
|---|---|---|
| How to treat a window with missing data, or with the loop in manual? | Skip it. It is neither "yes" nor "no" | SME R02 15.1 (our summary): count disjoint windows or eligible duration; page 18: an unavailable evaluation must not close an issue. AWS alarms do the same |
| How many windows must agree? | Two of the last three complete windows that do not overlap, as now | R02 15.1, unchanged |
| How far may the rule look back? | 96 hours | Own proposal. The gap of 28 to 30 December needs about 82 hours to reach the last complete window before it |
| Raw or scaled effort? | Scaled to the valve range and the PV range | Gate G4 already judges the scaled value. Today a loop can be "excessive effort confirmed" while G4 says PASS |
| Which effort limit? | Keep 8 (a score of 75 is reached at 6) | 3 and 8 are the present G4 limits for the scaled value |
| A loop without a PV range? | "Detected" at most | It cannot be scaled |
| How many periods for an oscillation? | 3 full periods for the full score; 2 periods: "suspected" at most; fewer: "detected" at most | 3 is the present minimum number of cycles for slow loops (G5); the score ignores it today |
| How much must the valve move? | The present setting of G9: 1 to 2 % by loop type. Less: "detected" at most | Existing setting |
| Valve at its limit? | More than half of the window at a limit: no oscillation or effort finding; the loop is on the Saturated card | Own proposal |

**Tried on real results** (by calculation, no engine run)

| | Now, if the 2-of-3 rule is met | With these answers |
|---|---|---|
| Plant, 31 December, oscillating at 75 or more | 16 | about 12 |
| Plant, 31 December, excessive effort at 75 or more | 11 | 6 or 7 |
| Lab, 30 November, oscillating at 75 or more | 9 | 3 |

- Lab: 6 of the 9 oscillations rest on 1 or 2 period estimates (about one full period). 7 of the 15 effort findings have G4 = PASS.
- The scaled value can also bring new effort findings on loops with a large PV range. The plant query did not list those; the lab has one.
- It needs correct PV ranges. In the lab one loop (FIC10505) has a range that is far too small.
- The check looks back 2.8 hours. An oscillation slower than about 50 minutes is "suspected" at most, slower than about 75 minutes "detected" at most.
