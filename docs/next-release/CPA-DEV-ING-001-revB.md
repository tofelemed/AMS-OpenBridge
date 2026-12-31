# CPA-DEV-ING-001 Rev B: CPA ingestion throughput, unregistered loops, late-feed alarm

| Document control | |
|---|---|
| Reference | CPA-DEV-ING-001 Rev B (replaces Rev A of 2026-12-30) |
| Date | 2026-12-31 |
| Audience | CPA development lead; whoever operates or changes the ingestion service |
| Component | `traverse-ingestion-service`, MQTT path of data source `f10c2493-9538-4093-9f55-25d709d9a8b0` ("HDPE OT loops (PIDParams)") |
| Production baseline | CPA v2.11.0 (`c1a3deb6`), with the 847-filter workaround of 2026-12-30 15:21:27Z |
| Change record | CHG-454, release v2.11.1 |
| Status | **Implemented, tested on the development PC and built as v2.11.1** (bundle `release-out/v2.11.1-20261231` (156 MB, 64 checksums OK), source `c1737a1f`, image ingestion-service `5ab1672927cd` (PROD)). Not deployed. Production retest open (section 7) |
| Related | Phase 1 review (`CPA-DEV-ING-001-phase1-review.md`), CPA-CHG-20261230, CPA-INC-20261125 Rev C, risk R-19 |

Rev B records the behaviour confirmed in the code, the design as built, and the test results. Measurements and code references of the
old version are in the Phase 1 review and are not repeated here.

---

## 1. Problem and cause

On 2026-12-30 live values at Marun were up to 16 minutes old and fell behind by about 19 s per minute, while ingestion used 10 % CPU
and reported `Healthy`.

**Cause.** One consumer handled all messages one after the other. For each message it could not use, it wrote a dead letter and waited
for Kafka, about 7 ms. That allowed about 137 dead letters a second. In December the gateway began to publish about 1,078 more points,
so 83 % of the 248 messages a second belonged to loops that are not registered in CPA. The rest queued at the broker.

---

## 2. Behaviour before the change, corrected

| Rev A | Correct behaviour |
|---|---|
| O-1: `session_expiry_seconds 86400` applies | It has no effect with `clean_session true`. Each disconnect discards the broker's queue |
| O-3: identity mismatch compares the topic with the registered binding | It means the payload contradicts its own topic. A loop that moves to another unit keeps flowing |
| O-6: two samples per slot under backlog | At most one sample per loop and 5 s of clock time. While a backlog drained, plant-time slots were skipped |
| O-7: no lag measure exists | `ingestion_source_latency_ms` existed but ended at 102 s, and nothing reads metrics at Marun |
| A-4: the message is acknowledged after processing | It is acknowledged when it enters the in-process queue. A crash lost up to 10,000 acknowledged messages |
| Not in Rev A | Samples went to Kafka one at a time, which limited a source to about 700 loops |
| Not in Rev A | A Kafka stall lost every sample of that time, without an error or a counter |
| Not in Rev A | `/health` answered HTTP 503 for any `Degraded` state |

O-2, O-4, O-5, O-8, O-9 and A-1, A-2, A-3, A-5, A-6 are confirmed (details in the Phase 1 review).

---

## 3. Design as built

```
MQTT → queue (2,000) → one consumer: topic → registry → payload → consistency → parameter → values per loop
                                       │          │
                                       │          └ not registered: count, keep newest payload, done
                                       └ unusable: dead-letter writer (10,000 waiting, own producer)
5 s grid → sample outbox (50,000) → Kafka, one batch per tick
```

**Change 1, unregistered loops.** The registry check comes before the payload is read. A message of an unregistered loop is counted in
memory and written to `ingestion.unknown_sources` once a minute, with its newest payload. No dead letter of any kind is waited for. A
full dead-letter writer drops new records and counts them.

**Change 2, throughput.** Rev A asked for several workers partitioned by loop. This was replaced, with approval, by one consumer that
never waits plus an outbox on the output side:

- The grid puts the samples of a tick into the outbox and goes on. One task sends each tick as one batch and starts the next one only
  after Kafka has confirmed it, so the samples of a loop stay in order. Refused samples are sent again first.
- Database work (loop state, unknown sources, gap register) has its own timers and cannot stop the grid.
- The service asks the MQTT broker for a window of 1,000 messages (MQTT 5 `Receive Maximum`). Without it a Mosquitto broker sends 20
  messages and then waits for our acknowledgements. Both work, but with 1,171 loops the larger window makes the values 1 to 2 s fresher
  (section 6). Nothing changes on the broker.
- A sample that Kafka can never take, for example with a MODE text of more than 1 MB, is dropped, counted and logged as an error. v2.11.0
  sent it again for ever, and no loop delivered any more.
- When the outbox is full, the oldest samples are dropped, counted and logged as an error. When Kafka is back, the hole is recorded as
  one data gap of the whole source, and the automatic backfill takes it.

**Change 3, alarm.** A feed is `Degraded` when one of these holds:

| Sign | Limit |
|---|---|
| Data arrives late: receive time minus source time of changed values, for more than 5 % of the loops and never for one loop alone | over 60 s, for 10 s |
| The oldest sample waits for Kafka | over 60 s |
| The message queue is nearly full | over 80 %, for 10 s |
| No message arrives | 120 s |

It is healthy again after one clear minute. The state is in `/health` (`checks.feed`), with HTTP 200, because the service still works;
503 stays for a lost database. Values per loop are in `/api/ingestion/loop-health`, not in metric labels. Registered loops without data
are counted for information; a stopped unit is not a fault. `/health` needs no login, so the names of these loops are only in
`/api/ingestion/loop-health`.

At Marun, where no monitoring reads metrics, the alarm shows as an error line in the log at the start and at the end, and in
`migration/daily-check.sh`. **Nobody is alerted within minutes** until the Pipeline Health page shows it (next frontend release).

---

## 4. Settings

`Ingestion__<Name>` in the container, `INGESTION_<NAME>` in `.env`. All are optional. A wrong value falls back to the default with an
error in the log.

| Setting | Default | Meaning |
|---|---|---|
| `UnregisteredPolicy` | `count` | `deadletter` also writes a dead letter per message, for a diagnosis |
| `UnknownFlushSeconds` | 60 | how often the unknown sources are written to the database |
| `QueueCapacity` | 2,000 | messages waiting to be processed; the rest waits at the broker |
| `OutboxCapacity` | 50,000 | samples waiting for Kafka: 54 minutes at 77 loops, 3.5 minutes at 1,171 |
| `DeadLetterCapacity` | 10,000 | dead letters waiting for Kafka |
| `LagWarnSeconds` | 60 | limit for late data and for the wait for Kafka |
| `StallSeconds` | 120 | time without any message |

Rev A's `Ingestion__Workers`, the Kafka batch settings and the policy `count+sample` were left out: the first is not needed, the second
stayed as they are, and the unknown-source list already keeps one example per loop.

**Metrics.** The existing names were kept: `ingestion_ot_parked_total{reason}` (unregistered) and `ingestion_ot_deadletter_total{reason}`.
New: `ingestion_ot_deadletter_dropped_total`, `ingestion_samples_dropped_total`, `ingestion_feed_lag_seconds{stat}`,
`ingestion_feed_degraded`, `ingestion_message_queue_depth`, `ingestion_unsent_samples`.

---

## 5. Delivery guarantee

| Event | Before | Now |
|---|---|---|
| Process killed | up to 10,000 waiting messages lost | up to 2,000 waiting messages, plus samples Kafka had not confirmed and waiting dead letters |
| Kafka stalls | every sample of that time lost, without a sign | nothing lost until the outbox is full; then the oldest, counted and recorded as a gap |
| Kafka stalls and the process stops | the same | unsent samples lost; the start-up check finds a hole of 10 minutes or more |
| Planned stop | the same as a kill | samples already made are sent, for up to 2 s |
| MQTT broker disconnects | broker's queue lost | the same (`clean_session true` stays). A gap of 10 minutes or more is backfilled |
| Dead letters | waited for | up to 10,000 can be lost in a crash. This is the only point that is weaker, by design. A payload over 8 KB is cut and its size noted |

`clean_session true` stays on purpose: with a kept session the broker would replay an outage within seconds, the grid would keep only a
few of the values, and no gap would be recorded.

---

## 6. Tests and results

Real image, own MQTT broker, one Kafka broker, own Postgres, on the development PC (rig: `tests/ingestion-load/README.md`). "Age" is the
age of the newest value when a sample is made. T-2 is checked in every run. T-2 was corrected: slots are counted by `ingest_ts_ms`,
because on a healthy feed the event time of a sample often belongs to the slot before.

**All tests passed; T-9 only when the service gets its CPU time (see below the table).** 600 messages a second, 20 % of them for 77
registered loops, unless the row says otherwise. T-6, T-8 and the two extras ran before the MQTT window was raised to 1,000; all other
rows are the final code.

| Test | Result |
|---|---|
| **For comparison:** v2.11.0, 2 min | about 12,700 of 72,000 messages processed; empty slots; 12,661 dead letters; health "Healthy" |
| **T-1** 30 min | **Pass.** 1,080,895 of 1,080,895 messages processed. Age p95 1.07 s, max 2.83 s; first half 1.09 s, second half 1.05 s, so no trend. Queue at most 75 of 2,000. Memory 213 to 223 MiB after the start. CPU 51 % of one core on average, 150 % at most |
| **T-2** order and grid, in T-1 | **Pass.** 27,643 slots: none empty, none with two samples, nothing out of order |
| **T-3** 1,000 extra messages every 45 s | **Pass.** 3,773 samples, no empty slot. Age p95 1.2 s, max 3.6 s |
| **T-4** unregistered and malformed, in T-1 | **Pass.** 863,997 unregistered sent and 863,997 counted. 899 malformed sent and 899 dead letters, no others |
| **T-5** MQTT broker restarted | **Pass.** Reconnects and subscribes again. 7 of 107,965 accepted messages lost in the restart, 4 of 2,695 slots empty, nothing double |
| **T-6a** feed stopped for 3 min | **Pass.** `Degraded` after 120 s ("no message for 120 s"), `Healthy` after the return. Empty slots only during the stop |
| **T-6b** Kafka stopped for 100 s | **Pass.** `Degraded` after 61 s ("samples have waited 61 s for Kafka"), then `Healthy`. No sample lost |
| **T-7** ingestion test project | **Pass.** 934 of 934, then the 131 tests around the last changes again (MQTT window, unsendable sample, size of dead letters, no loop names in `/health`). The 26 database tests were not run; they cover two stores this change does not touch |
| **T-8** Kafka frozen for 60 s | **Pass.** 3,234 samples, no empty slot, nothing double |
| **T-9** 1,171 registered loops, 1,400/s | **Pass, 3 of 3 runs of 5 min with CPU priority.** 69,089 slots each: none empty, none with two samples, nothing out of order. Age p95 1.8 to 1.9 s, max 4.8 s. CPU 67 % of one core. Without CPU priority, on the overloaded PC, one of two runs failed |
| **T-10** process killed under load, broker session kept | **Pass.** Running again after 20 s. Only the four slots of the downtime are empty, nothing double |
| **T-11** malformed payloads from unregistered loops, in T-1 | **Pass.** 87 sources with such a payload stored, no failed write |
| **Extra:** Kafka stopped for 12 min, room for only 1,000 samples | As designed: 10,241 oldest samples dropped and counted, exactly one whole-source data gap of 11.1 min. 2 of 3,621 samples arrived twice, see below |
| **Extra:** the image of the bundle itself, 2 min with malformed messages | 72,058 of 72,058 messages processed, no empty slot, values at most 3.4 s old, 59 malformed = 59 dead letters |
| **Extra:** a MODE text of 1.5 MB for one loop, 2 min, final code | Only the 2 samples with that text dropped and counted. The other 76 loops: no empty slot, values at most 4.6 s old |
| **Extra:** `UnregisteredPolicy=deadletter` | 57,598 dead letters for 57,598 unregistered messages, no empty slot, age max 3.4 s |

**T-9 and the CPU.** The development PC runs 37 containers on 6 CPUs, and programs there wait for a CPU 40 to 50 % of the time.
Without priority the first run left 784 of 67,918 slots empty and values were up to 43 s old; the second run had no empty slot and values
up to 8.4 s old. Then the rig got CPU priority, and the old and the new MQTT window ran in turns, three times each:

| MQTT window | Empty slots | Age p95 | Age max |
|---|---|---|---|
| 20 (the broker's own value) | 0, 0, 0 | 2.6 to 3.8 s | 4.3 to 5.6 s |
| 1,000 (this release) | 0, 0, 0 | 1.8 to 1.9 s | 3.3 to 4.8 s |

So the empty slots came from the missing CPU time, not from the window. With all loops registered the service needs a host that is not
overloaded. At today's plant load (T-1) it also passed without priority: in that run it had no CPU for 4.5 minutes in total, and the
values were at most 2.8 s old.

**Samples that arrive twice.** After a Kafka stop of more than about 5 minutes the service sends unconfirmed samples again, and Kafka may
already have had some of them. Both copies are identical. This is not new: v2.11.0 also tried again after a failure, and the loop
samples are specified as "at-least-once" (`docs/ot-data-integration/09`). The Short Feature and Response jobs drop exact duplicates, and
IoTDB overwrites the same time stamp.

**Limits of the rig.** One Kafka broker instead of the plant's cluster, generated values, and a busy development PC. The proof under real
conditions is the production retest in section 7.

---

## 7. Deployment and production retest

Runbook with commands, expected results and rollback: `v2.11.1-PROD-RUNBOOK.md`. Order:

1. Deploy the image with the 847 filters in place and check it.
2. Put the 11 wildcard filters back, with a backup and a guard on the current value.
3. Watch it: `live-latency.sh`, `sub-mix.py`, samples and dead letters per minute, CPU, health.
4. If the age rises again, put the 847 filters back (one command) and report it.

The constraints of Rev A hold: `deploy.sh --prod --skip-migration`, no `ALLOW_FLINK_SUBMIT`, no database migration, rollback tag
`pre-v2.11.1` before the deployment.

---

## 8. Open items

| Item | Who |
|---|---|
| Decide the date of the deployment | CPA development lead |
| Is any registered loop published on two branches, for example `SYS` and `U100_...`? Its values would mix into one loop | plant check |
| How many loops are active in the registry? 997 samples a minute is more than 77 loops can make | plant check |
| Was the hole of 30 Dec, about 15:05 to 15:21 UTC, backfilled? | plant check, runbook B |
| Alarm on the Pipeline Health page | next frontend release |
| Change 4, subscription built from the registry | decide after the production retest. The throughput no longer requires it |
