# Data-gap backfill: decisions made during the build (for owner review)

Build state, 28 Nov 2026: all phases are built and reviewed, and nothing is committed. Release v2.10.1 is proposed but
not built. Each line below is a decision I made when the plan or the spec left a choice open. Each one is now in the
code, and the ones that affect operation are also in `prod_decision.md`. Mark any you want changed.

## Need your answer

| # | Decision | Why | If wrong |
|---|---|---|---|
| D1 | **Quality when the OT IoTDB stores none = GOOD.** It is a setting per data source (`quality_when_absent`), shown in the wizard as "Quality when missing", with values GOOD or UNKNOWN. | The plant `root.traverse.ua` stores no quality. With UNKNOWN, every backfilled sample fails G0, so a backfill would change nothing. | Bad-quality OT periods are treated as good. Assumed GOOD is stored as plain GOOD, so it cannot be told apart later. |
| D2 | **One loop's read failure fails its whole chunk.** The run ends FAILED. Rows already written stay. You re-run the range without that loop. | It is rare: the read is from our own historian. A per-loop skip would add new surface to the job late in the build. | One bad loop blocks automatic backfills of its range until it is excluded. |

## Scope and data

- Raw data: only missing points are loaded, whatever the mode. Recalculation follows your answer: **RECALCULATE_ALL by
  default** for every trigger (setting `Backfill__RecalcMode`).
- Plant OT layout: `root.traverse.ua.cpa.**.{loop}`, each parameter a measurement, ms timestamps.
  - Each loop's device is found by its loop id and kept for 1 hour.
  - A loop missing on the OT side, or found twice, is skipped with that reason.
- Readiness and the preview's "available on OT" count PV only. SP, OP and MODE are stored on change, and the loader holds
  their last value.
- Each parameter starts from its last value before the range, however old, as live does.
- MODE numbers are mapped through the source's mode map, exactly as live.
- P, I, D and GW extras are read too, so a backfilled sample equals a live one.
- Late MQTT samples (gateway store-and-forward) go to the backfill path automatically. This is your decision 11.
  - "Late" means older than the newest value of the same signal by more than the allowed skew.
  - MQTT retained messages never count as late.
- Late samples come in batches of at most 60 minutes, at most 20,000 buffered per loop (about 290 MB worst case), and at
  most 1,000 samples per second.
- The late path seeds each loop from our own historian, because late MQTT has no OT source.

## Automatic gaps

- Automatic runs read the single active OT IoTDB source. If there are several, set `Gaps:OtSourceId`. With none, the
  gap waits: "no OT IoTDB source".
- A gap of a retired loop is dismissed: "loop retired".
- Automatic runs merge gaps of the same source only when they overlap or are at most 1 hour apart.
- After 3 failed automatic attempts, a gap becomes "needs a person", with one notification. Retry on the gap list starts
  a manual run.
- A gap that is still open is loaded up to now minus 10 minutes, and stays open from there.
- An automatic or late run that loaded nothing ends "nothing to load" without a recalculation. The exception is a failed
  run that wrote into the same range: then the recalculation still runs.
  - After you cancel a run part-way, finish the range with a manual run.
- The automatic scheduler assumes one ingestion-service instance.
- Deferred: replaying the gateway's late samples in time order. This is no worse than v2.10.0.

## Recalculation

- Recalculation runs as a separate bounded Flink job that reuses the live calculations.
  - The job splits the range into pieces of at most 48 hours, run one after another, because of memory at the plant.
  - Only one backfill recalculates at a time; the others queue.
  - Each job may run 180 minutes. That limit is not measured yet; Phase 6 measures it.
- Only 12 h and 24 h windows are recalculated (live fuses no 4 h windows). cplm-api passes the window kinds to the job,
  so the two always agree.
- Recalculated results replace the official result, and the old row is kept as a revision. The replaced row takes the
  recalculation's bundle hash.
- In RECALCULATE_ALL, a row whose result is unchanged is skipped. Otherwise a 7-day plant-wide run would write about
  1.7 GB of revisions.
- Windows that hold historian samples written before this release (no stored quality) can only fill missing rows, never
  replace existing ones.
- The job reads with the bundle settings deployed at each time. Settings change only at a deployment.
- Completion waits until cplm-api has stored every result, then marks the affected KPI days for recalculation. After
  30 minutes it ends DONE with a note.

## Evidence, episodes, events

- An evidence set is archived only when the official row carries this run's id.
  - A complete set replaces an incomplete one. In RECALCULATE_ALL, a complete set may also replace a complete one.
  - "Incomplete" means points missing, or a G15 decision of insufficient data.
- Sets still waiting for their row do not slow the archive. Up to 5,000 checks run per pass.
- A backfill more than 13 days back: archived sets for days 13-30 then read "historian differs". This is correct.
- Episodes are rebuilt in RECALCULATE_ALL.
  - Episodes with user actions are only extended or split, never deleted.
  - A kept episode that was open closes as "not supported by recalculation".
- Recalculated condition and System Response events go on two new backfill-only topics that only cplm-api reads, never
  on the live topics, so live Fusion is untouched.
  - A live condition that overlaps a recalculated one is skipped and counted.
- Recalculated System Response events have no chart evidence.
  - Their models age by event time, so they never become "latest" over newer live models.
  - Reviewed models are never replaced.

## Flink safety

- Backfilled samples join the live Long job before the profile step. All 20 operator ids of v2.10.0 are unchanged, so
  the savepoint restores as it is.
- Backfilled samples older than the Long job's 24 h 10 min buffer are dropped on arrival and counted.
- A fix found on the way: the profile cache could give an older sample a bundle that only started later. It now checks
  both ends. This also corrects out-of-order live samples, so it goes in the release notes.
- Backfill topic arguments refuse every live topic.

## Known limits (in prod_decision.md)

- A condition longer than about 24.5 hours that crosses a 48-hour piece boundary is lost.
- The plant time zone must be an IANA name (Asia/Tehran).
- While the plant is down plant-wide, the Long job holds backfilled samples in memory. Phase 6 S21 measures how much.
- The historian has no tuning, dynamic class or VP-held data, so recalculated results may drift from live once the
  plant publishes these.
- A pre-existing bug, not fixed here: cplm-api drops live gate rows while Postgres is down.

## Engineering-only rulings

These are in the ledger and change no behaviour you would see: review minors fixed early, lane splits, contract key
names, idempotent writes, locking against concurrent edits, and table ownership and grants in the SQL.
