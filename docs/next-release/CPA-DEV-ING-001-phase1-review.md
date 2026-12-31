# CPA-DEV-ING-001 Phase 1 review: ingestion lag at Marun

| | |
|---|---|
| Reviews | CPA-DEV-ING-001 Rev A |
| Date | 2026-12-30 |
| For | CPA development lead (approval), then implementation |
| Code reviewed | `src/services/ingestion-service` at `c1a3deb6`, the v2.11.0 source running at Marun |
| Status | Phase 1 complete. No service code changed. Waiting for approval |

File references are relative to `src/services/ingestion-service/`.

---

## 1. Result

**The root cause is confirmed.** One consumer handles all messages, and it waits for Kafka to confirm each dead letter before it takes the next message. The producer waits 5 ms to fill a batch, so each dead letter costs about 7 ms. That limits ingestion to about 137 dead letters per second, at low CPU.

**The production figures fit this.** 8,249 dead letters per minute means at most 7.3 ms each. At 248 messages/s with 45/s registered, that gives a capacity of 68 % of the input, which is the measured value.

**The plan is right on Change 1 and needs correction on Changes 2 and 3:**

| Change | Verdict |
|---|---|
| 1. Drop unregistered points cheaply | **Approve, and widen it.** No dead letter of any kind may block the consumer, not only `LOOP_NOT_REGISTERED` |
| 2. Concurrent workers partitioned by loop | **Replace.** The bounded queue already exists, and one consumer is enough once the wait is gone. The real second bottleneck is on the output side: samples are sent to Kafka one at a time |
| 3. Lag and stall alarm | **Approve with corrections.** The proposed metric would raise false alarms, and nothing at Marun reads `/health` or `/metrics` today |
| Test T-2 | **Correct it.** As written it fails on a healthy system |

---

## 2. Measurements

The deployed code was run unmodified against its own Mosquitto and Kafka containers on the development PC. Between runs only the Kafka output step was changed.

| Run | Load | Output step | Result |
|---|---|---|---|
| E1 | 255/s, 17 % registered (plant mix) | as deployed | **62–101/s handled**, queue full at 10,000, sample age 29 s → 57 s and rising |
| E2 | same | dead letter sent, **not awaited** | 255/s handled, queue 0, age p95 1.6–4.8 s, no upward trend |
| E3 | 600/s, 20 % registered (T-1 load, 2 minutes) | same as E2 | 600/s handled by **one consumer**, queue ≤ 27, age p95 ≤ 1.4 s under load |
| E4 | 6,000/s requested | unregistered dropped | about 2,800/s handled. The consumer queue was empty, so the limit was MQTT delivery or the load generator |
| E5 | 1,000/s, then process killed and restarted, persistent session | as deployed | **10,004 of 19,989 messages lost** |
| E6 | registered loops only, Kafka frozen 60 s | as deployed | **every sample of that minute lost**, `kafkaFailures` stayed 0 |
| E7 | **1,171 registered loops** | as deployed | 3,800–4,800 samples/min of 14,052 expected |
| E9 | same as E7 | samples sent in batches | 13,800–14,000 samples/min |
| E10 | same as E6 | samples sent in batches | **nothing lost**: 1,925 of 1,925 samples delivered |

Processing one message costs about 40 µs of CPU (about 25,000/s on one thread), registered or not.

**Limits.** The development PC is slower and noisier than the plant host: a dead letter took 10–19 ms here against about 7 ms at Marun. The test had one Kafka broker; Marun has two. Use the comparisons between runs, not the absolute figures. E3 ran 2 minutes, not the 30 that T-1 requires.

---

## 3. Observations O-1 to O-9

| # | Verdict | Detail |
|---|---|---|
| O-1 | **Confirmed, one correction** | One session, QoS 1. `session_expiry_seconds 86400` has **no effect** because it is only applied when `clean_session` is false (`Services/MqttClientOptionsFactory.cs:43`). Every disconnect discards the broker's queue |
| O-2 | **Confirmed** | One consumer: `Pipeline/OtLoopSubscriber.cs:157-169` |
| O-3 | **Confirmed, one correction** | Each dead letter is awaited (`OtLoopSubscriber.cs:210, 261`). `LOOP_IDENTITY_MISMATCH` does **not** compare the topic with the registered binding. It means the payload contradicts its own topic (question 3) |
| O-4 | **Confirmed** | Only the topic name can be set. An empty value falls back to the default |
| O-5 | **Confirmed** | Flushed every 10 s, one row update per source. With about 1,094 unregistered names that is up to about 6,500 updates/min |
| O-6 | **Corrected** | See below |
| O-7 | **Partly corrected** | `ingestion_source_latency_ms` already measures lag, but its buckets end at 102 s and nothing scrapes it at Marun. Warnings were probably hidden rather than absent: Marun is documented as running at log level `Error`, and these are warnings |
| O-8 | **Confirmed** | `vp`, `asset_uuid` and `schema_version` are also sent when present. Ingestion does **not** produce `traverse.cpa.live.loop.metrics`; the Flink job `LoopLiveRbeJob` does |
| O-9 | **Confirmed** | `area`, `device`, `site`, `equipment` and `item` are checked against the topic when present |

**O-6 in detail.** The grid emits exactly one sample per loop per 5 s of **wall-clock** time (0 of 1,540 slots had two). The sample carries the time of its newest value.

- **While lag grows**, plant time advances slower than the clock. The historian gets extra rows (1.4 per slot) and no holes.
- **While a backlog drains fast**, several plant slots fall into one tick and holes appear.
- **At the 15:21:27Z restart**, the broker's queue was discarded. Expect a hole from about 15:05Z to 15:21Z. Automatic backfill should have picked it up because it is longer than 10 minutes. **Please check** `ingestion.data_gap`.

**Where the backlog sat.** The first 10,000 messages (about one minute) wait inside ingestion. Only the rest queue at the broker.

---

## 4. Assumptions A-1 to A-6

| # | Verdict | Detail |
|---|---|---|
| A-1 | **Confirmed** | E1 against E2. There is no database access per message |
| A-2 | **Confirmed** | In-memory dictionary, refreshed every 60 s (`Pipeline/LoopRegistryCache.cs:90`) |
| A-3 | **Confirmed**, but not needed | The grid and the gap detector each use one shared lock, so parallel workers would mostly wait for each other |
| A-4 | **Confirmed, with a consequence** | The handler returns when the message enters the queue, so messages are acknowledged **before** they are processed |
| A-5 | **Confirmed**, but not needed | Accepting a value is thread-safe |
| A-6 | **Confirmed** | E9 and E10, no sample out of order |

---

## 5. Review questions

**1. Where is the time spent?** In `ProcessAsync` → `DeadLetterAsync` → `PublishDeadLetterAsync` → `ProduceAsync`, awaited (`OtLoopSubscriber.cs:210`, `:261`; `Pipeline/LoopSamplePipelineProducer.cs:78`). The producer uses `LingerMs = 5` and `Acks = All`. With one message in flight, the full linger is paid every time.

**2. What happens to a message for an unregistered loop?**

| Step | Awaited |
|---|---|
| Parse the topic | no |
| Parse the JSON payload | no |
| Compare payload with topic | no |
| Look up the registry (fails) | no |
| Count it in the unknown-source list (memory) | no |
| Log, at most once per 30 s per reason | no |
| **Write the dead letter to Kafka** | **yes** |

**3. What triggers `LOOP_IDENTITY_MISMATCH`?** The payload's `site`, `area`, `device` or `equipment` differs from its own topic (`Pipeline/OtConsistencyValidator.cs:12-31`).

- A registered loop that **moves** to another unit or line keeps flowing, because the unit and line are never compared with the registry.
- If its payload still names the old area, **every message of that loop is lost**. It appears only in the dead-letter topic (kept 3 days in the topic plan), not in the unknown-source list.
- This is not happening now. The 847 filters still accept any unit and line, and dead letters are 0.

**4. Existing concurrency settings?** None. MQTTnet 4.3.7.1207 with the managed client; no receive maximum is set. A bounded queue of 10,000 is fixed in code (`OtLoopSubscriber.cs:42-44`).

**5. When is QoS 1 acknowledged?** When the message enters the in-process queue, before processing and before Kafka. **Today's guarantee is therefore weak:** a crash loses up to 10,000 acknowledged messages (E5).

**6. How does the grid pick a value?** It takes the newest value held for each signal and stamps the sample with the newest source time among PV, SP, OP, VP and MODE. If nothing advanced, no sample is sent (`Pipeline/LoopJoiner.cs:365-433`).

**7. Which metrics and alerts exist?** `/metrics` has counters for messages, dead letters, parked messages, samples and Kafka failures, plus loops by state and source latency. Per-loop state is at `/api/ingestion/loop-health`.
**At Marun nothing reads them:** Prometheus, Grafana and Alertmanager are not deployed there. The daily check passes at 500 samples/min or more, so it would have reported OK throughout this incident.

**8. Who relies on `LOOP_NOT_REGISTERED` dead letters?** No service and no screen. These must change with it:

- `scripts/test-ot-loop-ingestion-e2e.ps1:336-357`
- `tests/ingestion-service.Tests/OtSubscriberIntegrationTests.cs:135, 150`
- `docs/ot-data-integration/09` §5 and `10` §5–6. The runbook describes replaying these records after a loop is registered; that option ends. Automatic backfill covers the need when the OT historian has the data.

---

## 6. Problems the plan does not cover

1. **Samples are sent one at a time** (`OtLoopSubscriber.cs:330-353`). At about 7 ms each, the limit is roughly **700 loops** per 5 s grid at Marun. Registering most of the 1,171 points would lose samples even with Change 1 in place.
2. **A Kafka stall loses samples silently.** The code comment says the queue fills and the broker holds the messages. It does not: the consumer keeps running and overwrites the held values. The live gap detector does not see the loss either, because it counts received messages.
3. **`/health` returns HTTP 503 whenever it is `Degraded`** (`Program.cs:140-146`). A lag alarm would make a working service look down to every caller of the gateway health address.
4. **Checking the registry first exposes a database fault.** The unknown-source table stores the payload as JSON. Today only parsed payloads reach it. After the change, one malformed message could make every batch write fail and retry forever. The design below prevents this.

---

## 7. Proposed design

### Change 1: nothing on the message path waits for a dead letter

- New order: topic → registry → payload → consistency → parameter. An unregistered loop is counted and dropped before its payload is parsed.
- **All** dead letters go through a bounded, non-blocking writer with its own Kafka producer. When it is full, the record is dropped and counted.
- Dead letters remain for malformed payloads, bad timestamps, wrong value types, unknown parameters and identity mismatch, on registered loops. Topics that do not fit the template are also still dead-lettered.
- The unknown-source list keeps the latest payload per loop, checks once per flush that it is valid JSON, and flushes every 60 s instead of 10 s.
- `Ingestion__UnregisteredPolicy` = `count` (default) or `deadletter`. I recommend leaving out `count+sample`, because the unknown-source list already keeps one example per loop.
- Reuse the existing metrics `ingestion_ot_parked_total{reason}` and `ingestion_ot_deadletter_total{reason}`. Add `ingestion_ot_deadletter_dropped_total`.

### Change 2: keep one consumer, fix the output side

- Each grid tick puts its samples into a bounded outbox. A separate task sends each tick as one batch and waits for that batch. Failed samples are re-sent before the next batch, so the order per loop holds.
- The grid never stops during a Kafka stall. Samples are kept and delivered afterwards.
- If the outbox fills, the oldest samples are dropped, counted and logged as an error.
- **Delivery guarantee: stronger than today.** A crash loses at most the queue (2,000 messages instead of 10,000) plus unsent samples. Today a Kafka stall loses those samples in any case.
- **Keep `clean_session true`.** With a persistent session the broker would replay an outage in seconds, the grid would keep only a few values, and the live gap detector would record no gap to backfill.

### Change 3: lag and stall alarm

- **Lag** = receive time minus source time per message, as fleet p95 and maximum over the last 60 s, or the age of the oldest unsent sample if that is larger.
- The plan's metric (age of the newest **emitted** sample) also rises when a loop is simply quiet. With 77 loops, four quiet loops would push p95 over 60 s.
- A nearly full queue is a second trigger, because it does not depend on clocks. The plant gateway clock was measured 132 s ahead in September.
- **Stall** = connected, but no message for `StallSeconds`.
- Silent registered loops are listed in `/health` (count and first names) for information only. A stopped unit is not a fault.
- `/health` shows `Degraded` with the values but answers **HTTP 200**. 503 stays for a lost database.
- Per-loop lag goes into `/api/ingestion/loop-health`, not into a metric label. The service's rule is no loop names in metrics (`Pipeline/IngestionMetrics.cs:5-9`).
- One error-level log line on entering and one on leaving the state, so it shows at Marun's log level. `migration/daily-check.sh` gets a lag check.

### Settings

| Setting | Default |
|---|---|
| `Ingestion__UnregisteredPolicy` | `count` |
| `Ingestion__UnknownFlushSeconds` | 60 |
| `Ingestion__QueueCapacity` | 2,000 |
| `Ingestion__OutboxCapacity` | 50,000 samples (about 54 minutes for 77 loops) |
| `Ingestion__DeadLetterCapacity` | 10,000 |
| `Ingestion__LagWarnSeconds` | 60 |
| `Ingestion__StallSeconds` | 120 |

`Ingestion__Workers` is not needed.

### Files

| Area | Files |
|---|---|
| New | `Pipeline/SampleOutbox.cs`, `Pipeline/DeadLetterWriter.cs`, `Pipeline/FeedHealth.cs`, `Models/IngestionOptions.cs` |
| Changed | `Pipeline/OtLoopSubscriber.cs` (431 lines, so publishing moves out), `LoopSamplePipelineProducer.cs`, `UnknownSourceInventory.cs`, `IngestionMetrics.cs`, `SubscriberStatusRegistry.cs`, `LoopHealth.cs`, `Program.cs`, `appsettings.json` |
| Operations | `infra/docker/docker-compose.yml` (settings), `migration/daily-check.sh` |
| Documents | `docs/ot-data-integration/09`, `10`, `prod_decision.md`, `changes_tracker.md`, release notes, runbook |

**Migration:** none. Only the ingestion image changes; Flink is not touched.

---

## 8. Tests

| # | Change to the plan |
|---|---|
| T-1 | Keep. Run the full 30 minutes |
| T-2 | **Correct.** Count slots by `ingest_ts_ms`, not `event_ts_ms`. On a healthy feed 50 % of samples carried an event time in the previous slot, because the tick fires a fixed fraction of a second after the boundary |
| T-3 | Keep. Today a 1,000-message burst blocks the consumer for about 7 s, longer than one slot. This probably explains the 29–30 November incident |
| T-4 | Keep, using the existing metric name |
| T-5 | Keep. Expected: the broker's queue is lost on a disconnect and the gap is backfilled |
| T-6 | Keep. Throttling Kafka is detected through the age of unsent samples |
| T-7 | Run the ingestion test project, not the full suite |
| **T-8 new** | Kafka frozen for 60 s: no sample lost |
| **T-9 new** | 1,171 registered loops: one sample per loop per slot |
| **T-10 new** | Process killed under load: loss no larger than the queue plus unsent samples |
| **T-11 new** | Malformed payload from an unregistered loop: the unknown-source flush still succeeds |

---

## 9. Decisions needed

| # | Decision | Recommendation |
|---|---|---|
| 1 | Replace partitioned workers with batched sending | Yes |
| 2 | Leave out the `count+sample` policy | Yes |
| 3 | `/health` answers HTTP 200 when only the feed is degraded | Yes |
| 4 | Where the alarm appears at Marun | Error log and daily check in this release; a row on the Pipeline Health page in the next frontend release. **Until then nobody is alerted within minutes** |

## 10. Checks at the plant

1. **Is any registered loop published on two branches**, for example `SYS` and `U100_…`? Both the wildcard and the 847 filters accept both, and the values would mix into one loop.
2. **How many loops are active in the registry?** 997 samples/min is more than 77 loops can produce (924). Either at least 84 loops are flowing or the count covered more than 60 s.
3. **Was the 15:05Z–15:21Z hole backfilled?** See section 3.

The 847-filter workaround is safe to keep until the release. A loop registered in the meantime still needs its filters added by hand.

## 11. Before Phase 2

- **Branch from `feat/loop-types`.** `main` and the main `AMS-open` folder still hold the ingestion code of 3 November.
- **`feat/loop-types` is not on the remote.** 192 commits, including the source running at Marun, exist only on the development PC. Pushing it should not wait for this release.
