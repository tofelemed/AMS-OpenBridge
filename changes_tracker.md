# Changes Tracker — pending production deployment

Running log of every change made since **2026-09-09**, kept so the prod release can be
reviewed as one set instead of reconstructed from git. Read top to bottom, then work the
[Deployment checklist](#deployment-checklist).

- **Branch:** `feat/ot-loop-ingestion`
- **Target:** Marun on-prem (air-gapped — images move by file, see the migration runbook)
- **Status legend:** ✅ done & verified · ⚠️ done, verification limited · ⬜ not started

---

## Summary — what a reviewer needs to know

Three problems are addressed here, all found while diagnosing *"G0 passes but the fleet
never produces a verdict"*:

1. **The MODE map was inverted**, so every controlling loop was excluded on G1 and only
   out-of-service loops were analysed. Root cause of the reported symptom. **Fixed by
   configuration, not code** — plus code so it can never fail silently again (CHG-003).
2. **The good-error band was a hardcoded 0.5 absolute EU**, making G3 unreachable for any
   loop not scaled 0–100. Now a fraction of the declared PV span (CHG-004).
3. Two ingestion changes committed earlier in the session (process-time `event_ts_ms`,
   quality = OT's verdict) are on the branch but **not yet in prod** (CHG-001, CHG-002).

Separately, a fourth defect found on **2026-09-10** while diagnosing the **/cpm/replay**
page: every raw-slice trend read returned 500, because the historian asked IoTDB for exactly
the one row count it refuses (CHG-009). Unrelated to the gate work and independently
deployable.

Fifth, also **2026-09-10**: **valve positioner feedback (VP)** is now carried end to end by
default, and the `param_roles` config trap that could black out every loop from one save is
closed (CHG-010). Ingestion-service only; the registry, Flink and the historian already
handled VP.

Sixth, **2026-09-10**: the Data Source wizard **deleted the whole `loop_ingest` block on every
save** (CHG-012) — the most probable reason production's `mode_value_map` was missing rather
than merely wrong. Frontend only, rides the CHG-006 rebuild.

Seventh, **2026-09-13**: the two CPM pages the plant reported as slow (**Overview**,
**Performance**) sorted the whole gate table on every fleet read — at plant size that is an
HTTP 500 at the 30 s timeout, not "slow". Fixed as **CHG-023**, shipped separately as
**release v2.4** (cplm-api, ams-frontend, historian-bff + three online indexes); the page sweep
also fixed `/calculations` (same failure), `/loops`, `gates/latest`, `/pipeline-metrics` and
the snapshot seed. See [Release v2.4](#release-v24--what-to-build-and-run). **CHG-024** then turned
the five remaining per-loop / per-item fan-outs into batch calls (readiness → resolver batch,
resolver → asset-model by-paths, bulk republish-evidence, Windows comparator, Governance roles);
it is **not in a release yet** — the four services to rebuild are listed in the entry.
**CHG-025** (also unreleased) fixes the Performance matrix search (the heatmap payload was cut
at 100 loops) and moves the Window inspector's detail sections onto a per-window sub-page.

**Service rebuilds required (v3):** `traverse-ingestion-service`, `cplm-api`, `historian-bff`, the
**frontend**, and the **Flink jar** (the three CPLM jobs must be *cancelled and resubmitted* — a restart deploys
nothing, see CHG-008). No database migration. One config edit per data source. The exact
service list and the scripts to run are in [Release v3](#release-v3--what-to-build-and-run).

### Verification status (2026-09-09)

The whole set was built and run on a full local stack — infra, gateway, auth, asset-model,
cplm-api, ingestion-service, frontend, Flink (10 jobs) — fed by the OT gateway simulator over
the mosquitto OT-broker stand-in.

| | Result |
|---|---|
| `test-ot-loop-ingestion-e2e.ps1` | **17 passed, 0 failed** (CHG-001/002/003 + CHG-007) |
| CHG-004 band discrimination | **proven** on the clean production jar — see the table in CHG-004 |
| CHG-006 registry round trip | **proven** against the live API — see CHG-006 |
| CHG-009 replay raw slice (2026-09-10) | **proven** on the live stack — full cursor walk returns IoTDB's own row count, see CHG-009 |
| CHG-010 VP end to end (2026-09-10) | `test-ot-loop-ingestion-e2e.ps1` **23 passed, 0 failed** on the rebuilt image (17 prior + 6 VP/overlay steps); ingestion unit tests **134/134** (was 115) |
| Frontend | built, deployed, and the served `LoopRegistry` chunk carries the new UI |
| Automated regression tests | ingestion-service only (134). The Flink suite still does not compile (Risks) |

---

Eighth, **2026-09-16**: **v2.5 Phase 1** (spec v6 Slice 1) — per-role provenance on the samples tuple,
protocol-specific quality, corrected G2/G4/G10/G11, fusion v2 with fault-scoped confirmation, episodes
that survive missing evidence, immutable run identity + evidence store + replay isolation, and the
Instrumental NE107 transmitter-health context end to end (CHG-026). Needs cpm-07 / cpm-07b / cpm-08,
five new Kafka topics, two new Flink jobs and the `quality_protocol` config on every loop data source.

Ninth, **2026-09-17**: **v2.5 Phases 2 and 3** — G12 is a real system-response analysis (event capture, bounded
estimation, holdout validation, model-domain frequency outputs), every gate emits its exact intermediates into a
checksum-verified evidence store with an immutable-selection workbench (17 views), G13 is an aligned peer analysis,
the registry stores the loop model separately from the tag prefix (CHG-027); and the gate configuration is governed
end to end - a 165-property catalogue as code with one hash, drafts → validate → shadow → hash-bound approval →
signed bundles that every property-reading Flink job ACKs before they take effect, one effective bundle per loop by
event time, rollback as a new deployment (CHG-028). Adds two Kafka topics, the Response job, `CPLM_GATE_CONFIG_KEY`
on the Flink containers and `traverse-auth-service` to the rebuild list (a revocation-epoch rounding found on the lab).
**Phase 4 started 2026-09-17 on the user's go**: every suite green on the clean tree, the five v2.5 images rebuilt
and running on the lab for the user's test tour ([WHATS-NEW-v2.5.md](WHATS-NEW-v2.5.md)); the reliability / load
probes, the bundle build and the tag follow that tour - see [Release v2.5](#release-v25--what-to-build-and-run).

## v3 DEPLOYED to Marun — 2026-09-10

Deployed from commit `78ef6ce`, release `release-out/v3-20260910` (968 MB). Order followed
[migration/V3-DEPLOY.md](migration/V3-DEPLOY.md).

| Step | Result |
|---|---|
| Transfer + `sha256sum -c` | 10/10 OK incl. every `ops/` path |
| MODE map (CHG-003, no deploy) | `PUT 200`; wire went from raw `1`/`2` to **AUT 62% / MAN 7% / IMAN 6% / UNKNOWN 25%** |
| 5 images loaded, all fingerprinted PROD | ingestion, cplm-api, historian-bff, ams-flink, frontend |
| Flink (CHG-004 engine half) | JAR replaced, both containers removed, **4 × RUNNING** with fresh start times 17:46 |
| `paramRoles` (CHG-010) | `"VP": "vp"` present |
| historian-bff (CHG-009) | `/raw/cursor` returns JSON, no 500 |
| cpm-01 | 14 registry + 56 tag-map rows |
| cpm-02 | **171 loops with all four bounds**, `still_undeclared = 0` |
| republish-evidence | **175/175 → 200**, zero 429s at `sleep 0.5`; the 14 new loops now carry 5 signal assets each |

**Found during the deployment, all confirmed live:**

- **The stored OP ranges were placeholders, not data.** All 157 "overwritten" rows held
  `{"opMin":0,"opMax":100}` written at onboarding, so the workbook replaced a default rather
  than a measurement. `LIC10601`'s impossible **OP 235.58 %** corroborates the workbook
  independently: it only makes sense on that loop's real 0–300 range.
- **`TIC10704` (3..5) and `TIC30304` (100..155) confirmed by the plant** and loaded with the rest.
- **25 % of tuples carry `mode: UNKNOWN`** — a loop that has *never received* a MODE message,
  not an unmapped value. MODE is published on change, so a subscriber that restarts cannot learn
  a mode until it next changes. **OT question: does the gateway set the MQTT retain flag on MODE?**
  Without it these loops stay excluded at G1 indefinitely. Re-measure once the stack has settled.
- **`FIC30203` stopped publishing 2026-09-05 18:29** (IoTDB's last row) while `FIC10405` is
  current — the IoTDB writer is healthy, that loop's data is absent upstream. OT question.
- **`SERVICE_LOG_LEVEL=Error` is only partly applied.** It rides the `kafka-env` anchor, and
  `historian-bff` (among others) does not merge that anchor — it still logs at Info. The 94e1f8f
  log-volume fix is therefore incomplete; not a v3 blocker, but the disk lesson is only half learnt.
- **V3-DEPLOY §F had a wrong URL**: `/api/hist/raw/cursor` binds `DateTimeOffset start/end`, so
  epoch-ms values 400 with an empty body. ISO-8601 required; `/raw` additionally needs `offset`.

---

## CHG-001 ✅ `event_ts_ms` carries OT process time

**Commit:** `9612db4` · **Service:** ingestion-service

`LoopJoiner` stamped tuples with the grid boundary from the *ingestion server's* wall clock.
It now uses the newest OT source timestamp among the tuple's members, and adds
`ingest_ts_ms` so lag and gateway clock drift stay measurable.

- A tick where no member advanced is **skipped, not re-stamped** — a repeated `event_ts_ms`
  would overwrite the previous row in IoTDB, which keys by device+timestamp.
- New metric `ingestion_loop_ticks_skipped_total`.

**Behaviour change downstream (no code):** Flink event time and IoTDB row timestamps become
process time. After an outage longer than the 2-minute watermark, backlog is dropped as late
— replay it through the IoTDB + recompute door, never the live topic.

**Verified:** 115/115 unit tests; live stream showed 0/40 messages on a grid boundary
(was 40/40), median source→ingest lag ~500 ms.

---

## CHG-002 ✅ Quality is OT's verdict only

**Commit:** `b0a4d98` · **Service:** ingestion-service

Tuple quality = worst-of the OT quality tags on pv/sp/op. The `stale_after_seconds` ageing
rule is removed entirely (config key, validation and joiner logic), because a setpoint
untouched for an hour is *unchanged*, not untrustworthy — and only the source may call a
value bad.

A stored `stale_after_seconds` in any existing config is now ignored — no migration needed.
Silence is still not mistaken for good data: a gateway that stops publishing advances no
timestamp, so the loop emits nothing (CHG-001's skip rule) rather than republishing
forward-filled values as GOOD.

**Verified:** 115/115 unit tests; live stream all `GOOD` with 4-day-old setpoints, which the
old 30 s rule would have marked `BAD`.

---

## CHG-003 ✅ MODE map: correct values, and never fail silently again

**Service:** ingestion-service · **Files:** `Pipeline/ModeVocabulary.cs` (new),
`Pipeline/OtLoopSubscriber.cs`, `Pipeline/OtIngestionHostService.cs`,
`Pipeline/IngestionMetrics.cs`

**The production problem.** `mode_value_map` was configured `{"4":"AUT","3":"CAS","2":"MAN"}`
— a guess, marked *"pending OT confirmation"*. The SME-confirmed CENTUM enum is
**1=AUT, 2=MAN, 3=CAS, 4=MAN IMAN**. So `1` (the only controlling mode, 12 of 21 loops in the
snapshot) was unmapped, passed through raw as `"1"`, failed the engine's auto vocabulary and
was counted **not-auto** → **G1 excluded every real loop**, while `4` — idle, SP = OP = 0 —
was labelled AUT and analysed. G0 stayed green throughout, which is why nothing looked wrong.

**Config change (do this first — no redeploy needed):**

```json
"mode_value_map": { "1": "AUT", "2": "MAN", "3": "CAS", "4": "IMAN" }
```

Use those exact tokens: the engine tests set membership (manual first, then auto) before its
substring fallback, and `AUT`/`MAN`/`CAS`/`IMAN` are all exact members. `3=CAS` **must** be
mapped — a cascade slave counts as auto, and leaving it out repeats the same silent exclusion
on a different subset. Saving changes the config fingerprint; the subscriber restarts itself
within 30 s.

**Code so this cannot recur silently:**

- `ModeVocabulary` mirrors the engine's auto/manual token sets.
- Per-value warning + `ingestion_mode_unrecognised_total` when a MODE the engine cannot
  classify is about to be published, naming the loop and the offending value.
- Startup warning when a `MQTT_LOOP_SAMPLES` source has an **empty** `mode_value_map`.

**Verified:** builds clean; 115/115 unit tests. Confirmed live: with the corrected map every
loop on `traverse.cpa.loop.samples.v1` carries `mode=AUT` and the CPLM jobs produce verdicts
for them; E2E 17/17. The unrecognised-value warning path is still not exercised (it needs a
deliberately bad map).

---

## CHG-004 ✅ Good-error band scales with the PV span

**Services:** Flink jar (all four CPLM jobs) + cplm-api
**Files:** `CplmLoopDynamicsProfile.java`, `CplmDynamicsParameterSetSupport.java`,
`CplmGateEngine.java`, `cplm-api/Services/CpmLoopRegistryService.cs`

`goodErrorPct` counted `|SP−PV| ≤ 0.5` in **absolute EU, hardcoded** — 0.5 % of span on a
0–100 loop, 0.05 % on a 0–1000 t/h flow, 50 % on a 0–1 fraction. Measured on HDPE: **0 of 6
temperature loops** inside the band (profile requires 50 % of samples), 3 of 6 level loops.
G3 was therefore unreachable for whole equipment classes, and OCE ≡ 0 with it.

The band is now `goodErrorBandPctOfSpan × (pvEngMax − pvEngMin)`, defaulting to
`0.005 × (100 − 0) = 0.5` — **byte-for-byte the old behaviour for any loop that declares no
PV range.** A declared range makes it proportional; an unusable range falls back to 0.5
rather than to zero (a zero band would silently WARN every loop).

- `CpmEngineeringRange` gains `PvMin`/`PvMax`, stored in `cpm.loop_registry.engineering`
  alongside `opMin`/`opMax` and broadcast on `cplm.loop.engineering` as `pvEngMin`/`pvEngMax`.
- The two evidence-publish sites (single + batch) were duplicate literals and are now one
  `EngineeringParameter()` helper — that duplication is exactly how one of them would have
  missed the new field.
- `goodErrorBandPctOfSpan` is overridable per loop/class through the existing parameter-set
  spine, so tuning it needs no code change.

**No loop declares a PV range yet, so this is inert until ranges are populated.** Entry is now
possible from the wizard, the CSV import or the API — see CHG-006. Rolling it out is a data
task, not a deploy task.

**Verified live (2026-09-09, full lab stack).** Three loops fed byte-identical PV/SP/OP/MODE
with |SP−PV| pinned at 2.0 EU, differing only in what they declare:

| loop | declares | band | `good_error_pct` | G3 |
|---|---|---|---|---|
| `ZZBAND_WIDE` | PV 0–100000 | 500.0 | **1.00** | **PASS** |
| `ZZBAND_NONE` | nothing | 0.5 | 0.00 | WARN |
| `ZZBAND_OPRNG` | OP 0–1 only | 0.5 | 0.00 | WARN |

`mae` was 2.00 on all three, so the only variable is the declared span. `ZZBAND_NONE` confirms
the undeclared case is unchanged, and `ZZBAND_OPRNG` confirms the merge is per-key: declaring
an OP range leaves the PV band alone. That loop also re-proved the OP half — OP fed at 0.5 on a
declared 0–1 range gave `saturation_pct 0.00`, i.e. it normalised to 50 % instead of reading as
pinned at the low limit.

**⚠️ Still not covered by an automated test** — see [Risks](#risks--pre-existing-issues). The
proof above is a manual lab run, not a regression test.

---

## CHG-006 ✅ Engineering ranges are enterable (closes the CHG-004 UI gap)

**Services:** cplm-api (read path) + frontend
**Files:** `cplm-api/Services/CpmLoopRegistryService.cs`, `frontend-ob/src/api/cpmApi.ts`,
`components/Cpm/AddLoopWizard.tsx`, `components/Cpm/csvImport.ts`,
`components/Cpm/BulkImportDialog.tsx`

CHG-004 shipped the mechanism but nothing could fill it: `CpmActivateRequest` had no
`engineering` field, so neither the wizard nor the CSV import could carry a range, and
`CpmLoopDto` did not return one — the wizard could not show or change a range it had never
been told about. Both holes are closed.

*Correction to an earlier draft of this entry:* an edit round-trip did **not** silently drop a
stored range. CHG-004's upsert is `COALESCE(@engineering::jsonb, …existing)`, and a live
round-trip confirms an omitted range is preserved. The real consequence of that same COALESCE
is the opposite one, and it is a genuine limitation: **a declared range cannot be cleared**
through the wizard or the API. Blanking the fields omits them, and omission means "keep".
Clearing one today needs a direct SQL update. Worth an explicit "clear ranges" affordance if
anyone asks for it; not a blocker, since a wrong range is corrected by overwriting it.

- **Read path:** `CpmLoopDto` gains `Engineering`, hydrated from `cpm.loop_registry.engineering`
  in both DTO SELECTs. Null when nothing is declared, so "absent" survives the round trip as
  absent rather than becoming a zero the engine would read as a real bound.
- **Wizard** (Classification step): PV min/max and OP min/max, prefilled in edit mode, with
  copy explaining that PV range scales the G3/OCE band and OP range feeds G10/G2r. Non-numeric
  input blocks Next; a **half-declared range is flagged** because the API defaults the missing
  bound (0 / 100) and would invent a span nobody wrote down. The Review step shows the ranges,
  or "not declared (PV band stays ±0.5 EU)".
- **CSV import:** four optional columns `pv_min, pv_max, op_min, op_max`, parsed to declared
  bounds only, with the same non-numeric error and half-declared warning per row. The
  downloadable template demonstrates both (row 1 PV-only, row 2 both).

**Verified live (2026-09-09):** against the running stack — `POST /loops/activate` with an
`engineering` block persists only the declared bounds to `cpm.loop_registry.engineering`;
`GET /loops` and `GET /loops/{id}` both return them; a wizard-shaped edit round-trip preserves
them; a loop declaring nothing stores `{}`, returns `null`, and emits **no**
`cplm.loop.engineering` parameter at all, so the engine keeps its 0.5 EU default. A
half-declared range (`pvMax` only) broadcasts `{"pvEngMin":0,"pvEngMax":500}` — the API really
does invent the missing bound, which is exactly what the wizard's half-declared warning and the
CSV row warning exist to prevent.

**Not verified:** the browser UI itself was not click-tested (no headless browser in this repo);
the wizard and CSV paths are covered only by typecheck, lint and build.

---

## CHG-007 ✅ Test fixtures that were green on the broken config

**Files:** `scripts/test-ot-loop-ingestion-e2e.ps1`, `ams-sims/sim_ot_gateway_mqtt.py`
**Ships no runtime code** — test fixtures only, but they are why the MODE bug survived.

Found while proving CHG-003 on the lab. The E2E created its data source with
`mode_value_map = @{ '4' = 'AUT' }` — the same wrong map production was running — and then
asserted `mode -eq 'AUT'`. **So the test passed green for exactly the reason the plant was
broken.** It now creates the SME-confirmed map and says why in a comment.

The simulator published `MODE = 4.0` unconditionally. Under the corrected map that is `IMAN`,
i.e. manual, so every simulated loop is excluded at G1 and the CPLM chain downstream of
ingestion proves nothing. `--mode` now selects the value, defaulting to `1` (AUT) so the feed
lands in the analysed path; pass `--mode 4` to exercise the exclusion path deliberately.

Two more fixture defects surfaced in the same run and are fixed here:

- **The first gateway call of every run failed.** `$GatewayBase` defaulted to `localhost`,
  which resolves to `::1` first; PS 5.1's `Invoke-RestMethod` blocks on the IPv6 attempt for
  the full `-TimeoutSec` before falling back, so check 1 timed out while `curl` answered the
  same URL in 0.75 s. Later calls reuse the fallen-back stack, which is why exactly one check
  failed. Defaults are now `127.0.0.1`.
- **The `FIC99999` parking probe was a race.** The sim published the unregistered sentinel at
  `t=0` and then not again for 300 s, but the subscriber needs up to 30 s to connect — so the
  only probe was lost and the check failed on timing, not behaviour. The sim now sends one
  extra probe at `t=45 s`, leaving the 300 s steady rate (and the DLQ-flood protection it
  exists for) untouched.

**Verified:** after the fix every loop on `traverse.cpa.loop.samples.v1` carries `mode=AUT`,
`quality=GOOD`, and the CPLM jobs produce gate verdicts for them.

---

## CHG-008 ⚠️ Deployment traps found while deploying this change set

Not code — two ways this release can appear to deploy and not deploy. Both bit during the
lab run, and the first would have shipped **nothing** to prod while looking successful.

**1. A Flink jar rebuild does not reach a running HA cluster.** The cluster runs
`high-availability.type: zookeeper`. On restart the JobManager logs
`Recovered JobGraph(jobId: …)` and resumes the *previously submitted* JobGraph **and its jar
blob** — the new jar sitting in `/opt/flink/usrlib` is never read. Rebuilding the image and
running `compose up -d` therefore changes nothing, silently. Proof: with the new jar deployed
and byte-verified in `usrlib`, a diagnostic print added to the engine never appeared, and the
band stayed at the old value; after `PATCH /jobs/<id>?mode=cancel` on the CPLM jobs followed by
`compose up flink-job-submit-cplm`, the same build printed immediately and the band changed.

> **Deploying the Flink half means: cancel the CPLM jobs, then resubmit.** Restarting the
> cluster is not a deployment step. Verify by checking each job's start time moved.

**2. `-DskipTests` cannot build this repo's Flink jar.** It skips test *execution*, not test
*compilation*, and the pre-existing `CplmLoopDynamicsAwareTest` compile failure still fails the
build — after `clean` has already deleted the previous jar. Use **`-Dmaven.test.skip=true`**.
`scripts/build-flink-jar.ps1` and the migration runbook should be checked against this before
the release, or the first person to run the documented command is left with no jar at all.

**Also seen (lab only, but nothing prevents it in prod):** two `MQTT_LOOP_SAMPLES` data sources
were active on overlapping topic filters. Both subscribers emitted a tuple per loop per tick
with the **same** `event_ts_ms` and *different* `mode` (one config carried the old map). IoTDB
keys on device+timestamp, so it keeps one of the two arbitrarily. Nothing warns about the
overlap. Deactivating the stale config resolved it; worth a duplicate-subscription guard.

---

## CHG-009 ✅ Replay raw-slice reads asked IoTDB for the one row count it refuses

**Service:** historian-bff (+ one frontend comment) · **Found:** 2026-09-10

`GET /api/hist/raw/cursor` returned **500 on every Evidence Replay raw-slice read**. Not an
outage — "the service is currently unavailable" is only how the frontend renders a 500.
IoTDB was refusing the query itself:

```
IoTDB query failed (code 708): Dataset row size exceeded the given max row size (10000)
SQL: SELECT pv,sp,op FROM root.site1.cpm.FIC10301 ... ORDER BY time ASC LIMIT 10000
```

IoTDB REST v2 rejects a result set that **reaches** `rest_query_default_row_size_limit`
(default 10 000), not one that exceeds it. Confirmed against the live engine: `LIMIT 9999`
returns data; `LIMIT 10000` **and** `LIMIT 10001` both return code 708.

historian-bff clamped `maxCount` to exactly `10_000`, and `CpmReplay.tsx` asked for exactly
that figure — its comment asserted *"10 000 is the server's cap"*. So every replay read
landed on the single forbidden value. `880b271` raised it 5 000 → 10 000 and walked it onto
the boundary; P2-22's fail-loud check then surfaced it honestly as a 500 instead of a silently
empty chart.

**Fix** — one named ceiling, `IoTDbClient.MaxRowsPerQuery` = `IoTDB:RestRowSizeLimit - 1`
(configurable, default 9 999). Both raw SQL builders and the `/raw/cursor` endpoint derive
from it, so the cap the API advertises is always one IoTDB will actually serve.

- The **endpoint** clamp had to move together with the builder clamp, not just the builder:
  `nextCursor` is derived from `points.Count == maxCount`. A builder capped at 9 999 under an
  endpoint still advertising 10 000 makes that equality unreachable — `nextCursor` comes back
  `null` and the cursor walk silently declares itself complete partway through the window.
  That is quiet data loss on an evidence screen, worse than the 500 it replaces.
- `/raw` (clamped to 500) and `/trend` (GROUP BY, ≤ `width` rows) could never reach the
  boundary; their builders were corrected anyway so no future caller can.

**Verified** on the live stack against a rebuilt image:

| | Result |
|---|---|
| The original failing URL | **HTTP 200** — 9 999 points, `hasMore=true`, non-null `nextCursor` |
| Full cursor walk | 9 999 + 7 223 = **17 222 rows = IoTDB's own `count(pv)`** — contiguous, no gap, no overlap |
| `/raw`, `/trend`, `/health` | 200 · zero `code 708` since restart |
| Build · `tsc --noEmit` · eslint | clean |

**Server-side fix — no frontend rebuild required** for it to take effect. The `.tsx` edit is a
comment only (it removed the stale "10 000 is the server's cap" claim that invited the bug)
and rides along with CHG-006's frontend rebuild.

**Known limitation, deliberately not changed:** replay still renders only the first page —
**9 999 of 17 222 samples, 58 % of a 24 h window** — behind an honest truncation note. The
backend's cursor paging was built for exactly this (Phase 6.5), but its only consumer never
uses it: `useRawWindow` passes `cursor: undefined` and never follows `nextCursor`. Two pages
would cover the window. Fixing the 500 is the bug; wiring the pager is a feature, so it is
left as a separate decision.

---

## CHG-010 ✅ Valve positioner (VP) end to end, and the `param_roles` trap closed

**Service:** ingestion-service · **Found:** 2026-09-10 · **Files:** `Models/LoopIngestConfig.cs`,
`Services/DataSourceValidation.cs`, `Pipeline/SubscriberStatusRegistry.cs`,
`Pipeline/OtIngestionHostService.cs`; fixtures `ams-sims/sim_ot_gateway_mqtt.py`,
`scripts/fixtures/hdpe-pilot-loops.csv`, `scripts/test-ot-loop-ingestion-e2e.ps1`;
tests `tests/ingestion-service.Tests/*`.

**What was already there.** `vp` is a first-class optional tuple member: the joiner carries it
without gating emission (`LoopJoiner.cs`), the registry accepts the `VP` signal role, mirrors it
into `tags.vp`, clears `NO_VP` and reports readiness `tag_vp` (`CpmLoopRegistryService.cs`,
`CpmReadinessController.cs`), `RawLoopIotDbConsumer` persists it as the `vp` measurement, and
Flink parses it (`CplmNormalizedSample.java:73`) so G14 becomes `CONFIRMED_CAPABLE` and the
0.89 confidence cap lifts (`CplmGateFusionEngine.java:231-237`). **None of those changed.**

**The gap.** The built-in `param_roles` map had no `VP` entry, so an OT `VP` leaf parked as
`UNKNOWN_PARAMETER` — safe and visible, but valve diagnostics never arrived.

**The trap.** `param_roles` *replaced* the built-in map. The natural edit, `{"VP":"vp"}`,
un-mapped `PV/SP/OP/MODE`; every loop on the source produced **0 tuples** with four parked
leaves (verified live before this change). On the plant that is the whole fleet going dark
from one config save, with G0 green.

**Changes (all ingestion-service):**

- Built-in map gains `VP → vp`. An OT `VP` leaf flows with **no config edit**.
- `param_roles` now **overlays** the built-ins (`LoopIngestConfig.EffectiveParamRoles`): an
  entry adds or re-points one leaf, a `null`/blank value removes a built-in entry (the only
  way to drop an alias, e.g. `{"MV": null}`), and everything unnamed stays.
- Validation refuses (`400`, field `loop_ingest.param_roles`) any **effective** map with no
  source parameter for `pv`, `sp`, `op` or `mode`, naming the role. Aliases count — un-mapping
  `SP` alone still leaves `SV → sp`. `ingest_ts_ms` (CHG-001) joins the reserved tuple fields.
- The effective map is **observable**: `GET /api/ingestion/stats` returns it as `paramRoles`
  and the subscriber logs it at start. Live, from this run:
  `effective param_roles D→d, GW→gw, I→i, MODE→mode, MV→op, OP→op, P→p, PV→pv, SP→sp, SV→sp, VP→vp`
  and after the overlay PUT: the same list plus `POS→vp`.

**Deliberately unchanged:** VP quality stays outside the tuple's GOOD/BAD verdict (worst-of
pv/sp/op), so a flaky positioner costs the loop its valve diagnostics, not its analysis; a loop
publishing no VP carries **no `vp` key** (never `0`), so `NO_VP` stays honest.

**No database migration.** `cpm.loop_tag_map.signal_role` already admits `VP` (script 32), and
because stored maps are now overlaid, every prod `param_roles` — full, partial or absent — is
forward-compatible as it sits. **No change** to cplm-api, Flink, historian or frontend.

**Verified (2026-09-10, full lab stack, rebuilt `traverse-ingestion-service`):**

| | Result |
|---|---|
| Unit tests (`tests/ingestion-service.Tests`) | **134/134** — 19 new: VP default, overlay/un-map/round-trip, guard per role, joiner VP ts + bad-VP-quality |
| `test-ot-loop-ingestion-e2e.ps1` | **23 passed, 0 failed** (~15 min; the 17 prior steps unchanged) |
| VP on the tuple, no `param_roles` configured | FIC10302 tuple carries numeric `vp` tracking `op`; `quality GOOD` |
| Loop without a positioner | FIC10405 tuple has **no `vp` key** |
| Parking | no `UNKNOWN_PARAMETER` row for `…\|VP` |
| IoTDB | `count(vp)` on `root.site1.cpm.FIC10302` > 0 |
| Registry | FIC10302 (fixture `vp_ot_tag`) → `tag_vp` ok, no `NO_VP`; FIC10405 still `NO_VP` |
| Overlay | PUT `param_roles {POS:vp}` → subscriber restarted (`startedAt` moved), `/stats.paramRoles` = built-ins + `POS`, FIC10302 tuples still `mode AUT`, `quality GOOD`, `vp` present |
| Guard | PUT `param_roles {PV:null}` → **400** naming `loop_ingest.param_roles` and `'pv'`; running map untouched |

**Not verified here:** the Flink G14 flip. `hasVp` is computed only in
`computeLongDiagnostics` and G14 is stamped by the fusion engine from the long window, so it is
not observable inside a 16-minute lab run; it was seen live on the probe loop before this
change and the Flink code path is untouched. The Flink suite still does not compile (Risks).

**Fixtures:** the sim publishes positioner feedback for `--vp-loops` (default `FIC10302`) under
`--vp-item` (default `VP`; use `POS` to rehearse an overlay); the pilot fixture maps
`FIC10302.VP`. Test-only: `Read-TupleFor` helper, steps 5b (VP present / absent / not parked)
and 11 (overlay / 400). Docs: runbook 10 §2b rewritten, mapping 09 §2 gains the `VP` row,
calculation reference §0 names the overlay rule.

**Two things still to confirm with OT** (config, not code): the exact leaf name (`VP` needs
nothing; anything else is one overlay entry), and that it is positioner **feedback**, not a
second copy of the output demand — G14 compares the two.

---

## CHG-011 ✅ Plant engineering ranges loaded (171 loops from the CPA workbook)

**Services:** none rebuilt — data + tooling only
**Files:** `scripts/cpm-01-onboard-missing-loops.sql` (new),
`scripts/cpm-02-load-engineering-ranges.sql` (new),
`scripts/fixtures/cpa-missing-loops.csv` (new), `scripts/import-cpm-loops.ps1`

CHG-004/006 built the mechanism; this is the data that makes it do anything.
`Loops Data for CPA.xlsx` supplies `pvMin/pvMax` (sheet *SH&SL Final*, long format) and
`opMin/opMax` (sheet *Loop Parameters*, wide format) for **171 loops** — both sheets cover the
identical set, all four bounds on every row, no duplicates, every span positive.

**Onboarding gap closed first.** 15 workbook rows had no registered loop; none of them were in
`hdpe-all-loops.csv` and none exist in the asset model, so they were never part of the plant
onboarding set. 14 are now registered from `cpa-missing-loops.csv`. `loop_type` mirrors the
engine's own `inferFromTag` so the registry row and the dynamics profile agree — FQIC/FC→`FIC`,
PDIC→`PIC`, and AIC/IIC/NIC→`UNKNOWN` (that pack has `priorGeometry 0.0`, so geometry-based
diagnosis stays off for those four until a class is assigned).

They sit at **`hdpe/unassigned/unassigned`** — a real node in the plant tree, not a guess. The
tag number does not predict the unit (27 of 33 digit prefixes map to more than one), so a
derived placement would have been an invention. Move them with the registry wizard once the
plant confirms each one. OT tag columns are blank on purpose: they only record `sourceTag`
metadata, and ingestion resolves by `loop_id` = the OT topic's loop level, so data flows
without them.

**`import-cpm-loops.ps1` now carries `pv_min`/`pv_max`.** It predated CHG-004 and could only
write the OP half, so a sheet with PV ranges would have silently dropped them. Half-declared
ranges warn, non-numeric values are a row error.

**Two pgAdmin-ready scripts, run in order** (no psql meta-commands — reports go to the
Messages tab via `RAISE NOTICE`, the final grid is the verification):

1. `cpm-01-onboard-missing-loops.sql` — writes `cpm.loop_registry` (14) and `cpm.loop_tag_map`
   (56 = 14 × 4 roles). **Verified byte-identical to what `POST /loops/activate` writes**: the
   API-produced rows were captured, deleted, recreated by the script, and diffed — no
   difference in either table.
2. `cpm-02-load-engineering-ranges.sql` — merges all 171 ranges with `||`, so other keys
   survive.

Both touch only loops that exist, never create one outside their own set, are idempotent, and
are transactional — swap the final `COMMIT` for `ROLLBACK` and every report still prints. The
CSV + `import-cpm-loops.ps1` path remains as the API-based alternative where prod access allows
it.

**What SQL alone cannot do, and the one call that fixes it.** An activate also writes
`cpm.loop_signal_asset` *and* the matching assets in the **traverse_assets** database — a
cross-database projection — then broadcasts to Kafka. A script against `traverse_cplm` reaches
neither, so the loops would exist with no UNS signals and Flink would never hear of them.
`POST /api/v1/cpm/loops/{loopId}/republish-evidence` does both (the endpoint is explicitly the
backfill path for loops onboarded without projection). **Verified on a fully cleared loop: 5
signal-asset rows — PV, SP, OP, MODE and DEVICE.**

**Verified on a live database, run in sequence from a cleared state:** script 1 inserts 14 + 56;
script 2 staged 171, skipped 1 (`TIC30206OLD`), and left **170 loops carrying all four bounds**.
Re-running both changes nothing (`INSERT 0 0`, `UPDATE 0`).

**✅ The `TIC30206OLD` decision is settled (plant, 2026-09-10): only `TIC30206` is in service**,
so the workbook row is now loaded onto it (`cpm-02` line 193, staged as `TIC30206`). Expect
report 1 to read *SKIPPED — none* and the final count to be **171**, one more than the run above.
That retarget is a one-line change to the staged loop id and has **not** been re-run against a
database — the merge path is unchanged and `TIC30206` is registered and modelled at
`hdpe/section_100/u1001_polymerization_reactor_1`, so it will match, but read report 1 on the
`ROLLBACK` dry run to confirm before committing.

**✅ The two OP ranges are confirmed (plant, 2026-09-10) and loaded.** Kept here because the
reasoning still applies to any future range load: `normalizeOp` is applied
unconditionally, so a wrong range is worse than none: `TIC10704` declares OP **3..5** and
`TIC30304` declares **100..155**. If either signal actually arrives as 0-100 %, an OP of 50
normalises to 2350 % / −91 %, G10 reads permanently saturated and G2r invalidates the window —
which **blocks the diagnosis**. Report 4 flags both. The wide ranges (0..300, 0..140) are the
benign direction this feature exists for.

**Not a uniform loosening.** Once the 14 are registered the split is **57 tighter / 59 looser /
54 unchanged** against today's flat 0.5 EU band — the tightest being 0.005 EU on `PIC80150`
(PV 0–1). Expect some G3 PASS → WARN; that is the fix working, not a regression.

**Resolves a standing risk:** `LIC10601` declares OP 0–300, so the "OP = 235.58 %, an OT-side
data question" in [Risks](#risks--pre-existing-issues) was never a data error — that loop's
output range genuinely is 0–300, and loading it fixes its saturation and G2r readings.

**Deployment note:** the SQL does not reach the engine. Flink reads these from the
`cplm.loop.engineering` broadcast that cplm-api emits on activate/republish, and nothing
re-reads the table — so `POST /api/v1/cpm/loops/{loopId}/republish-evidence` per updated loop
is required, or the load looks like a no-op. Cancelling the Flink jobs is **not** needed; this
is data, not code.

---

## CHG-012 ✅ The wizard no longer deletes `loop_ingest` on save

**Service:** frontend (rides the CHG-006 rebuild — no extra image) · **Found:** 2026-09-10
**Files:** `components/Administration/DataSourceWizard.tsx`, `components/Administration/dataSourcesApi.ts`

Found while answering "where in the UI do I set `mode_value_map`?". The answer is nowhere —
and the reason matters more than the answer.

**The defect.** The wizard rebuilt `profileConfig` from scratch on every save, writing
`{ mqtt: {…} }` and nothing else, while `DataSourceRepository` replaces the column wholesale
(`profile_config = @profileConfigJson::jsonb`, no merge). So **opening an `MQTT_LOOP_SAMPLES`
source in Edit, changing nothing, and clicking Save deleted the entire `loop_ingest` block** —
`mode_value_map`, `param_roles`, `grid_seconds`, `topic_template`. Every one of those has a
working default, so data keeps flowing and nothing logs an error; the only visible consequence
is that MODE stops being translated.

**It was NOT what happened to this plant — corrected 2026-09-10 during the v3 deployment.**
An earlier draft of this entry called wizard deletion the likely origin of the CHG-003 symptom.
Reading the live config disproved it: `profile_config` held **`loop_ingest` as an empty object**,
and a wizard save removes the key entirely rather than emptying it. So the MODE map was almost
certainly **never configured**, not configured-then-wiped. What the plant did confirm is the
*consequence*: live tuples carried `"mode":"1"`/`"2"` raw, so there was no map at all — which is
exactly why CHG-003's empty-map startup warning earns its place. The wizard defect is real and
worth having fixed; it just isn't this outage's cause. Everything else in `loop_ingest` was also
empty, so nothing was lost — the defaults matched the gateway's real topic shape.

**The fix** — the wizard now spreads the stored config and overrides only its own block:
`profileConfig: { ...(existing?.profileConfig ?? {}), mqtt: {…} }`. `ProfileConfig` gains an
index signature documenting that unrendered blocks exist and that **any** writer must carry
them through. The `mqtt` block itself was never at risk: every one of its keys, including
`tls.ca_cert_pem`, already round-trips through the form.

**Still no UI to *set* `loop_ingest`.** This stops the destruction; it does not add an editor.
Setting the MODE map remains an API operation (checklist step 1), and it must be a
read-modify-write — a hand-written `profileConfig` would drop the TLS `ca_cert_pem`, which is
the whole certificate.

**Verified:** `tsc --noEmit` clean, `eslint --max-warnings 0` clean. **No automated test** —
`src/frontend-ob` has no test runner configured (no `test` script, no vitest/jest), so the wizard
is covered only by typecheck, lint and build, exactly as CHG-006 notes.

**⚠️ Operational, until the new frontend is deployed:** do **not** edit an `MQTT_LOOP_SAMPLES`
data source in the wizard. Any save on the running build re-deletes `loop_ingest`, including a
map you have just restored. After the CHG-006/012 frontend ships, editing is safe again.

**Note:** `DataSourceWizard.tsx` is 605 lines, over the repo's 400–500 guideline (599 before this
change). Splitting it mid-release adds risk for no functional gain — worth doing, separately.

---

## CHG-013 ✅ `loop_ingest` is visible and the MODE map is editable

**Services:** frontend (rides the CHG-006/012 rebuild) · **Found:** 2026-09-10
**Files:** `components/Administration/LoopIngestPanel.tsx` (new), `adminUi.tsx` (new),
`DataSourcesConfig.tsx`, `dataSourcesApi.ts`

CHG-012 stopped the wizard deleting `loop_ingest`. It did not make it visible, and
invisibility is the deeper defect: a fleet-critical setting could vanish and stay vanished
because **the product never showed it**. Nobody could have noticed by looking.

Loop-samples data-source cards now carry a **Loop ingest** panel showing the effective
`mode_value_map`, grid, registry refresh, topic template and `param_roles` overlay — and,
when the map is missing or maps nothing to AUTO, a banner naming the exact consequence
("every sample counts as not-auto and Gate 1 excludes this source's whole fleet — with
Gate 0 still green"). That is the state the plant sat in undiagnosed.

The MODE map is **editable** (Admin only, `ingestion.manage`): value→token rows, a Yokogawa
CENTUM preset, and per-row classification — `counts as AUTO` / `counts as MANUAL` /
`NOT RECOGNISED`. `classifyMode()` mirrors ingestion-service `ModeVocabulary.cs`, which
mirrors Flink `CplmNormalizedSample`; manual wins before auto, exactly as the engine does,
so `4→IMAN` correctly shows as manual and `3→CAS` as auto. Saving is a read-modify-write of
the whole `profile_config` (CHG-012's rule), so the mqtt block and its TLS certificate are
carried across untouched.

**Deliberately not editable here:** `param_roles` (overlay semantics + a server-side guard —
it belongs in the API, and `scripts/set-mode-map.py` remains the bulk path), `grid_seconds`
and `topic_template`. They are shown, not typed into.

`Pill`/`Fact` moved to a shared `adminUi.tsx` — the panel needs them and importing from the
page that renders it would be a circular import. `DataSourcesConfig.tsx` shrank 257→233 lines.

**Verified:** `tsc --noEmit` clean · `eslint --max-warnings 0` clean · `npm run build` clean.
**Not click-tested** — `src/frontend-ob` still has no test runner, so no automated coverage
exists for this or any other wizard path (same limitation as CHG-006/012).

---

## CHG-014 ✅ Release tooling matches this plant

**Files:** `migration/deploy/build-release.py`

`build-release.py` generated `VM-STEPS.md` from **lab** assumptions. Three defects, all of
which would have been read as instructions on the plant:

1. **The Flink section was backwards for Marun.** It warned that "a RESTART DEPLOYS NOTHING
   because the HA JobManager resumes the previous JobGraph and its jar blob" and told the
   operator to `compose up flink-job-submit-cplm`. Marun has **no ZooKeeper HA** — the overlay
   replaces `FLINK_PROPERTIES` with RocksDB + MinIO checkpoints only — and
   `flink-job-submit-cplm` is profiled `lab-alarm`, absent from the `cpa` profile, so that
   command does nothing at all. The trap that *does* apply here is the mirror image:
   `04b-submit-flink-jobs.sh` uses `submit_if_missing`, so with the old JobManager still up it
   prints `[OK]` for all four jobs while they keep executing the **old jar**. Rewritten: remove
   both containers, `deploy.sh --prod` (04b resubmits all **four**, not three), verify start
   times moved — plus the cost note that no HA and no `-s savepoint` means fresh window state,
   so 12h/24h verdicts need up to a day.
2. **`sha256sum -c` was run from the wrong directory.** Step 1 was
   `cd /opt/AMS-open` … `sha256sum -c /tmp/v3/SHA256SUMS.txt`; sha256sum resolves each path
   against the **CWD**, not the sums file, so every entry failed `open or read`. **Reproduced
   deliberately** on a real release directory. Step 1 now runs from inside the release dir.
3. **The release shipped no SQL.** Images and the JAR travelled; `cpm-01`, `cpm-02`,
   `diagnose-gate-failures.sql` and `set-mode-map.py` did not — so a correctly deployed v3
   could not run checklist steps 1, 2, 9 or 10, on a host that can fetch nothing. New
   `OPS_FILES` copies them to `ops/`, checksummed with the rest; a missing one now fails the
   build rather than the deployment.

4. **A cp1252 stdout killed the v3 build after the work succeeded.** Found by running it:
   Windows hands a *piped* child process a cp1252 stdout, and `build-prod-images.py` logs
   `ok <svc> → <image>`. Printing that arrow raised `UnicodeEncodeError` and aborted the
   release **with the image already built**. `build-release.py` guarded its own streams for
   exactly this; the subprocess it spawns got its own. Now one `harden_stdio()` in
   `prodimages.py`, called by all three entry points (`build-prod-images`, `build-release`,
   `save-offline-bundle` — the last two had 4 and 6 unguarded non-ASCII strings of their own).
   Verified both ways: the same print crashes without it and degrades to `?` with it.
   Second-order trap worth knowing: the build was launched through `| tee`, so the pipeline
   reported **exit 0** while the build had failed. Run releases unpiped.

VM-STEPS also gained **step 0** (the MODE-map restore, which needs no deploy and is the step
that unblocks the fleet), a `df -h /` headroom check before loading, the paced republish
budget (120 mutations/min), and the CHG-012 warning not to edit these sources in the wizard.
The ingestion post-check now reads `/api/ingestion/stats` instead of the startup log, which is
silent at the plant's `SERVICE_LOG_LEVEL=Error`.

**Verified:** `--dry-run` renders the full v3 plan and the rewritten Flink section; a **real**
single-service build (`--only historian-bff --skip-build --skip-jar`) produced the directory,
and `sha256sum -c SHA256SUMS.txt` from inside it returned **OK on all five files** including
every `ops/` path — with the wrong-CWD run failing, as the fix predicts.

---

## CHG-015 ✅ Loop ingestion audit — "why is this loop dark?" in one GET

**Service:** ingestion-service · **Found:** 2026-09-11 (on the plant, the hard way)
**Files:** `Pipeline/LoopHealth.cs` (new), `LoopJoiner.cs`, `LoopRegistryCache.cs`,
`OtLoopSubscriber.cs`, `SubscriberStatusRegistry.cs`, `IngestionMetrics.cs`,
`PipelineEndpoints.cs`; tests `LoopHealthTests.cs` (new)

**What prompted it.** After v3 went in, 143 of 175 registered loops were producing
nothing. Establishing why took a two-hour MQTT inventory: capture every retained topic,
derive which loops publish which parameters, cross-reference against the registry. The
answer — **114 loops never publish SP** — had been sitting inside the joiner the entire
time. It gates emission until pv, sp AND op have each been seen, and said nothing.

**The gating is correct and is NOT relaxed.** Without SP there is no control error, so
those loops are unassessable, and defaulting the missing member is worse than silence:
`CplmNormalizedSample.java`'s P1-12 comment records a defaulted `op=0` once reading as
"G4 PASS, actuator healthy" for a valve nobody was receiving data from. Flink would
discard such tuples anyway (`isValid=false` on any non-numeric pv/sp/op), so emitting
them would only add Kafka volume. **The defect was the reporting, not the rule.**

**What was added:**

- **`GET /api/ingestion/loop-health`** — one row per registered loop: `state`, the
  `missing` required signals, which roles have been `seen`, `modeSeen`, last source
  timestamp, seconds since last emit, skipped ticks, `sourceFcs`. Filters: `?state=held`,
  `?loopId=`. Sorted worst-first so the actionable rows need no paging.
- **Four states**, each implying a different fix: `flowing`; `idle` (complete, source
  went quiet); **`held`** (a required signal has NEVER arrived — needs an OT change);
  `silent` (registered, not one message ever). Held deliberately outranks idle: an
  incomplete loop has also never emitted, but waiting will not fix it.
- **`silent` needs the registry**, which the joiner cannot see — a loop that never
  published has no joiner state at all. `OtLoopSubscriber` merges
  `LoopRegistryCache.ActiveLoops()` with the joiner snapshot every 10 s.
- **Roll-up on `/stats`** (`loopHealth`: total/flowing/idle/held/silent, missingByRole,
  noMode) and **Prometheus gauges** `ingestion_loops_by_state{state}` and
  `ingestion_loops_missing_role{role}` — so `held` climbing is alertable, not merely
  inspectable.
- Idle-ness is judged on **our** wall clock (`LastEmittedWallMs`), never the source's:
  the plant's gateway runs +132 s ahead, so comparing a source ts to now would mislabel
  healthy loops. Same lesson as CHG-001.

**`noMode` counts only otherwise-analysable loops.** First cut counted held and silent
loops too; a test caught it. A held loop's missing MODE is not the actionable fact — its
missing SP is. On the plant the 8 MODE-less loops were all flowing, which is exactly the
set worth chasing.

**Verified:** build clean, 0 warnings; **140/140 tests** (6 new, each reproducing a shape
seen on the plant: PV-only → held naming sp+op; PV+OP → held naming sp; complete → flowing
then idle; held outranking idle; MODE never gating; and the fleet roll-up).
**Not yet exercised against the plant** — first proof is the first deploy.

**What it would have answered instantly:** `GET /loop-health?state=held` → 114 rows, each
naming `sp`. That is the whole OT conversation, without touching the broker.

---

## CHG-016 ✅ Last-known loop values survive a restart

**Service:** ingestion-service (+ DB script 51) · **Built:** 2026-09-11
**Files:** `database/scripts/51_ingestion_loop_state.sql` (new),
`Services/LoopStateRepository.cs` (new), `Pipeline/LoopJoiner.cs`, `LoopHealth.cs`,
`OtLoopSubscriber.cs`, `OtIngestionHostService.cs`, `Program.cs`;
tests `LoopStateSeedTests.cs` (new)

**The gap.** The joiner held last-known values in memory only, so every restart threw
away everything learned. Normally harmless — a fresh subscribe pulls the broker's
retained set — but the plant proved the failure mode: the OT gateway publishes **only on
change**, MQTT keeps exactly **one** retained message per topic, and this broker lost its
retained store some time before 2026-09-06 20:15. A setpoint that last moved before that
is unobtainable by any client until it next happens to change, which for a stable loop can
be weeks. Every ingestion restart re-opened that hole.

**What it does.** `ingestion.loop_state` (keyed `config_id, loop_id`) holds each loop's
members, extras, mode token and emission watermark. The subscriber seeds the joiner from it
at start, saves every 60 s, and saves again on shutdown. **Once a signal has been received
it is never lost again** — and as each of the plant's quiet signals happens to change just
once, it is captured permanently rather than until the next restart.

**Safety rules, each with a test:**

- **Nothing is invented.** Only values actually received are stored, with their original
  source timestamp and quality. A restored member is indistinguishable from one that
  arrived a second ago — precisely what would have been true had the process never stopped.
- **Live data always wins.** A seed never displaces a member already present, and never
  overwrites a newer timestamp.
- **The emission watermark travels with the state, and never moves backwards.** IoTDB keys
  rows by device+timestamp, so re-emitting a published `event_ts_ms` would *overwrite* the
  original row rather than add one. A stale store must not license that.
- **Retired loops are not resurrected** — a stored row is only seeded if the registry still
  resolves that loop as active.
- **Best-effort throughout.** An empty, unreachable or stale store degrades to today's
  behaviour (wait for the wire); a failed save is logged and retried. Persistence must
  never be able to stall ingestion.

**Save cadence: every 60 s, on shutdown, AND immediately whenever a loop gains a role it
did not have before.** That last trigger is the point of the feature: on a source that
publishes a setpoint twice a week, the first arrival of that SP is the value hardest to
re-acquire, and leaving it unsaved for up to a minute is exactly the window in which a
restart would lose it. A steady update to a role already held does not trigger a save, so
this costs nothing at the ~120 msg/s the plant runs at. Seeding never raises the flag —
restoring is not new information.

**Values never expire — and that is the design, not an oversight.** A setpoint the plant
has not touched since March is not stale data, it *is* the setpoint; CHG-002 removed the
ageing rule because ageing one out marked healthy loops BAD. A restored member is used
indefinitely, keeps quality GOOD, and never stamps the tuple's `event_ts_ms` (that comes
from the newest member, normally the live PV). There is no TTL in the joiner, the
repository or the table.

**The counterweight is visibility, not expiry.** `/loop-health` now returns `memberTsMs` —
the source timestamp of every member held — so "this loop is being scored against a
setpoint from three months ago" is a fact you can read rather than infer. Raw timestamps
rather than ages, because the gateway clock runs ahead of ours (+132 s measured) and any
"seconds old" computed across the two would be wrong by that much.

**Visible, not silent:** `Restored` on each `/loop-health` row says whether a loop is
holding restored values, and the subscriber logs the seeded count at start.

**What it does NOT do.** It cannot recover the 114 loops that have never sent SP — we never
received those values, so there is nothing to have stored. **The gateway-side baseline
publish remains the only fix for those** (see
[docs/ot-data-integration/12-ot-discussion-points.md](docs/ot-data-integration/12-ot-discussion-points.md)).
This is durability insurance, not a cure.

**Verified:** build clean, 0 warnings; **150/150 tests** (10 new: restored SP completing a
PV-only loop, live-beats-restored, newer-restored-wins, watermark survives, watermark never
rewinds, audit visibility, a full snapshot→seed round trip through a second joiner, and the
immediate-save trigger firing on a first value per role but not on updates or on seeding,
and a six-month-old setpoint still being used, still GOOD, with its age visible).
**PROVEN ON THE PLANT 2026-09-11.** The OT gateway was restarted (a full publish, then
on-change) and the fleet went **36 → 161 flowing, 114 → 0 held, 7 → 0 without MODE** — every
"missing" signal existed all along. `ingestion.loop_state` captured all 161 within seconds
via the immediate-save trigger, and a subsequent restart of the ingestion service reported
**161 of 175 loops restored from the state store**, with `held` still 0.

One gap the live test exposed: the "restored N loops" startup message is `LogInformation`,
which the plant suppresses at `SERVICE_LOG_LEVEL=Error` — the single number proving restart
durability was invisible exactly where it mattered. The count is now on the `/stats`
`loopHealth` roll-up as `restored`, where no log level can hide it.

---

## CHG-017 ✅ MODE on the Loop Explorer summary

**Service:** frontend · **Files:** `utils/modeVocabulary.ts` (new),
`components/Cpm/explorer/SummaryTab.tsx`, `components/Administration/LoopIngestPanel.tsx`

The Summary tab showed live **PV / SP / OP** and not MODE — while MODE is the field that
decides whether any of it was scored at all. A loop in manual is excluded at Gate 1, so
every verdict on that page was computed *without* it; three numbers with no mode invite
the reader to judge performance that was never measured.

**The API already carried it.** `useLoopLive` has exposed `mode` (and `vp`, `quality`)
since Phase 7 — the tab simply rendered three of six fields. No backend change.

A fourth tile now shows the token plus what it means for analysis:

| Live value | Shown | Note |
|---|---|---|
| `AUT` / `CAS` | the token | closed loop · analysed |
| `MAN` / `IMAN` | the token | manual · excluded at G1 |
| `UNKNOWN` | `UNKNOWN` | **mode never published · excluded at G1** |
| absent | `—` | no live publisher |

`UNKNOWN` is deliberately its own case rather than folded into "manual": it means the
source has never published a mode (7 loops on the plant, 2026-09-11), which is an OT gap,
not an operator's choice — and the two need different people to fix them.

**Vocabulary de-duplicated.** The token sets now live in `utils/modeVocabulary.ts`, used by
both this tile and `LoopIngestPanel`'s per-row classifier. They must stay in step with
ingestion-service `ModeVocabulary.cs` and Flink `CplmNormalizedSample`; three copies would
have drifted. Manual-wins-before-auto is preserved, exactly as the engine resolves it.

**Fixed on the plant the same day:** the first version read only the live Sparkplug plane
and showed `—` for almost every loop. MODE is report-by-exception like everything else, and
it changes so rarely that the live plane is normally silent for it — a loop sitting in AUT
for a month publishes nothing, so there is no live value to read. The tile now uses the
**same two-plane rule as PV/SP/OP**: live first, last stored value second, with the source
named in the sub-line. The historian needed no change — its trend builder already decimates
`mode` with `last_value()` rather than averaging it, because it is categorical; the tab
simply was not asking for it.

**Verified:** `tsc --noEmit`, `eslint --max-warnings 0` and `npm run build` all clean. Not
click-tested — `src/frontend-ob` still has no test runner.

---

## CHG-018 ✅ Loop validation tooling (12 h gate investigation)

**Services:** none — read-only tooling
**Files:** `scripts/cpm-validate-loops.sql` (new),
`docs/cpm-loop-validation-runbook.md` (new)

A 13-section SQL investigation plus a 10-step runbook for validating a named set of
loops against a 12 h window. Built for the post-deploy check on FIC10409, FIC10509,
FIC10501, FIC10502, LIC10501, PIC00605, PIC80143, PIC80141, FIC80103, PIC80140 —
the loop list is a temp table in section 0, so it re-targets without editing queries.

Gate statuses live only inside `payload->'gates'` on `analytics.cplm_gate_results`;
the promoted columns carry metrics, not verdicts. Gate rows exist at **12h and 24h**
only — short features at 1/5/10/15/30/60m, long at 4/12/24h.

Sections: configuration → feed → 16-gate verdict → stability across windows → one
section per gate family with the numbers behind each status → first blocking
exclusion → configuration cross-checks → single-loop raw payload. The runbook covers
what SQL cannot see: tuple shape on Kafka, duplicate data sources, the
`cplm.loop.engineering` broadcast, Flink job start times vs the deploy, and consumer
group membership.

**Verified:** every section executed against the lab (0 errors) using loops that have
real 12 h history, including a deliberately absent loop to confirm missing data reads
as `-` rather than dropping the row. §11 correctly named G0 as the first blocker on
five loops; §12 caught NOT REGISTERED, missing verdicts and undeclared PV ranges.
Real data also exercised the G14 path: two loops sat at confidence exactly **0.890**
with `G14 INSUFFICIENT_EVIDENCE` — the no-VP cap demoting CONFIRMED to SUSPECTED.

**Not verified:** never run against prod — that is the point of handing it over.

---

## CHG-022 ✅ validate-loops.sh — six bugs, found by running it on the plant

**Services:** none. Diagnostic tooling only, nothing to deploy — copy the script to the VM.
**Files:** `scripts/validate-loops.sh`

Run on the plant 2026-09-12 to read the 12 h and 24 h verdicts for ten loops. The plant
answers were sound; the tool around them was not. In order of how badly each misled:

1. **Every healthy consumer group reported "2 members."** The check read the *partition*
   view and counted distinct `$NF` — which is `CLIENT-ID`, not `CONSUMER-ID` — under
   `awk 'NR>1'`. `kafka-consumer-groups` prints a **blank line before the header**, so
   `NR>1` let the header through and the literal string `CLIENT-ID` counted as a member.
   CLAUDE.md flags a split `cplm-results` group as silent data loss, so this alarm invites
   an operator to kill a healthy consumer. Verified on the plant: `--members` shows one
   consumer holding all 24 partitions.
2. **And it failed the unsafe way round.** A group with no members prints a single
   `has no active members.` line → counted 1 → reported `ok single consumer`.
3. **It probed a frames group that cannot exist.** `CplmEventFrameService` derives its group
   as `ConsumerGroupId + "-frames"` (`CplmEventFrameService.cs:66`) =
   `traverse-cpa-cplm-results-frames`. The script asked for `ams-api-cplm-results-frames`, a
   lab-era name from before CPLM moved out of ams-api — precisely the full-names trap
   CLAUDE.md warns about. Combined with (2) it printed a clean bill of health for a group it
   never looked at. The real group is present with one member on 8 partitions.
4. **`-H 24` read 12 h results.** `HOURS` drove only the header and the short-feature
   lookback; all four gate queries were pinned to `window_kind='12h'`. It printed
   `window=24h` over 12 h verdicts.
5. **`window_start >= NOW() - N hours` hid every long-window verdict.** A 12 h window ending
   now *started* 12 h ago, right at the boundary — so section 8 printed `(0 rows)` and
   `gates.csv` came out empty at 12 h while a 24 h run of the same data produced 432 rows.
   Filters on `window_end` now.
6. **Two notes asserted the opposite of the truth on Marun.** Engine health claimed
   *"ZooKeeper HA recovers the previous JobGraph + jar on restart"* — Marun has **no** HA, and
   an operator following that note would skip the mandatory container removal a deploy needs.
   The G1 note blamed `mode_value_map` for any loop at zero auto, when sibling loops on the
   same source reading `1.0000` prove the map is fine and the loop is genuinely in MAN.

**Added: `-a <timestamp>`** — report the verdict **as of** a past instant. Without it the
script always shows the *latest* verdict, which straight after a Flink restart is the
worthless one: the rolling buffer is empty and the engine keeps emitting from a partial one.
Today every loop read `INSUFFICIENT_DATA` at `conf 0.000`, with the 12 h and 24 h tables
byte-identical because both slices held the same ~25 minutes of samples. Both headers and
`run.txt` print the cutoff so a saved report cannot later be misread as current.

**Plant findings that survived all of the above** (genuine, unrelated to the tooling):
G0 fails on **completeness alone** — `bad_quality 0`, `dup_ts 0`, completeness 0.41–0.86
against the 0.98 threshold with 21–32 s gaps on a 5 s grid; **three loops produce no data
at all** (`FIC10501` — last verdict 09-03, `FIC10509`, `LIC10501`) despite being registered,
role-mapped, ranged and broadcast to Flink; and `FIC80103` is parked in MAN (`auto_pct 0`,
`saturation 1.0`, `op_std 0`, `SP=0` with `PV=420`), which is the plant, not the map.

---

## CHG-021 ✅ ams-api honours the plant log floor (found during the v2.3 deploy)

**Services:** ams-api (rebuild required — **not in v2.3**)
**Files:** `AMS.Api/Program.cs`

**Found by reading the v2.3 post-deploy logs.** They printed `INF`, on a plant configured
`SERVICE_LOG_LEVEL=Error`. Three separate causes, all in one block:

1. **The plant log floor never applied to ams-api at all.** `builder.Host.UseSerilog()` makes
   Serilog *replace* Microsoft.Extensions.Logging, and this configuration is built in code with
   no `ReadFrom.Configuration()`. So `Logging__LogLevel__Default` — set from `SERVICE_LOG_LEVEL`
   by the compose `x-kafka` anchor, and honoured by every other .NET service — was read by
   nobody, and Serilog's own default of `Information` stood. Neither `Logging__*` nor
   `Serilog__*` env vars could have fixed it from outside.
2. **`System.Net.Http` was unmuted.** `RawLoopIotDbConsumer` issues one POST per device per
   flush (~35/s across the HDPE fleet) and the HttpClient logger writes **four** Information
   lines per round trip: ~140 lines/s of pure noise.
3. **A Seq sink pointed at nothing.** `WriteTo.Seq(... ?? "http://localhost:5341")` ran in
   every non-Development environment. No deployment in this repo runs Seq or sets `Seq:Url`,
   so every prod process has been retrying a dead sink since it was written.

**Not a disk risk, a diagnostic one.** `ams-api` carries `logging: *default-logging`
(`max-size 10m`, `max-file 3`), so the json-file is capped at 30 MB — this could not refill the
disk. But at ~140 lines/s that ring holds roughly **25 minutes** of history, which means
CHG-020's once-a-minute stall message would rotate away before anyone read it. The change that
exists to make an outage visible was being hidden by the noise floor.

**Fix.** `MinimumLevel.Is()` from `Logging:LogLevel:Default` (mapping the two .NET names Serilog
does not share — `Trace`→`Verbose`, `Critical`→`Fatal` — since a silent fallback to Information
would defeat a deliberate setting); `MinimumLevel.Override("System.Net.Http", Warning)`; and the
Seq sink only when a URL is actually configured.

**Verified:** `dotnet build AMS.Api` clean, 0 warnings. **Not deployed** — v2.3 shipped before
this was found, and it is not urgent: the 30 MB cap bounds it. Goes in the next ams-api build.

---

## CHG-020 ✅ The historian no longer discards samples it cannot write

**Services:** ams-api (rebuild required — **not in v2.1**)
**Files:** `AMS.Api/BackgroundServices/RawLoopIotDbConsumer.cs`, `AMS.Api/Services/IotDbWriteClient.cs`

**The defect.** Chasing the PIC80105 trend gap (CHG-019) down to the write path found this.
`IotDbWriteClient.NonQueryAsync` returned a bare `false` for *every* failure — HTTP 5xx,
timeout, exception, and a statement IoTDB read and refused were indistinguishable. On a
rejected batch `InsertBisectingAsync` split to single rows, logged `Dropping poison sample`,
and **returned `true` regardless**, so `allOk` stayed true and the offsets were stored.

Three consequences, all verified in the code rather than inferred:

1. **On the 2026-09-12 disk-full, every row was dropped and every offset committed.** The
   samples were still in Kafka, with 7 d of retention, and the consumer walked straight past
   them. The resulting hole is permanent and cannot be backfilled — exactly the ~4 h gap seen
   on PIC80105.
2. `allOk = false` was **dead code**. The `"offsets not stored, batch will be redelivered"`
   warning could not be reached from an insert failure, so the one log line that would have
   revealed this never printed.
3. The bisect never retried a **half** — it descended straight to singles, so a rejected
   500-row batch always cost **501 statements**, never the `O(log n)` its comment claimed, and
   during an outage every one of them failed and logged at Error.

**Fix.**

1. **`IotDbWriteOutcome { Ok, Rejected, Unavailable }`.** Transport/auth/timeout/exception →
   `Unavailable` (the rows were never evaluated); HTTP 200 with a non-200 IoTDB code →
   `Rejected` (the statement was read and refused, so it *may* be one bad row). Cancellation
   now rethrows instead of being laundered into a write failure. `NonQueryAsync` survives as a
   thin bool wrapper for callers with no recovery to do.
2. **The batch-wide discriminator.** `Unavailable` is decisive but not sufficient: a disk-full
   IoTDB answers `Rejected`. So the flush also rules on what landed — **a single bad value
   cannot stop its 499 neighbours, so if nothing landed at all, the fault is the server.**
   Rejected rows are now *collected* by the bisect and judged once per flush, not dropped
   where they are found.
3. **Hold, don't discard.** On an infrastructure verdict the consumer pauses its partitions,
   keeps the buffer and the offsets, and retries the same rows until they land. IoTDB keys on
   `(device, timestamp)`, so the replay is a no-op. It logs at Error once a minute saying it is
   paused, for how long, and that the samples are safe only as long as topic retention.
4. **The ambiguous case is not resolved by guessing.** With fewer than 5 rejected rows and
   none landed there is genuinely not enough evidence, and pausing would be self-defeating —
   it stops the very siblings arriving that would settle it. So the buffer is held *without*
   pausing: the next flush either lands something (these are poison, drop them) or reaches the
   threshold (the server is down, pause). At ~120 samples/s that resolves within one interval.
5. Poison drops still happen — they are correct when siblings landed — but now carry a running
   total. There is **no metrics surface in ams-api at all** (no `Meter` anywhere in the
   project), so this is a log counter, not a Prometheus series; wiring one is a separate job.

**The trade, stated plainly.** A genuinely stuck IoTDB now **blocks the partition** instead of
discarding data. That is the intended direction — a loud stall with the data still in Kafka
beats a silent unbackfillable hole — but it means an IoTDB outage lasting longer than the
topic's retention still loses samples, and the consumer will not self-heal past a fault that
never clears. The stall log says exactly that.

**Verified:** `dotnet build AMS.Api` clean, 0 warnings. **Not verified:** no automated test —
`IotDbWriteClient` is a sealed concrete class with no seam to fake, so covering the
discriminator means extracting an interface first. The behaviour is reasoned from the code
paths above, not exercised.

**Deploy note — shipped as v2.2, deliberately NOT folded into v2.1.**
`release-out/v2.2-20260912`, ams-api only, 110 MB, no schema change and no Flink restart.
Kept separate because v2.1 carries the Flink jar, whose deploy needs both Flink containers
removed on a cluster with no ZooKeeper HA — bundling would put the only change that prevents
data loss behind the riskiest operation in the set.

**Verified in the built image**, not just at the commit: `AMS.Api.dll` (UTF-16, so
`tr -d '\0'` first) contains both `IoTDB is rejecting every write` and
`after IoTDB rejected it alone`.

**The trap that will silently no-op this deploy.** `ams-api` sits behind
`profiles: ["cpa-ams-api"]` (`docker-compose.marun.yml:205`) and `deploy.sh:69` adds that
profile only when `START_AMS_API=yes`. Without it, compose loads the new image, leaves the
**old container running**, and reports success — the same shape as the Flink
`submit_if_missing` trap. `RawLoopIotDbConsumer` is the only writer of `root.site1.cpm.*`
(no Flink job touches that tree), so this is the whole loop-historian write path. Confirm:

```bash
docker inspect -f '{{.Created}} {{.Image}}' ams-api
docker logs --since 5m ams-api | grep -c 'wrote .* samples'
```

---

## CHG-019 ✅ SP and MODE stay visible when they never change

**Services:** Flink jar (Loop Live RBE) + historian-bff + frontend
**Files:** `LoopLiveRbeJob.java`, `historian-bff/Program.cs`, `historian-bff/IoTDbClient.cs`,
`frontend-ob/src/api/cpmApi.ts`, `hooks/useCpm.ts`, `components/Cpm/explorer/SummaryTab.tsx`

**The report.** LIC30102 showed PV and OP but `SP —` and `MODE — no live value, none
stored`, on a loop that is plainly in AUT with a setpoint. Restarting the OT gateway
republished every value and changed nothing.

**Root cause — three correct pieces, wrong together.**
`LoopLiveRbeJob` emits a metric only on first observation, a numeric move past the 0.05
deadband, or a string change, and **it has no heartbeat**. `sparkplug-edge-node` writes each
emission to Redis with `SETEX … 3600`. So **any signal that does not change for an hour loses
its snapshot and can never regain it** — PV and OP move constantly and are refreshed; a held
setpoint and a constant MODE are emitted once and expire. Republishing from OT cannot fix it:
the filter compares against its own last emitted value and suppresses the unchanged repeat.
The prod job had been up ~2 days, so those snapshots died ~1 h after startup.

**Fix, in three layers.**

1. **Heartbeat (`LoopLiveRbeJob`).** A per-key processing-time timer republishes the last known
   value every `--heartbeat-seconds` (default 300). It carries the **original** sample
   timestamp — inventing a fresh one would make a month-old setpoint look just measured — plus
   a `heartbeat: true` marker. This also makes the existing 1 h TTL *correct* rather than
   merely survivable: a key now lapses only when the producer really has stopped, which is what
   makes "no live value" mean something. No TTL change needed.
2. **`GET /api/hist/last` (historian-bff).** IoTDB already stores pv/sp/op/vp/mode on every
   tuple, but nothing could ask it for a last value: `/trend` only sees inside its window and
   `/snapshot` reads the same Redis live plane. The new endpoint uses IoTDB's native
   `SELECT last` — an index lookup, not a window scan, with **no time bound** — and returns a
   per-measurement timestamp so the UI can show age instead of implying the value is live.
3. **Third plane in the UI.** `SummaryTab` now resolves live → trend bucket → last stored, and
   labels the third case `last stored 2d ago`. This also fixes a separate blind spot: `last`
   was the *final* bucket of 240, so any feed gap at the window edge rendered "—" even when the
   series was full.

**Verified:** Flink `mvn package` clean; historian-bff builds; frontend typecheck and lint
(`--max-warnings 0`) clean. `/api/hist/last` exercised through the gateway against live IoTDB,
returning `sp=63` and `mode=AUT` **47.6 h old** — exactly the values that render blank today.
One bug caught in that test: `SELECT last` returns `column_names: null` and puts headers in
`expressions`, so the first mapper returned an empty map.

**Audit 2026-09-12 — three corrections, all applied.**

1. **The heartbeat is correct and stays unbounded.** An audit first called the missing
   termination a blocking defect; that was wrong. For a report-by-exception signal, silence
   means *unchanged*, so republishing a held setpoint indefinitely is the right semantics —
   terminating it would discard the value precisely for the signals this change exists to
   serve. **But it does remove the previous staleness signal:** with a heartbeat, the key
   never expires, `live.hasData` is true forever, and `NO LIVE PUBLISHER` becomes
   unreachable. The Javadoc claimed the opposite ("letting the key lapse if the producer
   genuinely dies"), which would have misled the next reader; it now states what the code
   does and that **consumers MUST read the timestamp**.
2. **Staleness now shows in the UI.** `lastPoint` is refreshed on every message received, so
   a live loop's heartbeat carries a near-current ts while a dead one's freezes. The tiles
   render `live · 4h ago` past two heartbeat intervals instead of a bare `live (RBE)`.
   Without it a gateway outage would have shown every loop as live with frozen values — a
   worse failure than the blank tile being fixed.
3. **`noData` ignored the third plane.** A loop whose only evidence was a last stored value
   still rendered "No operating data", hiding the tiles this change exists to fill.

**Unaffected by any of this:** gates and trends. Both read
`traverse.cpa.loop.samples.v1`, where the joiner forward-fills SP into **every** tuple, and
`RawLoopIotDbConsumer` writes pv/sp/op/vp/mode on every one — so an unchanged setpoint is
already scored by the gates and already drawn as a flat line on the trend. The heartbeat
touches only the live plane.

**Verified:** Flink jar rebuilt clean (`onTimer` confirmed present in the artifact);
historian-bff builds; frontend typecheck, lint (`--max-warnings 0`) and build clean.
**Not verified:** the heartbeat has not run against a live broker — that needs the jar deployed.

**Root cause of the trigger — corrected 2026-09-12.** The entry above explains why SP and
MODE *stayed* blank; it named the wrong reason for why they went blank on that day. What
actually happened: **the VM disk filled, IoTDB began rejecting writes, and the historian plane
went dark.** PV and OP survived because they change constantly and so are refreshed on the
live plane; SP and MODE change rarely, had already lost their 1 h Redis snapshot, and had no
second plane to fall back to — so they rendered blank while their neighbours looked healthy.
The same disk-full event is what produced the ~4 h hole in PIC80105's trend (~11:24–15:18).

The RBE/TTL analysis is still correct and the defect it describes is real — an hour of no
change did lose the snapshot regardless of disk. **But it was not the trigger**, and a
deployment review that records it as such would draw the wrong conclusion about disk headroom.

**What that makes CHG-019 worth.** Not "fixes the blank tiles on LIC30102" but: it gives SP
and MODE a second plane, so the *next* historian outage degrades those fields to
`last stored 3h ago` instead of a blank — and the heartbeat means "no live value" finally
distinguishes a dead producer from a quiet one. It should still deploy, on that basis.

**It also exposed a worse defect, one layer down — see CHG-020.** The historian did not lose
those hours because writes were refused; it lost them because the consumer *discarded the
rows and committed the offsets* while they were being refused.

---

## CHG-005 ✅ Documentation & diagnostics

- `docs/cpm-calculation-reference.md` — widened from the four Flink jobs to the whole CPA
  chain: new **§0 ingestion layer** (incl. a per-gate table of what ingestion must deliver
  and how each gate fails when it doesn't), **§9 cplm-api derived values**, **§10 historical
  replay**, review flags 23–26. Review flags renumbered §9 → §11.
- `docs/ot-data-integration/10-ot-loop-ingestion-runbook.md` — §2 now carries the
  SME-confirmed MODE table, the exact-token reasoning and the "don't leave 3 unmapped"
  warning; open question #1 marked resolved.
- `scripts/diagnose-gate-failures.sql` (new) — six queries answering *which* gate is failing
  and why. Gate statuses live only inside `payload->'gates'`, so this digs into the JSONB.
- **Release tooling (CHG-008 follow-through):** `scripts/build-flink-jar.ps1` and
  `migration/deploy/build-prod-images.py` built the jar with `-DskipTests`, which cannot build
  this repo (CHG-008 §2); both now use `-Dmaven.test.skip=true`. New
  `migration/deploy/build-release.py` + manifest `migration/deploy/releases/v3.txt` — see
  [Release v3](#release-v3--what-to-build-and-run). `migration/UPDATE-RUNBOOK.md` §2 and
  `migration/deploy/README.md` point at it.

---

## CHG-023 ✅ CPM Overview / Performance were slow: the fleet reads sorted the whole gate table on every call

**Reported (2026-09-13):** `/cpm` (Overview) and `/cpm/performance` take many seconds to show
data on the plant. Audited `analysis.md` against the code and measured the read path on a
prod-scale copy of the gate table (171 loops × 11 days = 361k rows, real 3.3 KB payloads).

**Root cause.** `CpmFleetController` (`/api/v1/cpm/fleet/{summary,rankings,heatmap}`) found
each loop's newest verdict with `DISTINCT ON (loop_id)` over the **entire**
`analytics.cplm_gate_results` table, ordered by an expression no index serves, and rankings /
heatmap dragged every row's TOASTed payload through that sort. Performance fires four of these
per mount and again every 60 s; Overview two (and its trend chart waits for rankings). The
gateway cache excludes CPM, so every console repeats it. At plant size the calls exceed
Npgsql's 30 s command timeout → **HTTP 500** ("Timeout during reading attempt" ×11 in the
old service log during the BEFORE run). The plant's table grows ~33k rows/day (12h + 24h every
15 min per loop) with **no retention** — `migration/schema/03` never carried script 39's
hypertable/retention — so it only got worse.

The page sweep afterwards found the same class of defect on three more reads:
`/calculations` (engine-version lookup: 30 s → HTTP 500 at plant size; Calculations, Explorer,
Governance, Replay), `/loops/{id}/gates/latest` (per-loop expression sort on every click) and
`/loops` (1 + 2 queries per loop, nine pages mount it), plus a serial Flink walk behind
`/pipeline-metrics` (8.7 s cold) and a wildcard snapshot seed that paid for every dead device
name ever written to Redis (the lab carried 3,282 names for ~30 live devices).

### What changed

| Area | Change | Files |
|---|---|---|
| cplm-api reads | Per-loop **two index probes** (newest real verdict, else newest row — the ordering the endpoints always used) instead of whole-table `DISTINCT ON`; only `payload->'observability_flags'` / `payload->'gates'` leave the DB | `Data/FleetLatestSql.cs`, `Data/GateReadSql.cs`, `Controllers/CpmFleetController.cs`, `CpmAnalyticsController.cs` (gates/latest), `CpmEventsController.cs` (calculations) |
| Indexes | Three additive indexes, one definition, three mirrors | `Data/CplmReadIndexes.cs` (consumer self-heal DDL), `migration/schema/03-traverse_cplm.sql`, `database/scripts/52_cplm_fleet_latest_indexes.sql`, **plant:** `scripts/cpm-04-fleet-latest-indexes.sql` (CONCURRENTLY) |
| Cache | 15 s single-flight cache on the three fleet reads (`Cpm:FleetCacheSeconds`, 0 disables) and 10 s on pipeline-metrics (`Cpm:PipelineMetricsCacheSeconds`); failures never cached; a leaving caller cannot abort the shared query; `X-Cpm-Cache: HIT|MISS` header | `Data/FleetReadCache.cs`, `Program.cs` |
| Registry list | Tag map and links read once each and grouped in memory (3 queries, was 1 + 2L) | `Services/CpmLoopRegistryReads.cs`, `CpmLoopRegistryService.cs` |
| Pipeline metrics | Per-job Flink walk runs concurrently (checkpoints ∥ vertex metrics) | `Services/FlinkPipelineMetricsCollector.cs`, `CpmReadinessController.cs` |
| Frontend | Performance derives its 12 bad actors from its own 50-row ranking (no second rankings request; the "error" order still asks the server); `useFleetRankings` gains `enabled` | `components/Cpm/useBadActors.ts`, `CpmPerformance.tsx`, `hooks/useCpm.ts` |
| Frontend test runner | vitest + jsdom + Testing Library added; `npm test` | `package.json`, `vitest.config.ts` |
| nginx | gzip for JSON/JS/CSS (`gzip_proxied any`) — heatmap 112,059 B → 6,230 B | `src/frontend-ob/nginx.conf` |
| historian-bff | `GET /snapshot` reads every device's index + values concurrently; dead device names are pruned from `snapshot:devices` (the edge node SADDs a live one back on its next publish) | `SnapshotReader.cs`, `Program.cs` |
| Lab hygiene | Literal `</content></invoke>` removed from the tail of script 42 (a fresh lab volume stopped applying scripts there; prod unaffected) | `database/scripts/42_cplm_event_frames_indexes.sql` |
| Ops | Retention facts script (read-only) and BEFORE/AFTER probe; both travel in the bundle | `scripts/cpm-05-gate-results-retention-check.sql`, `scripts/cpm-06-fleet-perf-probe.sql`, `migration/deploy/build-release.py` |

### Measured (lab, 367k gate rows = plant scale; old image vs final image, via the gateway)

| Read | Before | After (cache miss / hit) |
|---|---:|---:|
| `fleet/summary` | 0.8–7.4 s | 18 ms / 24 ms |
| `fleet/rankings?limit=50` | 18.4 s once, **HTTP 500 at 30 s** otherwise | 57–95 ms / 17–31 ms |
| `fleet/rankings?limit=12` | **HTTP 500 at 30 s** (3/3) | 70–96 ms / 11–39 ms |
| `fleet/heatmap` | 30.0 s once, **HTTP 500** otherwise | 67–128 ms / 32–36 ms |
| Performance mount (4 calls, wall clock) | **34.8 s** | **0.14–0.18 s** |
| `/loops` (230 lab loops) | 0.44–0.52 s | 0.07–0.18 s |
| `/calculations` | **HTTP 500 at 30 s** (2/3), 31 s | 0.37–0.56 s |
| `/loops/{id}/gates/latest` | 0.15–0.34 s | 14–143 ms |
| `/pipeline-metrics` | 8.65 s cold | 2.19 s cold / 14–24 ms cached |
| `/api/hist/snapshot?assets=*` | 0.37–1.26 s | 37–84 ms (1,992 dead names pruned on first call) |

Pure SQL on the scratch plain table (what the plant has): rankings 9.8–17.6 s → 19 ms, heatmap
22.6 s → 20 ms, summary 532 ms → 1.8 ms; old-vs-new latest row per loop identical on all 171.
Response bodies of the old and new `summary` and `rankings` are byte-identical in content
(the other old bodies never arrived — they timed out).

### Tests (all green)

| Suite | What it proves | Count |
|---|---:|---:|
| `tests/cplm-api.Tests` (new; needs the lab Postgres on 5433) | new SQL returns exactly the legacy rows for rankings/heatmap/summary/gates-latest/calculations (legacy oracle verbatim, 600 s timeout — it needs it); plans use the new indexes; registry batch == per-loop hydration for every loop; pipeline-metrics walks concurrently and caches (stub Flink); cache single-flight/TTL/failure/cancellation semantics | 28 |
| `tests/historian-bff.Tests` (new; throwaway Redis `docker run --rm -d --name snaptest-redis -p 6390:6379 redis:7.2-alpine`) | snapshot reader parity, stale pruning, dead-device pruning, site-scope filter | 4 |
| `src/frontend-ob` `npm test` | bad actors = slice of the page ranking, one request; error order still fetched | 13 (incl. the 11 pre-existing time-expression specs, now runnable) |

### Plant deployment (v2.4) — order matters

1. `ops/cpm-06-fleet-perf-probe.sql` → keep the BEFORE output.
2. **`ops/cpm-04-fleet-latest-indexes.sql` BEFORE loading the cplm-api image** (CONCURRENTLY, no
   write lock, idempotent; prod's table is plain so CONCURRENTLY is allowed). Check the final
   query prints all three indexes with `valid = t`.
3. Load the three images, `deploy.sh --prod`. The self-heal DDL then finds the indexes present.
4. Confirm one member per CPLM consumer group (unchanged rule), then cpm-06 again → AFTER.
5. `ops/cpm-05-gate-results-retention-check.sql` (read-only) → decide P1-4 (TimescaleDB if the
   extension exists, else a nightly delete). Not part of this release.

**Rollback:** indexes are additive and can stay; reverting the cplm-api image restores the old
queries (slow, still correct). Frontend and historian-bff revert independently.

### Deferred, with reason

- **P3-8** gateway rate limiter (two serial Redis INCRs → one Lua call): ~1 ms/request, not worth
  the fail-open/fail-closed semantic risk in this release.
- **F07** readiness holds a DB connection across the resolver/Flink probes (1.3 s cold on the lab,
  then ~0.1 s): Explorer only, one call per loop click.
- **P1-4** retention: needs the plant decision (script cpm-05 gives the facts).
- The consumer's self-healed `cplm_gate_latest` VIEW orders recency-first (its "P1-3" fix) while
  the controllers order real-verdict-first; the rewrite preserves the controllers' behaviour.
  Aligning them is a product call.

### Lab notes

- The BEFORE/AFTER numbers come from 361,494 synthetic rows tagged `source = 'perf-synthetic'`
  (removed again after the run: `DELETE FROM analytics.cplm_gate_results WHERE source = 'perf-synthetic'`).
- The lab's contract Redis now holds ~1,290 device names instead of 3,282; the rest were dead.

---

## CHG-024 ✅ CPM batch APIs: the five fan-outs the batch audit ranked, built in order

**Why (2026-09-13):** after CHG-023 the fleet pages needed no batching, but five per-loop and
per-item fan-outs remained (`cpm-batch-api-candidates.md`). Each is now one request; the
existing single-item endpoints are untouched, every batch reports per item, and the two batch
endpoints that already existed (`POST /resolve/batch`, `POST /assets/by-paths`) are finally
connected end to end. **Not yet in a release** — see "Release" below.

### What changed

| # | Fan-out | Now | Files |
|---|---|---|---|
| 1 | Readiness: one `GET /resolve` per mapped role (pv/sp/op/vp/mode), five awaited round trips per loop click | one `POST /resolve/batch`, provenance read per index; labels, order and message unchanged; a short/failed answer is reported, never assumed fine | `cplm-api/Services/BindingProvenanceProbe.cs` (new), `Controllers/CpmReadinessController.cs` |
| 2 | binding-resolver `/resolve/batch`: one `GET /assets/by-path` per binding | `PathResolver.ResolveManyAsync` → one `POST /assets/by-paths` (≤ 2,000 paths); found → asset-model binding, absent → path fallback for that path only, asset-model down → all fallback (as today); results align with the input; the designer's H10 screen-open batch benefits too | `binding-resolver/Services/PathResolver.cs`, `Program.cs` |
| 3 | Operations: `POST /loops/{id}/republish-evidence` ×N from a shell with `sleep 0.5` (v3: 175 calls) | `POST /api/v1/cpm/loops/bulk-republish-evidence` `{ loopIds[] }` (≤ 5,000): one existence query, link projection per loop, then the service's existing signal-asset and evidence **batch** forms once; per-item outcomes (`notFound`, a loop failing link projection fails alone, a failed batch step marks every covered loop failed); one audit event `CPM_EVIDENCE_REPUBLISHED_BULK`; policy `cpm.manage` | `cplm-api/Services/BulkRepublish.cs` (new, pure orchestration), `CpmLoopRegistryService.cs`, `Controllers/CpmLoopsController.cs` |
| 4 | Windows comparator: six `GET /loops/{id}/kpis?resolution=K&limit=12` per loop selection | `GET /loops/{id}/kpis/latest?resolutions=1m,5m,10m,15m,30m,60m&limit=12` → `{ byResolution: { kind: { tier, count, samples } } }`; same SQL as the single read, now shared from `Data/KpiSql.cs` so the two cannot drift; 400 lists the unknown kinds | `cplm-api/Data/KpiSql.cs`, `Data/KpiReads.cs` (new), `Controllers/CpmAnalyticsController.cs`; frontend `api/cpmApi.ts`, `hooks/useCpm.ts` (`useCpmKpisByResolution`), `components/Cpm/windows/CompareAcrossKinds.tsx` |
| 5 | Governance role matrix: `GET /roles` then `GET /roles/{role}/permissions` per role | `GET /api/auth/roles?include=permissions` — one JOIN query in auth-service; the per-role route stays for edits | `auth-service/src/services/permission.service.ts`, `controllers/permission.controller.ts`; frontend `api/rolesApi.ts`, `components/Cpm/useRoleMatrix.ts` |

Not done, on purpose: Historical's trend + mode-track merge (2.6 in the audit) changes the mode
ribbon's bucket boundaries — a product decision first.

### Measured (lab, same three mapped loops and twenty mapped paths, old images → new images)

| Read | Before | After |
|---|---:|---:|
| readiness, cold, per loop (3 loops) | 3.22 / 0.70 / 0.24 s | 1.81 / 0.38 / 0.18 s |
| `POST /api/bindings/resolve/batch`, 20 paths | 0.93 / 0.17 / 0.41 s | 0.13 / 0.06 / 0.11 s |
| Windows comparator, one loop selection | six calls, 1.14–1.60 s in series | one call, 0.34–0.38 s |
| Governance matrix (4 roles) | five calls, 0.79–0.83 s in series | one call, 18–43 ms |
| republish, 3 loops | three calls, 1.7–6.2 s in series | one call, **0.21 s** (per-item results, unknown id reported) |

The BEFORE run's own republish step created AIC30601's four signal assets (10:01:19 UTC), which is
why the same twenty paths resolved 16 via asset-model before and 20 after — a measurement-order
artefact, not a code effect; the per-path contract is unchanged (proven by the resolver tests).

### Tests (all green)

| Suite | Added | Proves |
|---|---:|---|
| `tests/cplm-api.Tests` | `BindingProvenanceProbeTests` (6), `BulkRepublishTests` (5), `KpiReadsTests` (2, lab DB) | one batch request in role order with forwarded identity; short/failed answers reported; bulk order, per-item isolation, batch-step failure semantics, dedupe; by-resolution rows == single-read rows per kind, case-insensitive |
| `tests/binding-resolver.Tests` (new project) | `PathResolverBatchTests` (5) | one by-paths call, input order kept, duplicates sent once, unreachable → all fallback, batch == single per path |
| `src/frontend-ob` `npm test` | `useCpmKpisByResolution.test.tsx` (2), `useRoleMatrix.test.tsx` (2) | one request for all kinds / all roles; nothing fetched without a loop or without `rbac.manage` |

Totals now: cplm-api 41, binding-resolver 5, historian-bff 4 (unchanged), frontend 17; lint clean;
`tsc --noEmit` clean for the frontend and for auth-service (it has no unit-test harness — its change
is one query, verified end to end above).

### Release — NOT built (by request); fold into the next bundle

**Services to rebuild:** `cplm-api`, `binding-resolver`, `traverse-auth-service`, `ams-frontend`.
`cplm-api` and `ams-frontend` are already in `migration/deploy/releases/v2.4.txt`; add
`binding-resolver` and `traverse-auth-service` to that manifest (or a `v7.txt`) at release time.
**No schema change, no ops script, no Flink change.** No config knobs.

**Build-box proof for the bundle:** `dotnet test tests/cplm-api.Tests` (lab Postgres),
`dotnet test tests/binding-resolver.Tests`, `cd src/frontend-ob && npm test && npm run lint && npm run build`,
`cd src/services/auth-service && npx tsc --noEmit`.

**Plant proof after deploy:** `GET /api/v1/cpm/loops/<id>/readiness` (`binding_provenance` check
still passes for a loop whose signals are registered assets); `GET /api/v1/cpm/loops/<id>/kpis/latest?resolutions=1m,5m,10m,15m,30m,60m&limit=12`
answers 200 with six keys; `GET /api/auth/roles?include=permissions` answers 200 with
`permissions[]` per role; `POST /api/v1/cpm/loops/bulk-republish-evidence` with the loops from the
last data load replaces the shell loop (expect `republished == requested`, `notFound == []`).

---

## CHG-025 ✅ Performance matrix search could not find loops beyond the 100th; Window inspector detail moved to a sub-page

**Reported (2026-09-13):** (1) on **Performance → Calculation pathway**, searching `pic80140`
answered "No loops match" although the loop exists; (2) on the **Window inspector**, selecting
a window rendered its details at the bottom of a long list, so the reader had to scroll to
find what they had just clicked.

### 1. Matrix search — root cause and fix

The gate matrix pages and searches **client-side** over the `/fleet/heatmap` payload, and the
request asked for the server default of **100** loops (server cap 300). The plant has 171
monitored loops sorted by id; the lab has 230, cut at `G13_LOOP_B`; `PIC80140` sorts after the
100th, so it was never in the payload and the search reported a miss. The footer did say
"matrix serves the first 100 of N", but the empty state said "No loops match".

| | Before | After |
|---|---|---|
| `GET /fleet/heatmap` default / cap | 100 / 300 | **500 / 2,000** |
| response | `count`, `loops[]` | + **`total`** (monitored loops in scope) and **`truncated`** |
| client request | default (100) | asks for the whole allowance (`limit=2000`) |
| matrix footer shortfall | measured against the registry total from the summary | against the heatmap's own `total` |
| search miss on a truncated payload | "No loops match" | says the loop may be beyond the N loaded and to narrow the scope |

Files: `cplm-api/Controllers/CpmFleetController.cs`, `frontend-ob/src/api/cpmApi.ts`,
`components/Cpm/CpmPerformance.tsx`, `components/Cpm/GateMatrix.tsx`.
Cost: one extra `COUNT(*)` on the registry per (cached) heatmap call; the per-loop probes stay
~0.1 ms each, so 171 loops ≈ the same 70–130 ms as before; payload ≈ 100 KB (6 KB gzipped).

### 2. Window inspector — sub-page

`?window=<end>` now opens that window's **sub-page** instead of rendering below the list: a
header with **‹ All &lt;profile&gt; windows** (Back), "Window i of N loaded", and
**Newer / Older** icon buttons over the loaded windows; then Window results, Window metadata
(with the Historical/Trend links), Sample density + window contract, and Across window sizes.
The list is hidden while a window is open; the loop/profile toolbar stays. A `?window=` that
names no loaded row falls back to the list (it used to silently show the newest window). The
raw historian slice is now only fetched on the sub-page, not on every list render.

Files: `components/Cpm/CpmWindows.tsx` (462 → 225 lines), new `windows/WindowDetail.tsx`,
`windows/windowNav.ts`, `windows/windowMath.ts` (shared arithmetic, unchanged).

### Tests (green)

| Suite | Added | Proves |
|---|---:|---|
| `src/frontend-ob` `npm test` | `api/cpmApi.heatmap.test.ts` (1), `windows/windowNav.test.ts` (4) | the heatmap request asks for ≥ 2,000 loops; list vs sub-page resolution, Newer/Older neighbours, stale `?window=` → list |
| `tests/cplm-api.Tests` | `FleetHeatmapApiTests` (2, end to end through the lab gateway) | every monitored loop is in the payload and `total == count`, `truncated == false`; an explicit small `limit` reports `truncated == true` |

Totals: frontend 22, cplm-api 43; lint and `tsc --noEmit` clean.

### Lab verification (new images deployed)

`GET /fleet/heatmap?windowKind=24h&limit=2000` → `count 230, total 230, truncated false`,
113 KB in 0.09–0.14 s (gateway, cache miss); `PIC80140` is in the payload and a client-side
search for `pic80140` now hits it. Before: `count 100`, last loop `G13_LOOP_B`, `PIC80140` absent.

### Release — NOT built (by request)

**Services to rebuild:** `cplm-api`, `ams-frontend` (both already in the pending set from
CHG-023/024). No schema change, no ops script.

---

## Deployment checklist

Order matters: the config fix alone unblocks the fleet, so do it first and confirm before
shipping binaries.

1. ⬜ **Apply the MODE map** on each `MQTT_LOOP_SAMPLES` data source
   (`{"1":"AUT","2":"MAN","3":"CAS","4":"IMAN"}`). No deploy. **Via the API, not the wizard**
   (CHG-012: the shipped wizard deletes `loop_ingest` on save, and a hand-written
   `profileConfig` would drop the TLS `ca_cert_pem`) — read the source, merge the map into
   `profile_config.loop_ingest`, PUT the whole object back. Confirm within ~1 minute:
   `scripts/diagnose-gate-failures.sql` query 3 — `avg_auto_pct` should rise off zero, and
   tuples on `traverse.cpa.loop.samples.v1` carry `AUT`/`MAN`/`CAS` instead of `1`/`2`.
2. ⬜ **Confirm verdicts appear**: query 2 — G1 should stop being the universal failure, and
   G12–G15 should stop being `—`. Expect real diagnoses on the loops already flagging G8/G5.
3. ⬜ **Rebuild + deploy `traverse-ingestion-service`** (CHG-001/002/003/010).
   After it comes up, confirm the effective map in the log
   (`effective param_roles … VP→vp`) or `GET /api/ingestion/stats` → `paramRoles.VP == "vp"`.
   If a prod data source carries an explicit `param_roles`, leave it: it is now an overlay and
   VP comes from the built-ins. No `param_roles` edit is needed for VP.
   Beware the compose rename: prod may still run a container created as `ingestion-service`
   while compose now declares `traverse-ingestion-service`; if `compose up` reports a name
   conflict, `docker rm -f traverse-ingestion-service` first (~30 s ingestion pause, QoS-1
   persistent session covers it).
4. ⬜ **Rebuild + deploy `cplm-api`** (CHG-004 API half).
5. ⬜ **Build and deploy the Flink jar** (CHG-004 engine half). Inert until PV ranges are
   declared, so it can follow at a quieter moment — but do it in this exact order, because a
   restart alone deploys nothing (CHG-008):
   1. `mvn -B -Dmaven.test.skip=true package` — **not** `-DskipTests`, which fails after
      `clean` has removed the old jar.
   2. Rebuild the `ams-flink` image so `/opt/flink/usrlib` carries the new jar.
   3. **Cancel** the three CPLM jobs (`PATCH /jobs/<id>?mode=cancel`) and wait for CANCELED.
   4. Resubmit (`compose up flink-job-submit-cplm`), then confirm each job's start time moved.
6. ⬜ **Investigate the four `INSUFFICIENT DATA` loops** (FIC10403/10404/10501/10503) — a
   data-cadence question, not a gate one.
7. ⬜ **Rebuild + deploy the frontend** (CHG-006 UI half + CHG-012 + CHG-013). Until this
   lands, nobody may edit an `MQTT_LOOP_SAMPLES` source in the wizard — a save re-deletes
   `loop_ingest`, including the map restored in step 1. Once it lands, the card's new **Loop
   ingest** panel shows the MODE map and can edit it, so step 1's script becomes the bulk
   path rather than the only one.
8. ⬜ **Rebuild + deploy `historian-bff`** (CHG-009). Independent of every step above and of
   the frontend — it unblocks the Evidence Replay raw-slice trends on its own. Confirm a
   replay raw read answers 200 rather than 500:
   `GET /api/hist/raw/cursor?series=root.site1.cpm.<loop>&start=…&end=…&maxCount=10000&measurements=pv,sp,op`
   → `count: 9999`, `hasMore: true`, non-null `nextCursor`.
9. ⬜ **Onboard the 14 unregistered CPA loops** (CHG-011) — `cpm-01-onboard-missing-loops.sql`
   in pgAdmin against `traverse_cplm`. They park at `hdpe/unassigned/unassigned`; relocate each
   once the plant confirms its unit.
10. ⬜ **Load the engineering ranges** (CHG-011) — `cpm-02-load-engineering-ranges.sql`. Run
    once with `COMMIT` changed to `ROLLBACK` and read the Messages tab first: confirm
    `TIC10704` (OP 3..5) and `TIC30304` (OP 100..155) against the DCS. A wrong OP range blocks
    the diagnosis outright — worse than leaving it undeclared.
11. ⬜ **Republish evidence** for every touched loop
    (`POST /api/v1/cpm/loops/{loopId}/republish-evidence`) — **mandatory, not optional**: it is
    the only thing that projects the 14 loops' signal assets into the UNS tree *and* tells Flink
    any of the ranges exist. Without it both scripts are invisible to the engine.
    Then confirm `good_error_pct` moves on one loop from report 4 before trusting the fleet.
    Expect G3 to move PASS → WARN on some loops: 52 get a *tighter* band than today.
12. ⬜ *(when OT wires positioner feedback — data task)* Map each loop's `VP` role (wizard
    "Valve position", worksheet `vp_ot_tag`, or the `tags` array). Ingestion needs nothing if
    the leaf is `VP`; otherwise one overlay entry per data source, e.g.
    `"param_roles": { "POS": "vp" }` — **never** resend the whole map, and never `null` a
    primary (`PV/SP/OP/MODE`) — the API refuses it with 400. Confirm with
    `unknown-sources` (no `UNKNOWN_PARAMETER … |VP`) and a tuple carrying `vp` on
    `traverse.cpa.loop.samples.v1`. G14 flips to `CONFIRMED_CAPABLE` on the next long window.

**Rollback:** every code change is additive and defaults to prior behaviour — CHG-004
reproduces the old constant exactly when no PV range is declared, CHG-003 only adds
warnings, and CHG-010 only widens the built-in map and turns a fleet-blackout save into a 400. The one behavioural change that cannot be reverted by config is CHG-001's
process-time stamping; reverting it means redeploying the previous ingestion image.
CHG-009 only lowers a request cap by one row — reverting it simply restores the 500.

---

## Release v3 — what to build and run

Prod runs **v2** (the `b0a4d98` ingestion image and older everything else). v3 is this whole
tracker. Nothing here needs a schema change, so `migration/schema/*` and steps 00–05 are
untouched.

**Updated services (build these, nothing else):**

| Compose service | Image | Carries |
|---|---|---|
| `traverse-ingestion-service` | `ams-cpa-traverse-ingestion-service` | CHG-001, 002, 003, **010** |
| `cplm-api` | `ams-cpa-cplm-api` | CHG-004 (API half), 006 (read path) |
| `historian-bff` | `ams-cpa-historian-bff` | CHG-009 |
| `flink-jobmanager` (+ taskmanager, same image) | `ams-flink:1.0-SNAPSHOT` + the JAR file | CHG-004 (engine half) |
| `ams-frontend` | `ams-cpa-ams-frontend` | CHG-006 (UI half), CHG-009 comment, **CHG-012**, **CHG-013** |

Unchanged and **not** rebuilt: gateway, auth, asset-model, binding-resolver, audit-service,
sparkplug-edge-node, ams-api.

**Scripts to run — build box (in this order):**

```powershell
# 0. commit first: bundles ship `git archive HEAD` (UPDATE-RUNBOOK rule 2)
git status --short                                             # must be empty

# 1. prove the change set on the lab before building anything for the plant
dotnet test tests/ingestion-service.Tests                      # 134/134
.\scripts\test-ot-loop-ingestion-e2e.ps1                       # 23/23, ~15 min, needs run-all.ps1 stack

# 2. build + verify + save exactly the v3 set (jar with -Dmaven.test.skip=true, PROD
#    fingerprints, one .tar.gz per image written by Python, SHA256SUMS, VM-STEPS.md)
python migration/deploy/build-release.py --release v3 --dry-run   # read the plan
python migration/deploy/build-release.py --release v3             # → release-out/v3-<date>/
```

The manifest is `migration/deploy/releases/v3.txt`; `--only <service>` narrows a re-run.

**Scripts to run — plant VM:** the generated `release-out/v3-<date>/VM-STEPS.md`, which is
UPDATE-RUNBOOK §1 for each image plus the Flink special case, in order: `sha256sum -c`,
rollback point, `docker load` ×5, copy the JAR, `docker rm -f` the Flink JM/TM,
`deploy.sh --prod`, then **cancel + resubmit the three CPLM jobs** (CHG-008 §1), then
`deploy.sh --prod` again for the remaining containers. Do the
[Deployment checklist](#deployment-checklist) config steps 1–2 **before** any of it.

**Post-deploy proof (VM):** `scripts/diagnose-gate-failures.sql` queries 2–3 (G1 no longer
universal, `avg_auto_pct` off zero), the CHG-009 cursor URL answering 200/9999/`hasMore`, and
`/api/ingestion/stats` showing `paramRoles.VP == "vp"` on every `MQTT_LOOP_SAMPLES` source.

---

## Release v2.4 — what to build and run

Prod runs v3 + v2.3. v2.4 (the release formerly drafted as "v6") carries **CHG-023, CHG-024 and CHG-025** (the CPM Overview /
Performance read-path fix, the batch APIs, the matrix-search fix and the Window inspector
sub-page). Additive indexes, applied online before the swap. Step-by-step:
[migration/V2.4-DEPLOY.md](migration/V2.4-DEPLOY.md).

**Updated services (build these, nothing else) — manifest `migration/deploy/releases/v2.4.txt`:**

| Compose service | Image | Carries |
|---|---|---|
| `cplm-api` | `ams-cpa-cplm-api` | CHG-023: fleet/gates-latest/calculations per-loop index probes, 15 s single-flight cache, batched registry list, concurrent + cached pipeline-metrics, self-heal DDL for the three indexes · CHG-024: readiness → one resolver batch call, `POST /loops/bulk-republish-evidence`, `GET /loops/{id}/kpis/latest` · CHG-025: heatmap default 500 / cap 2,000 with `total` + `truncated` |
| `ams-frontend` | `ams-cpa-ams-frontend` | CHG-023: bad-actor list derived from the page ranking, nginx gzip · CHG-024: Windows comparator one request, Governance matrix one request · CHG-025: heatmap asks for the whole fleet, matrix says when truncated, Window inspector sub-page (Back / Newer / Older) |
| `historian-bff` | `ams-cpa-historian-bff` | CHG-023: `/snapshot` concurrent Redis reads + dead-device pruning |
| `binding-resolver` | `ams-cpa-binding-resolver` | CHG-024: `/resolve/batch` resolves every path with one asset-model `by-paths` call |
| `traverse-auth-service` | `ams-cpa-traverse-auth-service` | CHG-024: `GET /api/auth/roles?include=permissions` |

Unchanged and **not** rebuilt: gateway, asset-model, audit-service, sparkplug-edge-node,
ams-api, ingestion-service, Flink (no jar change, **no job resubmission**).

**Scripts to run — build box (in this order):**

```powershell
git status --short                                             # must be empty (bundles ship git archive HEAD)
dotnet test tests/cplm-api.Tests                               # 43/43 — needs the lab Postgres (run-all.ps1); ~7 min
dotnet test tests/binding-resolver.Tests                       # 5/5
docker run --rm -d --name snaptest-redis -p 6390:6379 redis:7.2-alpine
dotnet test tests/historian-bff.Tests                          # 4/4
docker rm -f snaptest-redis
cd src/frontend-ob; npm test; npm run lint; npm run build; cd ..\..   # 22/22, lint clean, tsc clean
cd src/services/auth-service; npx tsc --noEmit; cd ..\..\..
python migration/deploy/build-release.py --release v2.4 --dry-run
python migration/deploy/build-release.py --release v2.4             # → release-out/v2.4-<date>/ (5 images + ops/)
```

The manifest is `migration/deploy/releases/v2.4.txt`. `ops/` now also carries
`cpm-04-fleet-latest-indexes.sql` (run **before** the cplm-api swap),
`cpm-05-gate-results-retention-check.sql` (read-only, retention decision) and
`cpm-06-fleet-perf-probe.sql` (BEFORE/AFTER proof).

**Test proof before building (all currently green):** cplm-api 43, binding-resolver 5,
historian-bff 4, frontend 22; `npm run lint`, frontend and auth-service `tsc --noEmit` clean.

**Scripts to run — plant VM:** [migration/V2.4-DEPLOY.md](migration/V2.4-DEPLOY.md) §C, in order:
`sha256sum -c`, rollback point, cpm-06 (BEFORE), **cpm-04**, `docker load` ×5, `deploy.sh --prod`,
consumer-group check, cpm-06 (AFTER), the curl timings.

**Config knobs (env, optional):** `Cpm__FleetCacheSeconds` (default 15, 0 disables),
`Cpm__PipelineMetricsCacheSeconds` (default 10).

---

## Release v2.5 — what to build and run

Prod runs v3 + v2.3 + v2.4. v2.5 is the spec v6 set: **CHG-026** (qualification and safe semantics,
Instrumental NE107 health), **CHG-027** (G12 system response, the evidence workbench, G13 aligned
interaction, the loop model) and **CHG-028** (governed gate configuration). Additive schema applied
before the swap, eight new Kafka topics created before the jobs start, every CPLM job resubmitted plus
three new jobs, one configuration step per loop data source. Step by step:
[migration/V2.5-DEPLOY.md](migration/V2.5-DEPLOY.md). A plain-words tour of what the release adds, where it
is in the UI, how to try it on the lab and what the OT side must send: [WHATS-NEW-v2.5.md](WHATS-NEW-v2.5.md).

**Pre-production review (2026-09-25):** [docs/pre-prod/v2.5-pre-prod-readiness.md](docs/pre-prod/v2.5-pre-prod-readiness.md)
(baseline, delta, the gaps found in the plant procedure - source sync, ownership normalization, TM metaspace, validator
job list, topic counts - what operators will see, go / no-go) and
[docs/pre-prod/v2.5-ot-instrumental-requests.md](docs/pre-prod/v2.5-ot-instrumental-requests.md) (the MUST / SHOULD /
OPTIONAL requests to the OT gateway team and to Instrumental, and how a transmitter is mapped to a loop).

**CPA navigation and UI repair (2026-09-20, [CHG-030](#chg-030--cpa-navigation-and-ui-repair-overview-performance-explorer-historical-all-trends-events-system-response-2026-09-20)):**
`ams-frontend` only - context-carrying `ObcButton` navigation on Overview / Performance / Explorer / Historical /
Events / System Response, drag-rectangle zoom on every trend, clock-derived shelf state, contained Response layout.
No API, schema, topic or job change; same image, same manifest. Browser passes for Phases 5-7 are still owed
(the lab Docker engine went down, C: full).

**Episode shelving lifecycle (2026-09-20, [CHG-032](#chg-032--episode-shelving-as-its-own-lifecycle-shelve--update--unshelve--expiry--history-2026-09-20)):**
`cplm-api` (three new routes, the expiry sweeper, the action history) + `ams-frontend` (Review and shelf
section, Unshelve, History). **One new plant step:** `ops/cpm-09-event-shelving.sql` on `traverse_cplm` before
the cplm-api swap (additive, converts legacy `ack_state = SHELVED` rows; re-runnable) — already in C1 of
`V2.5-DEPLOY.md` and in `build-release.py`'s ops list.

**Phase 4.2 verification, 2026-09-17 10:43–10:52, clean tree at 1cc8a8b4:** Flink 266 run / 0 failures / 2 skipped ·
cplm-api 159/159 · ingestion 212/212 · binding-resolver 5/5 · historian-bff 4/4 · frontend 101/101 + lint + build
clean · auth-service `tsc` clean · simulators 17/17 · catalogue 165 properties, 4 copies identical. The five images
(`traverse-ingestion-service`, `cplm-api`, `historian-bff`, `ams-frontend`, `traverse-auth-service`) were rebuilt
from that commit with `SOURCE_COMMIT` and recreated on the lab (all healthy; `/capabilities` service commit =
1cc8a8b4, six engine workers on jar 4ea1da78). Still to run, after the user's manual test tour (they kill
cplm-api, stop Postgres and restart jobs): `test-cpm-v25-reliability.ps1`, `cpm-v25-load-probe.py --minutes 30`
(→ `docs/next-release/04-load-report.md`). **The bundle is NOT built and the tag is NOT set yet** -
`build-release.py --release v2.5` runs after the tour, from a clean tree.

**Evidence Workbench redesign (2026-09-17, after the rendered frontend audit — `docs/next-release/05-frontend-audit-2026-09-17.md`):**
`cplm-api` gains the KPI rows' run identity, `GET /loops/{id}/gates?projection=summary`, `POST /method-runs/evidence/batch`
and `GET /method-runs/{id}/evidence/bundle` (all additive; `EvidenceApiTests`, `KpiReadsTests`, `GateMatrixProjectionTests`);
`ams-frontend` carries the redesigned workbench (`WHATS-NEW-v2.5.md` §3.5 describes the new flow). Both images are on the lab;
they are in the v2.5 manifest already, nothing else changes for the plant.

**Audit follow-up, same day (every remaining finding, `05-frontend-audit` §4.6):** `cplm-api` additionally gains
`GET /loops/{id}/gates/latest` = the NEWEST evaluated window with `lastVerdict` (`?prefer=verdict` for the old
behaviour; the heatmap row follows), `RequiredJobs` covering the three v2.5 engines (readiness), the fleet
capability wording, `GET /conditions` (fleet-wide fast conditions) and `response-events?includeCensored=false`
+ `censoredCount` - all additive, no schema change (cplm-api tests 171/171). `ams-frontend` carries the
redesigned System Response and Gate Configuration pages, the Loop Explorer loop model, the fast-conditions table
on Loop Events and the "latest is the newest window" reading everywhere (frontend tests 225/225). Same two
images, same manifest; test counts below are the current ones.

**Gate Configuration frame redesign (2026-09-18, `05-frontend-audit` §4.7):** `cplm-api` gains two additive reads -
`GET /configuration/effective/summary?site&area&unit` (what every loop in scope runs under, one read) and
`GET /configuration/drafts?projection=summary` (list rows without layers / resolved / shadow); no schema change.
`ams-frontend` carries the new page frame (scope filter + loop search at the top, overview landing, Effective /
Bundles / Editor views). Same two images, same manifest.

**Performance follow-up, same day (`03-acceptance-evidence.md`, "System Response and Gate Configuration measured"):**
`scripts/cpm-07-v25-schema.sql` (and `database/scripts/53`) gain three indexes - GIN on `method_run_ids` for
`cplm_short_feature_results` and `cplm_long_feature_results`, partial `ix_evidence_manifest_unlinked` - all
`IF NOT EXISTS`, online, minutes on a plant-sized short table; the plant applies cpm-07 before the swap exactly as
listed (no extra step). `cplm-api` probes `response_event` first and through a materialized CTE, and its minute
reconcile is bounded (was a three-minute UPDATE every minute on a lab-sized manifest table - on the plant it would
have grown with the manifests). Result: a Response event opens in 1–2.6 s instead of 15 s; nothing else changes.

**Updated services (build these, nothing else) — manifest `migration/deploy/releases/v2.5.txt`:**

| Compose service | Image | Carries |
|---|---|---|
| `traverse-ingestion-service` | `ams-cpa-traverse-ingestion-service` | CHG-026: samples schema 1.1 (`roles{}` per-role time / quality / held), protocol-specific quality decoder (UNKNOWN ≠ GOOD, non-finite → DLQ), Instrumental NE107 health subscriber → `traverse.cpa.instrument.health.v1` + DLQ |
| `cplm-api` | `ams-cpa-cplm-api` | CHG-026/027/028: identity columns + `analysis_run` + evidence store, the five new consumers (conditions, evidence, response, health, config-acks - each one member), the 25 new endpoints (`/capabilities` + config section, `/gate-catalogue`, `/method-runs`, `/evidence`, `/analysis-runs`, `/response-events`, `/models`, `/instrument-health`, `/conditions`, `/investigations`, `/configuration/*`), fusion v2 reads, episode availability vs condition, claims-only identity · **CHG-032**: episode shelving lifecycle (`/events/{id}/unshelve`, `/events/{id}/actions`, `/events/shelving-policy`, expiry sweeper; needs `ops/cpm-09-event-shelving.sql` first) · **2026-09-25 pre-prod fixes (965b72bc, e24aac9e, 52664843, d5113d6e):** `GET /events/{id}/actions` no longer throws on real history; the evidence sweeper runs per policy row in batches, indexed, and **purges** expired manifests after a 7 d grace (none were ever removed before); `GET /analysis-runs/{id}` is index-served at plant-size manifest tables (was a 30 s timeout) |
| `historian-bff` | `ams-cpa-historian-bff` | CHG-026: source / verified / emission timestamps on the live snapshot |
| `flink-jobmanager` (+ `flink-taskmanager`, same image) | `ams-flink:1.0-SNAPSHOT` | the JAR: schema 1.1 codec, strict quality, RBE quality transitions, G2/G4/G10/G11 semantics, fusion v2, run identity + evidence artifacts, G12 kernel + Response job, Condition job, Instrument Context job, G13 aligned analysis, loop model, governed bundles (signed PREPARE/APPLY, ACKs, effective selection, no static SPINE); the TM needs `CPLM_GATE_CONFIG_KEY` (compose carries it) · **2026-09-25 (90fc8d56):** the Response Engine no longer crash-loops on a re-delivered sample (a duplicate event time entered the capture ring, `close()` threw out of `processElement`, Flink restored the same state and threw again for ever - found after an hour of lab running; `ResponseCaptureEvaluatorTest`) · **2026-09-25 evening:** capability announce from an unbounded source - a restore from the checkpoint that closed the bounded announce task looped for ever on `FLINK-25920` (`AnnounceOnceSource`, two unit tests, lab restore proof); Response Engine duplicate / late-sample guard with counters and per-loop capture reset; exponential restart back-off · **2026-09-27 patches (post-release, Marun):** completeness from the declared grid (`21e4260b`); per-partition watermarks at the source with idle-marking control streams and no post-join re-assignment (`6bbfc7b2`); partition idleness 30 min (`3d6a905e`); Short job parallelism from `CPLM_SHORT_PARALLELISM` (`04b0c2ce`). Bundles `v2.5-flink-patch-20260927` (jar b4a10e54) and `v2.5-flink-patch2-20260927` (jar f7c99294), image only |
| `ams-frontend` | `ams-cpa-ams-frontend` | Governance build identity + approvals queue, transmitter health panel + lanes, events availability/condition, Evidence Workbench (17 views), System Response workspace, registry Classification step, Gate Configuration workspace · **CHG-030** CPA navigation/UI repair · **CHG-032** shelve / unshelve / history on Loop Events |
| `traverse-auth-service` | `ams-cpa-traverse-auth-service` | CHG-028 lab finding: the revocation feed floors `credentials_changed_at` (a token issued in the same second as a credential change read as revoked) |
| `gateway` | `ams-cpa-gateway` | 2026-09-17 lab finding: the rate limiter failed CLOSED on a Redis timeout and token refresh was a "mutation" - one 1 s Redis stall logged every user out and held every request ~7 s. Now a `session` class (fail-open), one bounded Redis round trip, a circuit breaker with in-process counters (fail-closed = enforced locally), `GET /gw/ratelimit`, `X-RateLimit-Source`; `docs/api-gateway.md` §3; proofs `scripts/test-gateway-redis-outage.ps1` (Pause / Stop, 9/9 each), `scripts/validation/gw-redis-stall-load.mjs`, `scripts/validation/ui-refresh-resilience.mjs` |

Unchanged and **not** rebuilt: asset-model, binding-resolver, audit-service, display-service,
template-service, analysis-service, notification-service, sparkplug-edge-node, ams-api.

**Scripts to run — build box (in this order):**

```powershell
git status --short                                                   # must be empty (bundles ship git archive HEAD)
python scripts/gen-property-catalogue.py --check                     # the four catalogue copies are identical
docker run --rm -v "D:\HMI_Project_Usama\AMS-open\src\flink:/build" -v "$env:USERPROFILE\.m2:/root/.m2" -w /build maven:3.9-eclipse-temurin-11 mvn -q -o test   # 0 failures
python -m pytest migration/deploy -q                                 # 13 - release tooling: source archive (LF), VM step order, numbers
dotnet test tests/ingestion-service.Tests                            # 212
dotnet test tests/cplm-api.Tests                                     # 191 (lab Postgres on 5433; the 3 FleetLatestSql ranking oracles need a QUIET feed - two non-atomic reads)
dotnet test tests/binding-resolver.Tests
dotnet test tests/gateway.Tests                                      # 17 (no lab needed)
docker run --rm -d --name snaptest-redis -p 6390:6379 redis:7.2-alpine; dotnet test tests/historian-bff.Tests; docker rm -f snaptest-redis
cd src/frontend-ob; npm test; npm run lint; npm run build; cd ..\..    # 225, lint + build clean
cd src/services/auth-service; npx tsc --noEmit; cd ..\..\..
python -m pytest scripts/sim -q                                      # 17
.\run-all.ps1                                                        # then the lab proofs, each N passed / 0 failed:
.\scripts\test-ot-loop-ingestion-e2e.ps1
.\scripts\test-cpm-v25-slice1-e2e.ps1
.\scripts\test-cpm-v25-slice2-e2e.ps1
.\scripts\test-cpm-v25-slice3-e2e.ps1
.\scripts\test-cpm-v25-reliability.ps1 -LoopId FIC10405              # feed the loop >= 6 min first (an empty 1-min window reads as a gap); -Steps R3 re-runs one probe
.\scripts\test-gateway-redis-outage.ps1 -AdminPassword <pw>            # 9/9; and -Mode Stop 9/9 (pauses / stops ams-redis ~25 s)
python scripts/cpm-v25-load-probe.py --minutes 30                    # -> docs/next-release/04-load-report.md
node scripts/validation/ui-v25-audit.mjs                             # 19 pages, 0 console errors / 0 failed responses
node scripts/validation/ui-v25-shelving-zoom.mjs                     # 19/19 - CHG-032 lifecycle + CHG-030 zoom / Response layout, real clicks
# run the lab scripts one at a time on a quiet host: slice2's G12 capture censors on the source gaps a concurrent
# image build causes, and the ranking oracles compare two reads seconds apart
python migration/deploy/build-release.py --release v2.5 --dry-run
python migration/deploy/build-release.py --release v2.5 --skip-jar --out release-out/v2.5-20260925-r2   # RUN 2026-09-25 23:00 from the tagged commit (v2.5); --skip-jar ships the lab-proven jar 2dc8788aa07f
```

The manifest carries `!v25-upgrade`: `VM-STEPS.md` then emits the source-tree sync → the schema → cplm-api
stopped for cpm-07b → cpm-08 / cpm-09 → ownership normalization → topics → images → seven jobs →
signing-key proof → quality-protocol steps (`migration/deploy/test_build_release.py` pins that order). The bundle
carries `src-<commit>.tar.gz` (`git archive HEAD`, ~10 MB) beside the images since 2026-09-25 (pre-prod gap G1: the
VM's 04 / 04b / 05 scripts and both compose files are not in any image) and `ops/` gains `cpm-07-v25-schema.sql`,
`cpm-07b-v25-result-key.sql`, `cpm-08-v25-permissions.sql`, `cpm-09-event-shelving.sql`, `set-quality-protocol.py`
and `topics.txt`.

**Scripts to run — plant VM:** [migration/V2.5-DEPLOY.md](migration/V2.5-DEPLOY.md) §C, in order:
`sha256sum -c`, rollback point, `df -h`, **source tree** (`tar -xzf src-<commit>.tar.gz -C /opt/AMS-open`),
**cpm-07** (online), `docker stop traverse-cplm-api`, **cpm-07b**, **cpm-08**, **cpm-09**, `02-apply-schemas.sh`
(ownership normalization - gap G2), `04-create-kafka-topics.sh` (`ALLOW_CREATE_PREFIXED_TOPICS=yes`, 8 new topics,
15 `traverse.cpa.*`), **`04c-apply-topic-retention.sh`** (the minimum retention per consumer on the topics that already exist -
user decision 2026-09-25: samples 12 h, feature / evidence streams 6 h, record-bearing topics 3 d, live metrics 1 h),
the `retention_policy` STANDARD → 7 d step (evidence measured at 0.6-0.7 GB of chunks + ~0.4 GB of manifests per day at
161 loops), `docker load` ×7, JAR copy, `docker rm -f` JM + TM, `export START_AMS_API=yes
ALLOW_FLINK_SUBMIT=yes`, `deploy.sh --prod` (04b submits the seven jobs), the `CPLM_GATE_CONFIG_KEY` proof,
`set-quality-protocol.py --apply`, then the post-deploy proof (seven consumer groups with one member,
`/capabilities` jar + `config` section, `/gate-catalogue` 17).

**Post-deploy proof:** within the hour short windows carry `bundle_hash` / `method_run_ids` and COMPLETE
evidence manifests; Investigation shows hypotheses and the confirmation record; Evidence Workbench,
System Response and Gate Configuration appear in the navigation; health reads `NOT_CONFIGURED` for every
loop (expected until Instrumental publishes). 12 h / 24 h verdicts and G13 need up to a day.

**Config knobs (env, optional):** `Cpm__ConfigAckWindowMinutes` (5), `Cpm__ConfigProbeWindowMinutes` (5),
Flink job args `--evidence-emit ALL|EPISODES|NONE`, `--g12-delay-min-s`, `--gate-config-key`, `--site`.

---

## Release v2.6.2 — what to build and run (CHG-034 family-change debounce) — SUPERSEDED by v2.6.3, never deployed

**Updated service: `cplm-api`** (the only image; no Flink jar). Build: `python migration/deploy/build-release.py --release v2.6.2`
(manifest `migration/deploy/releases/v2.6.2.txt`). Scripts and steps at the plant, in order: extract the source archive
(the compose overlay now forwards the `Cplm__*` knobs; the daily check ships) → `ops/cpm-11-episode-debounce.sql` (online)
→ `bash migration/02-apply-schemas.sh` → image swap (`deploy.sh --prod`) → proofs (`printenv Cplm__FamilyChangeWindows`,
`FAMILY_CHANGED` closes per day falling to the tens). Details:
[CHG-034](#chg-034--episodes-no-longer-flip-with-the-fault-family-2026-10-03).

## Release v2.6.1 — what to build and run (v2.6 + Flink patch 2, one deployment)

The user's call on 2026-09-27: deploy the patch-2 jar and v2.6 together. **Updated services: `flink-jobmanager` (the
image the JobManager and TaskManager share; the jar inside it is the validated patch-2 jar f7c99294e0767ea9, shipped with
`--skip-jar`) and `cplm-api`.** Build: `python migration/deploy/build-release.py --release v2.6.1 --skip-jar` (manifest
`migration/deploy/releases/v2.6.1.txt`). The order differs from v2.6 alone in one place: the `.env` switches
(`CPLM_EVIDENCE_EMIT=episodes`, `CPLM_SHORT_PARALLELISM=4`, `CPLM_SHORT_EVIDENCE_EMIT` unset) are written in step 4a,
BEFORE step 5, because step 5 (`docker rm -f` JM + TM, `deploy.sh --prod`) resubmits all seven jobs with the new 04b;
6c then only proves (G5 and up only; `slots-available` 6; the jar in every worker's capability) - no cancel. Everything
else is the v2.6 list below: 4a overlay, 4d cpm-10a + ownership, step 5 + the cplm-api swap, 6c measurement for 24 h with
the headroom rule, 6d cpm-10b inside a stop, the cron file. Tests: the v2.6 suites plus `test_build_release.py` (25).
Plant note: [release-note-V2.6.md](release-note-V2.6.md) (v2.6.1 adds patch 2, see its top).

## Release v2.6 — what to build and run

Prod runs v2.5 (2026-09-26) plus the two Flink engine patches of 2026-09-27. v2.6 is **CHG-033** only: the
space fix after the 26 September outage. **Updated service: `cplm-api`** (the only image; no Flink jar, no
frontend). Build: `python migration/deploy/build-release.py --release v2.6` (manifest
`migration/deploy/releases/v2.6.txt`); built 2026-09-27 as `release-out/v2.6-20260927-r3` (source archive e3cc0b01, the
reviewed and fixed tree); the generated `VM-STEPS.md` carries every command with its expected output.
Production settings of record: [prod_decision.md](prod_decision.md). Scripts and steps to run at the plant, in order:

0. Extract the source archive over `/opt/AMS-open` first (`tar -xzf /tmp/v2.6/src-<commit>.tar.gz -C /opt/AMS-open`): the
   new `04b`, the cron drop-in and `stub-04b.sh` are files, not images (review finding 1 - without it the plant would
   resubmit the old 04b with short-tier evidence on).
1. `ops/cpm-10a-episode-evidence.sql` (online, additive) → `bash migration/02-apply-schemas.sh` (ownership).
2. Image swap: `bash migration/deploy/deploy.sh --prod`; `/health`; the `Evidence retention:` log line within 15 min.
3. `migration/.env`: `CPLM_EVIDENCE_EMIT=episodes` (the interim `none` goes; `CPLM_SHORT_EVIDENCE_EMIT` stays unset =
   none); `flink cancel` Short, Long and Fusion; `ALLOW_FLINK_SUBMIT=yes bash migration/04b-submit-flink-jobs.sh`;
   proof: manifests of the last 15 min are G5 and up only.
4. Measure 24 h (`select retention_class, count(*), pg_size_pretty(sum(total_bytes)) … group by 1`, the five table
   sizes, `df -h /`); headroom rule: if the plateau would come within 10 GB of full, set `GATE_RESULTS` to 14 d with
   `INSERT ... ON CONFLICT (record_class) DO UPDATE` (the row does not exist before cpm-10b; a plain UPDATE is UPDATE 0).
5. `ops/cpm-06-fleet-perf-probe.sql` (before) → `docker stop traverse-cplm-api` → `ops/cpm-10b-result-partitions.sql`
   → `docker start traverse-cplm-api` → the probe again → `relkind = p` for the three tables, DEFAULT partitions empty.
6. `sudo cp migration/cron.d/cpa-capacity /etc/cron.d/` (the prune line is gone); next day: oldest partition dropped, `df` moved.

Tests behind it: cplm-api suite on the lab (incl. the new `EvidenceClassTests`, `EpisodeCaptureTests`,
`EvidenceClassSweepTests`, `FeaturePartitionTests` on a throwaway plain database), `python -m pytest migration/deploy`
(18), `bash migration/deploy/stub-04b.sh` (the Short job's argument order). Details:
[CHG-033](#chg-033--bounded-evidence-and-partitioned-result-tables-the-marun-space-fix-2026-09-27).
Plant note: [release-note-V2.6.md](release-note-V2.6.md). Progress: [checklist.md](checklist.md) "CHG-033 / v2.6".

## Risks & pre-existing issues

- ~~**The CPLM Flink test suite does not compile**~~ — resolved in the v2.5 work: the suite runs
  (`mvn -o test` 269 run / 0 failures / 2 skipped on 2026-09-25 after 888e1963; an earlier "534 / 4" figure was one run counted twice) and every engine change since is
  covered; CHG-004's ⚠️ stands only for its own missing test.
- **G3 stays WARN on temperature loops until PV ranges are declared.** Expected, not a
  regression: CHG-004 only supplies the mechanism.
- ~~**`LIC10601` reports OP = 235.58 %**~~ — **resolved by CHG-011**: the loop's declared OP
  range is 0–300, so this was never bad data. Loading the range fixes saturation and G2r.
- **Evidence Replay shows 58 % of a 24 h window** (first page only, 9 999 of ~17 222 samples),
  labelled by a truncation note. Pre-existing and documented in the code; CHG-009 fixed the
  500 that hid it, and did not change the paging. See CHG-009.
- **Numeric `quality` is still ignored** (`OtPayloadParser` reads the field only when it is a
  JSON string, defaulting to `GOOD`). Harmless while the gateway sends `"GOOD"`; a silent
  integrity risk if it ever sends OPC integers. Deliberately deferred — see review flag 24.
- **G14 / VP is proven to Kafka + IoTDB, not through Flink.** The G14 flip lives on the
  long-diagnostics window, so no lab run under an hour can show it and the Flink suite cannot
  run. The Flink VP path is unchanged code; first proof on the plant is the first long window
  after a loop with a mapped, published VP.
- **Evidence Replay does not draw `vp`** (`CpmReplay.tsx` asks the historian for `pv,sp,op`).
  The rows are there (`count(vp)` > 0). A one-line measurement-list change plus a series;
  left out of CHG-010 because it is a UI feature, not part of the data path.


## CHG-027 ✅ v2.5 Slice 2 — G12 system response, evidence workbench, G13 interaction, loop model (spec v6 Phase 2)

**Reported (spec v6, audited against the code on 2026-09-16 — `docs/next-release/01-audit-vs-code.md`):**
G12 was a boolean "step test approved" flag (R01); per-gate evidence was scalars only and the
UI drew eight generic charts from summaries (R12); the evidence drawer opened "latest" instead of
the run a cell IS (R13); PV and OP shared one axis (R14); G13 was a boolean "has peer links" that
lifted a gate to PASS and fired the disturbance soft-block from the mere existence of a link (R09);
the loop's class was derived from its tag prefix on the client (R25) and nothing declared what the
data source can resolve (R05). Phase 2 closes R01, R05, R09, R12, R13, R14, R24 and R25.

### What changed

| Area | Before (audited at `5cec34ef`) | After |
|---|---|---|
| G12 kernel (`com.ams.flink.cplm.response.*`, commons-math3) | boolean flag → PASS / `NO_STEP_TEST` | model bank (FOPDT / SOPDT / SO_UNDERDAMPED / IPDT / INTEGRATOR_LAG) with exact ZOH simulators (Padé `expm`, fractional delay, gap policy); observed metrics with named censoring (robust endpoints, sustained crossings on the observed grid, exact ITAE, settling from band entry, qualified peaks, Theil-Sen slopes); safe event triggering + capture state machine (`SUPERSEDED_BY_EVENT`, `MODE_TRANSFER`, `HEALTH_INELIGIBLE`, `CAPTURE_MAX`, `BUDGET_EXCEEDED`); bounded output-error estimator with delay profile, integrating adapter (no static Kp), closed-loop PEM that abstains (`NO_EXCITATION`, `AMBIGUOUS_MODELS`); holdout validation (free-run vs one-step), covariance / profile-likelihood / block-bootstrap uncertainty, controller form adapters, model-domain frequency response, SIMC advisory (never applied); `G12Result` with the 52 catalogue quantities `{value|null, unit, path, uncertainty, method, support, config_hash, reason_if_null}` |
| `CplmResponseAnalysisJob` | — | event-time capture per loop (a stale held VP is not the applied input; a gap restarts the ring), bounded fits, results on `traverse.cpa.clpm.response.results.v1`, evidence on the evidence topic; lab-proven: COMPLETE `INPUT_TEST` events with Kp 3.000, τ 20.00 s, θ 2.7 ± 2.5 s; a second event VALIDATED against the first (validation RMSE 0.36, prediction RMSE 0.23) |
| cplm-api response | — | `analytics.response_event` / `response_metric` / `system_model` / `model_validation`, `cpm.controller_snapshot`, `cpm.loop_objective_version` (55); verbatim consumer `traverse-cpa-cplm-response`; `GET /loops/{id}/response-events` (rejected and censored listed, cursor-paged), `GET /response-events/{id}` (subgates A–H + quantities), `GET /loops/{id}/models?at` (as-of, never "latest"), `POST /models/{id}/review` (server-owned, If-Match, audited, perm `cpm.model.review`) |
| exact intermediates (G0–G11, G13–G15) | scalars | every gate emits its arrays with the workbook's field names through `EvidenceArtifact` (named columns, coded columns with legends, masks): G0 per-role qualification, G1 authority intervals, G2 events, G2r region, G3 error + cumulative integrals, G4 activity, G5 full ACF + crossings, **G6 Welch PSD in signal²/Hz whose segment follows the declared band**, G7 every cycle fit incl. rejected, G8 lag structure (`XCORR_ASYMMETRY_V1`; bicoherence stated NOT_INSTALLED), G9 polygons / corners, G10 limits + dwell episodes, G11 measurement + freeze episodes + NE107 lanes, G14 confirmation record, G15 decision record (argmax form). `EvidencePolicy --evidence-emit` (EPISODES default, ALL, NONE); replay mode `EVIDENCE_RECONSTRUCTION` applies the registry parameter set so a reconstructed run carries the original identity |
| evidence API | `/method-runs/{id}` only | manifests with `ETag` / 304, `GET /evidence/{id}/chunks/{n}` immutable bytes (sha ETag, site scope), readiness `PENDING/COMPLETE/FAILED/EXPIRED/PARTIAL`, `POST /analysis-runs {purpose: EVIDENCE_RECONSTRUCTION}` → ATTACHED under the original run; EXPIRED manifests revive on re-delivery; the JobManager client is a plain long-lived `HttpClient` (the resilience handler cut uploads at 10 s) |
| catalogue + investigations | static `GATE_ROLES` in three UI files; notes on acknowledge | `GET /gate-catalogue` (17 entries once incl. G2r, installed method/version, artifact kinds, capability state); `analytics.investigation_reference` (56) — `POST /investigations` pins evidence, outcome `WORK_COMPLETED / PERFORMANCE_RESTORED / INCONCLUSIVE` set explicitly (default INCONCLUSIVE) |
| evidence workbench (UI) | 8 generic charts; drawer on "latest"; mixed axes | `CpmChart` (one axis per unit group, `connectNulls:false`, stepped holds, bands named with their meaning, site zone, data table + CSV); `GateResultState` (9 stated states, never an empty chart); artifact codec (gzip + SHA-256 verified before anything draws); `GateEvidenceWorkspace` from an **immutable URL selection** (`/cpm/evidence?loop=&methodRun=&gate=`), signal context lanes, method trace from the run; 17 gate views on the exact artifacts; heatmap / gates cells carry `methodRunId`; historical + replay charts split by unit group with the site zone; `ResponseWorkspace` (`/cpm/response?loop=&event=`): events incl. rejected/censored, labelled prediction band, response-time markers, residuals + ACF, candidate models + delay objective curve + parameter intervals, Bode only when the kernel wrote it, model history as interval markers (no line), server-owned review; `styles/cpm-evidence.css` layout from OpenBridge tokens |
| G13 | boolean link flag; link ⇒ PASS and soft-block | `InteractionMath` on the long tier: peers' samples fanned out to the loops that list them (registry `cplm.loop.evidence` broadcast, reverse-indexed, keyed under the loop), nearest-sample alignment with a shared support mask, normalised cross-correlation over ±`g13LagMaxS`, Welch coherence in the loop's band; a peer is associated only when both floors clear on enough support; `INTERACTION_DETECTED → WARN` + soft-block, `NO_INTERACTION → PASS`, `UNAVAILABLE / NOT_CONFIGURED → NOT_EVALUATED` with the reason; the fused row shares the long tier's G13 run id (evidence: `interaction` record + per-peer `aligned_series` / `cross_correlation` / `coherence`); a long row without the analysis is `LEGACY_FLAG_ONLY` and drives nothing; G13 view with force graph ("graph relation is not proof"), lag / coherence panes, propagation table |
| loop model (registry) | `loop_type` CHECK + client `dynamicClassOf` | `cpm.loop_registry` gains `service_family`, `dynamic_class`, `objective_type`, `topology`, `command_path`, `acquisition{}`, `classification_source` (57); a `loop_type` only suggests a preset (`PRESET_FROM_LOOP_TYPE`), an explicit value is `EXPLICIT` and no later preset (single or bulk) overwrites it; validation names the field; `GET /registry-contract` lists the enums + presets; broadcast `cplm.loop.model` → Flink profile resolution (explicit class/objective override the pack; `DynamicClass` gains `INTEGRATING_LAG`, `UNDERDAMPED`, `UNKNOWN`); `MethodEligibility`: declared (else observed) grid vs the fastest period → G5/G6/G12 `LIMITED:BANDWIDTH` on the long + fused rows and the gate cells (NR-016); RBE holds are `RBE_HOLD` in G0 (NR-019); wizard `ClassificationStep` (five explicit selects, preset shown, typed acquisition); registry list / aside show the stored model with its source; `CpmLoopRegistryService` split into partial files |

Commits (branch `feat/v25-next-release`, tests first): 2A `f3a91c84` `33e167a7` `fbb2e8df` `ae226715` `1b0c6087` `79305f58` ·
2B `3599d519` `01e8122a` `81baa69c` `14c3cff1` `9bca728c` · 2C `c0e672dd` `dfc75202` `19727d1d` `f83688d6` `38f42e73` `8dd09e33` `a7d7b2a7` `117a9622` ·
2D `a5cdf73c` `7af35971` · 2E `8ec77afb` `f909830e` `5c986106` `f5f4d20a` `7854ebb1` `c73ef24d` `c00629e9` ·
2F `47dfbaa0` `a8d6df4e` `43b83a25` `22e56fa5` · 2G `1e7d2b8b` `910c5b93` `48695ba8` `52b4d4a6` `459bec7e` · 2G.2 (this entry).

### Migration and service update (facts the v2.5 release manifest carries; Phase 4 packages them)

| Step | What | Notes |
|---|---|---|
| SQL | `scripts/cpm-07-v25-schema.sql` on `traverse_cplm` now also carries 55 (response), 56 (investigations), 57 (loop model dimensions) | additive, idempotent, before the image swap; `migration/schema/03-traverse_cplm.sql` mirrors all of it for a fresh plant |
| Kafka | `traverse.cpa.clpm.response.results.v1` (new, 8 partitions, delete 30 d) | in `migration/kafka/topics.txt` / `scripts/kafka-reset-lab-topics.ps1`; **create before the jobs start** |
| Flink | jar rebuilt; the three CPLM jobs + Condition + Instrument Context are CANCELLED AND RESUBMITTED (the long job's operator chain changed: peer fan-out + peer buffer state, so no savepoint restore across this release); the NEW job `AMS - CPLM Response Engine` is submitted (`migration/04b-submit-flink-jobs.sh`, `migration/flink/JOBS.md`); optional job args `--evidence-emit ALL|EPISODES|NONE`, `--g12-delay-min-s` | check `docker logs ams-flink-job-supervisor` for `ClassNotFoundException`, `/jobs/overview` for RESTARTING; the TaskManager needs metaspace ≥ 512m for bounded replay submissions (see Risks) |
| Images | `cplm-api`, `ams-frontend`, the Flink image | `traverse-ingestion-service` unchanged since CHG-026; `ams-api`, gateway, the other Traverse services: unchanged |
| Config | every loop keeps its `loop_type` preset until a person declares the model in the wizard (Classification step) — `classification_source` tells which; peers come from `cpm.loop_link` (asset relationships or manual) and reach the long job through the registry broadcast (`republish-evidence` after linking) | G12 events need `u_applied`: VP fresh (`vpMaxAgeS`) or OP on `OP_TO_VALVE`; `--g12-delay-min-s` declares the smallest dead time the site needs resolved (0 = no bandwidth claim) |
| Consumer groups | + `traverse-cpa-cplm-response` | one member; listed on cplm-api `/health` |
| Permissions | `cpm.model.review` (review a system model), `cpm.analysis.create` (reconstruction / replay) | already in `cpm-08-v25-permissions.sql` (Phase 1) |

### Verification (lab, 2026-09-17)

- Unit (at 2G.2 close, 2026-09-17): Flink `mvn test` **264 run / 0 failures / 2 skipped**; cplm-api **159/159** (lab DB); frontend vitest **101/101**, `npm run lint` clean, `tsc` clean.
- 2B lab proof (jar `2a6dd18a…`): COMPLETE `INPUT_TEST` events (Kp 3.000, τ 20.00 s, θ 2.7 ± 2.5 s, settle 80.1 s, 12 artifacts); second event VALIDATED (validation RMSE 0.36, prediction RMSE 0.23, fit improvement 0.97).
- 2C lab proof: short-tier manifests COMPLETE; `/method-runs/{id}/evidence` ETag / 304; chunk bytes decoded to 61 × 6 columns; reconstruction under the original identity; retention cycle EXPIRED → reconstruct → ATTACHED / COMPLETE; G12 reconstruction refused 422.
- `scripts/test-cpm-v25-slice2-e2e.ps1` (new, 19 steps): **19 passed, 0 failed** at 04:45 on jar `4ea1da78…` (the fused-identity
  fix) - catalogue 17 once; schema 55/56/57; registry contract + an EXPLICIT LIC model surviving a preset re-activation; the
  running jar observed on results; G13 as the aligned analysis on the newest fused row with the API cell matching its own
  window; bandwidth eligibility on the long + fused rows; G5 `acf_series` / G6 `psd` on a COMPLETE manifest; the G13 evidence
  record under the long tier's run id shared with the fused row; a COMPLETE `INPUT_TEST` event (Kp 3.000); **NR-007: the second
  step censored the first (`SUPERSEDED_BY_EVENT`) and opened a second on the running job**; manifest ETag / 304 and chunk sha;
  `/method-runs` resolves the newest run's id (a pre-1G verdict-aware "latest" cell states null, never a made-up id);
  investigation outcome; SPA routes. Earlier runs on the cold lab found four defects fixed in this set (see the findings above
  and 6bdcfd78, 95f25b74, 770e3315, d0003ba5).
- `scripts/sim/loop_step_sim.py` gains `interrupted-step` (NR-007: a second step 30 s after the first).
- Lab findings while proving Slice 2 (all fixed in this set): the no-watermark control stream held every long-job timer
  (ea8ed2c7, `LongJobTopologyTest`); an EXCLUDED fused window (cold 24 h, G0 FAIL) read G13 as `LEGACY_FLAG_ONLY` as if an
  old jar had produced it, and carried an empty `method_eligibility` - the long tier's G13 identity and the grid's
  eligibility now ride every fused row (6bdcfd78, 95f25b74); **the streaming capture never looked for a second step while
  one was open** (the machine's SUPERSEDED_BY_EVENT path was only ever driven by its own unit test), so the interrupted-step
  scenario read COMPLETE on the lab - a sustained change of the open event's driving signal now supersedes it and the second
  event carries the whole input sequence (NR-007, `ResponseCaptureEvaluatorTest`); **the fusion job selected no bundle** (no site on
  the long result) while the long job had, so the two tiers computed different method run ids for one window - the long
  result now carries `site`, the fused row inherits the long tier's bundle identity and flags a divergence
  `BUNDLE_MISMATCH_FUSION` instead of forking the ids (d0003ba5, `ResultIdentityTest`).

### Risks and deliberate limits

- **Release blocker (Phase 4):** bounded replay / reconstruction submissions leak TaskManager metaspace (one user-code classloader per REST submission); the lab TM died of `OutOfMemoryError: Metaspace` at 256m. Lab compose runs 512m; find the leak or bound submissions per TM lifetime before v2.5 ships.
- Bounded replay evaluates G13 without peers (the replay source is one loop): a reconstructed long run reads `LEGACY_FLAG_ONLY` for G13 while its other gates reconstruct exactly.
- The G12 bandwidth claim needs `--g12-delay-min-s` > 0; unset, subgate A reports `NOT_ASSESSED` for bandwidth (the long tier's `method_eligibility` still bounds G5/G6/G12 from the profile's fastest period).
- Model promotion (VALIDATED → ACTIVE_BASELINE) is a person's review; the kernel never promotes.
- Objective types `RATIO / RAMP / BATCH / SUPERVISORY` are stored and displayed but map to no engine objective yet (the pack's objective stays).

## CHG-028 ✅ v2.5 Slice 3 — governed gate configuration (spec v6 Phase 3)

**Reported (spec v6, audited against the code on 2026-09-16 — `docs/next-release/01-audit-vs-code.md`):**
the only configuration surface was a free-text `thresholdProfileId` and a fire-and-forget metadata
broadcast (R16); Flink hydrated profiles from a process-wide static map (`SPINE`) fed by a broadcast
whose parse failures were swallowed, with a per-field overlay on the class pack and the canonical
topic gated off (R17); windows and estimator settings were compiled in with no change-class model,
so nothing distinguished a hot policy change from one that needs a build (R18). Phase 3 closes
R16, R17 and R18 (capacity declaration + validation; the bounded keyed scheduler stays a later
deployment, as spec §5.2 allows).

### What changed

| Area | Before (audited at `5cec34ef`) | After |
|---|---|---|
| catalogue as code (3A.1) | ~45 parser fields, G4 3/8 hardcoded, no typed inventory | `contracts/gate-config/v1/property-catalogue.json`: the 165 properties of the spec sheet (`CFG-001…165`) generated by `scripts/gen-property-catalogue.py` with type, unit, default (null = commissioning required), validation, change class, consumers, dependencies; ONE `catalogue_hash` (SHA-256 of the canonical document) carried by cplm-api (embedded), the jar (resource) and the UI (generated types); `--check` fails when any copy drifts |
| capability from the running jobs (3A.2) | version strings | `BundleProfileMapper` is the only table property → engine setting; `PropertyReaders` per job; every job announces a `CAPABILITY` record on `traverse.cpa.context.gate-config.acks.v1` at start (readable ids, catalogue hash, jar, compiled `ExecutionPlanCapacity`); `unsupported-in-build.json` names the 78 catalogue properties no job reads and why (`CapabilityCoverageTest` fails the build otherwise); `GET /capabilities.config` is what the RUNNING jobs announced: readable ids per job, not-read properties, mixed jars, `CATALOGUE_MISMATCH` stated |
| store + pure library (3B.1 / 3B.2) | — | schema 58 (`cpm.gate_config_bundle`, `gate_config_layer`, `config_approval`, `config_deployment`, `config_worker_ack`, `config_active`, `config_worker_capability`); RFC 8785 `CanonicalJson` (content hash); `EffectiveConfigResolver` FACTORY → SITE → exactly one PROFILE → LOOP → exactly one REGIME with `RESET_TO_INHERITED`, explicit null refused, `NO_VALUE` stated; `ChangeClassifier` promotes through the catalogue's dependants; `BundleValidator` (typed / finite / bounds / fraction ≠ percent / unknown field named; G9 never PRIMARY; uninstalled G6/G8 methods `DEPLOYMENT_REQUIRED`; G5 capacity vs 24 h; execution plan vs compiled capacity); the FACTORY layer is exported from the jar (`FactoryLayer` = catalogue starting values + the class packs; `FactoryLayerParityTest` fails the build when `factory-layer.json` drifts from the packs) |
| lifecycle (3B.3) | none | `GET /configuration/{catalogue,effective}`, drafts: `POST` (from the parent version or the factory + pack), `PATCH` requested changes under `If-Match` (409 stale), `validate`, `shadow` (a SHADOW analysis run over a retained interval through the replay job with `--bundle-hash / --bundle-properties-b64`; server-materialised before/after gate matrix; `POLICY_RECLASSIFICATION` when symptoms disappear), `approve` (an independent reviewer - self-approval 403 - bound to the content hash with an expiry; site-wide / objective / test-permission changes need `ControlAuthority`); deployments: `POST` (APPROVED only) → SCHEDULED → PREPARING → PREPARED → APPLYING → PROBING → `ACTIVE_VERIFIED` (a result pinned to the hash, or complete APPLY ACKs after the probe window); a NACK, a foreign hash or **mixed jars** → `ACTIVATION_FAILED` (NR-051); an incomplete matrix past the ACK window → `PARTIALLY_ACKNOWLEDGED`, never active; rollback = a new deployment of the previous bundle (NR-054); every transition audited; `CplmConfigAckConsumerService` (`…-config-acks`, one member) records CAPABILITY and ACK/NACK records; bundles leave signed (HMAC-SHA256 of the canonical bundle with `Auth:ServiceKey`) |
| Flink bundles (3C.1) | static `SPINE`, swallowed parse failures | the bundle topic joins the registry metadata on ONE control broadcast; `BundleBroadcastHandler`: PREPARE verifies the signature (`UNSIGNED`), validates locally (`GateConfigBundle`: catalogue identity, content hash, selectable scope, every property known / typed / in bounds, G5 period capacity, execution plan within capacity) and ACKs or NACKs naming every reason with its jar, commit and topology generation; APPLY needs a PREPARE (`NOT_PREPARED`); a `STATE_BOUNDARY` bundle opens a new epoch; garbage is `PARSE_ERROR` + `cplm_config_rejected` counter; `EffectiveBundleSelector`: LOOP > PROFILE > SITE, by effective-from event time within a scope - a window decides at its end, so `window_end ≥ effective_from` uses the new bundle and older windows keep the old, never mixed (NR-052); windows whose support began before a STATE_BOUNDARY effective time report `evaluation_state = WAITING / WARMUP` (NR-053); the bundle hash is the `bundle_hash` of every result, its epoch the `context_revision`; the static map is gone (`CplmDynamicsParameterSetSupport.resolve(..., Lookup)` over the operator's checkpointed broadcast state; bounded jobs build theirs with `CplmParameterUpdateReader`); the response job pins a capture to the bundle in force at its start; replays and reconstructions evaluate under `--bundle-hash` (the governed bundle behind the run's hash) |
| capacity (3C.2) | — | `ExecutionPlanCapacity` declares the compiled horizons (short 1m…60m, long 4h/12h/24h, event), 24 h + 10 min retention, 10 active horizons, `FIXED_COMPILED`; `execution-plan.installed.json` ships in the jar and the API; `ExecutionPlanCapacityTest`: the installed plan validates and equals the Java declaration; `long_30h`, a moved gate, another scheduler mode or a six-hour G5 period are `DEPLOYMENT_REQUIRED` by name (NR-055) |
| UI (3D.1) | free-text profile id | `/cpm/config` Gate Configuration workspace (nav; `cpm.config.read`): site → scope → reference → bundle version → gate → properties; `PropertyForm` (definition, unit, effective value + source layer, inherited value, Commissioning required, bounds, change class, dependencies, the build's not-read reason (locked), validation errors; typed inputs - a fraction refuses a percent, arrays replaced whole, reset to inherited); `EffectiveConfigDrawer` (read-only; from the Method Trace it names the bundle THAT run used and says when it is no longer the active one); `DiffImpactPanel` (per-property class, affected scope, no phased rollout in this build stated); `ShadowComparison`; `ApprovalPanel` (hash-bound approvals with expiry; the server's 403 / 409 shown as such); `DeploymentStatus` (ACK matrix per worker, NACK reasons, mixed jars called out, the active bundle per job, the probe, rollback) - a partial matrix never reads as active; Governance's approval queue is real |

Commits (branch `feat/v25-next-release`, tests first): 3A `45a8567f` `c62cfe66` `2cc34ed5` · 3B `8a0a6084` `9de5eb45` `5003d1cf` ·
3C `b3eb83c6` `96036c50` · 3D `1b853e89` · 3D.2 (this entry) · topics `c9ad3afb`.

### Migration and service update (facts the v2.5 release manifest carries; Phase 4 packages them)

| Step | What | Notes |
|---|---|---|
| SQL | `scripts/cpm-07-v25-schema.sql` on `traverse_cplm` now also carries 58 (config governance) | additive, idempotent, before the image swap; `migration/schema/03-traverse_cplm.sql` mirrors it |
| Kafka | `traverse.cpa.context.gate-config.v1` (compacted, 3 partitions, key `bundle_id`), `traverse.cpa.context.gate-config.acks.v1` (delete 7 d, 3 partitions) | in `migration/kafka/topics.txt` / `scripts/kafka-reset-lab-topics.ps1`; **create before the jobs start** (the jobs announce their capability on the ACK topic at start) |
| Flink | jar rebuilt; ALL six CPLM jobs are CANCELLED AND RESUBMITTED (the control broadcast gained the bundle source and a side output; no savepoint restore across this release); the Flink JobManager and TaskManager containers need `CPLM_GATE_CONFIG_KEY` = the platform `TRAVERSE_SERVICE_KEY` (compose: base + `docker-compose.marun.yml`) - without it every bundle is NACKed `UNSIGNED` and no deployment can verify | optional job args `--gate-config-topic`, `--gate-config-acks-topic`, `--gate-config-key`, `--site` |
| Images | `cplm-api`, `ams-frontend`, the Flink image | `traverse-ingestion-service` unchanged since CHG-026 |
| Config | until a site activates a bundle, every loop runs the FACTORY layer = the class packs exactly as before (the effective endpoint says `NO_ACTIVE_BUNDLE`); `Cpm:ConfigAckWindowMinutes` (default 5) and `Cpm:ConfigProbeWindowMinutes` (default 5) on cplm-api | a REGIME-scoped bundle and a DEPLOYMENT-class change are refused by the workers by design |
| Consumer groups | + `traverse-cpa-cplm-results-config-acks` | one member; listed on cplm-api `/health` |
| Permissions | `cpm.config.read / draft / validate / shadow / approve / activate / rollback` (Engineer: read…shadow; Supervisor: approve; Admin: all) | in `cpm-08-v25-permissions.sql` (Phase 1) |

### Verification (lab, 2026-09-17)

- Unit: Flink `mvn test` **263 run / 0 failures / 2 skipped** (CanonicalJson vectors = the API's + a Python-pinned HMAC; BundleBroadcastHandler 8; EffectiveBundleSelector 5; GateConfigTopology 3; ExecutionPlanCapacity 3; FactoryLayerParity; CapabilityCoverage; PropertyCatalogue); cplm-api **159/159** (lab DB; ConfigLifecycleTests 5, CapabilityManifest 6, PropertyCatalogue, ConfigLibrary); frontend vitest **101/101** (PropertyForm 3, DeploymentStatus 3), `npm run lint` clean, build clean.
- Lab (jar `03d04d12…`, six jobs RUNNING, `CPLM_GATE_CONFIG_KEY` set): `/capabilities.config` = `ANNOUNCED`, 6 workers on one jar, catalogue matches, 70 readable property ids, 78 declared unsupported.
- `scripts/test-cpm-v25-slice3-e2e.ps1` (new, 14 steps): **14 passed, 0 failed** at 02:52 on jar `27544b6f…` - fleet on one jar and one
  catalogue; a LOOP draft from the factory + pack; the typed edit under If-Match; stale etag 409; unknown field and a percent for a
  fraction refused by name; VALIDATED with class POLICY; self-approval 403, admin approval hash-bound; deployment: the five
  property-reading jobs ACKed PREPARE and APPLY (the Instrument Context engine listed as observer) → **ACTIVE_VERIFIED with 2
  results pinned to `f9153b00…`**; the effective configuration names the bundle and the edited value; v2 activated then rolled
  back → the previous bundle active again (`ROLLED_BACK` / `ACTIVE_VERIFIED`), v1 rows 7 → 7 untouched, v2 rows kept 3; SPA route.
  The bundles stay on the lab (v1 active for FIC10302: G4 warn ratio 4.5).

### Lab findings while proving Slice 3 (all fixed in this set)

- The Instrument Context engine announces a capability but reads no catalogue property and consumes no bundle, so it never
  answered and no deployment could verify: a job that reads nothing is an **observer** of a deployment (listed, parallelism 0),
  never a required ACK (80d68b56).
- Validation classified EVERY resolved property and reported a warn-ratio edit as STATE_BOUNDARY: the class of a bundle is the
  class of what it changes (its own layer + the diff to its parent) (80d68b56).
- A value the catalogue forbids (a percent for a fraction, out of bounds) landed in the draft and only validation refused it:
  the PATCH now refuses it by name and changes nothing (3de059b8); validation keeps the cross-field checks.
- With ZooKeeper HA on the lab, the recreated JobManager restored one job from its OLD jar blob (it was not RUNNING at cancel
  time) and the fleet ran two jars - `/capabilities.config` said so (`jarSha256s` = 2), the deploy helper now cancels any
  worker announcing another jar. Marun has no ZK HA; the runbook's post-check catches it either way.
- The auth-service revocation feed rounded `credentials_changed_at` to the nearest second, so a token issued in the same second
  as a credential change read as revoked (first login 401): floor() now, and `traverse-auth-service` joins the v2.5 manifest
  (3e87aea2).

### Risks and deliberate limits

- A worker holds the last APPLYd bundle in its checkpointed broadcast state; there is no "deactivate" (return to the factory layer) operation - the first bundle of a scope has no previous bundle to roll back to. Deleting a bundle row while the jobs still run under it leaves results whose hash no bundle explains; the E2E therefore keeps its bundles.
- The bounded keyed scheduler is not implemented: an execution plan beyond the compiled horizons is `DEPLOYMENT_REQUIRED` (capacity declaration + validation only, spec §5.2 option).
- A REGIME scope is refused by the workers (no regime selector in the engine); the API accepts REGIME drafts and the workers NACK them on PREPARE.
- Properties the build declares unsupported (78, `unsupported-in-build.json`) are accepted in a bundle and stated, not applied.
- The shadow comparison compares against the LIVE rows of the same windows; a loop without live results over the interval compares nothing (stated).
- Phased rollout with stop criteria is not part of this build: a deployment switches its whole scope at the effective time.

## CHG-026 ✅ v2.5 Slice 1 — qualification and safe semantics (spec v6 Phase 1, incl. Instrumental NE107 health)

**Reported (spec v6 "Traverse CPA Next-release engineering specification", audited against the
code on 2026-09-16 — `docs/next-release/01-audit-vs-code.md`):** the loop-performance product
could not make an operational diagnosis it could defend. One timestamp and one quality stood for
five roles; an unknown quality became `GOOD`; a heartbeat looked like a fresh sample; G2/G4 were
unit-dependent; G10/G11 counted samples, not seconds; G14 "confirmed" a valve fault from the mere
presence of VP; a window without evidence CLOSED an open episode; nothing carried a reproducible
run identity and a replay wrote into the live timeline; there was no transmitter-health context
at all. Phase 1 closes R02, R03, R04, R06, R08, R10, R11 (fast path), R15, R19, R20, R22 and R26,
and demotes G8 to supporting evidence (R07). G12 (R01), the evidence workbench (R12–R14), the loop
model (R05, R25) and governed configuration (R16–R18) are Phases 2–3.

### What changed

| Area | Before (audited at `5cec34ef`) | After |
|---|---|---|
| samples tuple (`traverse.cpa.loop.samples.v1`) | one `event_ts_ms` + one `quality` for pv/sp/op/vp/mode; VP/MODE held forever, hold invisible | **schema 1.1, additive, same topic**: `roles{}` with per-role `sample_ts_ms`, `verified_ts_ms`, `quality_native`/`quality_protocol`/`quality`, `unit`, `held`, `age_ms`; `binding_revision`. Every 1.0 reader proven unaffected (E2E 1A.3) |
| quality | `Str(root,"quality") ?? "GOOD"`; numeric quality dropped; NaN accepted | `QualityDecoder` per protocol (OPC_DA, OPC_UA, SPARKPLUG, STRING_ENUM, NONE); `UNKNOWN` is never `GOOD`; non-finite → DLQ `NON_FINITE`; Flink G0 counts `unknown_quality_pct`, reason `QUALITY_UNKNOWN` |
| live RBE | quality-only change never emitted; one `ts` | emits on a (value, quality) change; `source_ts` / `verified_ts` / `emission_ts` carried to the UI (source age shown) |
| G2 / G4 | 1.0 EU band; `>8 / >3` hardcoded | band policy (EU objective or fraction of declared span, else NOT_EVALUATED `NO_OBJECTIVE`); profile thresholds; dimensionless `activity_ratio_norm` |
| G10 / G11 | 5/95 % of samples; freeze ≥ 60 s **and** ≥ 10 % of the window | limits from the declared output range, dwell in **seconds**, `dwell_events[]`; freeze episodes retained (`freeze_events[]`), exclusion only on a material freeze; **fast path** `CplmConditionStreamJob` → `traverse.cpa.clpm.condition.v1` → `analytics.condition_event` → `/loops/{id}/conditions`, fused as evidence |
| fusion | `conf ≥ 0.90 && VP present` ⇒ CONFIRMED; G8 decisive | observations → hypotheses → fault-scoped **Confirmation** (CONFIRMED only from measured VP non-following dwell; CONTRADICTED cap 0.54; NOT_CONFIRMED cap 0.89); `score_semantics = EVIDENCE_SCORE_UNCALIBRATED`; G8 `XCORR_ASYMMETRY_V1` supporting only; served as `verdictV2` |
| episodes | EXCLUDED / INSUFFICIENT / NO_CALL closed open frames | `availability_state` vs `condition_state`; UNOBSERVABLE never closes; Clear only with `qualified_support_ms ≥ recovery_support_s`; overlapping windows add no support |
| run identity / replay | upsert by `sample_count`; replay wrote the live topic; version strings only | `method_run_ids` (one deterministic v5 uuid per gate), `bundle_hash` **in the unique key** (a different configuration is a new row, never an overwrite), `purpose` + `analysis_run_id` + `analytics.analysis_run`, `source_commit` / `jar_sha256` / `dataset_hash` on every result; `POST /analysis-runs`; IoTDB-backed replay (`HISTORIAN_QUALITY_ASSUMED`); latest-row reads serve LIVE only |
| evidence | scalars only | per-gate artifacts (f64le+gzip chunks ≤ 256 KiB, per-chunk + whole SHA-256) on `traverse.cpa.clpm.gate.evidence.v1` → `CplmEvidenceConsumerService` → `analytics.evidence_manifest` / `evidence_chunk`; `COMPLETE` **only** when every checksum verifies; `/method-runs/{id}[/evidence]`; daily retention sweeper (pinned never expires) |
| Instrumental NE107 | nothing | contract v1 + simulator; `INSTRUMENTAL_HEALTH` ingestion profile (strict schema, dedupe/conflict, epoch discipline, DLQ) → `traverse.cpa.instrument.health.v1`; effective-dated device bindings; `CplmInstrumentContextJob` (device state machine + §4.6 eligibility policy) → `traverse.cpa.context.instrument-health.v1`; cplm-api mirror + `/loops/{id}/instrument-health[/history]`; `health_lanes` on every verdict (PV INELIGIBLE ⇒ `EXCLUDED_INSTRUMENT_HEALTH`); `TransmitterHealthPanel`, health lane in Historical/Investigation, fleet `?health=` filters |

Commits (branch `feat/v25-next-release`, all with tests first): 1A `bbbbf083` `65db8eec` `5852567d` · 1B `4d311cdb` `5f31502e` ·
1C `7b256208` · 1D `0ff8edc0` `83c4ad57` `08ea68a2` `25a8de85` · 1E `49938db1` `1ec96268` · 1F `3535c78a` · 1G `04bdb7d5` ·
1H `eb56752c` `09d82159` `4ef64e9a` `9df8052e` `06418b2c` `210d26e9` `547482a5` · 1H.7 (this entry).
Files: see each commit; the branch compiles from `06418b2c` onward (the 1G commit carries whole
files that the 1H.5 commit's classes complete — stated in both messages).

### Migration and service update (the v2.5 release manifest is Phase 4; these are the facts it will carry)

| Step | What | Notes |
|---|---|---|
| SQL 1 | `scripts/cpm-07-v25-schema.sql` on `traverse_cplm` | additive (identity columns with defaults, new tables incl. the health mirror), before the image swap; idempotent |
| SQL 2 | `scripts/cpm-07b-v25-result-key.sql` | swaps the result unique key to `(loop_id, window_kind, window_end, source, bundle_hash)`; **run with cplm-api stopped**; ends with `ANALYZE` (the planner picked the wrong index otherwise) |
| SQL 3 | `scripts/cpm-08-v25-permissions.sql` on `traverse_auth` | ten `cpm.*` keys; Engineer gets six, Supervisor if present |
| Kafka | `migration/kafka/topics.txt` | new: `traverse.cpa.clpm.condition.v1`, `traverse.cpa.clpm.gate.evidence.v1`, `traverse.cpa.instrument.health.v1`, `traverse.ingestion.health-dlq`, `traverse.cpa.context.instrument-health.v1` (compacted). **Create them before the jobs start** — the lab fusion job restarted for hours because the condition topic had never been created |
| Flink | jar rebuilt (`mvn package` first — the image only COPIES the jar); cancel + resubmit the three CPLM jobs; submit the two NEW jobs `AMS - CPLM Condition Engine`, `AMS - CPLM Instrument Context Engine` (`migration/04b-submit-flink-jobs.sh`, `migration/flink/JOBS.md`); resubmit `AMS - Loop Live RBE Engine` | check `docker logs ams-flink-job-supervisor` for `ClassNotFoundException` and `/jobs/overview` for RESTARTING after the swap |
| Images | `traverse-ingestion-service`, `cplm-api`, `ams-frontend`, `sparkplug-edge-node` (1C: `AlarmMetricPublisher` carries source/verified/emission time) and the Flink image | `binding-resolver`, `asset-model`, `audit-service`, `display-service`, `template-service`, `historian-bff`, `notification-service`, `analysis-service`: only the synced `TraverseAuth.cs` permission list changed (no behaviour) — rebuild optional; `ams-api`, gateway: unchanged |
| Config | every `MQTT_LOOP_SAMPLES` data source needs `loop_ingest.quality_protocol` (`STRING_ENUM` for the CENTUM gateway's `"GOOD"` strings) or its loops become `UNKNOWN` quality — by design, never `GOOD` | `scripts/set-quality-protocol.py` ships with Phase 4; one `INSTRUMENTAL_HEALTH` data source per Instrumental publisher (none until Instrumental ships it — every loop shows `NOT_CONFIGURED` health until then, which is the intended state) |
| Consumer groups | `traverse-cpa-cplm-results`, `…-frames`, `…-evidence`, `…-conditions`, `…-health` | exactly one member each; `/health` on cplm-api lists all with `projectionLag` |

### Verification (lab, 2026-09-16)

- Unit: Flink `mvn test` 114 run / 0 failures / 2 skipped; cplm-api 96/96 (lab DB); ingestion-service 212/212; frontend vitest 51/51, `npm run lint` clean, `npm run build` OK; simulator pytest 17/17.
- `scripts/test-ot-loop-ingestion-e2e.ps1` **28/28** (three 1G steps added; the DLQ step now reads each partition's tail — the topic holds 168k records).
- `scripts/test-cpm-v25-slice1-e2e.ps1` (new, 18 steps): **18/18** at 15:14 on the redeployed jar (jar e09d6f40; NE107 path, fusion v2 + identity + health lanes, evidence COMPLETE, fleet filters, availability)
- Lab facts recorded in `docs/next-release/00-build-truth.md`: running jar `d382a97a…`; all five CPLM jobs RUNNING; health path proven MQTT → ingestion → Kafka → mirror → API and Flink context → eligibility; the evidence path emits only for episode-bearing long windows (`scripts/sim/loop_freeze_sim.py` exercises it).

### Risks and deliberate limits

- Instrumental's publisher is external; every plant loop reports `NOT_CONFIGURED` health until it ships (correct, not a defect).
- Evidence artifacts exist only for windows with a limit-dwell or freeze episode until Phase 2C.1 adds the per-gate series artifacts.
- The fast condition path covers G10/G11; the G12 response event path is Phase 2B.
- Retention of the v1 gate rows stays an ops decision (the sweeper touches evidence only).


## CHG-029 — Lab Docker disk exhaustion and Flink retention (2026-09-20)

**Scope:** lab runtime configuration and Windows Docker storage recovery. No CPA
API contracts or calculation algorithms changed.

C: exhausted while the Docker VHDX occupied about 173 GiB. Inside it, Flink had
accumulated old process-local temporary directories and RocksDB/file-log families.
The lab now uses INFO console logs under Docker's existing 10 MB x 3 rotation,
WARN RocksDB logs capped at 1 MB x 2 per database and stored with that database,
and startup-only cleanup of recognized temporary files. HA/checkpoint/savepoint
volumes are preserved. A duplicate crash-looping long-diagnostics job was stopped
after verifying the other copy's successful checkpoints.

Components: infra/docker/docker-compose.yml, infra/docker/flink-entrypoint.sh,
infra/docker/flink-log4j-lab.properties, scripts/test-flink-startup-cleanup.sh,
scripts/compact-lab-docker-disk.ps1, scripts/start-lab-docker.ps1. Host-only changes move WSL swap to D: and
reduce Docker builder GC's target to 5 GB; original configs are backed up.
Redis contract AOF recovery removed an invalid 688-byte tail after a complete
backup to D:. See [incident evidence and recovery record](docs/docker-disk-recovery-2026-09-20.md).

Validation: Compose config, shell/PowerShell syntax, and the isolated cleanup
regression passed. Offline compaction reclaimed 102.81 GiB; C: reached 107.2 GiB
free. After restart, Flink reported 13 running jobs / zero failed, no running
container was unhealthy/restarting, and Explorer loaded loop data in Chrome.
The Desktop stale-socket error was recovered separately; the guarded startup
helper is a workaround, not a vendor bug fix.


## CHG-030 — CPA navigation and UI repair: Overview, Performance, Explorer, Historical, all trends, Events, System Response (2026-09-20)

**Scope:** frontend only (`src/frontend-ob`). No API contract, backend, database script or Flink
job changed. Plan and per-phase findings: [docs/cpa-ui-fix-plan.md](docs/cpa-ui-fix-plan.md);
acceptance status: [docs/cpa-application-flow-audit.md](docs/cpa-application-flow-audit.md) §6.
Rules followed: every in-page route carries `?loop=` (plus `window` / `gate` / `kind` when
window-scoped), every navigation affordance is an `ObcButton`, no new eager fetch, disabled-with-
reason instead of hidden, `push` for visits and `replace` for in-page selection, files ≤ 500 lines,
`npm run lint --max-warnings 0` clean, the nav sidebar untouched.

### What was wrong and what changed

| Page | Defect (measured on the lab) | Fix |
|---|---|---|
| Overview | Analysis dialog painted under the top bar (modal z-index 60/61 vs a grid-item top bar at 100); its only action sat below 17 gate rows and opened the fleet matrix; the Flink runtime panel cost 2 requests + a 15 s poll; loop ids were text | Modal layer 1000/1001 with a fixed footer; `Open loop ›` (Explorer) / `Fleet matrix ›`; gate rows route to the gate panel; queue rows, event trail and the "Need attention" tile route with context; `PipelinePanel` removed. Initial calls 9 → 7, poll gone |
| Performance | Loop cell only selected; `Open in workbench` disabled for loading, absent and pre-v2.5 cells with one misleading title; `tab=calculations` case bug; `Window Inspector` was a text link; stale line had no route | Loop cell routes to the Explorer (native grid cell kept: `obc-button` has no `delegatesFocus`, so it cannot take the roving focus); five named button states with Replay promoted for legacy rows; `tab=Calculations`; Window Inspector / Pipeline Health / `Open loop ›` buttons. Initial calls unchanged (5) |
| Explorer | Rail stayed open with a loop selected; Summary had no gates or calculations; Workbench / Response were text links | Rail follows the URL (collapsed when a loop is named, on deep links and Back); Summary gate strip from the cached `gates/latest` row (0 requests) with a lazy gate detail that fetches that run's manifest + bundle only on click and renders the Workbench gate view; lazy Long / Short calculations (fused row from cache, one `kpis?limit=1` call per short kind picked); Context buttons open the exact fused run. Initial calls unchanged (9) |
| Historical + every PV/SP/OP chart | Legend swatches and tooltip markers used the ECharts palette (yellow/red/blue) while lines used the pens | `color` set beside `lineStyle.color` on every signal series (Historical, Overview focus, Explorer, Replay, Investigation); Historical gains an `Evidence Workbench ›` exit for the selected window |
| All trends | No drag-rectangle zoom | Shared `components/charts/{boxZoom,useBoxZoom,ChartZoomBar}`: ECharts' toolbox dataZoom feature shown to ECharts but off-canvas, driven by OpenBridge buttons (Zoom area · Undo · Reset, Escape cancels); the zoom rides in the option so live ticks keep it; wired into Historical (x on every lane, y on the signals grid), Overview focus, Explorer operating state, Investigation, Replay (time + phase plane), CpmChart (Workbench / Response / model history), Trajectory, Pipeline telemetry and TrendCore (Trend page, dialog, canvas symbol; split into `Designer/trend/*`, 583 → 366 lines). Zero requests on zoom |
| Loop Events | Expired shelves read "Shelved" for ever (EVT-833 three days past expiry); no Shelved views; four fixed durations; loop id text; `?loop=` ignored | `events/shelfState` derives ACTIVE / EXPIRED from the clock; filters Shelved and Shelf expired (expired also counts as unacknowledged); lazy shelve panel with presets, custom expiry, reason and Update shelf; a visible disabled Unshelve naming the missing endpoint; `?loop=` scopes the single events request; loop buttons everywhere; ack / shelve gated on `cpm.manage` |
| System Response | Context column 284 px; expanded outputs and the 52-row catalogue escaped it by 248 px; timestamps wrapped to three lines; censored events kept "Decoding…" skeletons; Workbench was a text link | Columns `1fr / 3fr / 1.4fr` (context stacks under the centre below 1400 px); contained key/value rows; catalogue as a lazy wide centre card; tables get a scroll wrapper; panels wait only for artifact kinds the manifest declares; `Open in Evidence Workbench ›` and `Open loop ›` buttons; missing timestamps read "unknown" |

### Changed components

- New: `components/Cpm/cpaHref.ts` (+test), `components/charts/boxZoom.ts` (+test), `useBoxZoom.ts`, `ChartZoomBar.tsx`, `components/Cpm/explorer/summary/{OperatingState,SummaryGateStrip,SummaryGateDetail,SummaryCalculations}.tsx`, `components/Cpm/events/{shelfState.ts,EventDetail.tsx,ShelvePanel.tsx}` (+test), `components/Cpm/response/QuantityCatalogue.tsx`, `components/Designer/trend/{trendSupport.ts,trendOption.ts,TrendLegend.tsx,TrendTimeBar.tsx}`.
- Changed: `CpmOverview`, `overview/{FocusedLoopDrawer,LoopFocus}`, `CpmPerformance`, `GateMatrix`, `GateEvidencePanel`, `AttentionList`, `CpmExplorer`, `explorer/{SummaryTab,LoopModelCard}`, `CpmHistorical`, `historical/{chartOption,SelectedWindowPanel}`, `CpmInvestigation`, `CpmPipeline`, `replay/ReplayChart`, `evidence/CpmChart`, `evidence/views/primitives/Trajectory`, `windows/WindowResults` (export), `CpmEvents`, `response/{ResponseWorkspace,EventAside,EventList,CandidateModelsTable}`, `Designer/TrendCore`, `shared.tsx` (KpiTile `action`), `global.d.ts` (`title`, `aria-pressed` on `ObcButton`), `styles/{app,cpm,cpm-evidence}.css`.
- Removed: `components/Cpm/overview/PipelinePanel.tsx` (only consumer was the Overview).

### Validation

- Unit: `npx vitest run` 62 files / 272 tests; `npm run lint` clean; `npx tsc --noEmit` clean; `npm run build` OK.
- Browser (lab Vite dev build, 1440×900 and 1036×647, Day / Night): Phase 1–4 journeys exercised with real clicks — Overview dialog above the top bar, every Overview / Performance / Explorer route lands with context and Back restores `loop` / `gate` / `tab`; Performance keyboard grid still one tab stop; Explorer deep link with `gate=` opens the detail; gate click adds only `method-runs/evidence/batch` + `…/evidence/bundle`; Short-window toggle adds exactly one `kpis` call; Historical tooltip markers match the pens.
- **Pending browser verification:** Phases 5–7 (box zoom on each chart, Events shelving, Response layout). The lab Docker engine failed during the run (C: full, see below); the box-zoom mechanism itself was proven with a real drag on a standalone ECharts instance in the same page (x 37.6–59.8 %, y 31.5–69.4 %).

### API gaps (frontend cannot close)

1. `POST /api/v1/cpm/events/{id}/unshelve` does not exist (only acknowledge, which clears the shelf, and shelve). The Unshelve button is visible and disabled with that reason.
2. Event frames carry no evaluated-window end or run id, so an episode cannot open its own evidence in one click (audit A2).
3. Rows without `method_run_id` (all prod v2 rows) cannot open the immutable Workbench; Replay / Window Inspector are the offered fallbacks.

### Release impact — updated services and the script to run

Only `ams-frontend` (`ams-cpa-ams-frontend`) changes; no other service, no database script, no Kafka
topic, no Flink artefact. It ships inside the v2.5 bundle (the image is already in
`migration/deploy/releases/v2.5.txt`), so the plant steps in
[migration/V2.5-DEPLOY.md](migration/V2.5-DEPLOY.md) are unchanged. If the frontend has to go out
alone (a v2.5 hotfix after the bundle is built):

```powershell
cd src/frontend-ob; npm run lint; npm run build                 # both must be clean
cd ../..; git status --short                                    # must be empty (bundles ship git archive HEAD)
python migration/deploy/build-release.py --release v2.5 --only ams-frontend
```

Plant: UPDATE-RUNBOOK §1 for that one image (`sha256sum -c`, rollback point, `docker load`,
`deploy.sh --prod`), then 200 on `/` and users press Ctrl+F5.

### Lab incident during this change (2026-09-20, ops)

The Docker engine on the lab PC answered HTTP 500 at ~10:45, was restarted (Docker Desktop restart,
then `scripts/start-lab-docker.ps1` after a stale-socket refusal) and the stack was healthy at
~11:00; by ~11:30 the engine was unreachable again. Cause: **C: had 244 MB free**;
`C:\Users\Admin\DockerDesktopWSL\disk\docker_data.vhdx` had grown to 166 GB (this morning's
CHG-029 compaction had left 107 GB free). Docker Desktop was stopped at 11:37 to halt the growth;
nothing was deleted. Next steps for ops: find what filled the VHDX in nine hours (Flink / Kafka
state under `infra/docker` retention), then run the elevated `scripts/compact-lab-docker-disk.ps1`
or move the VHDX to D:, then `scripts/start-lab-docker.ps1`.

## CHG-031 — Plant: disk-full → Kafka down → ingestion producer never reconnected (2026-09-18 → 09-20)

**Scope:** plant operations, Kafka topic retention, one new OT data source. No image rebuilt.

**What happened.** The VM filled (475 MB free). Root cause was ours: `traverse.cpa.clpm.feature.short.v1`
at 7 d retention, uncompressed, with no `segment.ms` (script 04's `<` excluded 7 d topics) — 20 GB
of Kafka's 30 GB. At 10:00:36 UTC Kafka logged `No space left on device` and
`Shutdown broker because all log dirs … have failed`; both brokers restarted. Every consumer
reconnected — **except the ingestion service's rdkafka producer**, which logged `2/2 brokers are
down` once and then stayed silent and "healthy" for 6 h, publishing nothing. The OT gateway does
not buffer, so 10:00 → restart on 2026-09-18 is an unrecoverable gap in samples, features and gates.

**What worked.** The historian consumer (CHG-020) held ~8 h of samples in Kafka while IoTDB was
refusing writes and replayed all of them in 24 s once space returned — every 30-min bucket before
10:00 is complete for every loop. First live proof of the hold-and-retry path.

**Fixes applied on the plant (online, no deletion):** `feature.short` → retention 1 d, lz4,
`segment.ms` 6 h; `dlq.ingestion.failed` (Instrumental's) → 1 d. Disk 475 MB → 16 GB free within
minutes. Repo made to match: `migration/kafka/topics.txt`, `04-create-kafka-topics.sh` (segment.ms
for every topic ≤ 30 d, cap 6 h), MARUN-DISK §2 incident row, §3 G per-topic probe, §3 I shared-disk
survey, §3 D "save logs before truncating".

**Ingestion recovery.** The data source had to be recreated: `HDPE OT loops`,
`mqtts://192.168.190.91:8883` (the **piarchiver-broker** mosquitto — not EMQX), inline CA
(PIArchiver Local CA), `servername: localhost`, new broker user `traverse-ingestion`, filter
`OT/HDPE/+/+/+/diagnostics/+`, plant mode map. Result: connected, 142/175 loops flowing within
60 s, Kafka log-end growing at ~28 samples/s, 0 dead-lettered. Facts recorded in MARUN-CONTEXT §12b.

**Defect to fix (open):** `traverse-ingestion-service` — `LoopSamplePipelineProducer` does not
recover from a total-broker outage (librdkafka all-brokers-down) and `/health` does not reflect
it. Fix: on a fatal producer error or an all-brokers-down window longer than N s, dispose and
rebuild the producer; expose `lastDeliveredAt` and fail health when it lags the source's
`lastMessageAt` by more than a threshold. Interim runbook: after any Kafka restart, check
`loop.samples` log-end is growing; restart the service if not.

**Also open:** `RawLoopIotDbConsumer` generic `catch` (line ~191) clears the held buffer on a
non-write exception (e.g. `EnsureTimeseriesAsync`) — those rows are re-read only after a restart.

## CHG-032 — Episode shelving as its own lifecycle: shelve / update / unshelve / expiry / history (2026-09-20)

**Scope:** `cplm-api` (API + schema + sweeper), `ams-frontend` (Loop Events), one new plant SQL step.
Design and runbook: [docs/cpa-event-shelving.md](docs/cpa-event-shelving.md). User request: "proper
shelve / unshelve management as we have acknowledge management", API changes allowed.

**What was wrong.** A shelf was stored by overwriting `ack_state` with `SHELVED`, so shelving forgot
the review; nothing but an acknowledgement could end a shelf (no unshelve route); nothing ran at
expiry, so an expired shelf stayed `SHELVED` for ever (lab EVT-833); who / when / why lived only on
the Kafka audit trail; there was no maximum duration.

**What changed.**

- Schema (additive, idempotent): `analytics.cplm_event_frames` gains `shelf_state` (NONE | SHELVED |
  EXPIRED), `shelved_by`, `shelved_at`, `shelve_reason` and a partial index on live shelves;
  new `analytics.cplm_event_actions` (ACKNOWLEDGED / SHELVED / SHELVE_UPDATED / UNSHELVED /
  SHELVE_EXPIRED with actor, at, until, reason). Legacy `ack_state = 'SHELVED'` rows are converted
  (shelf columns filled, history row written, ack reset to UNACKNOWLEDGED — a shelf never meant
  reviewed). Three identical copies: `database/scripts/60_cplm_event_shelving.sql` (lab),
  `scripts/cpm-09-event-shelving.sql` (plant, in `build-release.py` OPS_FILES and the VM steps),
  `migration/schema/03-traverse_cplm.sql` (fresh installs); `CplmEventFrameService.EnsureSchemaAsync`
  self-heals the same DDL.
- `cplm-api`: `Services/EventShelvingRules.cs` (pure transitions with explicit refusals),
  `Services/EventActionStore.cs` (frame + history row in one transaction; the sweeper's
  `UPDATE … RETURNING`), `Services/ShelvingOptions.cs` (`Cplm:Shelving` — MaxHours 168, SweepSeconds
  60, SweepEnabled), `Controllers/CpmEventActionsController.cs` (acknowledge and shelve moved here,
  unchanged routes; new `POST /events/{id}/unshelve`, `GET /events/{id}/actions`,
  `GET /events/shelving-policy`), `BackgroundServices/CplmShelfExpirySweeper.cs` (registered always,
  own switch). `CpmEventsController` is read-only: rows carry the shelf columns, the envelope carries
  `shelvePolicy.maxHours`, `includeShelved=false` hides active shelves only. Semantics: acknowledge
  leaves an active shelf and clears an expired one; shelve on an active shelf is an update; unshelve
  keeps the ack. Audit: `CPM_EVENT_SHELVE_UPDATED`, `CPM_EVENT_UNSHELVED`, `CPM_EVENT_SHELF_EXPIRED` added.
- `ams-frontend`: `api/cpmApi.ts` (`shelf_state` + shelf columns, `CpmEventAction`, `unshelveEvent`,
  `getEventActions`, `shelvePolicy`), `hooks/useCpm.ts` (`useUnshelveEvent`, `useEventActions`),
  `events/shelfState.ts` (shelf column first, clock second, legacy rows still read), `events/EventDetail.tsx`
  (Review and shelf section; Acknowledge / Shelve… / Unshelve… / History › with disabled-with-reason),
  `events/ShelvePanel.tsx` (presets within the site limit, capped custom expiry, required reason),
  new `events/UnshelvePanel.tsx` and `events/EventHistory.tsx` (lazy; the history fetches only while open),
  `explorer/HistoryTab.tsx` (active shelf still reads SHELVED). No new eager request on any page.

**Validation.** cplm-api build clean; unit suite 117/117 (`EventShelvingRulesTests` 5 new);
frontend lint / tsc clean, vitest 277/277 (`shelfState.test.ts` rewritten, `EventDetail.test.tsx` new),
`npm run build` OK. **Pending the lab (Docker down, C: full):** `EventActionsApiTests` (Integration:
transaction pairing, shelf/ack independence, sweeper once-only, events read + policy) and the browser
pass of Loop Events (shelve → Shelved with countdown, acknowledge keeps the shelf, Unshelve keeps the
ack, History rows, expiry return within a minute).

**Release v2.5 — updated services and scripts.** Images: `cplm-api`, `ams-frontend` (both already in
`migration/deploy/releases/v2.5.txt`). Plant, in C1 of [migration/V2.5-DEPLOY.md](migration/V2.5-DEPLOY.md)
right after cpm-08 and **before the cplm-api swap**:

```bash
docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < /tmp/v2.5/ops/cpm-09-event-shelving.sql
docker exec instrumental-postgres psql -U postgres -d traverse_cplm -tAc "select count(*) from analytics.cplm_event_frames where ack_state='SHELVED'"   # 0 after the conversion
```

Build box: `python migration/deploy/build-release.py --release v2.5` (cpm-09 rides under `ops/`
automatically). Lab: `.\run-all.ps1 -SkipBuild` after rebuilding the two images; the consumer's
self-heal DDL applies the schema, or run `database/scripts/60_cplm_event_shelving.sql` by hand.
Rollback: the columns and table are additive and ignored by the previous image; a previous image
would again write `ack_state = 'SHELVED'` on shelve, which the new one still reads.

## CHG-032 — Lab Docker disk exhaustion, second time: uncapped VHDX, no TRIM, broken vendor compaction, Flink HA repair (2026-09-20)

**Scope:** lab host operations and Flink HA recovery. No application code, images or
compose services changed; `scripts/start-ams-docker-full.ps1` gained an image prune step.

**What happened.** Nine hours after CHG-029's compaction, C: hit 0 again: `docker_data.vhdx`
regrew 75.6 GB → 166.4 GB while the ext4 inside held ~57 GB. Root cause is the disk, not
the data: a 1 TB dynamically expanding VHDX on a 480 GB C:, a Docker VM that never runs
`fstrim` and mounts without `discard`, and Docker Desktop's shutdown trim+compaction
skipped since last night's 4.91 / WSL 2.7.14 update (`wsl --unmount` "failed to detach").
When C: reached 0 the VM took I/O errors, ext4 went read-only, and MinIO lost one Flink HA
handle object; ZooKeeper still referenced it, so the JobManager crash-looped (19 fatals)
and the TaskManager re-restored RocksDB state at ~60 GB/h until it was stopped.
Full evidence and timeline: [docs/docker-disk-recovery-2026-09-20.md](docs/docker-disk-recovery-2026-09-20.md) (second section).

**Recovery done (12:10–12:30):** fsck (clean) → `fstrim` inside the VM → `Optimize-VHD`
166.4 → 70.5 GB, C: 96 GB free → Docker Desktop restarted, 31 containers up, Redis contract
AOF intact, gateway 200. JobManager left **stopped** pending the HA repair below.

**Permanent fix added (see the table in the doc):** `scripts/reclaim-lab-docker-disk.ps1`
(nightly trim+compact+verify), `scripts/watch-lab-disk.ps1` (10-min guard, graceful stop
< 20 GB), `scripts/install-lab-disk-guard.ps1` (registers both tasks),
`scripts/cap-lab-docker-disk.ps1` (one-time 160 GB hard cap), `scripts/repair-flink-ha-checkpoints.ps1`,
`scripts/gc-flink-checkpoints.ps1`, dangling-image prune in `scripts/start-ams-docker-full.ps1`,
timestamped log in `scripts/compact-lab-docker-disk.ps1`.

**Updated services:** none rebuilt (host/ops scripts only).

**Scripts to run for v3 (lab host, in this order):**
1. `docker stop ams-flink-jobmanager` → `.\scripts\repair-flink-ha-checkpoints.ps1 -Apply` → `docker start ams-flink-jobmanager` → expect 13 RUNNING at http://localhost:8082.
2. Admin: `.\scripts\install-lab-disk-guard.ps1` (nightly 03:30 reclaim + 10-min watch).
3. Admin, ~10 min stack downtime, after Flink is healthy: `.\scripts\cap-lab-docker-disk.ps1 -NewSizeGB 160`.
4. Once Flink REST is up: `.\scripts\gc-flink-checkpoints.ps1` (review) then `-Apply`.
5. Every `run-all.ps1` build now prunes dangling images automatically.

**Verification (2026-09-20 13:00-13:20):**
- Step 1 done: `repair-flink-ha-checkpoints.ps1 -Apply` removed the one broken reference
  (38/39 intact); JobManager restarted with 0 restarts, 13 RUNNING, *AMS - Alarm State
  Machine* logged "Restoring job ... from Checkpoint 12804".
- Step 2 done: tasks `AMS Lab Docker Disk Reclaim` (daily 03:30) and `AMS Lab Disk Watch`
  (10 min) registered as OWS02W\Admin, highest; event source registered; watch samples
  land in `D:\DockerSupport\disk-watch.csv` (last result 0).
- Step 4 done: `gc-flink-checkpoints.ps1 -Apply` deleted 61 of 61 orphaned directories
  (303 MB); 106 kept (13 live + newer than 7 days).
- Step 3 NOT applied: first run aborted at `resize2fs` because PowerShell turned the
  tool's stderr banner into a terminating error under `$ErrorActionPreference = 'Stop'`.
  Filesystem verified unchanged afterwards (block count 268435456, state clean, last
  checked by the run's own fsck). Fixed in `reclaim-lab-docker-disk.ps1` and
  `cap-lab-docker-disk.ps1` (stderr treated as text, guest tools `2>&1`, docker calls
  wrapped). Second launch: UAC prompt cancelled. Re-run when ~10 min of stack downtime
  is acceptable: elevated `.\scripts\cap-lab-docker-disk.ps1 -NewSizeGB 160`. If it logs
  "Hyper-V minimum size ... exceeds target" or `Resize-VHD` fails, the fallback is a
  rebuild into a new 160 GB disk (export volumes, recreate, re-import).
- First nightly reclaim log expected 2026-09-21 03:30 in `D:\DockerSupport\reclaim-docker-*.log`.

## CHG-033 — Bounded evidence and partitioned result tables: the Marun space fix (2026-09-27)

**Scope:** `cplm-api` (evidence classes, episode capture, the sweep, partition maintenance, self-heal indexes),
two plant SQL steps (`scripts/cpm-10a-episode-evidence.sql` online; `scripts/cpm-10b-result-partitions.sql` with
cplm-api stopped), the Flink submit script (`migration/04b`: the Short job's `--evidence-emit` switch, default
none), the cron drop-in (prune line retired, `migration/prune-short-features.sh` deleted). No Flink code, no API,
no UI change. Design: the user's `gate_evidence_workbench-proposed.md`; plan `.claude/plans/melodic-tumbling-bubble.md`;
progress [checklist.md](checklist.md) "CHG-033 / v2.6"; plant note [release-note-V2.6.md](release-note-V2.6.md).

**What was wrong.** v2.5 filled the plant's 96 GB shared disk in three hours (`docs/marun-capacity-remediation.md`):
every window with a finding emitted its artifacts - at Marun that is every window, ~1.4 GB/h into
`evidence_manifest` / `evidence_chunk` - and the three result tables had no retention at all (the repository's
retention is TimescaleDB, which the plant does not have). The interim controls held (`CPLM_EVIDENCE_EMIT=none`,
so an empty workbench; a cron DELETE that plateaus the feature tables) but gate results still grew 0.6 GB/day
for ever and nothing was a property of the product.

**What changed.**

- **Evidence by class** (`EvidenceBlobStore.RetentionClassOf`, `EvidenceRetentionSweeper` + `EvidenceRetentionTiers`):
  every live artifact is inserted as `TRANSIENT` and deleted outright after `Cplm:EvidenceTransientHours` (6) or,
  oldest first, once the class exceeds `Cplm:EvidenceTransientBudgetBytes` (2 GiB, counting ~1.2 KB of row overhead
  per manifest); an artifact a reconstruction or replay produced (`provenance.purpose` ≠ LIVE or an
  `analysis_run_id`) is `STANDARD` as before; `PINNED` untouched. The sweep runs every
  `Cplm:EvidenceSweepIntervalMinutes` (15; the old hours setting still honoured) and returns a `SweepResult`.
- **Episode capture** (`EpisodeCaptureStore`, `CplmEventFrameService`, `EventFrameLifecycle.Escalate`): the fused
  verdict's `method_run_ids` are parsed; on OPEN, ESCALATE (severity band rose LOW < MEDIUM < HIGH - the new
  `TransitionKind`) and CLOSE the frame service records them in `analytics.cplm_episode_capture` inside the frame's
  transaction and promotes the TRANSIENT manifests already stored to `EPISODE`; the sweep promotes late arrivals.
  OPEN + ESCALATE stop at `Cplm:EpisodeCaptureMax` (3, `capture_count` on the frame); CLOSE always captures.
  `EPISODE` expires `retention_policy.EPISODE` days (90) after the linked episode CLOSED, never while it is open.
  Only the long tier and fusion runs are captured: the fused ids are stamped from the 12h/24h window
  (`ResultIdentity.java:71`), so short-tier manifests never match them by design.
- **Result tables partitioned** (`scripts/cpm-10b-result-partitions.sql`, `FeaturePartitions`,
  `FeaturePartitionMaintenance`, `FeaturePartitionOptions`): short, long and gate results become daily RANGE
  partitions on `window_end` (PK `(id, window_end)`, id on a plain sequence, every existing index replayed with its
  name so `CplmResultSchema.Ddl` stays a no-op - proven; `created_at` indexes added for the evidence reconciler).
  The maintenance loop (every `Cplm:Partitions:MaintenanceMinutes` = 60, 5 s lock timeout, one pass at consumer
  start too) creates today + 2 (relocating DEFAULT rows first), DROPs days before today - `retention_policy` days
  (`SHORT_FEATURES` 3, `LONG_FEATURES` 30, `GATE_RESULTS` 30) and prunes DEFAULT below the cutoff. Retention is by
  window day for every purpose - the lab's Timescale semantics. A table that is not partitioned is skipped, so
  the lab's hypertables are untouched. The feature upserts moved to `Data/CplmFeatureUpsertSql.cs`.
- **Short tier off at the source** (`migration/04b-submit-flink-jobs.sh`): `--evidence-emit
  "${CPLM_SHORT_EVIDENCE_EMIT:-none}"` as the Short job's FIRST argument (`EvidencePolicy.fromArgs` takes the first
  match); `migration/deploy/stub-04b.sh` runs 04b against a fake docker and prints every job's value.
- **Schema, four copies as always:** `scripts/cpm-10a-episode-evidence.sql` (plant), `database/scripts/61_cplm_episode_capture.sql`
  (lab), `migration/schema/03-traverse_cplm.sql` (fresh install), `CplmEventFrameService.EnsureSchemaAsync` (self-heal, DDL only).
- **Release wiring:** `migration/deploy/releases/v2.6.txt` (`!v26-retention`, cplm-api only), `build-release.py` OPS_FILES +
  VM-STEPS blocks 4d / 6c / 6d; `migration/cron.d/cpa-capacity` without the prune line.

**Tests.** cplm-api suite on the lab: **216 / 216** (new: `EventFrameLifecycleTests` +4, `EvidenceClassTests` 3,
`EpisodeCaptureTests` 4, `EvidenceClassSweepTests` 3, `FeaturePartitionTests` 10 on a throwaway plain database
`cplm_plain_test` built from `migration/schema/03` + the self-heal DDL + cpm-10b, `SchemaV25Tests` +1);
`python -m pytest migration/deploy` 18; `bash migration/deploy/stub-04b.sh` (Short = none, others = episodes, override honoured).
Every task RED -> GREEN with the full suite before its commit (ledger `.superpowers/sdd/melodic-tumbling-bubble/progress.md`).

**End-to-end on the lab (2026-09-27).** The new image ran as the lab's `traverse-cplm-api` and, as a second instance with its
own consumer groups, against a plain database built from `migration/schema/03` + `cpm-10b`. Records produced into the lab Kafka
in Flink's shape drove the real consumers: manifest + chunk -> COMPLETE / TRANSIENT; fused verdicts -> OPEN -> ESCALATE -> CLOSE
with the four capture rows and three in-transaction promotions; the late artifact promoted by the first sweep and logged; the
gateway API returned the artifacts as COMPLETE / EPISODE; on the partitioned database the feature upserts landed in today's
partition (a 30-day replay in DEFAULT, a duplicate key upserted, ids from the new sequence), 256 replayed real verdicts and 8 real
Flink manifests (TRANSIENT) went through without an error. One defect found and fixed: the VM step 6d proof query
(`relname||relkind` is ambiguous on PG15; now `relkind::text`, pytest-pinned).

**Migration / service update.** See "Release v2.6 - what to build and run" above. Order matters: cpm-10a online -> image
swap -> evidence on + three jobs resubmitted -> 24 h measurement -> cpm-10b in a stop -> cron file.

**Cost per day (plant, 144 loops, measured cadence x lab bytes per row).** Short features 1.5-2.5 GB/day (3 d ≈ 5-8 GB),
long 0.16 GB/day (30 d ≈ 5 GB), gate results 0.6 GB/day (30 d ≈ 18 GB), evidence TRANSIENT ~10 GB/day written and deleted
within ~5 h (3-5 GB plateau), EPISODE ≤ 0.1 GB/day (≤ 10 GB after 90 d). Net permanent growth ≈ 0.1 GB/day; plateau ≈ 35-45 GB
with 30 d of gate results, ≈ 25-35 GB at 14 d - the headroom rule in the VM steps decides after the measurement.

**Plant outcome (2026-09-27 → 10-02).** v2.6.1 live 27 Sep 17:30 UTC. TRANSIENT held at 1.75 GB as designed. EPISODE did not:
fused verdicts flip fault family between consecutive 15-min windows on many loops (580 episodes opened and 481 closed per day,
348 closes FAMILY_CHANGED, 413 episodes under an hour), so ~1,350 capture events a day promoted ~300k manifests a day into a
class kept 90 d; with 34 orphaned Flink checkpoint directories (5 GB, every `docker rm -f` of the JobManager leaves the jobs'
last checkpoint) the host reached 1.4 GB free on 2 Oct. Recovery: evidence off, `EPISODE` = 2 d, evidence tables truncated
(no pinned rows), orphans deleted → 17 GB free. **Open: CHG-034 - episode capture must debounce family flips (one episode per
loop/window-kind across consecutive windows, or capture only on OPEN of a frame that survived N windows) before
`CPLM_EVIDENCE_EMIT=episodes` returns; the VM steps must `flink cancel` every job before removing the JobManager.**

**Risks and known limits.** The plateau at 30 d of gate results exceeds today's ~25 GB free (headroom rule; storage - remediation
item 1 - is still the real fix). Frames already open at the plant get no OPEN capture (ESCALATE / CLOSE only). A replay of a
window older than retention is ephemeral, as in the lab. A fresh install (03 -> cpm-10b -> first start) builds the two feature GIN
indexes on the empty parents at that first start. The ~10 GB/day TRANSIENT churn is WAL + vacuum load on the shared cluster,
not space. Pre-existing and untouched: `ConfigEffectiveSummaryTests` races the config lifecycle tests (NullReference in
`CpmConfigurationController.ShapeSummary` line 277 when a bundle field is null mid-mutation) - failed twice in eight full runs,
passes alone.

## CHG-034 — Episodes no longer flip with the fault family (2026-10-03)

**Scope:** `cplm-api` (`EventFrameLifecycle`, `CplmEventFrameService`), one online plant SQL step (`scripts/cpm-11-episode-debounce.sql`,
mirrors `database/scripts/62_…` and `migration/schema/03`), the plant compose overlay, the release builder, the daily check.

**What was wrong.** At Marun the fused diagnosis flips fault family between consecutive 15-minute windows on many loops. The
lifecycle keyed an episode on the family, so each flip closed one episode (`FAMILY_CHANGED`) and opened another: 580 opened and
481 closed per day, 413 shorter than an hour, 348 closes `FAMILY_CHANGED`; and since v2.6 every OPEN and CLOSE captured ~95
artifacts, the EPISODE evidence class grew ~1 GB a day (the 2 October disk incident).

**What changed.** A verdict of a different family no longer closes the open episode. The episode records it as the candidate
family and counts consecutive windows (`candidate_family`, `candidate_windows` on `cplm_event_frames`); a window of the
episode's own family resets the count, a third family restarts it; after `Cplm:FamilyChangeWindows` (default 3 = 45 minutes)
consecutive fault windows the episode closes `FAMILY_CHANGED` and the new one opens exactly as before (an unjudged or
insufficient-support window neither counts nor resets). A candidate window extends the episode (support, last diagnosis) but
never ratchets its peak, moves its severity or escalates; a closed row carries no candidate. Captures are
unchanged in kind (OPEN / ESCALATE / CLOSE), so a stable fleet captures tens of times a day. Also: the plant compose forwards
`Cplm__EvidenceTransientHours`, `Cplm__EvidenceTransientBudgetBytes`, `Cplm__EvidenceSweepIntervalMinutes`,
`Cplm__EpisodeCaptureMax`, `Cplm__FamilyChangeWindows` from `.env` (the 2 October finding that a `.env` key did not reach the
container); the Flink swap in the VM steps cancels every job before removing the JobManager and sweeps orphaned checkpoint
directories (34 orphans / 5 GB found); `migration/daily-check.sh` + `MARUN-DAILY-CHECK.md`.

**Tests.** `EventFrameLifecycleTests` (+5: candidate, takeover after three, reset on own family, third family restarts, escalate
on a candidate window; the two former immediate-change tests rewritten), `SchemaV25Tests` (+2 columns), `test_build_release.py`
(+5: cancel before removal + orphan sweep, compose pass-through, v2.6.2 manifest and steps). Full suite + lab injection below.

**Deliberately not done.** The fusion engine's instability itself (why the diagnosis flips) is a Flink question for the engine
owner; the Short job's 5-minute checkpoint timeout (jar) stays as is - a backlog after an ingestion stop can still push it into
the restart loop seen on 3 October; `MARUN-DAILY-CHECK.md` section 4 has the recovery.

## CHG-035 — Loop Explorer: 12 h / 24 h fused window toggle; trend charts drop the data table (2026-10-03)

**Scope:** `ams-frontend` only (`src/frontend-ob`): `components/Cpm/explorer/{SummaryTab,LoopWorkspace}.tsx`,
`explorer/summary/WindowKindToggle.tsx` (new), `CpmExplorer.tsx`, `CpmPerformance.tsx`, `cpaHref.ts`,
`evidence/CpmChart.tsx`, `api/cpm/evidence.ts`, `styles/cpm.css`, `styles/cpm-evidence.css`. No service, schema or Flink change.

**What the operator asked.** The Summary page of the Loop Explorer evaluated the 24 h fused window only ("Evaluated 24h
window · ending …"); the 12 h verdict exists but could not be reached from the hub. Every trend chart carried a "Data
table / CSV" disclosure that printed every point into the page when opened; it was not used, and the CSV should be a
click, not a table.

**What changed.**
- The Explorer reads the fused window kind from `?window=` (default `24h`), the same name and default as Performance, so
  the matrix's "open loop" hand-off now lands on the window it was showing (`explorerHref` gained `kind`). The workspace
  verdict pill and the Summary gate strip read the same kind (one `gates/latest?windowKind=` request, one query key). A
  12h / 24h `ObcToggleButtonGroup` in the "Gates on the latest fused result" panel head writes it with `replace` and drops
  `?gate=` (a gate selected on one window is not that gate's row on the other); options come from
  `resolutions.fusion.firesOn` (static per deployment, cached), with the same empty-first-emit guard Performance has.
- `CpmChart` lost the `<details>` data table; one flat `Export CSV` button remains and builds the file only on click.
  The dead `.cpm-chart__table` rule is gone; `.cpm-chart__more` stays for the zero-crossings disclosure in LongViews.
- `.cpm-panel-head__right` is a flex row (toggle beside the pill).
- **Evidence reconstruction reads the historian.** The workbench's "Reconstruct" posted `source: 'kafka'`, so at the
  plant only windows inside the samples topic's 12 h retention could be rebuilt and anything older rebuilt from nothing.
  `postReconstruction` now defaults to `source: 'iotdb'` (the API and the replay job's `IotDbBoundedSource` already
  supported it: `root.<site>.cpm.<loop>.{pv,sp,op,vp,mode}` over exactly the run's support). User decision 2026-10-03:
  the historian is the durable source. Lab proof below.

**Tests.** `cpaHref.test.ts` (+1: `explorerHref` writes `?window=`), `explorer/summary/WindowKindToggle.test.tsx` (new, 2:
options and selected value; a served kind forwarded, an empty or unknown emit dropped — the two OpenBridge wrappers stubbed
as `LoopModelCard.test` stubs `ObcButton`, the Lit group never assigns its slot under jsdom), `evidence/CpmChartCsv.test.tsx`
(new, 1: no table, no `<details>`, no serialised values, one `Export CSV` button). Every test watched RED before the code.
`api/cpm/evidence.test.ts` (new, 1: the request body names `source: 'iotdb'`). Frontend suite 282 / 282, `npm run lint` clean, `npm run build` clean. Lab browser pass 2026-10-03 (Vite 5174, FIC10302):
12h → eyebrow "Evaluated 12h window", a different fused run id on the workbench link, one `windowKind=12h` request, the
verdict pill updated; G5 detail: 2 charts, 0 data tables, 2 CSV buttons; 0 new console errors.

**Deliberately not done.** The Historical / Window Inspector pages keep their own window parameters (`?window=` there is
the window END, `cpaHref.ts` documents the split); a source picker in the workbench (Kafka for a very recent window) is not
offered — the historian covers every window the historian keeps, which at the plant is longer than Kafka's 12 h.

### Release v2.6.3 — what to build and run (ONE bundle: CHG-034 + CHG-035; replaces v2.6.2)

- **Updated services: `cplm-api`** (CHG-034 debounce) **and `ams-frontend`** (CHG-035). No Flink jar (plant stays on
  f7c99294e0767ea9). Source archive: compose `Cplm__*` pass-through, Flink-swap orphan sweep, daily check.
- Build: `python migration/deploy/build-release.py --release v2.6.3 --skip-jar --out release-out/v2.6.3-<date>` (manifest
  `migration/deploy/releases/v2.6.3.txt`, directive `!v262-debounce`). The v2.6.2 bundle is withdrawn.
- Plant, in order (the bundle's VM-STEPS.txt has the exact commands): extract the source archive → `ops/cpm-11-episode-debounce.sql`
  (online, additive) → `bash migration/02-apply-schemas.sh` → `docker load` both images → `deploy.sh --prod` with the usual
  exports → proofs: `printenv Cplm__FamilyChangeWindows` = 3 in the container; `200` on `/` and users press Ctrl+F5; Loop
  Explorer › Summary shows the 12h / 24h toggle; a trend chart shows "Export CSV" and no "Data table / CSV"; next day
  `FAMILY_CHANGED` closes in the tens.

## CHG-036 — Historian-backed bounded runs were refused by Flink: the replay source is now declared BOUNDED (2026-10-03)

**Scope:** `src/flink` only (`CplmHistoricalReplayJob.java`), one new test. Ships as the v2.6.3 add-on "replay jar patch 4"
`release-out/v2.6.3-20261003/flink-replay-jar-patch4/` (jar sha256 `043a645633a56579…`: bounded source, IOTDB_PASS, writer device path; Flink suite 279 / 0 / 2 skipped), a host-file replacement — no
Flink image swap, no job cancel or resubmit.

**What was wrong.** Found at Marun during the v2.6.3 test (step H) and reproduced in the lab: every
`EVIDENCE_RECONSTRUCTION` with `source=iotdb` (and every REPLAY with that source) came back
`ANALYSIS_RUN_SUBMIT_FAILED` — the JobManager rejected the program at submit time with "Detected an UNBOUNDED source
with the 'execution.runtime-mode' set to 'BATCH'". The job runs in BATCH (its Kafka branch is bounded by offsets),
but the historian branch wired its `IotDbBoundedSource` through `env.addSource(SourceFunction)`, which declares every
legacy source CONTINUOUS_UNBOUNDED whatever its `run()` does. Present since v2.5; never exercised because the UI sent
`source: 'kafka'` until CHG-035. The plant's `analysis_run` rows at 06:07 and 09:13/09:25 UTC carry the stack.

**What changed.** `CplmHistoricalReplayJob.historianSource(env, fn)` builds the source through the public
`DataStreamSource(env, typeInfo, new StreamSource<>(fn), false, name, Boundedness.BOUNDED)` constructor, same uid /
name / parallelism 1 as before. BATCH mode takes no checkpoints, so the FLINK-25920 restore loop that bit the announce
source in streaming jobs cannot occur here.

**Tests.** `CplmHistoricalReplayJobTest` (new, 2): the bounded wiring passes `env.getStreamGraph()` in BATCH (the
JobManager's pre-flight) with one source of parallelism 1; the legacy `addSource` wiring throws the exact
IllegalStateException. RED (missing method) → GREEN; Flink suite 277 run / 0 failures / 2 skipped (Docker Maven).
Lab 2026-10-03: with the new jar mounted into cplm-api the same POST that failed is **accepted** (HTTP 202, run
cc6dd5e2, job 516b30ff, tier long, source iotdb); the lab TaskManager has 0 free slots (two duplicate jobs after a
Docker restart), so the run waits there — completion is proven at the plant (6 free slots), step H of the runbook.

**Delivery and provenance.** cplm-api uploads its own mounted jar for bounded runs (`CplmRecompute__JarPath` =
host `src/flink/target/ams-flink-1.0-SNAPSHOT.jar`), so the fix reaches the plant by replacing that file (`cp`, not
`mv`: the bind mount holds the inode) and restarting cplm-api. The seven engine jobs keep the image jar
f7c99294e0767ea9; reconstruction manifests record the replay jar's hash in their provenance. The next Flink image
release carries the same source, which closes the split.

**Second cause, found after the jar patch (plant 10:37 UTC).** With the bounded source fixed, the plant still answered
"Could not execute application". A hand-built submission of the identical program arguments straight to the JobManager
was accepted (job c6b5bf75), which isolated the difference to one argument: `--brokers`. The job's `main` reads the
registry's parameter-update topic (`CplmParameterUpdateReader.readParameterUpdates(brokers)`) before submitting, and
cplm-api fills `--brokers` from `CplmRecompute:BootstrapServers`, whose default was the lab's `kafka:9092`; the plant
container set only the jar path for that section, so every submission there (Kafka or historian source, since v2.5) was
refused. Fixes: (1) the plant overlay forwards `CplmRecompute__BootstrapServers` from `KAFKA_BOOTSTRAP_INTERNAL`
(`test_plant_compose_gives_recompute_the_plant_brokers`, 35/35) — applied at the plant as a one-line patch of the overlay
and a cplm-api recreate; (2) `CplmRecomputeOptions.BootstrapServers` is now unset by default and
`EffectiveBootstrapServers` falls back to the service's own `Kafka:BootstrapServers` (`CplmRecomputeOptionsTests`, 3/3,
RED→GREEN) — ships with the next cplm-api image. The `Selector$CloseMode` lines in the JobManager log are Kafka admin
threads orphaned by cancelled jobs, not a cause.

**Third cause, found once the job ran (plant 11:0x UTC).** The bounded source opened the historian with
`root/root`: the compose files hand every Flink container the password as `IOTDB_PASS` (what `PipelineConfig` reads),
the replay job read `IOTDB_PASSWORD`. The lab's IoTDB keeps the default password, so only the plant failed
("801: Authentication failed" in `IotDbBoundedSource.run`). Fix: `CplmHistoricalReplayJob.envFirst` reads
`IOTDB_PASS` then `IOTDB_PASSWORD` (`historianCredentialsFollowTheFleetEnvNames`, RED→GREEN; suite 278 / 0 / 2 skipped);
the add-on jar is rebuilt. The plant's interim proof passed the credentials as program
arguments on a hand submission.

**Fourth cause, and the end-to-end proof (plant 12:23 UTC).** With credentials passed, the job ran and wrote nothing:
it read `root.<registry site>.cpm.<loop>` (`--site hdpe`, the UNS hierarchy site), while the historian writer stores
loops under its configured prefix `IotDb:LoopRootPrefix` = `root.site1.cpm` with SafeNode names (a leading digit
prefixed by `_`). A hand submission with `--site site1` produced `STANDARD/COMPLETE=3` manifests for run b6c924cf
(job 50d52c31): **reconstruction from the historian is proven at the plant.** Fixes: the job resolves the device from
`--iotdb-device`, else `--iotdb-root-prefix`, else `LOOP_ROOT_PREFIX`, else `root.site1.cpm`, joined with a SafeNode
mirror — never from the registry site (`historianDeviceFollowsTheWriterNotTheRegistrySite`, RED→GREEN); cplm-api passes
`--iotdb-device` = its own `IotDb:LoopRootPrefix` + `SafeNode(loop)` (`HistorianDeviceIsTheWritersPrefixPlusTheSafeNodeName`,
RED→GREEN, 4/4) — next image. Until then the jar's default prefix covers the plant.

**Closed at the plant 2026-10-03 13:19 UTC.** Patch 4 swapped (container jar `043a6456`, overlay brokers), then the
normal path — the request the workbench's Reconstruct button sends, nothing supplied by hand — for PIC10412 run
5d0d8ebf: accepted (run 4d697f22, job 50c44fb0), `STANDARD/COMPLETE=3` within 20 s.

### Release v2.6.3 add-on — what to run (CHG-036)

- Updated artifact: the host jar `/opt/AMS-open/src/flink/target/ams-flink-1.0-SNAPSHOT.jar` (replay/reconstruction only).
- Steps: `release-out/v2.6.3-20261003/flink-replay-jar-patch4/STEPS.md` — checksum, rollback copy, `cp` over the
  host jar, then the overlay line `CplmRecompute__BootstrapServers: ${KAFKA_BOOTSTRAP_INTERNAL:-kafka-1:9092,kafka-2:9092}`
  under cplm-api, `deploy.sh --prod` (recreates cplm-api), `printenv CplmRecompute__BootstrapServers` in the container,
  `sha256sum` inside the container = `043a6456…`, then RUNBOOK step H.

## CHG-037 — Evidence checksums failed on the plant UI: no SubtleCrypto over plain HTTP (2026-10-03)

**Scope:** `ams-frontend` only (`src/frontend-ob/src/components/Cpm/evidence/artifactCodec.ts`). Release v2.6.4.

**What was wrong.** The plant UI is served at `http://192.168.190.91:8090`. Browsers expose `crypto.subtle` only in a
secure context (HTTPS or localhost), so the artifact codec's checksum call threw "Cannot read properties of undefined
(reading 'digest')" for every chunk, the Explorer gate panel reported "An artifact did not verify … nothing is drawn
from bytes that failed their checksum", and no evidence chart drew at the plant. The lab runs on localhost and never
showed it.

**What changed.** `sha256Hex(bytes, subtle)` uses the native engine when the context has one and a pure-JavaScript
SHA-256 (FIPS 180-4) otherwise; `browserPorts.sha256` passes `globalThis.crypto?.subtle`. Same digest either way, so the
verification rule ("nothing is drawn from bytes that failed their checksum") is unchanged.

**Tests.** `artifactCodec.test.ts` (+2, RED→GREEN): the fallback matches the reference digests for `abc`, the empty
input and a 100 KB input compared with Node's `createHash`; the native path still matches. Frontend suite, lint and
build below. Lab browser proof with `crypto.subtle` removed from the page: Summary G11 (2 charts) and Workbench G8 (4 charts) verify and draw through the fallback. Plant proof: Ctrl+F5, open a gate on the Explorer Summary or the Evidence Workbench → the charts draw.

**Also in v2.6.4: the workbench polls while a reconstruction is pending.** The plant rebuilds a window in ~20 s, but
`GateEvidenceWorkspace` refetched the manifest once (too early) and then held it for 30 s, so the charts appeared only
on a reselect. The manifest is now polled every 10 s after an accepted reconstruction (`RECONSTRUCTION_POLL_MS`), and
the hook stops by itself once readiness is COMPLETE; the Summary gate detail already polled at 15 s.
`GateEvidenceWorkspace.test.tsx` (+1: fails without the change, passes with it; the hook coalesces manifest reads into
the batch endpoint, which the test counts). Suite 285 / 285, lint clean, build clean.

### Release v2.6.4 — what to build and run

- Updated service: `ams-frontend` (image). Nothing else; no SQL; no jar; no `.env` change. Deploys on top of v2.6.3.
- Build: `python migration/deploy/build-release.py --release v2.6.4 --skip-jar --out release-out/v2.6.4-<date>`.
- Plant: `sha256sum -c`, `gunzip -c ams-cpa-ams-frontend.tar.gz | docker load`, `deploy.sh --prod` with the usual
  exports (recreates ams-frontend only), `200` on `/`, users Ctrl+F5, then a gate's evidence charts draw.

## CHG-038 — The Short Feature job looped on expired checkpoints instead of catching up (2026-10-04)

**Scope:** `src/flink` (`CplmShortFeatureStreamJob.configureCheckpointing`), one test. Ships in release v2.6.5
(Flink image swap) together with CHG-036's cplm-api fallbacks and patch 4's replay fixes.

**What was wrong.** Three times at Marun (27 September, 3 October, 4 October) the Short job fell a few minutes behind
real time and never recovered: 32 completed checkpoints against 212 failed, 14 h behind, 1.48 M samples queued on
4 October. The job checkpointed every 3 min in exactly-once mode with a 5-minute timeout and Flink's default of zero
tolerated failures. Its six window operators (1-minute tumbling and sliding 5/1, 10/2, 15/5, 30/5, 60/5 minutes; one
sample lives in about 32 window instances in RocksDB) keep up with the live feed but cannot drain a backlog in five
minutes, so the aligned barrier waited behind the queue, the checkpoint expired, the job failed, the restore rewound
Kafka to the last good checkpoint, the backlog grew, and the next checkpoint expired too. The trigger varied (a Kafka
or TaskManager stall of a few minutes); the inability to recover was the constant. The manual remedy (cancel, reset
the group's offsets to latest, resubmit) loses the short windows of the looped period.

**What changed.** `configureCheckpointing`: tolerated checkpoint failures 1,000 (an expired checkpoint no longer fails
the job), unaligned checkpoints after a 30 s aligned attempt (the barrier overtakes the backlog; exactly-once kept),
timeout 15 min; cadence 3 min / 1 min pause and retain-on-cancel unchanged. Left alone, the job clears a backlog of
hours in well under an hour. The six other engine jobs keep their settings (thousands of completed checkpoints against
0 to 5 failed; their windows slide every 15 min).

**Tests.** `CplmShortFeatureStreamJobTest` (RED: method missing → GREEN); Flink suite below. The daily check's
section 4 (per-job checkpoint counts, Short consumer lag) and section 5 (minutes behind) are the operational proof.

### Release v2.6.5 — what to build and run

- Updated services: **`flink-jobmanager`** (image; the TaskManager uses it too) and **`cplm-api`** (image). No schema,
  no `.env`.
- Build: `python migration/deploy/build-release.py --release v2.6.5 --skip-jar --out release-out/v2.6.5-<date>` after
  `mvn package` (Docker Maven) has produced the jar.
- Plant: the bundle's VM-STEPS step 5 — `flink cancel` every job, `docker rm -f ams-flink-taskmanager ams-flink-jobmanager`,
  `deploy.sh --prod` (04b resubmits all seven), orphan-checkpoint sweep guarded by the running-jobs list; then cplm-api
  swap; proofs: `/capabilities` → one `jarSha256` on all workers, 7 RUNNING, 6 slots free, Short job checkpoints
  completing; next morning's daily check.


## CHG-039 — The Short Feature job: one sample buffer instead of six window operators; checkpoints deleted on cancel (2026-10-05)

**Scope:** `src/flink` — `CplmShortFeatureStreamJob` (graph + checkpoint cleanup), new `ShortFeatureBufferFn`,
`ShortWindowSpecs`, `ShortFeatureEmitter`; tests `ShortWindowParityTest`, `ShortWindowBacklogBench` (measurement),
`CplmShortFeatureStreamJobTest`. `migration/daily-check.sh` + `MARUN-DAILY-CHECK.md` §1. Ships in release v2.6.6
(Flink image swap). No schema, no topic, no cplm-api change; the output records are byte-identical.

**What was wrong.** Marun daily check 2026-10-05 05:56 UTC: 3 GB free on the shared disk, the Short job 1.46 M samples
(~14 h) behind with 18 failed checkpoints, no short features for 10 min. Two defects in the Short job:
1. *Cost.* Six `WindowOperator`s (1m tumbling; sliding 5/1, 10/2, 15/5, 30/5, 60/5 min) each kept their own copy of
   every member, so one sample was stored **32 times** (1 + 5 + 5 + 3 + 6 + 12) in RocksDB and every firing re-read its
   whole window. Live it kept up; after any pause it drained a backlog at ~22 samples/s per core, under back-pressure
   its unaligned checkpoints carried the queued data, and CHG-038's tolerance only stopped the restart loop — it could
   not make catching up cheap.
2. *Leak.* The job set `RETAIN_ON_CANCELLATION`, overriding the cluster's `DELETE_ON_CANCELLATION` (chosen on
   2026-10-02 precisely because retained trees filled this disk). Every cancel or redeploy of the Short job left its
   checkpoint tree in MinIO: the 2026-10-05 recovery cancel left **4.1 GB** (checkpoints 4.8 GB → 0.7 GB after the sweep).

**What changed.**
- `ShortFeatureBufferFn` (one `KeyedProcessFunction` per loop) fires all six kinds from one buffer with Flink's exact
  window contract (`ShortWindowSpecs`): fire when the watermark reaches `end - 1` if the window has members; fire again
  for every member arriving within its allowed lateness; drop a sample late for every window it falls in; members in
  arrival order. Same kinds, sizes, slides and lateness; cplm-api's window contract is unchanged.
- State layout, chosen so a sample costs O(1) to write: the sample is stored once under its arrival sequence
  (`MapState<seq, sample>`); a per-minute index (`MapState<minute, long[] seqs>`) turns a window into a run of minutes
  (every window starts and ends on a whole minute); a firing reads only the minutes of the largest window it fires;
  eviction deletes whole minutes once the last window that can hold them is cleaned. Every firing and eviction time is
  a minute boundary − 1 ms, so ONE chained event-time timer per loop (re-armed each minute while anything is buffered)
  replaces per-sample timers. Per sample: 1 sample write + 1 small index write + at most 1 timer, against 32 list
  appends + 64 timer registrations before.
- `ShortFeatureEmitter`: the per-window maths and evidence side output, shared verbatim with the old window function.
- **State backend (decided 2026-10-05):** the Short job sets `HashMapStateBackend` itself
  (`configureStateBackend`); every other job keeps the cluster's RocksDB. Checkpoint storage (MinIO) is unchanged.
- **TaskManager memory:** `taskmanager.memory.process.size` 2560m → **3584m** (plant overlay and lab compose): task heap
  640 → ~1,100 MB for the ~250 MB heap buffer, managed 717 → 1,086 MB (RocksDB 45 → 68 MB per slot for the other jobs).
  The host has 62 GiB with ~10 GiB available.
- Checkpoints: `DELETE_ON_CANCELLATION` (cadence, timeout, tolerance, unaligned from CHG-038 unchanged).
- Daily check: a `checkpoints N MB` line (WARN > 1.5 GB, ACT > 3 GB); the short-features line no longer prints
  "newest window - UTC, -1 min behind" when there are no rows.

**How the layout was chosen (lab 2026-10-05, measured, not guessed).** Three cuts ran on the lab under the full-plant
simulator (161 loops, ~215 samples/s):
1. one flat `MapState<seq, sample>` read whole and scanned for eviction on every timer: fine at the plant's density,
   but at ~5,000 buffered samples per loop it fell to **16 samples/s** after a TaskManager restart (stuck at watermark);
2. one-minute `MapState<minute, List>` buckets: **153 samples/s**, thread dumps 8/8 inside `RocksDB.put` — every sample
   re-wrote its whole minute (60–80 heavy samples);
3. the final layout above. Thread dumps then put the remaining cost in reads (`RocksDB.get` + POJO decode of the 1.1
   tuple with its five-role map): each sample is decoded ~20× over its life (5m/10m re-read 10 min every minute, 60m reads
   an hour every 5 min) — the old graph paid the same reads plus 32× the writes. A heap cache of decoded samples would
   remove most reads but needs ~150–200 MB of the ~640 MB task heap the seven plant jobs share: **not done**; recorded in
   `prod_decision.md` §7 as the next lever if a larger plant needs it.

**Tests.**
- `ShortWindowParityTest` runs the v2.6.5 six-operator graph and the new operator on one scripted stream (3 loops,
  150 min, jitter, local disorder, late samples in every lateness band inside and beyond 30 s / 60 s / 90 s / 2 / 3 min,
  duplicates, a loop silent 45 min, a 10-min watermark jump with the stalled samples draining late, evidence ALL):
  15,749 records, identical as a multiset, on the heap **and** the RocksDB backend; plus window assignment checked
  against Flink's own `SlidingEventTimeWindows` for 12,000 timestamps. Mutation checks: disabling late re-firing
  (15,749 vs 13,683) and evicting 5 min early (15,749 vs 15,230) both fail it.
- Flink suite: 283 run, 0 failures, 2 skipped (as before).
- `ShortWindowBacklogBench` (144 loops, 30-min backlog queued, RocksDB, parallelism 1, evidence off; `-Dshort.bench.real=true`
  uses the lab's real 1.1 tuple from `src/test/resources/cplm/real-loop-sample.json` with a resolved profile):

  | 30-min backlog, plant rate (51,840 samples) | v2.6.5 six windows | CHG-039 buffer |
  |---|---|---|
  | real 1.1 tuples | **22 samples/s** (13,416 done in the 10-min cap), checkpoint 43.4 MB and growing | **648 samples/s** (all in 80 s), checkpoint 13.9 MB — **~30×** |
  | light synthetic tuples | 130 samples/s, checkpoint 31.3 MB | 3,308 samples/s, checkpoint 2.7 MB |
  | 1 s feed, 90-min backlog (777,600, light) | not run (hours) | 1,705 samples/s |

  This matches the plant: 22/s × 4 subtasks ≈ 88/s of capacity against a 29/s feed keeps up live but drains a backlog
  at ~60/s (1.46 M ≈ 7 h, growing meanwhile).
- **The plant's RocksDB memory is the second bottleneck (found 2026-10-05, measured).** Marun/lab TaskManager: 717 MB
  managed memory over 16 slots = ~45 MB of RocksDB memory per slot; there `RocksDB.put` stalls (thread dumps 26/33).
  `ShortWindowBacklogBench -Dshort.bench.managedMb=N`, real tuples, 90-min buffer, one core:

  | RocksDB memory per slot | 45 MB (Marun today) | 72 MB | 128 MB | heap state (`HashMapStateBackend`) |
  |---|---|---|---|---|
  | CHG-039 operator | 47 samples/s | 127 | 208 | **804** (full snapshot 116 MB; ~250 MB live heap) |

  On RocksDB at Marun's 45 MB per slot the new operator would still take ~2 h for a 1.46 M backlog; on the heap, at
  ~800/s per core × 4, about 8 min. Hence the heap decision above. Marun read-only diagnosis the same day (v2.6.5 job):
  source 100 % back-pressured again, Short state **596.6 MB**, a checkpoint takes **553 s** against a 3-min interval,
  RocksDB working dir 3.6 GB, disk 5.2 GB free; no active swapping (si/so 0; swap held by Instrumental's sqlservr).
- Lab, same TaskManager and feed (overloaded lab TM: 14 jobs, RocksDB writes throttled): v2.6.5 job **7 samples/s**
  (its 60m operator 100 % busy), CHG-039 82–94 samples/s.

**End-to-end on the lab (final build, jar `b432802ffcd25622`, heap state).** Lab TaskManager recreated with 3584m
(taskHeap 1,101 MB). Short job submitted with the supervisor's arguments at parallelism 3 (the free slots); OT
simulator, 30 HDPE loops through mosquitto → ingestion-service → `traverse.cpa.loop.samples.v1` (~37 samples/s, buffer
~140,000 samples at 60 min — Marun-like). Readings 11:28–12:06 UTC: window operator busy 0–30 ms/s while keeping up;
all six kinds written by cplm-api, newest window ~3 min behind real time (out-of-orderness + exactly-once commit, as
before); checkpoints 0 failed, growing with the buffer (79 MB at 38 min); heap 540–770 MB of 1,230 with no old-generation
GC. At 11:36 a lab ZooKeeper suspension suspended all 16 jobs: the Short job restored from its heap checkpoint and
resumed producing windows (restore proof). Near-full buffer (55 of 60 min, 12:18–12:23): busy 0 ms/s, windows ~2 min
behind, checkpoint 111–118 MB (bench predicted ~116 MB), heap 647–843 of 1,230 MB, no old-generation GC. A second
restore ~12:12 (while the PC wrote the bundle image) recovered by itself; its cause was not verified.

### Release v2.6.6 — what to build and run

- Updated services: **`flink-jobmanager`** (image `ams-flink`; the TaskManager uses it too) and the **TaskManager memory**
  (`migration/deploy/docker-compose.marun.yml`: process 3584m; applied when step 5 recreates the TaskManager). Source
  archive: that overlay, `migration/daily-check.sh`, `MARUN-DAILY-CHECK.md`. No schema, no topic, no `.env`, no cplm-api /
  frontend change. Check before deploying: `free -g` shows ≥ 2 GiB available beyond the +1 GiB the TaskManager takes.
- Build: `mvn package` (Docker Maven) → `python migration/deploy/build-release.py --release v2.6.6 --skip-jar
  --out release-out/v2.6.6-<date>`.
- Plant (VM-STEPS step 4a + step 5, same as v2.6.5): extract `src-<commit>.tar.gz` over `/opt/AMS-open`; load the
  `ams-flink` image; `flink cancel` every job; `docker rm -f ams-flink-taskmanager ams-flink-jobmanager`;
  `deploy.sh --prod` (04b resubmits all seven); then the orphan-checkpoint sweep guarded by the running-jobs list —
  it must also remove the v2.6.5 Short job's tree, which that version keeps on cancel.
- Proofs: `/capabilities` → one `jarSha256` on all workers; 7 RUNNING, 6 slots free; the Short job's graph shows
  `cplm-short-windows` and `/checkpoints/config` → `delete_on_cancellation: true`; within the hour all six short kinds
  in `analytics.cplm_short_feature_results`; next morning's daily check: `checkpoints` under 1.5 GB, Short lag under
  50,000, short features minutes (not hours) behind.
- Rollback: load the `ams-flink:pre-v2.6.6` image tag and repeat step 5 (output format unchanged, nothing to migrate).

## CHG-040 — SME review #1-#2: Loop Performance menu organised by user task; menu keeps the loop and plant scope (2026-10-05)

**Source:** `SME_review.md` (2026-10-05), points 1 and 2. First item of the SME review batch; the batch is deployed as one
release at the end.

**Scope:** `ams-frontend` only (`src/frontend-ob`): `components/nav/{cpmTasks.ts, cpmTasks.test.ts, navItems.ts,
Sidebar.tsx}` (new; the menu and sidebar moved out of `App.tsx`, 991 → 833 lines), `App.tsx`, `components/CommandPalette.tsx`,
`components/Cpm/shared.tsx` (`WorkspaceHeader` gained `page`), the headers of the 13 Loop Performance pages,
`styles/app.css` (`.nav-subsection__title`). No route, service, schema or Flink change; bookmarks keep working.

**What the SME said.** (1) Navigation follows internal analysis functions: Evidence Replay, Evidence Workbench,
Investigation, Window Inspector and Calculations are separate pages whose difference is not clear; organise around the
task — find the problem, check the loop, understand the cause, record the action. (2) Opening another page from the menu
asks to select the loop again.

**Verified against the code.** Both correct. The Loop Performance group was one flat list of 13 entries in build order
(configuration pages between the analysis pages); six pages answer "why did this loop get this verdict" with nothing
saying which to use. The URL is the only selection state (`cpaHref.ts`) and every sidebar entry navigated to the bare
path, so the menu dropped `?loop=` and `?site/area/unit=`; every one of the 13 pages reads `?loop=`.

**What changed.**
- `cpmTasks.ts` is the one source of truth per page: the task (Find problems / Check a loop / Understand the cause /
  Set up) and one plain sentence of what the page answers. The sidebar renders the group under those task sub-headings
  in task order, the sentence is the entry's tooltip, and each page header shows the task as its eyebrow and the
  sentence as its copy (pages with a dynamic title — Evidence Workbench, a loop's Gate Configuration, a loop's System
  Response — show "task · page name"). Internal wording left the headers ("Gate-level forensics", "Windowing internals").
  Titles aligned with the menu labels: "Loop explorer", "Loop events", "Historical", "Calculations".
- `cpmNavHref`: a menu entry (sidebar and Ctrl+K palette) opened FROM a Loop Performance page keeps `loop`, `site`,
  `area`, `unit`. Pipeline Health and Governance (System group) and every non-CPM page stay bare.

**Deliberately not done.** The evaluated window is not carried — each page names it differently (`window` = kind on
Performance/Explorer, = END on Historical/Replay, `profile` on the Window Inspector, a run id on the Workbench); a
canonical period belongs with SME #3 (persistent loop/period header). Merging Replay / Workbench / Window Inspector into
one evidence page is deferred: too large a UI change for this release. "Record the action" has no page of its own yet:
Loop Events (acknowledge/shelve) sits under Find problems; loop-level notes are SME #23.

**Tests.** `nav/cpmTasks.test.ts` (new, 6: loop + scope carried, window not carried, bare path from/to outside Loop
Performance and to Pipeline Health, blank values dropped, every page has task + purpose). Frontend suite 291 / 291 (67
files), `tsc` clean, `npm run lint` clean (0 warnings), `npm run build` clean. **Lab browser pass 2026-10-05** (Vite 5174,
admin, FIC10301): sidebar shows the four sub-headings and all 13 tooltips; from `/cpm/explorer?loop=FIC10301&site=site1`
each of the 12 other Loop Performance entries opened with `loop=FIC10301&site=site1` (Investigation and Evidence Workbench
opened on the loop with no "pick a loop" prompt; the Workbench resolved its newest run on its own); every header shows the
task eyebrow + purpose; from `/trend` the menu opens the bare `/cpm/investigation`; 0 console errors. Dev-only note: Vite's
first-use dependency optimisation reloads the page and drops the in-memory session — log in again (not a product bug).

## CHG-041 — SME review #3: a loop context bar that stays in view (loop, service, location, period) (2026-10-05)

**Source:** `SME_review.md` point 3. **Scope:** `ams-frontend` only: `components/Cpm/context/LoopContextBar.tsx` (+ test,
new), `styles/cpm-context.css` (new, imported in `main.tsx`), one line in each of 11 pages (Explorer, Historical,
Investigation, Evidence Workbench, Replay, Window Inspector, Calculations, System Response, Loop Events, Performance,
Overview). No service, schema or Flink change; no new request (the bar reads the cached `useCpmLoops` list).

**What the SME said.** On long pages the loop and the period go out of view; a persistent header should show the
current loop, service, location and selected window.

**Verified on the lab before the change (1440×900, FIC10301).** Correct. Loop pages run 1.9–4.9 screens; after
scrolling to the bottom the loop id was nowhere on screen on Investigation, Evidence Workbench, Performance, Window
Inspector, Overview, Historical and Calculations; no page showed the loop's site › area › unit (the scope filter
said "All sites"); the window sat inside a card (Investigation) or a toolbar. The registry has no "service" field —
`displayName` + `loopType` + `criticality` is what exists (a real service description would be a new registry column).

**What changed.** One sticky row under each page header: `LOOP <id> <displayName> <type · criticality>` ·
`LOCATION site › area › unit` · `PERIOD <what this page shows>`. The period is passed by the page because "window"
differs per page: Investigation the evaluated fused window (latest / selected) with start → end; Replay the selected
24h fused window; Evidence Workbench the opened run's window in the site zone; Window Inspector the profile list or the
opened window; Historical the from → to range; Calculations "Latest results · 24h fused window" with its times; System
Response the selected response event; Explorer "Gates: latest 24h fused window · trend: last 8 h"; Performance / Overview
/ Events a label only (they hold no single window). Times always name the zone. The bar renders nothing without a loop,
says "not in the loop registry" for an unknown id, sticks flush to the scroller edge across the full width, wraps on
narrow screens, and publishes its measured height (`--cpm-context-h`) so the sticky side panels (Performance evidence
inspector, Workbench explain column, Response event list) stop 16 px below it instead of sliding under it.

**Deliberately not done (user decision 2026-10-05, Option A).** The period is shown, not carried between pages; a shared
period parameter belongs with SME #12–#13. No "service" registry field (backend + migration).

**Follow-up (user, 2026-10-05):** the bar is NOT shown on the fleet pages — Overview and Performance — where a carried
`?loop=` only highlights a row; it stays on the 9 loop pages (Explorer, Historical, Investigation, Evidence Workbench,
Replay, Window Inspector, Calculations, System Response, Loop Events filtered to a loop). Lab-checked: absent on `/cpm` and
`/cpm/performance?loop=FIC10301`, present on Explorer / Investigation / Events; 0 console errors.

**Tests.** `context/LoopContextBar.test.tsx` (new, 7: period text with range/zone, epoch + end-only, label-only and
unparseable times, location text, no loop → nothing, case-insensitive loop match with all four facts, unknown loop).
Frontend suite 68 files green, `tsc` clean, lint clean, build clean. **Lab browser pass 2026-10-05** (Vite 5174, FIC10301):
bar present with the right loop/location/period on all 11 pages; scrolled to the bottom it holds at the scroller top (62 px)
on every page, full width, horizontal overflow 0; Workbench explain column and Performance inspector hold 16 px below it;
1000 px wide it wraps to three lines and the panels' offset follows (79 px); night theme via tokens; 0 console errors.

## CHG-042 — SME review #4: the loop page opens with a summary (condition, severity, cause, evidence, data, next check) (2026-10-05)

**Source:** `SME_review.md` point 4 (+ the #6/#24 separation for the readiness banner). **Scope:** `ams-frontend` only:
`components/Cpm/explorer/summary/{LoopSummaryCard.tsx, summaryText.ts, summaryText.test.ts}` (new),
`explorer/{LoopWorkspace.tsx, SummaryTab.tsx, readinessCauses.ts}`, `cpaHref.ts` (+`investigationHref`, `historicalHref`),
`context/LoopContextBar.tsx` (shared `fmtInstant`), `styles/cpm-loop-summary.css` (new, in `main.tsx`). No request added:
the card reads the `gates/latest` row LoopWorkspace already holds (same query key).

**What the SME said.** The main loop page should show a short summary first — current condition, severity, diagnosis,
important evidence, data availability and next checking action; today they are scattered between badges, gate panels and
lower sections.

**Verified on the lab before the change (FIC10301, 1440×900).** Correct. Severity (`HIGH`) and the engine's recommendation
were in the served row but shown nowhere on the Explorer (only on Investigation); the evidence score sat at 1,155 px below
the fold; the leading hypothesis and the data facts (12,068 samples, observability flags) were not shown at all. The most
prominent element above the fold was a yellow "Degraded evidence · 2 causes" banner whose causes were configuration gaps
(no VP mapped, no peer links), not faults. B2_027PIC: newest window insufficient (93 samples), last real verdict "excluded
mode" 57 days earlier — nothing said so.

**What changed.**
- **Loop summary card** at the head of the loop workspace, above the tabs (so it heads every tab and fits the first screen:
  388–704 px of a 732 px viewport). Tone on the left border like the KPI tiles. Condition in plain words ("Oscillation
  confirmed", "Not evaluated: not enough data", "Excluded: loop not in automatic"); severity pill + loop criticality;
  leading cause with "evidence score" (tooltip: uncalibrated, not a probability — SME #20 wording); evidence seen (present
  observations, main first, supporting marked); data (samples + window, and "ended N days ago" in caution colour once the
  window is older than its own size); limitations (observability flags as what each costs, two shown + "and N more");
  next check (engine recommendation, else a state-specific fallback) with ONE primary action that goes where the check is
  done — Investigation for a finding, Window Inspector for insufficient data, Historical for excluded mode — and the
  Evidence Workbench as secondary. When the newest window has no verdict, the card names the last verdict and its age.
- **Readiness banner**: with nothing blocking it is "Configuration limits" in neutral styling, items labelled LIMIT (muted);
  blocking causes keep the alarm treatment ("Not producing verdicts", BLOCKING).
- One date format across the summary surfaces (`fmtInstant` / `fmtPeriod`, zone named).

**Deliberately not done.** Header pills (GOOD / health / diagnosis label clarity) = SME #9; trend scaling = SME #10.

**Tests.** `summary/summaryText.test.ts` (new, 12: condition wording incl. not-judged states, limitation phrases
de-duplicated, evidence order/cap/legacy, leading cause, next-check fallback, age text, primary action per state,
staleness = window size), `cpaHref.test.ts` (+2), `context/LoopContextBar.test.tsx` (+1 `fmtInstant`). Frontend suite
69 files green (one unrelated CHG-032 `EventDetail` test timed out once under full-suite load and passes on rerun and
alone), `tsc`, lint and build clean. **Lab browser pass 2026-10-05:** FIC10301 card complete above the fold, no false
stale flag; B2_027PIC shows the last verdict "Excluded … 10 Aug 01:00 GST (57 days ago)", "ended 48 days ago", primary
"Open Window Inspector ›" → `/cpm/windows?loop=B2_027PIC`; card present on the Signals tab; night theme and 1000 px
stacked layout, no horizontal overflow; 0 console errors.

## CHG-043 — SME review #5/#6: the Overview shows the operating picture; configuration limits move to Readiness (2026-10-05)

**Source:** `SME_review.md` points 5 and 6. **Scope:** **`cplm-api`** — `Data/FleetLatestSql.cs` (`SummaryByStatus`,
`StaleAfterSeconds`), `Controllers/CpmFleetController.cs` (`fleet/summary` gains an additive `statuses` block; `diagnoses`
unchanged); **`ams-frontend`** — `components/Cpm/overview/{OperatingPicture.tsx, ReadinessStrip.tsx, operatingStates.ts
(+test)}` (new), `CpmOverview.tsx`, `api/cpmApi.ts` (`CpmFleetStatuses`), `styles/cpm-loop-summary.css`. Tests:
`tests/cplm-api.Tests/FleetStatusSqlTests.cs` (new). No schema change, no migration, no new index.

**What the SME said.** (#5) The Overview gives too much space to missing positioner feedback and configured peers while the
basic operating picture is incomplete — show healthy, poor performance, excluded, stale and not evaluated; configuration
limitations can sit in a separate readiness section. (#6) "Need attention 164" beside "164 loops evaluated" mixes counts;
excluded mode, missing data and confirmed abnormal performance must not look like the same problem.

**Verified before the change (lab, 230 monitored).** Correct. The four tiles were Loops monitored 230, Need attention 164
(= every non-green verdict: 162 confirmed oscillation + 1 suspected final element + 1 excluded mode; the sub-label "164
loops evaluated" was the same number), and two configuration counts (224 without VP, 228 without peers) in caution yellow.
`SummaryByDiagnosis` counts a loop's newest real verdict of ANY age and skips loops with none: 66 loops appeared nowhere,
B2_027PIC's 57-day-old verdict counted as current; no healthy / stale / not-evaluated count existed.

**What changed.**
- cplm-api `statuses`: every monitored loop in exactly one state (they add up to `loops.monitored`) — no verdict →
  `insufficientData` (it has LIVE rows) or `noResult`; verdict window ended longer ago than the window size → `stale`
  (checked first); `EXCLUDED_*` → `excluded`; NORMAL/NONE/HEALTHY → `healthy`; CONFIRMED_/SUSPECTED_/DETECTED_/CLASSIFIED_*
  → `poor`; anything else → `unclassified` (counted, never dropped); plus `staleAfterSeconds`. Lab: poor 161, stale 3,
  insufficient data 1, no result yet 65 = 230; 20 ms (EXPLAIN ANALYZE); cached like the other fleet reads.
- Overview: an **Operating picture** panel — "230 loop(s) monitored · of 230 registered", one segmented bar (part-to-whole;
  not-evaluated hatched so it differs from excluded by pattern, not only colour) and five KPI tiles in the SME's order
  (Healthy · Poor performance · Excluded · Stale · Not evaluated) with count, share and a one-line meaning; "Show loops ›"
  opens Performance on `rows=attention` / `rows=notEvaluated` (no button where Performance has no matching filter).
  Configuration limits moved to a neutral **Readiness · Configuration limits** strip at the bottom with "Open Loop Registry ›".
  An older cplm-api without `statuses` gets a stated notice, not zeros.

**Deliberately not done.** Priority-queue ranking (#7), "100% conf" wording in the queue (#20), trend scaling (#10).

**Tests.** `FleetStatusSqlTests` (new, integration against the lab DB: every monitored loop in one state and the counts equal
a C# oracle over a plain DISTINCT ON read; a site scope sums to that site's monitored loops) + `FleetStaleAfterTests` (8
cases); fleet SQL suites 20/20. `overview/operatingStates.test.ts` (new, 5). Frontend 70 files green, lint / tsc / build
clean. **Known pre-existing failure:** `EvidenceClassSweepTests.The_transient_budget_deletes_the_oldest_live_rows_until_the_class_fits`
fails on the lab DB with or without this change (proven by stashing it) — not caused here, to be looked at separately; the
rest of cplm-api.Tests passes (235/236). **Lab browser pass 2026-10-05:** cplm-api rebuilt and restarted (`docker compose
build cplm-api && up -d --no-deps cplm-api`, healthy in 8 s); the Overview shows 0 / 161 / 0 / 3 / 66 with 70 % / 1 % / 29 %;
the two "Show loops ›" open `/cpm/performance?rows=attention` and `?rows=notEvaluated`; Readiness strip at the bottom;
panel 260 px tall (~360 px in the first cut — tiles compacted); 1000 px keeps the five tiles on one row; night theme;
0 console errors.

## CHG-044 — Responsive guards across the CPM pages (user rule, 2026-10-05)

**Source:** user rule during the SME batch — every page, container card, KPI, button and trend must be responsive.
**Scope:** `ams-frontend` only: `styles/cpm-responsive.css` (new, imported in `main.tsx`). CSS only, no component change.

**Measured on the lab before the change** (13 CPM pages, page-level horizontal overflow of `.page-content`, outermost
element past the visible content edge; Chrome's narrowest window ≈ 500 px): Performance +130 (toggle group, pagination),
Loop Explorer +108 (gate-strip panel head: kind toggle + verdict pill on one unbreakable row), Investigation +135 (fr grid
columns grown to min-content by nowrap window rows), Evidence Workbench +1,484 (an unbroken id in a key/value row; at
768 px +16 from a KPI tile value), Loop Events +465 (filter toggle group), Gate Configuration +4 (pills in a table cell).
Overview, Historical, Replay, Window Inspector, Calculations, System Response, Loop Registry: 0.

**What changed (shared rules, so every page benefits):** panel heads and their right-hand controls wrap under the title;
`.cpm-grid-2` children may shrink (`min-width: 0`); Investigation window rows use shrinkable columns and stack under
600 px; key/value values wrap long tokens (`overflow-wrap: anywhere`, label capped at 45 %); OpenBridge toggle groups and
pagination scroll inside their own box; data tables scroll inside their card under 900 px (desktop untouched); KPI tiles
shrink and wrap long single-word values.

**Lab pass 2026-10-05:** all 13 pages at 0 px page overflow at ~500, 768, 1000 and 1440 px (wide content — the Performance
matrix, tables, toggle groups — scrolls inside its own container). Frontend 70 files green, lint and build clean, 0 console
errors. **Known, deferred to SME #15:** raw machine tokens in Workbench tiles (e.g. `OSCILLATION_TUNING`) now wrap
mid-word on narrow screens instead of overflowing; #15 replaces them with plain wording.

## CHG-045 — SME review #7: the priority queue ranks by ISA-18.2-style priority and says why (2026-10-05)

**Source:** `SME_review.md` point 7. **Scope:** **`cplm-api`** — `Data/FleetPrioritySql.cs` (new: queue + shelved count),
`Controllers/CpmFleetController.cs` (`fleet/rankings?orderBy=priority`, additive row fields `priority`, `episodeOpenedAt`,
`episodeWindowCount`, `ackState` and response `shelvedCount`; the other orders unchanged); **`ams-frontend`** —
`components/Cpm/overview/{PriorityQueue.tsx, priorityReason.ts (+test)}` (new), `CpmOverview.tsx`, `api/cpmApi.ts`,
`hooks/useCpm.ts` (`useCpmLoop` no longer retries a 404), `styles/cpm-loop-summary.css`. Tests:
`tests/cplm-api.Tests/FleetPrioritySqlTests.cs` (new). No schema change, no migration, no new index.

**What the SME said.** Several loops show the same 100% confidence but very different performance (plant: FIC10401 good 97 %,
LIC10404 good 21 %). The queue needs a visible ranking reason including severity, criticality and persistence; confidence
alone does not say which loop needs action first.

**Verified before the change (lab).** Correct. The queue was `ORDER BY confidence DESC`; 162 loops share confidence 1.00,
so its top rows were alphabetical (FIC00701, FIC10301, FIC10302 …). Severity is HIGH on 164 of 165 verdicts, the registry's
criticality (12 critical / 15 high / 190 medium / 13 low) was not used, persistence (the open episode's `opened_at`,
`window_count`) was not used, the good-error bar was shown but did not order anything, and shelved loops competed for the
top six.

**Decision (user: "check what the standard is and go with that").** ISA-18.2 / EEMUA 191: priority from consequence
severity × time to respond, at most 3–4 levels, target distribution ~5 % high / 15 % medium / 80 % low; a shelved alarm is
removed from the active list and shown in a separate shelved list; acknowledged alarms stay listed, marked. Implemented as
three levels — consequence = loop criticality, urgency = finding severity (critical: HIGH/MEDIUM→High, LOW→Medium; high:
HIGH→High, MEDIUM→Medium, LOW→Low; medium: HIGH→Medium, else Low; low: Low; unset criticality = medium, unset severity =
LOW). Inside a level: worst control impact (lowest good-error share), then longest persistence (oldest open episode), then
evidence score, then loop id. Queue = current findings only (the CHG-043 "poor performance" rule), actively shelved
episodes left out and counted, an expired shelf brings the loop back.

**What changed in the UI.** Overview queue rows: priority badge (High = alarm tone, Medium = caution, Low = neutral), loop
route, condition in plain words, an "Acknowledged" marker, and a reason line ("High-criticality loop · High severity ·
persisting 10 h (1 window) · evidence score 100") beside the good-error bar (impact said once). The panel states the rule in
one line; "N shelved ›" opens Loop Events on the shelved filter when any are shelved. "Highest-confidence finding" became
"Top-priority finding" and says why the loop heads the queue; the focus panel reads "top-priority loop". A `?loop=` outside
the queue (healthy, excluded, not evaluated) now previews through a single-loop lookup made only in that case (before: "not
in the ranking"); an unknown id still says so, with one request instead of three retries.

**Lab result.** 161 queued + 0 shelved = the operating picture's 161 poor; 1 High (FIC10302, high criticality), 160 Medium,
0 Low — the lab registry is almost all "medium" and the engine rates nearly every finding HIGH severity, so ISA-18.2's "High
stays rare" holds but Low is empty: review criticality and severity at the plant (prod_decision.md). Medium loops order
worst-impact first (16 % in band before 22–23 %).

**Tests.** `FleetPrioritySqlTests` (new, integration on the lab DB: every queued row is a current finding, its level equals
the C# matrix, rows follow level → impact → persistence; queue + shelved = POOR count; shelving one episode inside a rolled-
back transaction removes it and counts it, an expired shelf brings it back) + `FleetPriorityLabelTests`; fleet SQL suites
27/27. `overview/priorityReason.test.ts` (new, 6). Frontend 71 files green, lint / tsc / build clean; cplm-api.Tests
242/243 (the pre-existing `EvidenceClassSweepTests` failure, CHG-043). **Lab browser pass 2026-10-05:** cplm-api rebuilt and
restarted; queue and finding card as above; rows 115 px (first cut ~170, impact moved beside the reason); 0 px page overflow
at 500 / 768 / 1000 / 1440; night theme; no console errors in normal use (a deliberately unknown `?loop=` logs its one 404).

## CHG-046 — SME review #8: signal quality, instrument health, control performance and diagnosis are labelled apart (2026-10-06)

**Source:** `SME_review.md` point 8. **Scope:** `ams-frontend` only: `components/Cpm/FacetPill.tsx` (+test, new),
`overview/{LoopFocus, GoodErrorBar, PriorityQueue}.tsx`, `explorer/{LoopWorkspace.tsx, summary/OperatingState.tsx}`,
`AttentionList.tsx`, `styles/cpm-loop-summary.css`. No service change.

**What the SME said.** A green GOOD badge, a green performance bar and a red confirmed diagnosis can appear together; they may
refer to different things but the labels do not say so. Separate signal quality, control performance and diagnostic condition.

**Verified before the change.** Correct. Four facts, unlabelled or colliding: the Overview focus panel's green "● GOOD" (live PV
signal quality, OPC/NE107) with a green-tinted PV pill; the queue / attention-list bar "good 22%" / "good error 22%" (share of
the evaluated window in the good-error band) — the same word as the signal's GOOD; the Explorer header's red "CONFIRMED
OSCILLATION" (the verdict) with no caption; "HEALTH NOT CONFIGURED" (Instrumental transmitter health). The focus panel's OP pill
was permanently caution-yellow (it matched the OP pen colour) — an alert colour used as a pen identity (ISA-101).

**What changed.** One `FacetPill` — a fixed caption + the toned value — for the four facets everywhere they appear:
**Signal quality** (Good / Uncertain / Bad / Maintenance / Out of service, NE107), **Instrument health** (OK / Limited / Fault /
Not configured), **Diagnosis** (the plain condition wording of the loop summary), and **Control performance**, which is the bar,
now "N% in band" with the facet tooltip (never "good N%"). Overview focus panel: PV / SP / OP / MODE value pills neutral, signal
quality its own captioned pill. Explorer header: Instrument health + Diagnosis captioned; operating-state line: Signal quality.
Queue rows: the condition is the Diagnosis facet.

**Found during the lab pass and fixed (same facet):** the focus panel said "Signal quality · Good" for a value last received 16 h
earlier (the lab simulators had stopped overnight). Signal quality is now judged as of now: a value older than 10 min (two of the
feed's 300 s heartbeats — the Explorer tiles' existing threshold) shows its age, and a stalled "Good" becomes **"Uncertain · last
value 16 h ago"** in caution tone (OPC UA: Uncertain, last usable value). A stalled Bad stays Bad, with its age.

**Tests.** `FacetPill.test.tsx` (new, 7: caption always present, each facet's caption, quality and health wording, fresh vs
stalled quality). Frontend 72 files green, lint / tsc / build clean. **Lab browser pass 2026-10-06** (Docker restarted after the
overnight stop): Overview focus "SIGNAL QUALITY Uncertain · last value 16 h ago" (warn), neutral value pills, queue rows
"DIAGNOSIS Oscillation confirmed" and "22% in band"; Explorer header "INSTRUMENT HEALTH Not configured" (muted) and "DIAGNOSIS
Oscillation confirmed" (bad), operating-state line Signal quality; 0 px page overflow on Overview / Explorer / Performance at
500 / 768 / 1000 / 1440; night theme; 0 console errors.

## CHG-047 — SME review #9/#10: trends get named PV and OP axes with units, the band explained, and a Fit / Engineering-range scale (2026-10-06)

**Source:** `SME_review.md` points 9 and 10. **Scope:** **`ams-frontend`** — `components/Cpm/trend/{SignalTrend.tsx,
trendOption.ts (+test)}` (new, shared by the Overview focus panel, the Explorer operating state and the Investigation
evidence chart, replacing three copies), `historical/chartOption.ts` (+test updated), `replay/ReplayChart.tsx`,
`CpmHistorical.tsx`, `CpmReplay.tsx`, `AddLoopWizard.tsx`, `csvImport.ts` (+`csvImport.unit.test.ts`), `api/cpmApi.ts`,
`styles/cpm-loop-summary.css`; **`cplm-api`** — `CpmEngineeringRange.PvUnit`, `CpmLoopRegistryReads.ReadRange`,
`CpmLoopRegistryService.Bulk.cs` (`HasRange`, `SerializeRange`, `EngineeringMerge`); tests `EngineeringUnitTests.cs` (new).
**No schema change, no migration** (`engineering` is a jsonb column: `pvUnit` is one more optional key). The Flink
`cplm.loop.engineering` broadcast is unchanged (numbers only).

**What the SME said.** (#9) FIC10401 shows a confirmed oscillation but its trend looks flat: PV ≈ 800 on a wide scale
with OP ≈ 29 at the bottom — PV/SP need a useful scale and OP a separate percentage scale. (#10) Loops whose PV and OP
share a magnitude look reasonable on one axis though their units differ; every axis needs units and clear signal
assignment; the shaded envelope needs explaining.

**Verified before the change.** Correct. The Overview focus trend, the Explorer 8 h trend and the Investigation evidence
chart drew PV, SP, OP (and VP) and the band on ONE unnamed value axis. Historical and Replay already split PV/SP from
OP/VP but named the axes with the placeholder "EU" and "pp". The band had no legend entry or explanation. No real unit
existed anywhere: the registry's engineering block had ranges only, and none of the 1,080 lab assets of the loops' signals
carried `engineering_unit`.

**What changed.**
- Shared trend: left axis **"PV / SP (<unit>)"**, right axis **"OP (%)"** / **"OP / VP (%)"**, each named and drawn in its
  pen colour; time axis with readable day boundaries ("5 Oct", not "5"); legend under the chart with **"PV min–max per
  point"**; a caption explaining the band; tooltips with units ("PV: 801 kg/h · OP: 29.4 %").
- **Scale switch (DCS / PI Vision practice — user decision 2026-10-06):** **Fit to data** (default: autorange, shows the
  shape) | **Engineering range** (the registered PV range and OP range, OP falling back to 0–100 %: shows where the loop
  sits in its span); the range option is disabled, with its reason, when no PV range is registered.
- A stalled feed (buckets with no values) shows "No signal values in this trend range" instead of an empty frame.
- **PV unit (Part B):** the Add-Loop wizard has a "PV unit" field beside the ranges (shown on Review); the bulk CSV has an
  optional `pv_unit` column; cplm-api stores, returns and serialises it (trimmed, at most 24 characters); **a ranges-only
  re-import keeps a registered unit** (`EngineeringMerge`). Until a loop has one, every axis reads "(unit not set)" —
  never a fake "EU". Historical and Replay use it too; their "pp" axis is now "OP / VP (%)"; Historical's lanes moved
  down 12–24 px and its grids gained right margin so the named axes do not clip or overprint.

**Tests.** Frontend: `trend/trendOption.test.ts` (new, 10: axis assignment and names, pen-coloured axes, band legend,
VP on the OP axis, tooltip units, fit / range / fallbacks, "unit not set", stalled feed), `csvImport.unit.test.ts` (new,
3), `historical/chartOption.test.ts` updated to the new axis names. 74 files green; lint / tsc / build clean. cplm-api:
`EngineeringUnitTests` (3 unit) + `EngineeringMergeSqlTests` (3 on the lab Postgres, evaluating the real merge
expression); full suite **249 / 249** — the `EvidenceClassSweepTests` failure noted in CHG-043/045 did not reproduce this
run (it depends on the lab data's state; still worth a look). **Lab pass 2026-10-06:** cplm-api rebuilt and restarted;
FIC10401 edited in the wizard with PV unit `kg/h` (Review: "PV 0–2500 kg/h · OP 0–100"; API and DB return `pvUnit`);
Investigation chart: "PV / SP (kg/h)" 73–79 left, "OP (%)" 29–35 right, the oscillation visible in both; Engineering
range: PV 0–2500 kg/h, OP 0–100 % (PV sits at ~3 % of its registered span — worth checking that range with the plant);
Overview and Explorer (lab feed stalled 17 h) show the no-values state; Historical and Replay show the unit; 0 px page
overflow on all five pages at 500 / 768 / 1440; night theme; 0 console errors. Lab data note: FIC10401 now carries
`pvUnit: "kg/h"` in the lab registry.

### CHG-047 follow-up — stored-XSS fix for the PV unit (2026-10-06, automated security review)

The PV unit is user-entered (wizard / CSV) and was concatenated into the ECharts **tooltip HTML** of the shared trend,
Historical and Replay: a unit like `<img src=x onerror=…>` would have run in every viewer's browser. Fixed on both sides:
- **cplm-api** `Validate` (both the single and the bulk path): `engineering.pvUnit` must match the allowlist
  `^[\p{L}\p{N} °%/.\-·²³µ()^*]{1,24}$` → 422 `REGISTRY_VALIDATION` (single) / per-row `REGISTRY_VALIDATION` (bulk).
- **frontend** `utils/escapeHtml.ts` (new): the unit (and Historical's overlay unit) is HTML-escaped in all three tooltip
  builders; axis names are canvas text and unaffected. The wizard and the CSV import apply the same allowlist and say why.
- Tests: `EngineeringUnitTests` (+17 allowlist cases), `escapeHtml.test.ts` (new), a hostile-unit tooltip test and a CSV
  row-problem test. Frontend 75 files green; cplm-api 266 / 266. **Lab proof:** `POST /loops/activate` with
  `pvUnit:"<img src=x onerror=alert(1)>"` → 422 with the allowlist message; `POST /loops/bulk-activate` → row failed
  `REGISTRY_VALIDATION`, 0 activated; the probe loop does not exist (404).

## CHG-048 — SME review #11: the Loop Explorer trend gets periods (presets, ‹ / ›, custom, Live) and carries them to Historical (2026-10-06)

**Source:** `SME_review.md` point 11. **Scope:** `ams-frontend` only: `components/Cpm/trend/{TimeRangeBar.tsx,
useTrendRange.ts, trendPeriod.ts (+test)}` (new), `historical/{timeRange.ts, RangeToolbar.tsx}` (the period row moved
into `TimeRangeBar`), `CpmHistorical.tsx`, `explorer/summary/{OperatingState.tsx, LoopSummaryCard.tsx}`, `CpmExplorer.tsx`,
`cpaHref.ts` (`historicalHref` takes a period), `nav/cpmTasks.ts` (+test), `styles/cpm-loop-summary.css`. No service change.

**What the SME said.** The Explorer has a rolling 8 h trend but older data is not convenient to reach from the same view; add
time presets, custom dates and previous/next period controls; opening Historical should carry the same loop and period.

**Verified before the change.** Correct. The Explorer trend was a fixed rolling 8 h with no controls; the summary card's
Historical link carried the loop only; the menu carried loop and scope, never a period. Historical already had presets,
‹ / ›, Now and custom From / To — inside its own toolbar, unusable elsewhere.

**What changed.**
- **One shared period bar** (`TimeRangeBar`) for Historical and the Explorer: presets as one segmented group + Custom,
  ‹ / › one span, Now (Historical) or Live (Explorer), the custom pair applied on Apply with a stated error for a missing
  or backwards pair. (Historical's "Custom" segment now actually opens the date fields — before, clicking it did nothing
  until the range already was custom.)
- **Explorer trend:** `8h` = LIVE (no `from` / `to` in the URL, rolling and refreshing as before); 24h / 7d / 30d, ‹ / › and
  a custom pair pin an absolute period in the URL as `?from=&to=` — the same names and meaning as Historical. The bar and
  the trend line say "live" or "fixed period"; polling only while live; the operating-state tiles' trend fallback (the
  newest bucket) only while live, so a past period is never shown as the loop's current value.
- **"Open in Historical ›"** on the bar (and the summary card's Historical action) carries the loop and the period; a live
  view is handed over as its absolute 8 h at the moment of the click.
- **Menu carry:** `from` / `to` travel between the Explorer and Historical only (the two pages that read them identically);
  a live Explorer hands Historical its absolute 8 h. Every other page still gets loop + scope only.
- The sticky context bar's period reads "trend: last 8 h" or the pinned range.

**Tests.** `trend/trendPeriod.test.ts` (new, 3), `nav/cpmTasks.test.ts` (+3: pinned period carried Explorer ⇄ Historical,
live 8 h made absolute, never carried to Replay). Frontend 76 files green, lint / tsc / build clean. **Lab browser pass
2026-10-06** (lab feed stalled since 5 Oct, so live 8 h is empty): FIC10401 Explorer shows 8h · live and the no-values state;
24h pins `from/to` and shows 5 Oct's data on both axes, context bar "trend: Oct 05, 10:41 AM → Oct 06, 10:41 AM"; Open in
Historical → `/cpm/historical?loop=FIC10401&from=…&to=…` with the same range; menu Historical → Explorer keeps the period
("fixed period"); Live → `?loop=FIC10401`; menu live Explorer → Historical gets the absolute last 8 h; Custom: a backwards pair
says "\"To\" must be after \"From\".", 12:00–17:00 on 5 Oct pins and plots; 0 px page overflow at 500 / 768 / 1440 on Explorer
and Historical (the bar stacks on a phone); night theme; 0 console errors.

## CHG-067 — SME review #12: the evaluated window is visible on the trend; the diagnosis opens it and compares it with now (2026-10-06)

> Renumbered from CHG-049 at the 7 Oct 2026 merge: two sessions had taken CHG-049 within four minutes of each other, and the
> evidence-storage fix (CHG-049 below, 107 references across code, ops and the manifest flag `chg049-evidence`) keeps the number.
> This feature's commits (8fe16de2 and follow-ups) still say CHG-049 in their messages; the code comments now read CHG-067.

**Source:** `SME_review.md` point 12. **Scope:** `ams-frontend` only: `components/Cpm/trend/{evaluatedWindow.ts (+test),
trendOption.ts (+tests), SignalTrend.tsx, TimeRangeBar.tsx, useTrendRange.ts}`, `explorer/summary/LoopTrendPanel.tsx` (new —
the trend section moved out of `OperatingState.tsx`), `explorer/{LoopWorkspace.tsx, SummaryTab.tsx, summary/LoopSummaryCard.tsx}`,
`styles/cpm-loop-summary.css`. No service change; the gate row is the one LoopWorkspace already reads (same query key).

**What the SME said.** The live trend and the evaluated evidence are different time ranges — make that more visible; clicking
the diagnosis should open the exact evaluated period and allow comparing it with the current condition.

**Verified before the change.** Correct. Only caption text told the two apart ("rolling 8 h, not an evaluated window" /
"Evaluated 24h window · ending …"); nothing on the chart showed where the evaluated window lay. On the lab they did not even
overlap (trend = today, verdict = 4–5 Oct) and nothing said so. The diagnosis was not clickable; no view compared then and now.

**What changed.**
- **The evaluated window on the trend:** drawn as a labelled, dashed band ("Evaluated 24h window · Oscillation confirmed")
  wherever it overlaps the plotted range (the x axis now spans the whole requested range). When it lies outside, a line says
  so — "Evaluated 24h window · 4 Oct 16:15 → 5 Oct 16:15 GST is outside this trend range — the diagnosis is about that window,
  not this one." — with **Show evaluated period ›**; when it partly overlaps, **Show only that window ›**.
- **The diagnosis opens its period** from three places: the header **Diagnosis** pill (now a button), the summary card's
  **Show on trend ›** (Data row), the gate strip's **Show this window on the trend ›**. Each pins the trend to exactly the
  window (`from` / `to`, CHG-048), turns the comparison on, selects the Summary tab and scrolls the trend into view.
- **Compare with now:** while the trend IS the evaluated window (the bar says "evaluated window"; a caption "Evaluated window
  (diagnosis)"), a toggle adds a second trend **"Now · live 8 h"** under it — both on ONE y-scale (union of both, padded 5 %
  and snapped to a clean step: 72–80 kg/h, 20–40 %), so a swing reads the same size in both. The live trend is fetched only
  while the comparison is on. Choosing any other period leaves the comparison. An empty trend's message now names which trend
  is empty; the custom From / To pair stays closed for the evaluated window (an app-chosen, non-preset range).

**Tests.** `trend/evaluatedWindow.test.ts` (new, 6: window parsing, overlap, exact-window match, shared bounds snapped,
empty axes, `pinEvaluated`), `trend/trendOption.test.ts` (+2: band + x range; shared bounds vs engineering range). Frontend 77
files green, lint / tsc / build clean. **Lab pass 2026-10-06** (FIC10401): live trend → outside-range line + Show evaluated
period; header Diagnosis click → `from=2026-10-04T12:15Z&to=2026-10-05T12:15Z&compare=1`, trend scrolled into view, band
labelled, context bar "trend: Oct 04, 04:15 PM → Oct 05, 04:15 PM"; with the lab OT simulator restarted (it had stopped
with Docker overnight) the "Now · live 8 h" trend draws the fresh samples (PV ≈ 77 kg/h, OP ≈ 33 %) on the shared scale;
0 px page overflow at 500 / 768 / 1440; night theme; 0 console errors. **Lab note:** `scripts/start-ot-loop-soak.ps1` fails
when more than one ingestion data source is active (its connection-test URL joins all ids → 404); the simulator was started
directly with the script's arguments (pid in `%TEMP%\ot-soak-sim.pid`) — script fix not in this batch.

## CHG-050 — SME review #13: the evidence pages lead with the conclusion; the detail collapses; no scroll inside the scroll (2026-10-06)

**Source:** `SME_review.md` point 13. **Scope:** `ams-frontend` only: new `components/Cpm/{CollapsibleSection.tsx,
ConclusionStrip.tsx, SelectionSummary.tsx}` and `styles/cpm-evidence-layout.css` (imported in `main.tsx`);
`evidence/{GateEvidenceWorkspace.tsx, ExplainPanel.tsx, EvidenceHeaderStrip.tsx}` (+ the two tests), `CpmInvestigation.tsx`,
`investigation/ReasoningChain.tsx`; `styles/app.css` (one shell rule, below). No service change.

**What the SME said.** The evidence pages are long; the conclusion gets lost under pickers and detail, and the explain column
scrolls inside the page.

**Verified before the change.** Correct (1440 × 900, FIC10401). Evidence Workbench was 4.3 screens; the verdict began at
785 px, below the first screen (which was pickers, title and facts); the Explain column scrolled on its own (605 of 2,199 px
visible). Investigation was 5.5 screens; the fleet "Analysis cases" chips came before the conclusion (545 px); the reasoning
chain and hypotheses took 1,490 px. Evidence Replay (2.2 screens) was fine and is unchanged.

**What changed.**
- **Pickers fold to one line** once something is selected — "Showing FIC10401 · 24h — fused verdict · ends … · Change ▾"
  (Workbench: scope / loop / window kind / evaluated window / jump to date; Investigation: plant scope + case chips + loop /
  mode / profile / window). With nothing selected the pickers are simply open.
- **The conclusion stays in view:** after the verdict card (Workbench) or the Final conclusion card (Investigation) scrolls up
  out of sight, a one-line strip docks under the loop context bar — verdict pill, the sentence / next-best action (ellipsised;
  hidden on a phone), **Back to conclusion ↑**. It takes no layout height, so showing it never moves the page.
- **Detail collapses behind a one-line summary** (OpenBridge accordion item on a CPM surface; the summary shows while closed):
  Workbench — *Evidence for G15 · Decision* (open), *Signal context* (closed, now after the evidence); Explain — *Why this
  result* first and open, then *What this gate asks / Method / Parameters used / Configuration / Identity*, closed.
  Investigation — *Reasoning chain* ("Eligibility → Evidence → Fusion · reason code …") and *Hypothesis comparison* ("Leading:
  Oscillation — tuning · NOT APPLICABLE"), closed; the investigation note is its own card. Closed content is not rendered.
  Each open / closed choice is remembered per section in the browser (`localStorage` `ams-cpm-section:<id>`).
- **No scroll inside the scroll:** the Explain column flows with the page. The gate definition left the Workbench header — it is
  Explain › *What this gate asks*.
- **Shell fix found by the 390 px check:** grid items default to `min-width: auto`, so the top bar widened the app's main
  column to 472 px on a phone and every page was clipped on the right. `.app-root > * { min-width: 0 }` — all pages now fit;
  the top bar itself is still crowded at 390 px (pre-existing, not in this change). At ≤ 600 px the gate tiers wrap their
  chips and long machine tokens break inside evidence sections.
- `obc-accordion-card` was tried first and rejected: its shadow wrapper is fixed at 320 px and shows a description only in
  its "large" size, so it cannot span a column. `obc-accordion-item` is full width.

**Tests.** `ExplainPanel.test.tsx` (section order: reason first; closed sections open on demand), `GateEvidenceWorkspace.test.tsx`
(identity behind its section, pickers behind *Change*). Frontend 77 files / 363 tests green; lint / tsc / build clean.
**Lab pass 2026-10-06** (FIC10401): Workbench 4.3 → **2.23 screens**, the verdict card whole on the first screen (530 → 763 px);
Investigation 5.5 → **2.64 screens**, the conclusion is the first card (332 px); the strip appears only after scrolling past
the conclusion and docks exactly under the context bar; Back to conclusion returns; 0 nested scrollers; open / closed
remembered across navigation; 0 px page overflow at 1440 / 1000 / 768 / 390 (tables scroll in their own wrappers); night
theme; 0 console errors.

## CHG-051 — SME review #14 + #15: engineering language instead of engine codes; readable precision (2026-10-06)

**Source:** `SME_review.md` points 14 and 15 (approved together). **Scope:** `ams-frontend` only. New:
`components/Cpm/{vocabulary.ts (+test), CodeLabel.tsx}`, `evidence/views/{engineTrace.tsx (+test)}`. Changed: ~45 display
sites across Overview, Performance, Events, Explorer, Historical, Investigation, Workbench, Replay, Window Inspector,
Calculations, System Response, Gate Configuration, Governance and Pipeline; `api/cpm/verdict.ts` (stiction label);
`evidence/format.ts`, `investigation/keyFacts.ts`, `shared.tsx` (`fmtDuration` below 1 s); `styles/{cpm-evidence-layout,
cpm-responsive}.css`. No service, schema or engine change.

**What the SME said.** #14: internal wording is exposed — ARGMAX_RANKED, qualified_support, disqualifier codes, long machine
explanation strings; use engineering language, keep raw identifiers under advanced information. #15: unnecessary precision —
scores with many decimals, support duration in milliseconds; round sensibly, readable time units.

**Verified before the change (whole application).** Correct. A lab scan of the visible text of every route (three loops: a
confirmed oscillation, a suspected valve problem, insufficient data; collapsed sections opened) plus every code value in
`analytics.cplm_gate_latest` found, among others: on the Workbench `ARGMAX_RANKED`, `qualified_support 86400000 ms`,
`EVIDENCE_SCORE_UNCALIBRATED`, verdict tiles `OSCILLATION_TUNI/NG` broken mid-word, the `explanations` string
`OSCILLATION=G5=PASS,period=NO_VALID_CYCLE;…` and the fusion reason `selected_family=oscillation, family_score=1.000,
weighted=0.351, G14_cap=0.89…`, scores like `0.3142214703210277`; on Investigation "Machine reason
`stiction:NO_SHAPE_EVIDENCE`", disqualifier pills, method ids `XCORR_ASYMMETRY_V1`, "LEGACY FLAG", `2700.00s`; on the Explorer
`FAST_SELF_REG`, `OP_TO_VALVE` and breadcrumbs `section_600 › u6002_pellet_homogenization_ii_silo_4_5`; the Overview queue
`section_100`; Gate Configuration `FLOW_FAST_SELF_REG`, `ACTIVE_VERIFIED`; System Response `CANDIDATE_MODEL`; Pipeline
`18804ms`; and diagnoses shouted in capitals everywhere. Root cause: no vocabulary — ~55 places did `code.replace(/_/g, ' ')`
on their own and ten small label maps each covered a corner. (The non-CPM routes redirect to the CPM Overview in this build.)

**What changed.**
- **One vocabulary** (`vocabulary.ts`): statuses, reasons / flags, disqualifiers ("Stiction ruled out: no stiction-shaped
  cycles"), hypotheses, observations, case / condition / availability, model and bundle lifecycle, dynamics, profiles, command
  path, method ids ("Autocorrelation (oscillation)"); diagnoses read "Oscillation confirmed", "Valve nonlinearity (stiction)
  suspected". Health words follow NAMUR NE107. An unknown code is humanised in sentence case (acronyms and gate ids kept),
  never hidden. Location slugs read "HDPE › Section 600 › U6002 pellet homogenization II silo 4/5".
- **One way to show a code** (`<CodeLabel>`): the label, the raw code on hover. Every former `replace(/_/g, ' ')` site uses it
  or the vocabulary functions.
- **Machine strings made readable:** G15 decision → Leading cause / Case / Open condition / Availability / Qualified support
  "24 h", hypotheses "ranked by evidence score — the highest leads; scores do not add up", the `explanations` string as a
  table (symptom · gate · result · note). Investigation: Severity / Selected family / Reason in words; the Reason row is hidden
  when it only repeats a disqualifier. G14 "Valve confirmation" with labelled fields. Not-evaluated gates: "Not evaluated:
  the engine looked and declined — Reason: no clean oscillation cycle."
- **Advanced information kept:** the exact codes and engine strings sit in a closed "Advanced — engine trace (raw codes)"
  disclosure on the G15 view and the Investigation conclusion card; every label carries its raw code on hover; Explain ›
  Parameters keeps the raw value on hover and counts composite engine records ("6 entries — read them in the evidence view").
- **Precision (#15):** scores and ratios 2 decimals, percentages 1, embedded long decimals 3; durations as s / min / h
  (`2700.00s` → "45 min", `86400000 ms` → "24 h", `18804ms` → "19 s"; under 1 s stays in ms). The exact values stay in the
  artifacts and the engine trace.
- **Phone width (found by the 390 px check):** long labels in key-value pills wrap; the Explorer period stepper and the
  Performance segmented toggle no longer run off the screen.

**Tests.** `vocabulary.test.ts` (every code served by the lab DB has a label with no underscore and no shouting; unknown codes
humanised; diagnoses, disqualifiers, methods, locations), `engineTrace.test.ts` (explanations parsing; formatter labels,
composite records, rounding, ms → duration); 27 existing tests updated from raw codes to labels. Frontend 79 files /
372 tests green; lint / tsc / build clean. **Lab pass 2026-10-06:** re-scan of 40 page views (3 loops × 11 pages + 7 fleet
pages, sections opened, Advanced excluded) and every gate view G0–G15 of FIC10401 and SYN_TIC_002: **no raw code, key=value
string, millisecond duration or long decimal left in the main text** (the only match is a user name on Governance — a real
identifier); 0 px page overflow at 1440 / 390; night theme; 0 console errors.

## CHG-052 — SME review #16: one gate symbol per meaning; the word beside it; a legend (2026-10-06)

**Source:** `SME_review.md` point 16. **Scope:** `ams-frontend` only: `components/Cpm/gateStatus.ts` (+ new
`gateStatus.test.ts`), new `GateLegend.tsx`; callers `GateMatrix.tsx`, `evidence/{GateChipStrip, ExplainPanel, VerdictCard,
GateEvidenceWorkspace, useEvidenceWindows}`, `explorer/{CalculationsTab, summary/SummaryGateStrip, summary/SummaryGateDetail,
summary/SummaryCalculations}`, `CpmReplay`, `CpmCalculations`, `CalcDrawer`, `GateEvidencePanel`, `overview/FocusedLoopDrawer`,
`investigation/ReasoningChain`, `windows/WindowResults`; `styles/{cpm-evidence-layout, cpm-responsive}.css`. No service change.

**What the SME said.** The red cross is used for a confirmed condition, for STRONG evidence and for failed / excluded checks;
make the meanings clearly different, with readable labels and consistent symbols, so a gate need not be opened to understand it.

**Verified before the change.** Correct. `gateStatus.ts` chose the symbol from the colour alone, and FAIL, STRONG, EXCLUDED and
CONFIRMED were all "bad" → the same red `×`, spoken "failed". Lab fleet (24 h): `×` stood for G0 FAIL (window rejected by data
qualification, 18 loops), G4/G7/G8/G9 STRONG (strong symptom evidence, 13) and G15 CONFIRMED (the condition, 162). The reverse
also held: on the diagnostic gates G5–G11 PASS means "this method did not see the symptom" (`LongDiagnosticsCalculator`), yet
it showed a green ✓ — FIC10401 had ✓ on G5/G6 beside a confirmed oscillation (part of SME #24).

**What changed.** The mark follows the gate's role (its tier: eligibility, performance, diagnostic, confirmation, decision) and
its status; ISA-101: colour is never the only cue and red is kept for what needs action.

| Meaning | Mark | Colour | Word |
|---|---|---|---|
| check passed (eligibility / performance PASS) | ✓ | neutral | OK |
| check needs attention (WARN) | ! | amber | Attention |
| performance check failed (FAIL) | ✕ | red | Failed |
| window not usable (eligibility FAIL, EXCLUDED) | ⊘ | grey | Not usable |
| symptom not seen (diagnostic PASS) | ◯ (drawn small) | grey | Not seen |
| symptom seen (diagnostic WARN) | ◐ | amber | Seen |
| strong symptom (STRONG) | ⬤ | amber | Strong |
| condition suspected / confirmed (G14 / G15) | △ / ▲ | amber / red | Suspected / Confirmed |
| valve fault ruled out by measured VP (CONTRADICTED) | ✓ | neutral | Ruled out |
| no verdict | — | grey | Not evaluated / Insufficient / N/A / Pending |

- Gate chips (Workbench, Explorer) show mark + gate + word ("⬤ G4 Strong", "▲ G15 Confirmed"); a one-line legend sits under
  every gate strip and above the Performance matrix (symbol-only cells there, the meaning in the hover / spoken label).
- Pills on Replay, Calculations, Explain, Verdict, drawer and Window Inspector take the same colour rule (a G7 "Strong
  evidence" pill is amber, not red); Calculations' assessment reads the mark's word instead of "Acceptable / Review / Outside".
- The evaluated-window picker labels read "G0 not usable (source quality unknown)" instead of "G0 FAIL (QUALITY_UNKNOWN)".
- Explorer › Calculations counts by meaning: "N findings or attention · N checks failed · N clear · N not evaluated or not usable".
- **Unchanged on purpose:** the fleet filter / roll-up grouping (`reviewSeverity`) — "Needs attention 165" and the per-gate bars
  count exactly as before; only how each result looks and reads changed.
- Glyphs are the large geometric forms (✕ ◯ ⬤): in the UI font × ○ ● render at half the height of ✓ ◐ ▲ (measured 7×5 px vs 11×8).
- **Found by the 390 px check:** Calculations rows (an inline six-column grid) ran 44 px off a phone screen — they stack per
  metric under 600 px; calculation values go through the shared formatter (`4118.000 count` → `4118`, SME #15).

**Tests.** `gateStatus.test.ts` (new, 5: role from tier; the three former red crosses get three marks; check vs symptom;
no-verdict words; review grouping unchanged); `GateChipStrip` / `useEvidenceWindows` tests updated to the new words. Frontend
80 files / 377 tests green; lint / tsc / build clean. **Lab pass 2026-10-06:** Workbench FIC10401 strip "! G0 Attention · ✓ G1–G3 OK ·
⬤ G4 Strong · ◯ G5/G6/G8/G11 Not seen · ◐ G10 Seen · — G7/G9/G12/G13 Not evaluated · — G14 N/A · ▲ G15 Confirmed"; Performance
matrix: red only on G15 Confirmed, B2_027PIC G0 "⊘ window not usable"; counts unchanged (Needs attention 165, Evaluated 165,
Not evaluated 65); 0 px page overflow at 1440 / 390 on Workbench, Explorer, Performance, Calculations, Replay; night theme;
0 console errors.

## CHG-053 — SME review #17: a missing calculation never reads as 0.00 (2026-10-06)

**Source:** `SME_review.md` point 17. **Scope:** `ams-frontend` only: new `components/Cpm/{metricAvailability.ts (+test),
MetricValue.tsx}`; `CpmInvestigation.tsx`, `investigation/WindowBrowser.tsx`, `explorer/summary/SummaryCalculations.tsx`,
`windows/WindowResults.tsx`, `CpmCalculations.tsx`, `CalcDrawer.tsx`, `verdictAge.ts`, `overview/FocusedLoopDrawer.tsx`,
`vocabulary.ts` (one label), `styles/cpm-evidence-layout.css`. No service, schema or engine change.

**What the SME said.** Some unavailable or excluded calculations show as 0.00 (the excluded-mode comparison shows several
zero metrics); distinguish a measured zero from not calculated, not applicable and insufficient evidence.

**Verified before the change.** Correct. Lab, last 10 days of fused rows (~7,000): `stiction_score`, `triangularity`,
`acf_period_s` and `freeze_index_s` are stored as 0 on every row — including the 6,552 CONFIRMED_OSCILLATION windows (an
oscillation "period of 0 s"). The engine writes 0 where a method did not qualify (FIC10401: `period_status NO_VALID_CYCLE`,
G7 NOT_EVALUATED). Excluded-mode windows (B2_027PIC, loop not in automatic) still carry metrics computed on manual data (good-
error time 100 %, effort 12.6, reversals 0) and "0 %" confidence. 20 loops carry an effort ratio with `effort_qualified=false`.
The Investigation key facts / previous-current table and Explorer's fused calculations showed all of them as numbers;
Calculations and Window Inspector flagged only window-level declines.

**What changed.**
- **One rule per metric** (`metricAvailability`), from what the row already carries — its diagnosis, gate statuses, flags,
  disqualifiers, and the `period_status` / `*_qualified` fields when a raw window row has them: **measured** (the number; a
  measured 0 stays "0") · **N/A** "loop not in automatic — the window was excluded" · **Insufficient data** (insufficient /
  declined / failed data qualification) · **Not calculated** with the reason ("no clean oscillation cycle", "G7 not
  evaluated") · **Not scored** ("stiction ruled out: no stiction-shaped cycles") · **Not qualified** (a computed value the
  engine did not qualify). A period of 0 s is never a measurement.
- Applied on Investigation key facts (status + reason under the tile) and its previous / current table (a delta only between
  two measurements; a line "Previous window excluded (loop not in automatic)"), Explorer › Calculations, Window Inspector
  window results, the Calculations page and its drawer (per metric, replacing the window-only check).
- **No confidence without a verdict:** "0 %" no longer shows for excluded / insufficient / not-evaluated windows (Investigation
  pill "no verdict", Explorer, drawer, "last verdict Excluded: loop not in automatic · 58 d ago").
- The not-a-measurement text is grey body text, never number-styled. Wording: "Stiction ruled out: its own checks failed".

**Tests.** `metricAvailability.test.ts` (new, 5: measured zero kept; placeholder zeros by reason; computed-but-unqualified;
excluded / insufficient / G0-failed windows; raw KPI rows with declines, qualification flags and period status). Frontend 81
files / 382 tests green; lint / tsc / build clean. **Lab pass 2026-10-06:** FIC10401 confirmed window — "Stiction score: Not
scored · stiction ruled out: no stiction-shaped cycles", "OP triangularity: Not calculated · G7 not evaluated", "Oscillation
period: Not calculated · no clean oscillation cycle", "Freeze index 0 s" and "Effort ratio 2.51" kept as measurements; the
table's deltas only on measured rows. B2_027PIC excluded-mode comparison — every metric and the confidence "N/A", no deltas,
"Previous window excluded (loop not in automatic) · Current window excluded (loop not in automatic)". Calculations: long
metrics of the latest unqualified row "Insufficient data"; Window Inspector short windows keep their measured values;
Performance "last verdict Excluded: loop not in automatic · 58 d ago" (no 0 %); 0 console errors.
**Engine follow-up (not in this batch):** the Flink jobs should write null, not 0, for an unqualified method — recorded in
`prod_decision.md`.

## CHG-054 — SME review #18: every evaluated window named by its size and end; paging in the window browser (2026-10-06)

**Source:** `SME_review.md` point 18. **Scope:** `ams-frontend` only: new `components/Cpm/windowLabel.ts` (+ test);
`investigation/{WindowBrowser, CaseTriage}.tsx`, `CpmInvestigation.tsx`, `CpmReplay.tsx`, `evidence/{useEvidenceWindows.ts
(+test), GateEvidenceWorkspace.tsx (+test)}`, `styles/cpm-evidence-layout.css`. No service change.

**What the SME said.** The recent-window buttons repeat labels like "Oct 5 · EXCLUDED MODE"; each needs its end time and
duration — the same date and status do not identify which window opens.

**Verified before the change.** Correct. Investigation's window browser named a 24 h window by its DATE only
(`{ month, day }`) plus the diagnosis; 24 h windows slide every 15 min, so neighbours share the date and usually the verdict —
on the lab B2_027PIC showed five identical "Aug 10 · Excluded: loop not in automatic" buttons. No duration anywhere, and only
the newest five were reachable there. The other pickers (Investigation / Replay selects, the Workbench picker) had the end
time but in the long locale form ("10/6/2026, 2:00:00 PM GMT+4"), unlike the context bar's "6 Oct 14:00 GST", and no size.

**What changed.**
- **One name for a window** (`windowLabel.ts`), in the loop context bar's format (zone named, 24 h clock): "24 h · ends
  6 Oct 14:00 GST"; the span "24 h window · 5 Oct 14:00 → 6 Oct 14:00 GST" on hover and for screen readers.
- **Investigation window browser:** two-line tiles — **Ends 10 Aug 00:45 GST** / "● 24 h · Excluded: loop not in automatic" —
  the newest tagged "Latest", the current one outlined; **‹ Newer · 1–5 of 100 · Older ›** paging (opens on the page holding
  the current window). The comparison headers read "Previous · 24 h ending 10 Aug 00:45 GST".
- **Same name in every picker:** Investigation "Evaluated window", Replay window select, Workbench evaluated-window picker
  ("24 h · ends 6 Oct 13:00 UTC · Not evaluated: not enough data (too few samples) · 6 min ago" — also the last raw
  `INSUFFICIENT DATA (INSUFFICIENT_SAMPLES)` and a "0 %" on no-verdict windows gone), and the folded selection lines
  ("FIC10401 · 24 h fused window · ends 6 Oct 17:00 GST (latest)").
- **Phone:** the CHG-050 conclusion strip's verdict pill now ellipsises at 390 px so "Back to conclusion" always fits.

**Tests.** `windowLabel.test.ts` (new, 3: size from kind / span; two sliding windows of one day differ; span text);
`useEvidenceWindows` / `GateEvidenceWorkspace` tests updated. Frontend 82 files / 385 tests green; lint / tsc / build clean.
**Lab pass 2026-10-06:** B2_027PIC excluded windows read "Ends 10 Aug 01:00 GST · LATEST", "Ends 10 Aug 00:45 GST", …
"00:00 GST", each "24 h · Excluded: loop not in automatic", pager "1–5 of 100"; Replay "24 h · ends 6 Oct 14:00 GST ·
Oscillation confirmed"; 0 px page overflow at 1440 / 390; night theme; 0 console errors.

## CHG-055 — SME review #19: "Why this result" = measured vs required, evidence, what remains open; symptom kept apart from cause (2026-10-06)

**Source:** `SME_review.md` point 19. **Scope:** `ams-frontend` only: new `components/Cpm/{causeAnalysis.ts (+test),
CauseBreakdown.tsx}`, `evidence/{whyRules.ts (+test), ExplainWhy.tsx}`; `evidence/{ExplainPanel.tsx (+test),
GateEvidenceWorkspace.tsx, views/FusionViews.tsx, views/headlines.ts (+test)}`, `CpmInvestigation.tsx`,
`explorer/summary/LoopSummaryCard.tsx`, `investigation/cases.ts`, `api/cpm/{verdict.ts, gates.ts}`,
`styles/cpm-evidence-layout.css`. No service change (reads the existing effective-configuration and gate-history APIs).

**What the SME said.** "Why this result" repeats that the engine judged the result; it needs the measured value, the
threshold, the evidence that supported the conclusion and the limitation that remains — and observed oscillation must be kept
apart from tuning being a possible cause.

**Verified before the change.** Correct. For FIC10401 G15 the panel read "The engine judged G15 Decision confirmed. Read the
evidence below; every value is this run's own…" — built from the status token and the state, nothing measured. The leading
hypothesis was shown as "Oscillation — tuning" / "Leading cause", beside "Oscillation confirmed": the confirmed thing is the
symptom; tuning is the highest-scoring explanation (score 1.00 from one symptom, QUALIFIED — G14 confirms valve claims only).

**What changed.**
- **Why this result, four parts** (Workbench Explain, per gate): the result in one sentence; **Measured vs required** — each value
  against the threshold that applied (the engine's copy in the fused row when it has one, else the effective configuration at
  the run's time; "Thresholds: FLOW_FAST_SELF_REG profile · factory / profile layers, as in force at 6 Oct 10:00 UTC"),
  requirements with ✓ / ✕ (G5 "Accepted cycles ✓ 11 · ≥ 5 required", "Regularity ✓ 1 · ≥ 0.1"), detection thresholds as a
  position (G4 "62.74 — above the high level · attention at 3 · high at 8" — the normalised activity ratio the engine actually
  compares), "no threshold configured for this profile" where none is, placeholders as "Not calculated (…)" (CHG-053);
  **Evidence behind it** (samples, retained artifacts; for G15 the cause breakdown); **What remains open** — the window's flags
  that limit this gate ("No valve position mapped: a valve cause cannot be confirmed", …) and, for G14 / G15, "Evidence scores
  rank the explanations; they are not probabilities". Rules: G3, G4, G5, G6, G7, G10, G11, G15 (persistence: agreeing windows vs
  required). Fetched only while the section is open (the window's fused row incl. insufficient windows, the configuration).
- **Symptom apart from cause** (Investigation conclusion, Workbench G15 "Why", G15 view, Explorer summary): **Observed** (symptom
  + gates) · **Possible cause** (evidence score, "not confirmed — a tuning review or an approved step test would confirm it") ·
  **Ruled out** (the engine's reason, plus the flags that limited the check: "no stiction-shaped cycles — note: no valve
  position mapped; no clean oscillation cycle, so it could not be checked fully") · **No evidence / not assessed**. Hypotheses
  are named as causes ("Controller tuning"); the G15 tile and the Explorer row read "Possible cause … · not confirmed".
- `getGateHistory` gains an optional `includeInsufficient` (the API already accepted it).

**Tests.** `whyRules.test.ts` (new, 4), `causeAnalysis.test.ts` (new, 3); `ExplainPanel`, `headlines`, `summaryText`, `cases` tests
updated. Frontend 84 files / 392 tests green; lint / tsc / build clean. **Lab pass 2026-10-06** (FIC10401 window ending
6 Oct 10:00 UTC): G15 "condition confirmed · Agreeing windows ✓ 3 · ≥ 3 required to persist", Observed sustained oscillation
(G5, G6) / cross-correlation asymmetry (G8) / actuator stress (G4, G10) / output at a limit (G10), Possible cause Controller tuning
(leading, 1.00, not confirmed) and Excessive actuator effort (0.31), Ruled out sensor / valve stiction / external disturbance with
their caveats, No evidence: actuator at a limit; G5 / G4 rows as above; insufficient windows say "The whole window: not
evaluated: not enough data"; 0 px overflow at 1440 / 390; night theme; 0 console errors.

## CHG-056 — SME review #20: "confidence" is an evidence score — named, scaled and explained as one (2026-10-06)

**Source:** `SME_review.md` point 20. **Scope:** `ams-frontend` only: new `components/Cpm/{evidenceScore.ts (+test),
EvidenceScoreNote.tsx}`; `CpmInvestigation.tsx`, `AttentionList.tsx`, `CalcDrawer.tsx`, `CpmCalculations.tsx`, `CpmPerformance.tsx`,
`CpmEvents.tsx`, `calcCatalogue.ts`, `events/EventDetail.tsx`, `explorer/{HistoryTab, SummaryTab}.tsx`,
`explorer/summary/{LoopSummaryCard, SummaryCalculations}.tsx`, `historical/SelectedWindowPanel.tsx`,
`investigation/WindowBrowser.tsx`, `overview/FocusedLoopDrawer.tsx`, `evidence/{useEvidenceWindows.ts, whyRules.ts}`,
`verdictAge.ts` (+ tests), `styles/cpm-evidence-layout.css`. No service change.

**What the SME said.** 100 % confidence needs a clearer meaning: the Workbench says scores are uncalibrated while the Overview
shows percentage confidence; if it is an evidence score, call it that, explain it near the result, and do not make it look like
statistical certainty.

**Verified before the change.** Correct. The engine's `confidence` (`CplmGateFusionEngine`) is the selected family's evidence
score — how fully the observed symptoms match that family — capped at 0.89 for a valve claim without valve-position
confirmation (G14) and at 0.54 for a single window not yet persistent. Uncalibrated. Yet ~15 places printed "N% confidence" /
"Confidence" (Investigation pill "100% confidence", Explorer, drawer, Performance, Historical, comparison table, attention list,
episode "peak confidence", Workbench picker "… 100%", Calculations "Confidence band" / "Fused confidence", "By confidence"),
while the Workbench and (since CHG-042 / 045) the Explorer summary and priority reasons said "evidence score". Lab: 152 of 182
loops at 100 — the SME's "several loops at 100 %".

**What changed.**
- **One name and format:** "evidence score 97" (0–100, no %) everywhere it appears; "By evidence score"; "Evidence-score band
  (evidence score ≤ 55)"; Calculations "Fused evidence score" = "100 / 100"; "peak evidence score" on episodes. The CSV export
  keeps the machine column `confidence`.
- **Its meaning beside the result** (Investigation conclusion, on hover everywhere the score shows): "Evidence score: how fully
  the observed symptoms match this finding's signature (0–100). Not a probability, and not a priority — the queue ranks by
  criticality, severity and persistence."
- **The caps explained** when they bind, from the engine's own reason string: "capped at 89: a valve cause cannot be confirmed
  without valve position (G14)" (lab SYN_TIC_002); "capped at 54: not yet persistent (1 of 3 windows agree)". Also in the Explorer
  summary and as a row in the Workbench G15 "Why this result".

**Tests.** `evidenceScore.test.ts` (new, 2: format never a percentage; both caps and the no-cap case); `verdictAge`,
`useEvidenceWindows` tests updated. Frontend 85 files / 394 tests green; lint / tsc / build clean. **Lab pass 2026-10-06:**
Investigation SYN_TIC_002 pill "evidence score 89" + note "This score is capped at 89: a valve cause cannot be confirmed without
valve position (G14)"; FIC10401 "evidence score 100", comparison row "Evidence score 100 | 100"; no "confidence" left in the
Performance page text; 0 console errors.

## CHG-057 — SME review #21: empty pages say what, why and where next; unavailable actions show their reason (2026-10-06)

**Source:** `SME_review.md` point 21. **Scope:** `ams-frontend` only: `components/Cpm/shared.tsx` (`EmptyState` gains `next`
links), new `ReasonedButton.tsx` (+ test); `response/{ResponseWorkspace, ModelHistory}.tsx`, `CalcDrawer.tsx`,
`CpmCalculations.tsx`, `CpmOverview.tsx`, `explorer/{HistoryTab, SignalsTab}.tsx`, `investigation/{CaseTriage,
HypothesisPanel}.tsx`, `events/{EventDetail, ShelvePanel, UnshelvePanel}.tsx`, `CpmGovernance.tsx`, `CpmPipeline.tsx`,
`CpmReplay.tsx`, `config/{DeploymentStatus, ShadowComparison}.tsx`, `styles/cpm-evidence-layout.css`. No service change.

**What the SME said.** Empty pages need a more helpful next step — System Response has no events / model for the selected loop,
and other pages ask to select the loop again; explain what is unavailable, why, and where to go next; unavailable actions should
have their reason visible.

**Verified before the change.** Correct. 112 empty states in 50 files: ~40 are "Loading…" (fine), 8 genuine empties named the
gap with no reason or way forward. System Response for a loop without events said "No event selected — Choose an event on the
left" (nothing to choose; 119 censored candidates on FIC10401) and "No system model" without saying how one is made. ~9 actions
gated by role / prerequisite gave their reason only in a hover title or not at all. Loop carry-over: the menu (CHG-040) keeps the
loop on all 13 pages (lab-checked), but Calculations still opened with "1 · Select the loop — Which loop do you want to
evaluate?" and the full picker while the loop was selected.

**What changed.**
- **Empty state = what · why · where next** (`EmptyState` + up to two links that keep the loop): System Response "No response
  events for this loop — events are captured from qualifying setpoint or output changes; none qualified in the retained period
  (119 captured candidates were censored …). A system model needs at least one accepted event." → *Step-test settings (Gate
  Configuration › G12)* · *Setpoint changes in Historical*; the "Choose an event" and empty "Event details" panels are hidden when
  there is nothing to choose; "No system model" says a model is estimated from an accepted response event. Also: episodes
  (drawer, Explorer history → Historical), Overview "No recent events" → Loop Events, Explorer "No signal mappings" → Loop
  Registry, Calculations "No matching metrics" → *Clear search and filters*, Investigation "No evaluated loops yet" (names the
  plant scope → *Clear the plant scope*, else → Pipeline Health), "No hypotheses on this window".
- **Unavailable actions show why** (`ReasonedButton`: the reason under the disabled button, tied by `aria-describedby`):
  Acknowledge / Shelve / Unshelve ("Already acknowledged", "The episode is not shelved", "Needs the cpm.manage permission"),
  Governance chain verify (admin.audit.view), Pipeline E2E (cpm.manage / no reference loop), Replay export / re-run, deployment
  roll-back (cpm.config.rollback), shadow run (cpm.config.shadow / validate first). Lifecycle actions already showed theirs.
- **Calculations** no longer asks for a loop that is selected: "1 · Loop — FIC10401 · Flow controller …" with the pickers folded
  behind "Showing … Change ▾" (the CHG-050 pattern).
- Event detail "Fault family OSCILLATION" → "Oscillation" (a CHG-051 leftover).

**Tests.** `ReasonedButton.test.tsx` (new, 3: reason shown and described-by when disabled, none when enabled; empty state what /
why / next link). Frontend 86 files / 397 tests green; lint / tsc / build clean. **Lab pass 2026-10-06:** System Response
FIC10401 as above, the G12 link lands on `/cpm/config?loop=FIC10401&view=effective&gate=G12`; the menu carries FIC10401 to all
13 pages and none asks for a loop; Loop Events "Unshelve…" shows "The episode is not shelved"; night theme; 0 console errors.
(The lab cplm-api was stopped 13:50–13:58 UTC by the CHG-049 session's evidence reclaim; checks ran after its restart.)

## CHG-058 — SME review #22: loop notes — always available, linkable to an episode later, never an acknowledgement (2026-10-06)

**Source:** `SME_review.md` point 22. **Scope:** **schema** `database/scripts/63_cplm_investigation_event_link.sql` (+ live plant
`scripts/cpm-13-investigation-event-link.sql`, fresh-plant mirror `migration/schema/03-traverse_cplm.sql`, `build-release.py`
OPS_FILES); **`cplm-api`** `Services/InvestigationStore.cs`, `Controllers/CpmInvestigationsController.cs` (+
`tests/cplm-api.Tests/InvestigationEventLinkTests.cs`); **`ams-frontend`** new `api/cpm/investigations.ts`, `hooks/useLoopNotes.ts`,
`components/Cpm/investigation/LoopNotes.tsx` (+ test), `components/Cpm/events/EpisodeNotes.tsx`; `CpmInvestigation.tsx`,
`CpmReplay.tsx`, `events/EventDetail.tsx` (+ test), `styles/cpm-evidence-layout.css`. Backend commits fa41b8ac + 1eaa1f86.

**What the SME said.** Investigation notes exist only when an open event frame exists; a user may need to save a preliminary
observation for a loop with insufficient evidence or no open event — provide loop-level notes and allow linking them to an event
later.

**Verified before the change.** Correct, and worse: the Investigation "Investigation note" and the Replay "Record your finding" boxes
appeared only with an open, unacknowledged episode ("No open event frame" otherwise), and saving sent the text AS the
acknowledgement comment — writing a note acknowledged the episode (ISA-18.2: acknowledgement is a deliberate act). The v2.5 loop-
level record already existed (`analytics.investigation_reference`, schema 56 / plant cpm-07: loop, method run, pinned evidence,
note, explicit outcome; cplm-api create / outcome / get / list per loop) — no page used it (lab: 8 rows, all E2E), and it could
not reference an episode.

**What changed.**
- **Schema (additive, online):** `investigation_reference.event_id BIGINT NULL` → `cplm_event_frames(id) ON DELETE SET NULL`
  + partial index. A note on a loop with no episode is the point; a retention-deleted episode leaves the note on the loop.
- **cplm-api:** `POST /investigations` accepts `eventId` (same loop only: 404 `EVENT_NOT_FOUND`, 422 `EVENT_OTHER_LOOP`);
  `PATCH /investigations/{id}/event` links or unlinks later; `GET /events/{eventId}/investigations`; every read carries `eventId`;
  notes capped at 4,000 characters. Linking never writes an episode action.
- **Loop notes panel** (Investigation — shown for any selected loop, with or without a verdict — and Evidence Replay): note +
  outcome (Inconclusive / Work completed / Performance restored) + "Attach to this evaluated window" (the window's G15 run; its
  evidence pinned) + "Also acknowledge the open episode EVT-n and link the note to it" (opt-in, off by default). The loop's notes
  newest first with author, time, outcome, links to the window / episode, "Link to episode…" (the loop's 20 most recent
  episodes) and the outcome editable. Without `cpm.manage` the save shows "Needs the cpm.manage permission" (CHG-057).
- **Loop Events › episode:** "Notes on EVT-n" (the linked notes) and "Link a loop note" for notes written before it opened.

**Tests.** cplm-api `InvestigationEventLinkTests` (new, 3, lab DB: note without an episode, linked later and unlinked, listed for
the episode, **no episode action written**; refused for another loop's / a missing episode; over-long note refused) — project
269/269 green. Frontend `LoopNotes.test.tsx` (new, 3: no episode needed + window / evidence attached; acknowledges only when ticked
and links the note; permission reason) — 87 files / 400 tests green; lint / tsc / build clean. **Lab:** migration applied to lab
traverse_cplm 14:10 UTC (column + index verified); Investigation FIC10401 shows the panel with the opt-in for open episode
EVT-1968; a saved note landed on FIC10401 with the window's run, author admin, and **no action on EVT-1968** (test row removed).
The episode link and "Notes on EVT-n" are verified once the lab cplm-api carries fa41b8ac + 1eaa1f86 (cherry-picked onto the
CHG-049 lab build at its S8→S9 boundary — the lab cplm-api is that session's).

## CHG-059 — SME review #23: optional inputs (valve position, peer links) have an applicability and five states (2026-10-06)

**Source:** `SME_review.md` point 23. **Scope:** **`cplm-api`** new `Services/Registry/OptionalInputs.cs`; `CpmLoopRegistryContracts.cs`,
`CpmLoopRegistryReads.cs`, `CpmLoopRegistryService.cs`, `Registry/CpmLoopRegistryService.Bulk.cs` (engineering merge keeps the
new keys), `Controllers/CpmReadinessController.cs`, `Controllers/CpmFleetController.cs` (+ `tests/cplm-api.Tests/OptionalInputsTests.cs`,
`OptionalInputsSqlTests`, an `EngineeringUnitTests` merge case); **`ams-frontend`** new `components/Cpm/optionalInputs.ts` (+ test),
`OptionalInputFields.tsx`, `explorer/readinessCauses.unit.test.ts`; `api/cpmApi.ts`, `AddLoopWizard.tsx`, `csvImport.ts` (+ test),
`LoopRegistry.tsx`, `ProfileAside.tsx`, `explorer/LoopWorkspace.tsx`, `explorer/readinessCauses.ts`, `explorer/summary/summaryText.ts`,
`LoopSummaryCard.tsx`, `causeAnalysis.ts`, `CauseBreakdown.tsx`, `CpmInvestigation.tsx`, `evidence/ExplainWhy.tsx`, `ExplainPanel.tsx`,
`GateEvidenceWorkspace.tsx`, `overview/capabilityCopy.ts` (+ test), `overview/ReadinessStrip.tsx`, `CpmPerformance.tsx`,
`styles/cpm-loop-summary.css`. **No schema** (the registry `engineering` JSONB gains two optional keys). Backend commits 5439474d +
4b92430a.

**What the SME said.** VP and peer links are shown as configuration warnings on loops that may not have them; distinguish
"available", "expected but unmapped", "not installed", "not applicable" and "temporarily unavailable" — only "expected but
unmapped" is a configuration gap.

**Verified before the change.** Correct. Every loop without a VP tag got the same warning ("Map a VP signal to lift the confidence
cap") and counted in the fleet tile `loopsCappedByMissingVp` — a loop driving a variable-speed drive, a valve with no positioner
feedback, an unmapped positioner and a mapped tag that went quiet all read alike (lab: 224 of 230). Peer links likewise: a stand-
alone loop had a permanent "No peer links" warning. The registry had no way to say "this loop has no valve".

**What changed.**
- **Applicability per loop** (registry `engineering.vpApplicability` / `engineering.peerApplicability`: `EXPECTED` | `NOT_INSTALLED`
  | `NOT_APPLICABLE`; anything else refused with 400). Absent = derived: VP from the loop model's command path (`OP_TO_VFD`,
  `OP_TO_PV` → not applicable, otherwise expected); peers expected. One rule in `OptionalInputs` (C#) with its SQL twin for fleet
  counts, a test keeps them equal; the frontend `optionalInputs.ts` mirrors it.
- **Five states** = applicability × mapped × seen in the latest 24 h window (`payload.vp_available`): AVAILABLE, EXPECTED_UNMAPPED,
  NOT_INSTALLED, NOT_APPLICABLE, TEMPORARILY_UNAVAILABLE (mapped, no samples). Readiness checks `tag_vp` / `peer_links` carry
  `state` + `applicability`; only expected-unmapped and temporarily-unavailable are warnings; the plant facts go in a new `notes`
  list.
- **Fleet summary:** `loopsCappedByMissingVp` now counts VP expected-but-unmapped, `loopsWithoutDisturbanceContext` peers expected
  but missing; new `vpNotInstalled`, `vpNotApplicable`, `peersNotApplicable`. Performance tile: "N/M" over valve loops only;
  Overview Readiness strip: "Valve position expected but not mapped", "Peer links expected but missing" and a "Plant facts,
  nothing to fix: …" line.
- **Explorer:** readiness banner "N to fix · M plant fact(s)", each cause labelled Blocking / Configuration / Waiting for data
  (short features and diagnosis still to arrive are not configuration), plant facts as "Plant fact" rows; a loop with only facts
  reads "What this loop can be checked for". Loop summary, Investigation cause rows and Workbench Explain read `NO_VP` as the
  sentence true for the loop ("No valve on this loop: valve (stiction) diagnosis does not apply", "No positioner feedback
  installed: a valve cause can be suspected, not confirmed", "…expected but not mapped: map its tag…").
- **Registry:** the VP column reads Mapped / Not mapped / Not installed / No valve; the detail rows say what it means; the edit /
  add wizard's Signal mappings step has "Valve position on this loop" and "Interacting loops (G13)" (Derive / Expected / Not
  installed / Not applicable); bulk CSV columns `vp_applicability`, `peer_applicability` (spaces / hyphens tolerated; free text is a
  row problem). A CSV without them keeps what is stored.

**Not changed (engine).** The Flink fusion job still emits `NO_VP` and applies the 0.89 valve-claim cap without knowing the
applicability; on a loop declared "no valve" the UI reads the flag as "does not apply", but the engine could still rank a valve
hypothesis there. Follow-up owed in the fusion job (recorded in `prod_decision.md`).

**Tests.** cplm-api `OptionalInputsTests` + `OptionalInputsSqlTests` + merge case — 64/64 in the filtered run (lab DB). Frontend
`optionalInputs.test.ts` (new, 6), `readinessCauses.unit.test.ts` (new, 4), `capabilityCopy.test.ts` (rewritten, 4), CSV columns (2) —
Cpm suite 75 files / 339 tests green; lint / tsc / build clean. **Lab** (cplm-api with 5439474d + 4b92430a, cherry-picked onto the
CHG-049 lab build 2026-10-06 ~16:20 UTC): all 230 lab loops are UNKNOWN / OP_TO_VALVE, so nothing reclassifies by default —
`fleet/summary` capability 224 VP expected-unmapped / 228 peers expected-missing / 0 facts; AIC30601 readiness `tag_vp` and
`peer_links` = EXPECTED_UNMAPPED. Declared through the wizard on FIC10302 (Interacting loops → Not applicable, "Update loop"):
stored `engineering.peerApplicability = NOT_APPLICABLE` beside the ranges; the activation result reads peers "Not applicable";
Explorer banner "1 to fix · 1 plant fact(s)" (VP mapped but no samples → TEMPORARILY_UNAVAILABLE, pill "Waiting for data" —
`vp_available=false` in the latest 24 h row confirms it; peers as a "Plant fact" row); Overview Readiness 227 peers + "Plant facts,
nothing to fix: 1 without interacting loops". Reverted afterwards. Explorer day 1440 / night 390 px, no horizontal scroll.
**CHG-058 lab check done on the same build:** a loop note on FIC10302 saved with no episode and its window run attached (box
unticked), then linked through "Link to episode…" to EVT-2213 → `event_id = 2213`, EVT-2213 still UNACKNOWLEDGED; test note removed.
**Found, not changed:** Loop Events searches and deep-links (`?event=`) only within its top-200 fetched slice, so an episode of a loop
outside it (EVT-2213) cannot be opened there — the episode-side "Link a loop note" is reachable only for episodes in the slice.

## CHG-063 — Loop Events filtered, searched and paged on the server; an episode opens by id (2026-10-06)

**Source:** found during the CHG-058 / CHG-059 lab pass; the user asked for server-side pagination. **Scope:** **`cplm-api`** new
`Data/EventPageSql.cs`, `Controllers/CpmEventPageController.cs` (+ `tests/cplm-api.Tests/EventPageTests.cs`); **`ams-frontend`** new
`api/cpm/eventPage.ts`, `components/Cpm/events/useEventPage.ts`, `components/Cpm/CpmEvents.page.test.tsx`; `CpmEvents.tsx`,
`events/shelfState.ts` (comment). **No schema** (existing indexes on `cplm_event_frames` serve it). Backend commit 32bccb54.
(CHG-060 … CHG-062 are the parallel session's stress-test fixes.)

**What was wrong.** Loop Events fetched one 200-row "worst first" slice (`GET /events?limit=200&sort=triage`) and filtered that slice
in the browser: the state tabs, the search box, the plant scope and the `?event=` deep link all reached only those 200 rows. The lab
holds 500 episodes (325 open), so an open low-priority episode such as EVT-2213 (FIC10302) could not be found, and its link — from
Investigation › Loop notes "EVT-2213 ›" — opened a different episode with "not in the fetched set".

**What changed.**
- **cplm-api `GET /api/v1/cpm/events/page`:** `state` (the eight tabs: all / open / unobservable / unacknowledged / acknowledged /
  shelved / shelfExpired / closed — the SQL mirrors the frontend `matchesEventFilter`, shelves judged against NOW()), `loopId`, `site`
  / `area` / `unit` (from the registry; an episode of an unregistered loop is left out under a scope, as before), `q` (loop tag, loop
  name, family, diagnosis; case-insensitive; LIKE wildcards are literal), `sort` triage | recent, `page` (1-based), `pageSize` (max
  100). Returns `total`, `pageCount`, every tab's count under the same loop / scope / search, `shelvePolicy`, `events`. Unknown
  state / sort → 400.
- **cplm-api `GET /api/v1/cpm/events/{id}`:** one episode whatever its state or rank; 404 `EVENT_NOT_FOUND`.
- `GET /events` is unchanged (Overview, Investigation, Replay, Explorer history, loop notes keep using it).
- **Loop Events page:** 20 per page from the server, the previous page stays visible while the next loads; tabs read "Open (325)";
  the count line is the server total ("500 event(s) · open first, highest evidence score first", "… matching “FIC10302”"); search is
  debounced 300 ms into one request; pager "21–40 of 500 · page 2 of 25". A deep-linked episode not on the page opens by id with
  "EVT-n is not on this page of the list (filter, search or rank)"; a missing one says "does not exist (retention?)" and falls back.
  Acknowledge / shelve refresh the page (same query-key prefix).

**Tests.** cplm-api `EventPageTests` (new, 5, lab DB: each tab holds exactly the frontend predicate's episodes incl. an overdue shelf
back in Unacknowledged before the sweeper; pages disjoint and ordered; search on family / diagnosis with literal `%` `_`; by id + 404;
400s and page-size cap) + `EventActionsApiTests` — 9/9. Frontend `CpmEvents.page.test.tsx` (new, 5: request carries URL filters and
page; totals and tab counts; Next asks page 2; off-page deep link by id; missing id falls back) — 90 files / 417 tests; lint / tsc /
build clean.
**Lab** (cplm-api with 32bccb54 cherry-picked onto the lab build as f306d728, 2026-10-06): `events/page?state=open&page=2` → total
325, page 2 of 17, 20 rows, counts all 500 / open 325 / unobservable 322 / unacknowledged 324 / acknowledged 6 / shelf expired 1 /
closed 175; `events/2213` 200, a missing id 404. Page: tabs with counts; `?filter=open&event=1644` (a closed episode) opens EVT-1644 with
"not on this page"; search "FIC10302" → its 2 episodes (EVT-2213, EVT-2212); Next → "21–40 of 325 · page 2 of 17". Found in the pass
and fixed: with counts the tab group overflowed at 1440 px — counts are now a dimmed figure after the label ("Open 325") and "Open ·
unobservable" is "Unobservable" (the tab only ever holds open episodes); the count line is hidden while there is no data (it read
"0 event(s)" during a transient 500). Day 1440 and night 390 px, no horizontal page scroll.

## CHG-064 — SME review #24: a verdict says what it rests on and what it was judged without; a pass on partial inputs is not a green OK (2026-10-06)

**Source:** `SME_review.md` point 24. **Scope:** **`ams-frontend`** only — new `components/Cpm/inputLimits.ts`, `conclusionBasis.ts`
(+ `conclusionBasis.test.ts`); `gateStatus.ts` (`gateMark(status, gate, inputFlags?)`, meanings `ok-limited` / `not-seen-limited`,
legend entry), `causeAnalysis.ts` + `CauseBreakdown.tsx` (`cells`), `explorer/summary/LoopSummaryCard.tsx`, `explorer/LoopWorkspace.tsx`,
`explorer/SummaryTab.tsx`, `explorer/summary/SummaryGateStrip.tsx`, `evidence/GateChipStrip.tsx`, `evidence/GateEvidenceWorkspace.tsx`,
`evidence/ExplainWhy.tsx`, `CpmInvestigation.tsx`, `FacetPill.tsx` (+ test), `styles/cpm-evidence-layout.css`. No backend, no schema.

**What the SME said.** HEALTH NOT CONFIGURED and a CONFIRMED diagnosis are shown together; that does not make the diagnosis wrong, but
the app must explain what was confirmed and what instrument-health information was unavailable. Same for green PASS statuses.

**Verified before the change.** Correct. The Explorer header put a grey "Instrument health: Not configured" beside a red "Diagnosis:
Oscillation confirmed" with nothing connecting them; the Investigation "Instrument health" row was an empty lane; a gate that passed
without one of its inputs (G11 freeze with no transmitter health source, G12 with no step test, G13 with no peer links) showed the
same mark as a pass on full inputs. Also found: the engine's observation `basis` lists the gates it CONSULTED, so "Sustained
oscillation — G5, G6" sat beside G5 / G6 chips reading "Not seen" (PIC10201).

**What changed.**
- **Basis + Not checked** on the Loop summary card (Explorer) and the Investigation conclusion: "Confirmed from sustained oscillation ·
  cross-correlation asymmetry (G8) · actuator stress (G10) …" and one sentence per input the verdict was judged without, with what it
  leaves open ("Transmitter health: no NE107 health source is bound, so a sensor fault is not ruled out", valve position, peer
  interaction G13, step response G12). "No problem found" names its missing inputs too. Inputs that do not apply on the loop
  (CHG-059: no valve, no interacting loops) are not listed. On the summary card those inputs move out of "Limitations" (said once).
- **Cited gates are the ones that fired** on the window (seen / strong / attention / failed / suspected / confirmed) — in the basis
  and in the Investigation "Observed" rows.
- **Instrument health pill:** "Not configured · not checked" / "Unknown · not checked"; tooltip: no source means not checked —
  missing diagnostics are not OK (NE107). Investigation row: "No health data for this window — not checked" instead of an empty lane.
- **PASS on available data:** a pass whose gate is limited by a missing input reads "✓ OK on available data" (or "◯ Not seen on
  available data" for a symptom gate) in grey, with the missing input in its label; green ✓ OK only for a pass on full inputs
  (ISA-101). Explorer gate strip, Workbench chip strip and Explain. Legend: "OK on available data (an input missing)". The fleet
  Performance matrix is unchanged — its rows carry no window flags.

**Tests.** `conclusionBasis.test.ts` (new, 6: confirmed basis + health not checked; "No problem found" lists gaps, no verdict → none;
inputs that do not apply are left out; only fired gates cited; PASS qualifier per gate role; flag filtering), `FacetPill.test.tsx`
updated — 91 files / 423 tests; lint / tsc / build clean. **Lab:** PIC10201 (latest 24 h window CONFIRMED_OSCILLATION): header "Not
configured · not checked" beside "Oscillation confirmed"; summary card Basis / Not checked (4 items) with Limitations reduced to "No
clean oscillation cycle"; Investigation Basis / Not checked in the cause layout, health row in words, Observed "Sustained oscillation"
without G5/G6; G11 chip "◯ Not seen on available data" in the Explorer strip and the Workbench; day 1440 and night 390 px, no
horizontal scroll.

## CHG-065 — KPI display consistency across the CPA pages (KPI documentation gaps, Phase 1) (2026-10-07)

**Source:** `kpi-documentation.docx` §14 and the page-by-page KPI research (2026-10-07); fix plan approved by the user. **Scope:**
**`ams-frontend`** only — `causeAnalysis.ts`, `investigation/HypothesisPanel.tsx`, `explorer/HistoryTab.tsx`, `CpmReplay.tsx`,
`replay/TransformationStepper.tsx`, `replay/LineageStrip.tsx`, `CpmHistorical.tsx`, `historical/chartOption.ts`, `shared.tsx`
(`diagnosisBand`, `toneFor`), `verdictAge.ts`, `explorer/summary/summaryText.ts`, `evidence/useEvidenceWindows.ts`,
`CpmInvestigation.tsx`, `investigation/WindowBrowser.tsx`, `CpmPerformance.tsx`, `overview/priorityReason.ts`, `styles/cpm.css`
(+ new `displayConsistency.test.ts`; tests updated: causeAnalysis, useEvidenceWindows, verdictAge). No backend, no schema.

**What was wrong (each re-checked in code before the change).** The same quantity appeared on two scales and some labels
contradicted the data: hypothesis scores "evidence score 1.00 / 0.31" beside the 0–100 evidence score everywhere else; Explorer
History "peak 100%"; Replay and the Historical overlay printed good-error / AUTO / completeness as raw 0–1 fractions (overlay unit
"% (0-1 fraction)"); the Historical verdict lane labelled CONFIRMED_* as "Suspected"; EXCLUDED windows amber on some screens, grey on
others; three different age formats; Investigation case chips always counted 24h windows even on the 12h profile; the window
comparison showed an evidence score on rows without a verdict; Performance carried a second, different mini-legend; the queue rule
text omitted its fourth sort key; Replay printed "Normalize (0 s grid)". Found during the lab check: the Replay summary never showed
G0–G4 values (it read the long-tier KPI row, which keeps those fields only nested) and blamed "no long-tier row"; the hypothesis
score bar overlapped the evidence text when the panel is half width.

**What changed.**
- Evidence scores 0–100 everywhere (hypotheses, observations, History run line "peak evidence score N"); fractions × 100 as % on
  Replay (Completeness, In AUTO, Good-error time) and the Historical good-error overlay (axis "%").
- Historical verdict lane: Confirmed / Suspected / Developing / Normal; an unjudged window grey. `toneFor`: EXCLUDED_* grey
  everywhere (ISA-101: amber = needs attention).
- One age format, `verdictAge.ageText`: "45 s ago · 12 min ago · 30 h ago · 14 days ago".
- Investigation case chips follow the 12h / 24h profile; the window comparison shows no evidence score without a verdict.
- Performance: the header mini-legend removed (the full gate legend stays); queue rule names "then evidence score".
- Replay: the summary reads the verdict's own numbers first (the fused row), the long-tier row second, so G0–G4 now show values;
  whole numbers without decimals; a missing grid reads "grid not reported" (stepper and lineage).
- Hypothesis rows: name and score on one line, evidence text under them (any panel width; one column under 600 px).

**Tests.** `displayConsistency.test.ts` (new, 5) + 3 updated — 92 files / 428 tests; lint / tsc / build clean. **Lab** (2026-10-07):
PIC10201 Investigation causes "evidence score 100 / 31", hypothesis panel 0 / 100 / 0 without overlap (1440 day, 390 night, no
horizontal scroll), Explorer History "peak evidence score 100", window comparison 100 → 100 "0 pt"; Historical FIC10302 good-error
overlay 12–30 % on a "%" axis; Replay PIC10201 G3 MAE 1.314 / Good-error 17.3 % (= Investigation) and G0 Completeness 100.0 %, Sample
count 22,321; Replay "Normalize (grid not reported)"; Performance shows one legend.

## CHG-066 — KPI read paths agree: LIVE history, one fleet population, flags on the matrix (KPI documentation gaps, Phase 2) (2026-10-07)

**Source:** `kpi-documentation.docx` §14; plan approved by the user. **Scope:** **`cplm-api`** `BackgroundServices/CplmResultConsumerService.cs`,
`Controllers/CpmAnalyticsController.cs`, `Data/FleetLatestSql.cs`, `Controllers/CpmFleetController.cs`,
`Services/Config/ConfigDeploymentService.cs`, `Controllers/CpmConfigDeploymentsController.cs` (+ new `tests/cplm-api.Tests/KpiConsistencyTests.cs`);
**`ams-frontend`** `api/cpm/gates.ts`, `api/cpmApi.ts`, `hooks/useCpm.ts`, `components/Cpm/CpmPerformance.tsx`, `GateMatrix.tsx`,
`useBadActors.ts`, `CpmReplay.tsx`, `config/configSupport.ts`, `config/DeploymentStatus.tsx` (+ `config/deploymentVerification.test.ts`).
**No schema** (`cplm_gate_results.confidence` is already nullable). Commits: cplm-api 56a04696, frontend 5064743f.

**What was wrong (re-checked in code).** A missing fused `confidence` was stored 0.0 and could show as "evidence score 0"; window
history (`/loops/{id}/gates`) mixed REPLAY rows into Historical / Investigation (lab: 4 REPLAY rows); the fleet `diagnoses[]` counted
unmonitored loops and non-LIVE rows while the matrix counts monitored LIVE loops, so Performance's "top N of M" compared two sets; the
tiles counted EXCLUDED / INSUFFICIENT windows as "evaluated"; the health filter changed the tiles only (not the matrix or attention
list); "in scope" meant all registered loops on one line and monitored loops on another; the matrix could not show "OK on available
data" (rows carried no flags); a configuration deployment read "Active and verified - a result carries this bundle hash" also when it
was activated by the probe-window fallback with no result.

**What changed.**
- Consumer: absent / null `confidence` → NULL.
- `GET /loops/{id}/gates`: `purpose` (default LIVE; `ANY` returns re-runs too — the Replay page asks for ANY).
- `fleet/summary` `diagnoses[]`: monitored loops, LIVE rows only. `fleet/heatmap`: `health=` (same clause and 400 as the rankings)
  and `observabilityFlags` per row.
- Performance: tiles count only loops with a real verdict; the health filter applies to tiles, matrix and attention list; the scope line
  reads "N monitored loop(s) in scope"; matrix cells use the loop's effective input flags ("OK on available data", CHG-064 rule).
- Deployment probe records `verifiedBy` (RESULT / ACK_WINDOW); the served semantics say which rule applied; the UI reads "Active -
  applied by every worker; not yet verified by a result …" (amber) for ACK_WINDOW. The activation rule itself is unchanged (a scope with
  no producing loop must still activate).

**Tests.** cplm-api `KpiConsistencyTests` (new, 3: history LIVE vs ANY; diagnosis distribution excludes REPLAY and unmonitored;
heatmap flags + health filter) with FleetLatestSqlTests / ConfigLifecycle — 18/18, deployment tests 6/6; build clean. Frontend
`deploymentVerification.test.ts` (new, 3) — 93 files / 431 tests; lint / tsc / build clean. **Lab:** with the current cplm-api, Performance
reads "230 monitored loop(s) in scope" and "top 50 of 163 evaluated" (was 164 — one excluded loop no longer counted). On the lab
cplm-api with 56a04696 + c8a33529 (2026-10-07, cherry-picked by ams-open-2c as d12a44cf / bebac177): `fleet/heatmap` 200 with no filter
(230 rows, 165 with flags), missing-binding 229, stale-collection 1, active-affected 1, `bogus` → 400; FIC10302 history with
insufficient windows LIVE 357 vs `purpose=ANY` 361 (the 4 REPLAY rows); Performance matrix B2_027PIC G10 "symptom not seen on the
inputs available — no valve position"; "Stale collection" narrows tiles, roll-up and matrix together (all 1). Deployment wording: no
deployment has run since the change (the existing ones are result-verified, 647 / 648 pinned, and read "Active and verified"); the
ACK_WINDOW wording is covered by unit tests. **Fixed during the lab pass (c8a33529):** the heatmap `total` count was a plain raw string,
so `{healthWhere}` reached Postgres literally and every heatmap request answered 500 — a controller-path test now covers it.

**Phase 3 (engine) is not here:** per the user, gate / fusion changes belong to the parallel session (ams-open-2c); the list was handed
over 2026-10-07.

## CHG-069 — Overview and Performance open on the whole plant from the menu (2026-10-07)

**Source:** user, 2026-10-07 ("overview and performance page should show all the loops - selected loop context should not be there").
**Scope:** **`ams-frontend`** only: `components/nav/cpmTasks.ts` (`cpmNavHref`), `components/nav/cpmTasks.test.ts`. No API, no schema.

**What was wrong.** The menu link logic (CHG-040) carried `loop`, `site`, `area` and `unit` from a loop page to every Loop Performance
page. From Explorer on FIC10503 (`?loop=FIC10503&site=hdpe`), Overview opened at "175 loop(s) in scope" with a focus panel on FIC10503,
and Performance opened at "All 175" with FIC10503's row selected and its per-window evidence panel open.

**What changed.** `/cpm` and `/cpm/performance` are plant-wide pages, so the menu (sidebar and command palette) always opens them bare,
with no loop and no site / area / unit filter. All other loop pages keep the CHG-040 carry. In-page links that open a loop on
Performance on purpose (Explorer gate detail, the Overview loop drawer) are not affected: they use `performanceHref`, not `cpmNavHref`.

**Tests.** `cpmTasks.test.ts`: the scope-carry case now targets Loop Events; new case: Overview / Performance get neither loop nor scope
from Explorer or Overview. 10/10; tsc / lint / build clean. **Lab (Vite 5174, menu clicks from `/cpm/explorer?loop=FIC10503&site=hdpe`):**
Overview → `/cpm`, "230 loop(s) in scope", no focus panel; Performance → `/cpm/performance`, "All sites", "230 monitored loop(s) in
scope", "All 230", no selected row, no evidence panel, at day 1440 and night 390.

## CHG-049 — Evidence storage is bounded by what the plant needs, and the daily check measures the files (2026-10-06)

**Scope:** `src/flink` (evidence cycle cap + `cycle_scores`, `EvidencePolicy`, per-loop throttle, `04b` arguments),
`cplm-api` (evidence consumer: orphan chunks + count gate; RESPONSE retention; `Cplm__EvidenceExpiredGraceDays` forwarded by
compose; `ix_response_event_created`), `scripts/cpm-12-evidence-response-retention.sql` and
`scripts/cpm-12b-evidence-reclaim.sql`, `migration/deploy/build-release.py` (+ `chg049-evidence` VM steps),
`migration/daily-check.sh` + `MARUN-DAILY-CHECK.md` §1 / §7, `MARUN-DISK.md` (ZooKeeper rule), `prod_decision.md`.
Ships in the accumulating SME-batch release below (version assigned when the batch closes). Commits in `checklist.md`.

**What was wrong.** Marun daily check 2026-10-06 05:21 UTC: 1.4 GB free of 96 GB. Evidence was the controllable part:
chunk 2424 MB + manifest 1273 MB = **3.7 GB on disk** while the daily check's payload sum said 1.9 GB "within budget" (a
DELETE never shrinks table files). Manifests: EPISODE COMPLETE 325,016, EPISODE EXPIRED 240,823, TRANSIENT 265,632 written
in 6 h (~1 M/day of write-then-delete); average 43 manifests per run, maximum 4,321. The response tables (0.8 GB;
`response_event` 50,821 rows since 2026-09-25, `response_metric` 2.64 M rows) had no retention. The same morning two
non-evidence events hid the picture: a 2.6 GB uncapped container json-log and Instrumental's ZooKeeper crash-looping on a
zero-byte transaction log (`log.91a0`), which took Kafka and 6 of 7 Flink jobs down; `piarchiver-broker` (not ours) was also
crash-looping, so 0 samples arrived from the OT feed (left to its owners).

**What changed.**
- Flink: one evidence artifact carries at most `--evidence-max-cycles` (**12**, env `CPLM_EVIDENCE_MAX_CYCLES`) cycles, with
  the per-cycle scores kept in `cycle_scores`; at most one artifact per loop and window kind every
  `--evidence-min-interval-min` (**60**, env `CPLM_EVIDENCE_MIN_INTERVAL_MIN`). Both pass through `04b`.
- Policy `episodes`: the Long job emits only on G7..G11 findings (G5 / G6 alone are context); Fusion emits on G14 /
  diagnosis, or when a health lane is PV-ineligible or limited (a merely configured lane no longer counts).
- cplm-api evidence consumer: orphan chunks are skipped with a warning (no 2 s stall); the count gate avoids reading
  payloads until all chunks are there.
- Retention: `retention_policy` row `RESPONSE` = **14 days** (new, `cpm-12`, online; 30 d would hold ~1.5 GB here);
  `Cplm__EvidenceExpiredGraceDays` = **1** (was the built-in 7, never forwarded by compose); `ix_response_event_created`.
- `cpm-12b` (cplm-api STOPPED, after at least 1 h of the new jar): removes expired tombstones and rewrites the evidence
  tables so the space returns.
- Daily check §7: `evidence tables N MB on disk` from `pg_total_relation_size` (WARN > 1536 MB, ACT > 3072 MB).
- Runbooks: `MARUN-DISK.md` §3 J (ZooKeeper zero-byte log: back up both volumes, MOVE the file out of `version-2/`, never
  rename in place) and the 2026-10-06 row; `MARUN-DAILY-CHECK.md` §1 (an uncapped json-log can be GBs) and §7.
- Final-review fixes: the capped G7 / G9 per-cycle artifacts take the **accepted** cycles first (first and last cycle
  kept, the rest evenly spaced; G9 follows G7's cycle ids when they line up), and the workbench counts accepted / total
  from `cycle_scores` ("showing k of N cycles"), so a capped window never reads "No accepted cycle" against its verdict.
  The throttle forgets a window the policy skips (a finding back after a PASS emits at once) and records state only
  when records were output. The RESPONSE purge keeps events a system model was created from. The RESPONSE row is in the
  lab and fresh-install schemas too. VM steps: `cpm-12` is followed by an `indisvalid` check (an interrupted
  CONCURRENTLY build leaves an invalid index: drop it and re-run); the `cpm-12b` guard prints the three tables' size
  (with `response_metric`) and `df -h /` BEFORE cplm-api is stopped.
- Left alone: the short-feature GIN index `ix_cplm_short_feature_results_method_run_ids` is used by `MethodRunResolver`.
- Plant actions already taken 2026-10-06 (before this release): log truncated, /tmp bundles deleted, `TRUNCATE
  analytics.evidence_chunk, analytics.evidence_manifest` (pinned = 0 checked; emission left ON), ZooKeeper log moved
  out; disk 1.4 → 11 GB free. See `prod_decision.md` §6.

**Tests.** Flink full suite 298 run, 0 failures, 2 skipped (baseline 289). cplm-api `Evidence|Response|SchemaV25` 50 / 50
(baseline 45). `test_build_release.py` 45 passed. `bash -n migration/daily-check.sh` clean; the new SQL prints an integer
on the lab Postgres. After the final-review fixes: Flink 307 run, 0 failures, 2 skipped; cplm-api 51 / 51;
`test_build_release.py` 45 passed; frontend `vitest src/components/Cpm/evidence` 107 passed, lint and build clean.

**End-to-end on the lab (Task 8 stage A, 2026-10-06, jar `19b95248`, cplm-api from fe0ee52c).** Full Flink swap (13
jobs cancelled, JM + TM recreated, Short with `--evidence-emit none`, Long / Fusion default `episodes` 12 cycles / 60
min, all six CPLM CAPABILITY records = `19b95248`); cplm-api with grace 1 d (lab override); `cpm-12` online
(`indisvalid` t). T0 = 10:29 UTC (24 h soak, stage B, pending).
- **Warm-up:** no CPLM output for ~30 min after a stateless submit (`SAMPLE_IDLENESS` 30 min holds the watermark while
  unfed partitions are idle). Expect the same at the plant.
- **Volume (G5..G15, TRANSIENT + EPISODE), 2 h window 11:15-13:16:** all loops 7,836 → 1,663/h, 101.3 → 10.0 MB/h, but
  the stateless restart cut the long tier from 161 to the 10 fed loops. **Like for like (the 10 fed loops, full hour):
  1,200 → 504/h (2.4×), 15.9 → 6.4 MB/h — below the 5× target.** Long 960 → ~264/h (3.6×; the throttle emits once
  per loop × kind per hour plus on signature changes, as designed). Fusion is unchanged at 240/h: it emits every
  window whenever the diagnosis is not PASS / NO_CALL / PENDING (INSUFFICIENT_DATA counts). The cycle cap, the plant's
  main lever, is not exercised: the lab has had 0 valid cycles since 2026-09-25. Max per run G9 = 1. G12 (Response
  job, outside CHG-049) ran at ~935/h after the restart.
- **Evidence still there:** episode G9 runs captured on the new jar read COMPLETE (EPISODE); a throttled run reads
  NONE + the RECONSTRUCT action (never an error). Reconstruction of a throttled run (kafka) → STANDARD/COMPLETE in
  ~17 s. Reconstruction of a 48-cycle G7 run (iotdb) emitted 48 `cycle_fit` + `cycle_scores` (cycles_total =
  cycles_emitted = 48, uncapped); the API serves 49 COMPLETE artifacts.
- **Consumer:** 0 `fail:` lines and 0 orphan / swept warnings from the swap to 14:00 across two cplm-api restarts
  (drill (b) included); lag 0, one member per group. **Drill (a):** Long cancelled + resubmitted; its first firing emitted
  30 of 30 loop × kind pairs at once.
- **RESPONSE 14 d:** the first sweep purged 7,308 events (7 kept: a system model was built from them).
- **cpm-12b** (cplm-api stopped 7.5 min, script 6 min 35 s): the three tables 5,059 → 3,606 MB; daily-check line 4,920 →
  3,552 MB (chunk 3,273 → 2,360, manifest 1,647 → 1,191, response_metric 137 → 54); 84,694 TRANSIENT deleted, 0
  EXPIRED; the ~1.05 M STANDARD replay manifests stay. On the lab the Docker VHDX grew 2.6 GB (no TRIM).
- Open for the SME / controller: Fusion throttle, or INSUFFICIENT_DATA no longer counted as a finding. The 24 h soak
  reading (stage B).

**Stress test on the lab (Task 9, 2026-10-06, jar `9622d11d` = Task 10 fusion policy + throttle; full results in
`docs/next-release/chg049-stress-results.md`).** Stopped in S1; S2-S8 not run; S9 deferred (cplm-api rebuild first).
- **S1 (161 loops) FAIL:** the Flink TaskManager ran out of heap after 25-30 min and the JVM did not exit (no
  `ExitOnOutOfMemoryError`): 0 TaskManagers, all 13 jobs RESTARTING until the TM was recreated by hand. The Short
  job's heap state (275 MB checkpoint at 30 min) could not be restored on the same TM, and a stateless Short OOMed again
  while replaying its backlog. The lab is left with Short cancelled (12 of 13 RUNNING).
- **Lab L1:** six active MQTT loop-sample sources on the same topics (five e2e leftovers) put every tuple on Kafka 6×;
  the Long tier then infers a 0 s sample period and never accepts a cycle (the cause of "0 valid cycles since
  2026-09-25"). The cycle cap and `cycle_scores` therefore remain unproven on the lab.
- Before the OOM the throttle held: 1,508 emissions over 805 loop × kind × tier series, 0 re-emits within 60 min
  without a signature change; max per run G9 1, G5 3; 0 evidence `fail:` lines; evidence lag < 2,000, one member.
- Findings for a follow-up: TM `-XX:+ExitOnOutOfMemoryError` (F1), a bound on the Short heap buffer and its recovery
  runbook (F2), ingestion guard against duplicate loop-sample sources + Long-tier duplicate-timestamp drop (L1).

**Stress re-run on the lab (Task 17, 2026-10-06/07, jar `b514d2b7` = CHG-049 + CHG-060..062; full results in
`docs/next-release/chg049-stress-results.md`, section "Re-run at plant × 3").** 161 loops at the 5 s grid = 33 tuples/s (plant × 3
= 87/s is not reachable at a 5 s grid; the grid change was refused), one source, 24 limit-cycle loops.
- **S1 PASS:** 4 h, no OOM; G9 max 25 manifests per run; 1,065 of 1,416 `cycle_scores` capped (cycles now accepted: L1 is gone);
  throttle 0 violations; 27.9k manifests/h, 49.9 MB/h TRANSIENT; TM post-GC heap ~510 MB, peak 709 MB. S2, S4a-d, S5, S6 (cpm-12b
  6,581 → 3,760 MB in 12.6 min), S8 (300k events purged in 5,000-event transactions, one 35.4 s), S11 PASS. S3 blocked (no
  episode can open until a 12h window has ≥ 0.95 coverage). S10 skipped (tool refused). S9 not started (cplm-api rebuild first).
- **Findings needing code:** F4 (P1) a slow Response fit expires the checkpoint, the task does not cancel and the TaskManager kills
  itself, restarting every Flink job (three times; Response left CANCELLED on the lab); F3 a reconstruction's colliding artifact ids
  keep the live run's TRANSIENT rows (mixed datasets in the served set).

## CHG-060 — Both Flink JVMs exit on an OutOfMemoryError (2026-10-06)

**Scope:** `infra/docker/docker-compose.yml` (JM / TM `FLINK_PROPERTIES`), the HA compose (JM, JM-2, TM, TM-2), the marun overlay
(JM, TM), `prod_decision.md` §4 / §6, `migration/MARUN-DAILY-CHECK.md` §4. Ships in the SME-batch release below. Commit b7fb65c1.

**What was wrong.** Task 9 S1 (161 loops on the lab, 2026-10-06): the TaskManager ran out of heap 25-30 min in. The JVM did not
exit, so the container stayed Up and all 13 jobs, the alarm jobs included, sat in RESTARTING until the TaskManager was
recreated by hand. Docker's `unless-stopped` only restarts a process that exits.

**What changed.** `env.java.opts.jobmanager` and `env.java.opts.taskmanager` = `-XX:+ExitOnOutOfMemoryError` in every
`FLINK_PROPERTIES` block (lab compose JM / TM, HA JM / JM-2 / TM / TM-2, marun overlay JM / TM). No heap dump (a dump over 1 GB on
the shared 96 GB disk is a disk incident). A TaskManager OOM now restarts the TM and the jobs resume from their checkpoint; a
JobManager OOM restarts the JM and, with no HA at the plant, the jobs are gone (daily check §4 shows fewer than 7: `04b`).

**Tests.** `pytest` 46 passed.

**End-to-end on the lab (Task 17, 2026-10-06/07).** `-XX:+ExitOnOutOfMemoryError` reaches the TM and JM JVMs (ps). No OOM in
~11 h. Every TM death (Docker crash, three self-kills from the Response job (F4), a `docker kill`) restored all jobs from their
checkpoints; a JVM exit is restarted by Docker (RestartCount 1 → 3), a `docker kill` is not (manual stop). The forced-OOM drill (S10)
was skipped: the test job was refused.

## CHG-061 — The Short buffer is bounded: one profile per loop, no duplicate samples, a hard per-loop cap (2026-10-06)

**Scope:** `src/flink` (`ShortProfileRegistry`, the Short buffer / `CplmShortFeatureStreamJob` options, `04b` arguments),
`migration/04b-submit-flink-jobs.sh`, `migration/daily-check.sh` + `MARUN-DAILY-CHECK.md` §4, `prod_decision.md` §3 / §4.
Commits 96f14511 (a), 31154549 + afdc1d53 (b).

**What was wrong.** The CHG-039 Short buffer lives on the heap. In the 2026-10-06 stress run its checkpoint reached 275 MB after
30 min; restoring it ran the TaskManager out of heap (15:22 UTC), and starting without state and replaying the backlog ran it
out again (15:39 UTC). Every buffered sample carried its own copy of the resolved dynamics profile (~117 members), and nothing
bounded the buffer when the watermark stalled.

**What changed.**
- (a) The buffer keeps one profile per loop (`ShortProfileRegistry`: content SHA-256 key, per-loop keyed MapState) and
  drops an exact duplicate `(loopId, eventTsMs)` at ingest. The state names moved to `-v2`, so a restore of an old checkpoint
  starts with an empty buffer. Bench, real tuples, heap backend: checkpoint 57.9 -> 27.1 MB (-53 %); heap per buffered sample
  3.33 -> 2.31 KB (-31 %; the target was 40 %, the measured figure is reported).
- (b) Hard per-loop cap: `--short-max-samples-per-loop` (0 = derived; 04b passes `${CPLM_SHORT_MAX_SAMPLES_PER_LOOP:-0}`).
  Derived cap = max(ceil(1.4 x 3960 s / grid), 1100) from the declared `grid_seconds` (fallback 5 s): **1,109 at Marun**
  (1.4 x the 792 samples of normal running, about 92 min of data; sized to the 1,100 MB task heap, see `prod_decision.md` §4). An
  explicit value > 0 overrides it with no floor. The oldest whole minutes are evicted; if the arriving sample's own minute is
  the oldest left it is dropped. Log `SHORT_BUFFER_CAPPED loop=... samples=... watermarkLagMs=... cap=... declaredGridS=...` at
  most once per loop per hour; Flink counter `shortBufferCapped`.
- (final review) A dropped exact duplicate is counted on the Flink counter `shortDuplicatesDropped` and logged as
  `SHORT_DUPLICATE_DROPPED loop=... ts=...` at most once per loop per hour. The Marun Flink log config
  (`infra/docker/flink-log4j-console.properties`, root ERROR) carries a WARN override for `ShortFeatureBufferFn`, so both lines
  reach the plant log. G0's duplicate condition is now inert for the short tier: the buffer drops the duplicate before the
  window maths, so `duplicate_timestamps` (`dup_ts` in `validate-loops`) reads 0 even on a doubled feed; the Kafka-tuple check
  in `scripts/validate-loops.sh` is the one that still detects it.
- Daily check §4: `SHORT_BUFFER_CAPPED` count in the TaskManager log over 24 h (WARN if > 0), with the recipe in
  `MARUN-DAILY-CHECK.md` §4.
- The `ShortProfileRegistry` javadoc figure was corrected (about 1.0 KB saved per sample, not 2.2 KB; comment only).

**Tests.** Flink full suite 319 run, 0 failures, 2 skipped (baseline 289). Bench with a stalled watermark: heap 145 MB at
130 min fed, 152 MB at 390 min (3 x the cap): flat. Final-review fixes: `ShortBufferCapTest` (1,109 at 5 s; a normal feed peaks
at 768 per loop, under 1,100) and `ShortBufferRestoreTest` (heap-backend snapshot and restore at the cap with two profiles gives
the same output as an uninterrupted run; `shortDuplicatesDropped` counted).

**End-to-end on the lab (Task 17, 2026-10-06/07).** 161 loops, 33 tuples/s, 4 h: no OOM, Short checkpoint ~55 MB / 5 s (Task 9:
275 MB / 65 s). With a partition held at a frozen timestamp the cap engaged at 45.5 min of watermark lag: 156 loops at 1,109,
156 `SHORT_BUFFER_CAPPED` WARN lines, `shortBufferCapped` 3,714, checkpoint flat at 81.4 MB, **peak TM post-GC heap 713 MB (design
estimate 738 MB)**; the release of 65 min of windows passed without a failure. A quiet partition alone never reaches the cap (idleness
releases the watermark at ~32 min). The Short job restored its state after every TM restart (output within a minute, no warm-up).

## CHG-062 — Duplicate loop samples are ignored, and a second overlapping source is refused (2026-10-06)

**Scope:** `src/flink` (`SignalMath`, the Long tier), `src/services/ingestion-service` (data-source API, subscriber manager),
`scripts/test-ot-loop-ingestion-e2e.ps1`, `migration/MARUN-CONTEXT.md` §12b, `prod_decision.md` §4.
Commits 538d4d9b (a), 06a953cf + 680c165e (b), this commit (c).

**What was wrong.** On the lab six active "E2E OT Gateway (mosquitto-test)" sources (five leftovers of the e2e script, which
created a source and never reused or reliably removed it) delivered every sample 6x. The Long tier then inferred a 0 s sample
period and found 0 oscillation cycles on the lab from 2026-09-25 onwards. Nothing in ingestion refused a second source on the
same topics.

**What changed.**
- (a) `SignalMath.filterHalfOpen` keeps the first sample of a repeated `eventTsMs`; `inferSamplePeriodSec` ignores zero
  diffs; the Long `onTimer` dedupes the rolling buffer by timestamp and the peer buffer by (loopId, timestamp). SYN-TIC x6 gives
  the same period and cycles as the clean series.
- (b) Ingestion refuses an overlapping `MQTT_LOOP_SAMPLES` source. Conflict = same normalized endpoint (scheme, lower-case
  host, default ports 1883 / 8883) AND (overlapping topic filters OR the same effective client id). API: 409
  `{error:"overlaps active source '<name>' (<id>)", field:"topics"}` on POST, on PUT (when active and a feed field changed) and on
  activate (when not already active). Subscriber manager: the oldest source wins (created_at, config_id); a loser is parked with
  `ConnectionError "duplicate feed: overlaps '<name>'"` and re-checked every 30 s, and a winner leaving logs "Starting subscriber
  '<name>' (duplicate-feed winner gone)". Same endpoint without overlap: one LogWarning (the Marun diagnostics-vs-PIDParams trap,
  `MARUN-CONTEXT.md` §12b). The real plant filter `OT/HDPE/+/+/+/PIDParams/+` against the lab filter
  `OT/+/+/+/+/PIDParams/+` is pinned as overlapping.
- (c) `test-ot-loop-ingestion-e2e.ps1` reuses its source by name (GET `/data-sources`, PUT the profile and activate, else POST,
  as `start-ot-loop-soak.ps1` does), deactivates `'OT Gateway (lab soak)'` while it runs and restores it in `finally`, and the
  cleanup moved into try/finally so a failed step no longer leaks a source. Parse-checked only (it needs the lab).

**Tests.** ingestion 237 / 237; Flink full suite 319 run, 0 failures, 2 skipped. The e2e script parses clean.

**End-to-end on the lab (Task 17, 2026-10-06/07).** One active source: 0 duplicate (loop, event_ts) keys; the Long tier reads a
5.06 s period and accepts cycles again (G7/G9 PASS on the limit-cycle loops). API activate of a leftover duplicate → 409; an SQL
re-enable → the subscriber manager runs one feed only (the older config wins and the newer is parked "duplicate feed"), and switches
back ("duplicate-feed winner gone") when the leftover is deactivated.

## CHG-075 — One slow G12 fit can no longer restart every Flink job: the fit budget is a deadline, Response checkpoints tolerate a busy operator (2026-10-07)

**Scope:** `src/flink` (Response job: `EstimatorSettings` deadline, `FitBudgetExceeded`, `ResponseEvaluator` censor branch,
`ZohSimulator` / `InputReconstruction` exact-ZOH speed-ups, `CplmCheckpointing` shared by Short and Response,
`ResponseFitBench`), `prod_decision.md` §4 / §6, `migration/MARUN-DAILY-CHECK.md` §4, `migration/deploy/build-release.py`
(two stale lines). Ships in release v2.7.0 below (`flink-jobmanager`). Commits 44245ba3, 829ac29e, 872f1393, 2b6ac121, 3527edaf.

**What was wrong.** Task 17 lab stress re-run (finding F4, 2026-10-06/07): the Response job's G12 fit ran inside one
`processElement` for minutes. Its 120 s checkpoint expired (0 tolerated failures, aligned), the restarting task could not
cancel within 180 s, and the TaskManager killed itself, so every Flink job, the alarm jobs too, restarted. After the restore
the job re-read the same input and wedged again: three TaskManager self-kills on the lab (03:47, 03:58, 04:16 UTC on 7 Oct).
The budget (`fitBudgetMs`) was only checked after a fit had finished. Cause of the slowness: `ZohSimulator` cached the
discretised model by the exact step length, so with real, jittered timestamps nearly every step ran `expm`, inside every
Jacobian evaluation at every delay, and `InputReconstruction` was O(n²). The Response job was left CANCELLED on the lab
(12 of 13 jobs) until this fix.

**What changed.**
- The G12 fit budget is a deadline the fit honours: `EstimatorSettings.deadlineNanos` = start + `fitBudgetMs` (default
  **20,000 ms**; job argument `g12-fit-budget-ms`). It is checked (with `Thread.isInterrupted`) in the OE theta loop,
  `refineDelay`, every BoundedLm evaluation, every 256 samples inside `ZohSimulator.simulate`, and every PEM order / nk
  iteration. Expiry throws `FitBudgetExceeded`, re-thrown before BoundedLm's generic catch, and `ResponseEvaluator` routes it
  to the existing censor branch: `NOT_ESTIMATED / BUDGET_EXCEEDED`, `evaluationState=CENSORED`, rejection
  `ESTIMATION:BUDGET_EXCEEDED`, plus the `budget_ms` and `budget_stage` outputs. Never a partial model. An interrupted
  (cancelled) fit re-throws and emits nothing; the event is evaluated again after the restore.
- Exact-ZOH speed-ups with results identical to before (parity 7.8e-14 relative, bound 1e-9): an `InputReconstruction`
  cursor (O(n) instead of O(n²)) and a closed-form first-order discretisation for FOPDT / IPDT (no `expm`).
- Bench `ResponseFitBench` (14,400 jittered samples = 4 h at 1 s, production grid θmax 600 s / 5 s, on the loaded lab host):
  FOPDT **5,007 s → 46 s**, same parameters to 2e-13; SOPDT 390 s after. At the plant's 5 s grid an event has at most
  2,880 samples (about 9 s FOPDT), inside the 20 s budget; long 1 s-grid events censor as `BUDGET_EXCEEDED` (ruling: keep 20 s).
- Checkpoints: the shared helper `CplmCheckpointing` (Short delegates to it unchanged: 180 s / 60 s). Response now checkpoints
  every 300 s with a 120 s minimum pause, timeout 900 s, 1,000 tolerable failures, unaligned after 30 s aligned, and
  **`DELETE_ON_CANCELLATION` (was RETAIN)**. Unaligned checkpoints cannot overtake a fit still inside `processElement`; a
  barrier waits at most about 20 s for the fit to stop, well inside the 900 s timeout.
- Not changed (deferred): `relTol` is plumbed but never applied to BoundedLm; LM non-convergence silently returns p0 as a
  valid trial; two further speed-ups were rejected because they moved fitted parameters by up to 1.3e-6 and need an SME
  decision (time rebase to t−t[0], the µs discretisation-cache key).

**Tests.** Flink full suite 334 run, 0 failures, 2 skipped (+ the fix-round tests). RED: the budget test timed out at 120 s on
the old code; GREEN 5.03 s with a 5 s budget.

**End-to-end on the lab (Task 21, 2026-10-07, the exact v2.7.0 build: jar `abbcf7af`, cplm-api from aa365097).** Full Flink swap
(12 jobs cancelled, JM + TM recreated, `-XX:+ExitOnOutOfMemoryError` in the TM, Short by hand with `--evidence-emit none`, the rest
by `ensure_flink_jobs.py`): **13 / 13 RUNNING, Response included**, no duplicates, all six CPLM CAPABILITY records = `abbcf7af`;
the Response `/checkpoints/config` reads 300 s / 120 s / 900 s / 1,000 tolerable / unaligned / delete on cancellation. T0 09:49:18 UTC;
go/no-go feed (161 loops, 24 limit cycles) from 09:54:24.
- 67 min watched (to 10:56): Response checkpoints **0 failed** in every JobMaster lifetime (latest chk 7-13 COMPLETED, 0.6-15.4 s,
  5-15 MB); evaluate operator busy max 22-542 ms/s (F4: pinned at 1000); **TaskManager RestartCount 0** (F4: three self-kills in ~30 min).
- `response_event` on the new jar: 3,919 events, **BUDGET_EXCEEDED 0, ESTIMATED 32, max `fit_ms` 822 ms**. No new step event in the
  hour (the step sim's loop is fed by the lab's own feed, so it was not run); the bench stays the production-size figure.
- Deviation (lab, not Response): four ZooKeeper session stalls of 31-40 s (JM 10:09 and 10:18, TM 10:23 and 10:34; VM load 40-55 on
  6 vCPUs, 4.2 GB swap) made every job lose leadership and restore from its checkpoint, as in Task 17 I1; every Response restart is
  "Job leader ... lost leadership", none from the job itself. **PASS.**

## CHG-076 — A reconstruction replaces the live artifacts it collides with (2026-10-07)

**Scope:** `cplm-api` (`EvidenceBlobStore.UpsertManifestAsync`, `EvidenceApiTests`), `prod_decision.md` §3 / §6. Ships in release
v2.7.0 below (`cplm-api`). Commit 61584c90.

**What was wrong.** Task 17 lab stress re-run (finding F3, S7): a capped live run and its uncapped reconstruction share
deterministic evidence ids (cycles 0-11 and `cycle_scores`). The consumer's ON CONFLICT kept the live rows, so the served set
mixed two datasets (96 `cycle_fit` from the reconstruction, 12 of them really from the live run, and a `cycle_scores` that said
78 / 12), and those 13 rows stayed TRANSIENT: the sweeper deleted them after 6 h while the 84 STANDARD rows stayed, so the
reconstructed set lost cycles 0-11 and its `cycle_scores`.

**What changed.**
- `EvidenceBlobStore.UpsertManifestAsync`: when the incoming manifest is a reconstruction (`RetentionClassOf == STANDARD`:
  provenance `analysis_run_id`, or purpose ≠ LIVE) and an unpinned row with the same `evidence_id` exists in PENDING /
  COMPLETE with a different sha256, its chunks are deleted and the manifest is reset to PENDING in ONE transaction
  (`SELECT … FOR UPDATE`, DELETE, upsert). The class becomes STANDARD unless it is EPISODE (kept); PINNED rows are untouched;
  a same-sha re-emit is a no-op; a live (TRANSIENT) re-delivery of a COMPLETE row stays a no-op; `method_run_id` /
  `gate_result_id` are kept.
- A reconstruction reviving an EXPIRED / FAILED TRANSIENT row also becomes STANDARD (before: it stayed TRANSIENT and was swept
  in 6 h).
- Not changed (deferred): `PutChunkAsync` could reject a chunk whose sha ≠ `chunk_sha256[chunk_no]` (a late-live-chunk race;
  unreachable through Kafka ordering, since live and reconstruction records share `method_run_id` and so the partition).

**Tests.** cplm-api `Evidence|Response|SchemaV25` 57 / 57 (+6). `EvidenceApiTests` 243-246 rewritten: an identical-sha re-emit
stays a no-op; a different-bytes reconstruction replaces the COMPLETE row.

**End-to-end on the lab (Task 21, 2026-10-07, cplm-api from aa365097, jar `abbcf7af`).** EVIDENCE_RECONSTRUCTION (iotdb) of a live
capped G9 run (`3ca06723`, FIC10406 12h, 25 TRANSIENT manifests, dataset `fbde2fed`): the Flink job finished in ~1 min and the stored
set is **299 manifests, all STANDARD / COMPLETE, one dataset (`b7a64a60`), all from analysis run 40afd5e0**: the colliding live rows
(cycles and `corners`) were replaced, 0 TRANSIENT left. **PASS** (F3 closed). Seen on the way, not CHG-076: under the lab load the POST
reported "Flink did not accept the submission in time" while the job ran, and the `analysis_run` row stayed `CREATED`.

## CHG-068 — ZooKeeper start guard: a zero-byte transaction log no longer crash-loops ZooKeeper (2026-10-07)

**Scope:** `infra/docker/zookeeper/zk-start-guard.sh`, lab `infra/docker/docker-compose.yml` (`zookeeper`: read-only mount + `command`),
`migration/instrumental/` (override + README for Instrumental's `instrumental-zookeeper`), `migration/daily-check.sh` §2,
`tests/ops/zk-start-guard.test.sh`, `prod_decision.md` §4 / §6, `migration/MARUN-DISK.md` J. Ships in release v2.7.0 below.

**What was wrong.** Seen 2026-09-26 (`log.7dbe`) and 2026-10-06 (`log.91a0`): a full disk leaves a zero-byte transaction log and ZooKeeper
3.8.x exits with `EOFException` at every start (upstream ZOOKEEPER-2332 / ZOOKEEPER-2376, fixed only in 3.9.3 / 3.10.0; ZOOKEEPER-2745,
data loss from an invalid snapshot after disk-full, is still open). Both Kafka brokers lose their coordinator and every Flink job restarts.
Renaming the file in place does not help (`log.<hex>.<anything>` is still parsed); it must leave `version-2/`.

**What changed.**
- `zk-start-guard.sh` is the container command: it moves every zero-byte `log.*` from `version-2/` to `quarantine/` (timestamped, never
  deleted) and then `exec`s `/etc/confluent/docker/run`. `ZK_TXNLOG_DIR` overrides `/var/lib/zookeeper/log`.
- Lab compose mounts it read-only and sets the command (takes effect at the next recreate of `ams-zookeeper`; NOT recreated during the go/no-go).
- Instrumental's ZooKeeper: compose override + `migration/instrumental/README-zookeeper-guard.md` (plant steps).
- Daily check §2 counts zero-byte logs in `microservices_zookeeper-logs` via a throwaway `alpine` or `python:3.11-alpine` container (WARN "cannot check"
  when neither image exists); ACT > 0 points to `MARUN-DISK.md` J.
- Not changed: the ZooKeeper upgrade to >= 3.9.3 (later item).

**Tests.** `bash tests/ops/zk-start-guard.test.sh` 7 / 7 (zero-byte and renamed zero-byte logs moved, real log and snapshot kept, idempotent, no `version-2/`);
`bash -n` on the guard and `daily-check.sh`; `docker compose -f infra/docker/docker-compose.yml config --quiet` OK.

**End-to-end on the lab.** Guard proven in a throwaway `cp-zookeeper:7.5.3` container 2026-10-07: zero-byte renamed log → quarantined → started;
lab `ams-zookeeper` not recreated during the go/no-go.

### SME review batch release **v2.7.0** — what to build and run (bundle 7 Oct 2026, plant deploy 8 Oct; manifest `migration/deploy/releases/v2.7.0.txt`)

- Go/no-go (user decision 2026-10-07, replaces the 24 h soak gate): about 6 h on the exact shipping build with all 13 lab jobs
  (Response included) decides the plant deploy; the 24 h soak keeps running in parallel and anything it finds after the gate
  becomes a follow-up patch.
- Updated services: **`ams-frontend`** (CHG-040 … CHG-048, CHG-050 … CHG-059, CHG-063 … CHG-067, CHG-069, CHG-049 G7 view), **`cplm-api`** (CHG-043, CHG-045, CHG-047, CHG-049, CHG-058, CHG-059, CHG-063, CHG-066, CHG-076),
  **`flink-jobmanager`** (image `ams-flink`, CHG-049, CHG-061, CHG-062a, CHG-075; the TaskManager uses it too: full Flink swap, cancel
  every job before `docker rm -f` of JM and TM, then the orphan-checkpoint sweep) and **`ingestion-service`** (CHG-062b: image
  `traverse-ingestion-service`, `docker load` and recreate; no schema).
- Marun overlay (CHG-060): the `FLINK_PROPERTIES` of JM and TM changed (`-XX:+ExitOnOutOfMemoryError`); `deploy.sh` applies the
  overlay, so the recreate in the Flink swap picks it up. Afterwards the flag is visible in the TaskManager and JobManager process arguments.
- New optional `.env` key (CHG-061): `CPLM_SHORT_MAX_SAMPLES_PER_LOOP` (unset = 0 = derived = max(ceil(1.4 x 3960 / grid), 1100),
  1,109 at Marun); `04b` passes it as
  `--short-max-samples-per-loop`.
- The Short job restarts with EMPTY state (CHG-061: state names moved to `-v2`); after the swap expect about 30 min of warm-up
  (`SAMPLE_IDLENESS`) before the short features and verdicts resume. Daily check §4 gains a `SHORT_BUFFER_CAPPED` line (WARN > 0 in 24 h).
- Schema (CHG-049): `cpm-12` online after `deploy.sh` (RESPONSE retention row, `ix_response_event_created`; then the
  `indisvalid` check must print `t`), then `cpm-12b` with cplm-api STOPPED, at a quiet time, only after the new jar has run
  at least 1 h and only if free disk >= 2 x the printed size of the three tables (VM step 6g). Optional `.env` keys `CPLM_EVIDENCE_MAX_CYCLES` (12)
  and `CPLM_EVIDENCE_MIN_INTERVAL_MIN` (60). The batch manifest must carry `!chg049-evidence`.
- Build: `mvn package` (Docker Maven, the jar is needed for CHG-049; no `--skip-jar`) → `python migration/deploy/build-release.py --release v2.7.0 --out release-out/v2.7.0-20261007`.
- **Built 2026-10-07 (GO 16:50 UTC after 7 h on the shipping build) — SUPERSEDED by the final bundle `v2.7.0-20261008` below; do not deploy this one:** `release-out/v2.7.0-20261007` (897 MB, SHA256SUMS 27/27 OK)
  from `feat/v25-next-release` head 848e49a1. Images: ams-flink 4c746777…, cplm-api 1dafd1f0…, traverse-ingestion-service fa4ab7ab…,
  ams-frontend 69de633d…; jar bfff05f0…. Plant procedure: `VM-STEPS.md` in the bundle (Flink swap with the ZooKeeper guard →
  app images → cpm-12 → cpm-13 → ≥1 h → cpm-12b → daily check).
- The batch manifest `migration/deploy/releases/v2.7.0.txt` (bcb65977) lists `!chg049-evidence`, `flink-jobmanager`, `cplm-api`,
  `traverse-ingestion-service` (CHG-062b; the compose/manifest name) and `ams-frontend`. Schema order at the plant: `cpm-12`
  (online), `cpm-12b` (cplm-api stopped, at least 1 h after the swap, free-space guard), `cpm-13` (online, additive; CHG-058 — VM step 6f runs it right after cpm-12; it may run before or after the cplm-api swap, but before the new endpoints are used).
- Marun Flink log config (CHG-061): `infra/docker/flink-log4j-console.properties` gains a WARN override for
  `ShortFeatureBufferFn` (root stays ERROR); the overlay mounts it, so the Flink recreate picks it up.
- Plant: `docker load` the `ams-frontend`, `cplm-api`, `ams-flink` and `traverse-ingestion-service` images; then the Flink swap from the VM steps (cancel every job, `docker rm -f ams-flink-taskmanager ams-flink-jobmanager`) → `deploy.sh --prod` (04b resubmits all seven; 7 RUNNING) → `200` on `/`; users press Ctrl+F5.
  cplm-api restarts its consumers: check each CPLM consumer group has exactly one member afterwards (SingleMemberGuard).
- ZooKeeper guard (CHG-068): the lab compose changed (applies at the next `ams-zookeeper` recreate). Plant: Instrumental's ZooKeeper gets the
  guard in this release's swap window, AFTER the Flink cancel + `docker rm -f` of JM and TM and BEFORE `deploy.sh --prod`: follow
  `migration/instrumental/README-zookeeper-guard.md` (about 1 min without a Kafka coordinator; STOP rule: not bound in 60 s → `up -d zookeeper` without the override).
  The generated VM steps (flag `chg049-evidence`) carry the block between the Flink `docker rm -f` and `deploy.sh --prod`, and both files ship in
  `ops/` (`OPS_FILES`; `test_build_release.py` 49 passed). The ZooKeeper upgrade to >= 3.9.3 is a later item.
- Proofs (CHG-040): the Loop Performance menu shows four task sub-headings; open a loop in the Loop Explorer, then
  Investigation from the menu: the same loop is open without picking it again. (CHG-041) on Investigation, scroll to the
  bottom: the LOOP / LOCATION / PERIOD bar stays at the top. (CHG-042) Loop Explorer on any loop opens with the
  Loop summary card above the tabs; a non-blocking readiness banner reads "Configuration limits" in neutral grey.
  (CHG-043) `GET /api/v1/cpm/fleet/summary` carries `statuses` whose values add up to `loops.monitored`; the Overview shows
  the five-state operating picture and a Readiness strip at the bottom.
  (CHG-045) the Overview queue rows carry a High / Medium / Low priority badge and a reason line; `fleet/rankings?orderBy=priority`
  returns `shelvedCount` and per-row `priority`.
  (CHG-046) loop facets carry captions: SIGNAL QUALITY / INSTRUMENT HEALTH / DIAGNOSIS pills, "N% in band" bars; a live value
  older than 10 min shows "Uncertain · last value …".
  (CHG-047) loop trends: "PV / SP (unit)" left, "OP (%)" right, Fit to data / Engineering range switch, band legend +
  caption. **Plant data step:** load PV units with the registry bulk import (`pv_unit` column; a ranges-only CSV keeps
  them) — until then axes read "(unit not set)".
  (CHG-048) Loop Explorer › Summary trend has 8h (live) / 24h / 7d / 30d / Custom, ‹ / ›, Live and "Open in Historical ›",
  which opens Historical on the same loop and period.
  (CHG-067, was CHG-049) the evaluated window is a labelled band on the trend; the header Diagnosis pill opens that window with
  "Compare with now" (a second live 8 h trend on the same scale).
  (CHG-050) Evidence Workbench and Investigation open with a one-line "Showing … · Change ▾", the verdict / conclusion on
  the first screen, evidence and reasoning in collapsible sections; scroll down and a "Back to conclusion ↑" strip docks
  under the context bar.
  (CHG-051) no engine codes in the main text: the Workbench G15 view reads "Leading cause Oscillation — tuning", the
  Investigation card "Oscillation confirmed", Explorer "Fast self-regulating"; open "Advanced — engine trace (raw codes)" to
  see the exact codes; durations read "45 min" / "24 h".
  (CHG-052) gate chips read "⬤ G4 Strong", "◯ G5 Not seen", "▲ G15 Confirmed" with a legend under the strip; on the
  Performance matrix red appears only for confirmed conditions and failed checks.
  (CHG-053) Investigation › Key facts on an oscillating loop with no clean cycle reads "Oscillation period: Not calculated —
  no clean oscillation cycle" (not 0.00 s); an excluded-mode window compares as "N/A", without a 0 % confidence.
  (CHG-054) Investigation › Recent windows: each tile reads "Ends <date time zone>" / "24 h · <verdict>", with ‹ Newer /
  Older › paging; every window picker uses the same "24 h · ends …" name.
  (CHG-055) Evidence Workbench › Explain › Why this result shows "Measured vs required" rows with the profile's thresholds;
  Investigation's conclusion lists Observed / Possible cause (not confirmed) / Ruled out / No evidence.
  (CHG-056) no "% confidence" anywhere: results read "evidence score 97" with the meaning beside the Investigation conclusion;
  a capped score says why (e.g. "capped at 89: a valve cause cannot be confirmed without valve position").
  (CHG-057) System Response on a loop without events explains why and links to the G12 step-test settings and Historical;
  a disabled action shows its reason under the button.
  (CHG-058) Investigation › Loop notes saves a note on a loop with no open episode, and does not acknowledge anything unless the
  box is ticked; `SELECT event_id FROM analytics.investigation_reference LIMIT 1` works (the column exists).
  (CHG-059) `GET /api/v1/cpm/fleet/summary` → `capability` carries `vpNotInstalled` / `vpNotApplicable` / `peersNotApplicable`;
  readiness for a loop carries `notes` and `tag_vp.state`. **Plant data step:** with the process owner, mark loops on drives or
  without positioner feedback (registry CSV `vp_applicability`, `peer_applicability`, or the wizard) — until then every unmapped VP
  counts as expected, which is the old behaviour.
  (CHG-063) `GET /api/v1/cpm/events/page?state=open&page=2` returns `total`, `counts` and 20 events; Loop Events tabs show counts,
  the pager reads "21–40 of N", searching a loop tag finds its episodes whatever their rank, and `/cpm/events?event=<any id>` opens
  that episode.
  (CHG-064) a loop whose latest window is confirmed shows "Instrument health: Not configured · not checked", and its Loop summary
  card / Investigation conclusion list "Basis" and "Not checked"; a gate passed without its input reads "OK on available data".
  (CHG-065) no "1.00"-style or "%" evidence scores anywhere; Replay and the Historical good-error overlay show %; the Historical
  verdict lane says "Confirmed" for a confirmed finding; Replay G0–G4 summary rows show values.
  (CHG-066) `GET /api/v1/cpm/fleet/heatmap?health=missing-binding` answers 200 with `observabilityFlags` per row; Performance reads
  "N monitored loop(s) in scope" and its matrix shows "OK on available data" where an input is missing.
  (CHG-069) from a loop page the menu's Overview and Performance open on all loops, with no site filter and no selected loop.
- Rollback (CHG-049): reload the pre-release images (`pre-<release>-images.txt`) for `ams-flink`, `cplm-api` and `traverse-ingestion-service` and repeat the
  Flink swap; the RESPONSE retention row and the index can stay (harmless to the old build).
- Proofs (CHG-049): 7 jobs RUNNING with one `jarSha256`; daily check §7 `evidence tables N MB on disk` under 1536 MB after
  `cpm-12b` and flat the next morning.
- Proofs (CHG-060..062): the TaskManager process carries `-XX:+ExitOnOutOfMemoryError`; 7 jobs RUNNING after the warm-up; daily
  check §4 `Short buffer cap` reads OK; a second overlapping `MQTT_LOOP_SAMPLES` source is refused (409) instead of doubling the feed.
- Proofs (CHG-075 / CHG-076): the Response job is among the 7 RUNNING and its checkpoints complete (JobManager
  `/jobs/<id>/checkpoints`: `failed` stays 0); `ams-flink-taskmanager` RestartCount stays 0 (daily check §2); `BUDGET_EXCEEDED`
  censors in `analytics.response_event` are normal under load (daily check §4). A reconstruction's artifacts read STANDARD /
  COMPLETE with one dataset (no TRANSIENT rows left from the live run).
- Known, documented, not fixed in v2.7.0 (F5, user decision 2026-10-07): TaskManager `OutOfMemoryError: Direct buffer memory` in the Kafka fetchers during a mass restore (seen once on the lab at 13 jobs, not reproduced in 5 trials; the TaskManager stays up and the tasks restart from checkpoints). Symptom, numbers and the prepared plant patch (framework off-heap 256m + process.size 3712m, no image change) are in `prod_decision.md` section 6; daily check §4 gains a WARN line; apply the patch if it appears on two days or during a normal deploy.

- **Final bundle (2026-10-08 05:35 UTC):** `release-out/v2.7.0-20261008` (897 MB, head `1db5f415`, SHA256SUMS 27/27) supersedes `release-out/v2.7.0-20261007` (head 848e49a1; same images/jar source, but its src archive lacks the F5 daily-check line and records). Image archives: ams-flink `abc7ee47…`, cplm-api `8dc5dff3…`, traverse-ingestion-service `8e0a74fc…`, ams-frontend `5de936d7…`; jar `27e400bf…`. The plant runs its `VM-STEPS.md` (generated from 1db5f415).

## OPS — CPLM database export for hand-over: `migration/backup-cplm-db.sh` (2026-10-08, no CHG number: no service, schema or image change)

**Scope:** new `migration/backup-cplm-db.sh`; `prod_decision.md` section 8. No service is updated, no migration runs, no release is needed.

**What it does.** Writes `traverse_cplm` (schema + data: loop registry, calculated KPIs, gate / short / long feature results,
event frames, response, evidence) as ONE SQL script that creates the database and ends with a per-table row-count self-check.
One exported REPEATABLE READ snapshot covers pg_dump, the counts and the hypertable copies (consistent while the consumers write).
No owners / grants; partitions load through the root; lab Timescale hypertables become plain tables; `\restrict` lines stripped
(`--keep-restrict` keeps them). Options: `--gzip`, `--sample-rows N`, `--inserts` (GUI tools), `--verify` (trial restore into a scratch DB, then drop;
not at Marun), `--container` / `--user` / `--db`. Refuses a short output disk; a broken stream or a file without the footer is deleted
and reported as FAILED.

**Script to run.**
- Plant: `bash migration/backup-cplm-db.sh --gzip --out /var/tmp/cplm-export`
- Lab:   `MSYS_NO_PATHCONV=1 bash migration/backup-cplm-db.sh --container ams-postgres --user ams_user --gzip --out <dir>`
- Restore (receiving team): `gunzip -c traverse_cplm-<ts>.sql.gz | psql -U postgres -v target_db=traverse_cplm` → last line `restore check OK`.

**Tests.** `bash -n` OK. Lab run 2026-10-08 (9.1 GB, 38 tables, 5,984,968 rows, 3 hypertables): snapshot, counts, schema and
data streamed to 1.8 GB gzip, then the lab host ran out of commit memory (44.9 / 45.7 GB, kernel leak) and the WSL VM restarted
mid `evidence_chunk`; the truncated file was deleted and the end-of-file guard added. Complete (all rows) lab export + restore check: pending.
Sample mode `--sample-rows N` (added the same day: full schema, first N rows per table, foreign keys NOT VALID, sequences at source values):
lab 2026-10-08 `--sample-rows 10 --verify` -> `traverse_cplm-20261008T104631Z-sample10.sql` (672 KB; 38 tables, 70 indexes, 17 FKs) and
`restore check OK: 38 tables, 257 rows`; scratch DB dropped. The trial restore caught and fixed three bugs before that: `docker exec -i`
inside the table loops ate the loop's stdin (only the first table was written; loops now read fd 3), setval booleans printed as `t`,
and pg_dump's `client_min_messages = warning` hid the OK notice.

## DEPLOYED - Release v2.7.0 at Marun (2026-10-10, Flink jobs RUNNING since 09:17 UTC)

**Live:** CHG-040..048, 058, 059, 063..066 (SME batch; ams-open-8c's SME #12 = CHG-067), CHG-049, 060, 061, 062, 068, 075, 076.
Bundle `release-out/v2.7.0-20261008` (head `1db5f415`, SHA256SUMS 27/27 on the VM).

**Services updated (all on the new image, verified container image id = loaded image id):**
- `ams-flink-jobmanager` + `ams-flink-taskmanager` (`ams-flink:1.0-SNAPSHOT`, jar `27e400bf…`): 7 jobs RUNNING, 16 slots.
- `traverse-cplm-api` (`ams-cpa-cplm-api:latest`): 7 consumer groups `traverse-cpa-cplm-*`, 1 member each.
- `traverse-ingestion-service` (`ams-cpa-traverse-ingestion-service:latest`).
- `ams-frontend` (`ams-cpa-ams-frontend:latest`).
- Instrumental's `instrumental-zookeeper`: recreated with the CHG-068 start guard (project `microservices`,
  `docker-compose.instrument-only.yml` + `zookeeper-start-guard.override.yml`); 75 topics, 0 under-replicated; backup `/var/tmp/zk-backup-v2.7.0`.

**Scripts run (in order):** `sha256sum -c` → rollback list `/tmp/pre-v2.7.0-images.txt` (49) → `docker load` x4 →
`tar -xzf src-1db5f415.tar.gz -C /opt/AMS-open` (+ `RELEASE-COMMIT`) → jar copy → cancel 7 jobs, `docker rm -f` JM + TM →
ZooKeeper guard → compose `up -d --no-deps --no-build --pull never flink-jobmanager flink-taskmanager cplm-api traverse-ingestion-service ams-frontend`
→ `ALLOW_FLINK_SUBMIT=yes bash migration/04b-submit-flink-jobs.sh` → checkpoint orphan sweep → `ops/cpm-12` (index valid `t`) →
`ops/cpm-13` → `migration/02-apply-schemas.sh` (0 tables not owned by ams_user) → stop cplm-api, `ops/cpm-12b`, start →
`migration/daily-check.sh` (all OK; evidence tables 32 MB, from 2.1 GB).

**Deviations from VM-STEPS (fix in build-release.py before the next bundle):**
1. VM-STEPS had no source-extract step; done by hand before any script (earlier releases had it).
2. `deploy.sh --prod` stopped at compose up: `curlimages/curl:8.9.1` (emqx-init) and `minio/mc` (minio-init) had been pruned
   from the plant and cannot be pulled offline. Worked around with `--no-deps` on the five services + 04b by hand. Images re-shipped
   in `release-out/init-images-20261010` (curl `c22f31f7…`, mc `768ac82e…`); load them so a full `deploy.sh --prod` works again.
3. cpm-12b ran ~10 min after the Flink swap instead of ≥ 1 h: recent TRANSIENT evidence deleted, refills from new runs. No other effect.
4. `sudo` password prompts swallow the rest of a pasted block: split blocks at the first `sudo`.

Flink downtime 09:08-09:18 UTC (no HA, fresh window state; 12h/24h verdicts need up to a day).
Same-day incident before the deploy (disk 100 %, ZooKeeper zero-byte log, broker / OT publisher chain): `prod_decision.md` section 6.

## CHG-077 — Valve position is declared per loop; a loop without one is never "degraded" or "VP not mapped" (2026-10-10)

**Source:** user, 2026-10-10 (item 1: "vp should be optional ... if not it will not show degraded or vp not mapped throughout the loop;
when the loop has vp but we don't map it, it should show degraded / reduced confidence"). **Scope:** **`cplm-api`**
`Services/CpmLoopRegistryReads.cs` (+ `tests/cplm-api.Tests/OptionalInputsTests.cs`); **`ams-frontend`** `optionalInputs.ts`,
`OptionalInputFields.tsx`, `AddLoopWizard.tsx`, `registryShared.ts`, `ProfileAside.tsx`, `conclusionBasis.ts`, `summaryText.ts`,
`evidence/VerdictCard.tsx`, `evidence/GateEvidenceWorkspace.tsx`, `evidence/ExplainWhy.tsx`, `GateEvidencePanel.tsx`,
`investigation/confirmationCopy.ts`, `investigation/HypothesisPanel.tsx`, `CpmInvestigation.tsx`, `LoopRegistry.tsx` (+ tests).
**No schema** (the setting is `cpm.loop_registry.engineering.vpApplicability`, CHG-059). Commit bef2fe8e.

**What was wrong.** The per-loop declaration existed (CHG-059, a four-way select), but the registry stamped `NO_VP` on every loop
without a VP tag, so the State pill read "Degraded"; "Not installed" still counted as a gap ("OK on available data", "not checked");
raw flag pills, the G14 prose and the wizard note said "no valve position mapped" whatever the loop had.

**What changed.**
- Wizard: one checkbox "This loop has a valve position (positioner feedback)", saved explicitly (EXPECTED / NOT_APPLICABLE); an edit
  shows what the loop is today (declared, or derived from the command path). The G14 note shows only when ticked and no VP tag is mapped.
- cplm-api: `NO_VP` / `NO_UPSTREAM_LINKS` only where the loop declares the input (the registry's "Degraded" follows).
- UI: NOT_INSTALLED and NOT_APPLICABLE both mean "this loop has no valve position": no NO_VP pill, no "OK on available data", no
  "not checked" line, no limitation; G14 reads "does not apply". The client-side filter also covers windows the engine still flags.
- Ticked and unmapped: unchanged — Degraded, "OK on available data", a valve cause stops at suspected (evidence score capped at 89).
- **Not changed (handed to the gates owner):** the Flink engine still emits `NO_VP` and the 0.89 cap without reading the declaration;
  the "capped at 89" note can therefore still appear on a valve claim of a no-VP loop until the engine reads it.

**Tests.** cplm-api `OptionalInputsTests` 28/28 (new: NO_VP / NO_UPSTREAM_LINKS by declaration). Frontend `optionalInputs.test.ts`
(new: `flagsForLoop`, `vpAbsent`, registry State), `conclusionBasis.test.ts`. **Lab (2026-10-10):** FIC10503 edited in the wizard
(unticked) → saved `vpApplicability: NOT_APPLICABLE`; registry "Valve position: None on this loop — G14 does not apply", Observability
shows only "No peer links"; Explorer G10 "Not seen" (no "on available data"); Performance G14 panel has no NO_VP pill. After the cplm-api
rebuild: FIC10503 flags `[NO_UPSTREAM_LINKS]`, B2_027PIC (expected, unmapped) keeps `[NO_VP, NO_UPSTREAM_LINKS]`. Wizard at 390 night.

## CHG-078 — Readiness hints in plain words; a signal value is "live" or its age, never both (2026-10-10)

**Source:** user, 2026-10-10 (item 2). **Scope:** **`cplm-api`** `Controllers/CpmReadinessController.cs`; **`ams-frontend`**
`explorer/summary/OperatingState.tsx` (+ `liveSource.test.ts`). Commit e8cf8773.

**What changed.** Readiness messages carried API routes ("Add asset relationships, then POST /cpm/loops/{id}/republish-evidence",
"POST /api/v1/cpm/loops/activate", "see /cpm/pipeline-status"); they now name the screen and the button. The Loop Explorer PV / SP / OP /
MODE cards read "live" while the feed is current and "last received 13 days ago" once it has stalled (was "live · 13d ago"), in the one
CPA age format.

**Tests.** `liveSource.test.ts` (3). **Lab:** after the cplm-api rebuild, FIC10503 readiness reads "Add the loop's upstream / peer links
in the asset model, then use "Re-project links & republish evidence" on this loop in the Loop Registry." The lab feed is stopped, so
the cards show the stored-value path ("last stored 2 days ago"); the stalled-live path is covered by the unit test.

## CHG-079 — Modal inspectors are centred again on pages with the loop context bar (2026-10-10)

**Source:** user, 2026-10-10 (item 5, Calculations screenshot). **Scope:** **`ams-frontend`** `styles/cpm-context.css`, `CalcDrawer.tsx`.
Commit 82fb55df.

**Cause.** The CHG-041 sticky rule `.cpm-screen .cpm-inspector { top: var(--cpm-context-h) }` out-ranked `.cpm-inspector--modal
{ top: 50% }`; with `translate(-50%, -50%)` the Calculations dialog sat about 230 px above the screen, its title and Close under the
header. The rule now applies to docked inspectors only (every modal inspector on a context-bar page was affected). Also: spacing
between the Definition tab's description and the Contract head.

**Lab.** Calculations → a row: dialog top 164 px of 900 (1440 day), 117 of 844 (390 night), 214 of 1000 (768 day), head visible.

## CHG-080 — Zoom area / Undo / Reset stay on the Trend page when a From/To window is pinned (2026-10-10)

**Source:** user, 2026-10-10 (item 3). **Scope:** **`ams-frontend`** `Designer/TrendCore.tsx`, `Designer/TrendPage.tsx`. Commit 7304d5f4.

**Cause and change.** The Trend page hides TrendCore's time-bar for a pinned window (its range / step / Now buttons drive the internal
window) and the zoom controls lived inside it. TrendCore gets an opt-in `showZoomBar`: with the time-bar hidden it shows the window's
clocks and Zoom area / Undo / Reset alone; a newly pinned window resets the zoom. The canvas trend symbol does not opt in (unchanged).

**Lab.** `/trend?tags=…fic10503.pv,sp&from=…&to=…`: zoom bar present (time-bar absent); a dragged zoom enables Undo / Reset, Reset
disables them again; live mode unchanged; 390 night fits (no horizontal scroll).

## CHG-081 — SuperAdmin role: only it holds Gate Configuration, Administration, Pipeline Health and Governance (2026-10-10)

**Source:** user, 2026-10-10 (item 4: "create a user super admin; only he can have gate config and the administration side, pipeline
health, governance; this super admin will be in my hand"). **Scope:** **migration `scripts/cpm-14-superadmin-role.sql`** (+ rollback),
**`traverse-auth-service`** `rbac/permission-catalog.ts`, `utils/roles.ts`; **`display-service`** `Program.cs` (`IsAdmin`);
**`ams-frontend`** `App.tsx`, `nav/navItems.ts`, `ProfileAside.tsx`, `explorer/LoopModelCard.tsx`, `evidence/ExplainPanel.tsx`,
`evidence/ExplainWhy.tsx`, `Administration/UserManagementConfig.tsx`, `Designer/ShareDialog.tsx` (+ tests); `build-release.py`
OPS_FILES. Commits ea554d0d, b372fda8.

**What changed.**
- `cpm-14` (traverse_auth, one transaction, idempotent): role `SuperAdmin` with every permission; the SuperAdmin user from psql
  variables (bcrypt via pgcrypto, no password in the repo); **aborts before revoking anything unless an active SuperAdmin exists**;
  then `cpm.config.*`, `admin.users.edit`, `admin.audit.view`, `rbac.manage`, `ingestion.view`, `ingestion.manage`, `system.manage`
  leave every other role and those users' sessions end (`credentials_changed_at`).
- auth-service catalog: SuperAdmin system role; those keys SuperAdmin-only by default (a role "reset to default" keeps it so).
  Bulk import cannot create SuperAdmins (deliberate).
- UI: Pipeline Health and Governance need `system.manage` (menu + route); Administration no longer opens on `asset.edit`; the
  "Effective configuration" / "Configuration this run used" buttons and the explain-panel configuration read need `cpm.config.read`
  (the why-rows fall back to the run's own provenance). SuperAdmin counts as an admin for display ownership (display-service, ShareDialog).
- **Server enforcement:** Gate Configuration (cplm-api `cpm.config.*` policies), Administration (auth-service / ingestion-service keys)
  are enforced server-side. Pipeline Health and Governance read shared `analytics.view` endpoints also used by other pages: those two
  pages are gated in the UI only.

**Tests.** auth-service `tsc` clean; display-service builds; frontend tests for the hidden configuration buttons; build-release pytest 49.
**Lab (2026-10-10):** cpm-14 run → `superadmin_users 1, superadmin_keys 38, grants_revoked 17, roles_reduced Admin, Engineer`; re-run →
0 revoked. Logins: superadmin (role SuperAdmin, 38 keys) → `/configuration/catalogue` 200, `/configuration/effective` 200,
`/api/auth/users` 200; admin (25 keys) → 403 / 403 / 403, CPM reads 200. UI: admin's menu has no Gate Configuration, Pipeline Health,
Governance, Administration, no "Effective configuration" button, `/cpm/config` redirects to the Overview; superadmin sees all four.
The lab superadmin's password is in `infra/docker/.env` (`LAB_SUPERADMIN_PASSWORD`, git-ignored).

### Patch release **v2.7.1** — what to build and run (CHG-077 … CHG-081)

- Updated services: **`ams-frontend`** (CHG-077 … 081), **`cplm-api`** (CHG-077, CHG-078), **`traverse-auth-service`** (CHG-081),
  **`display-service`** (CHG-081). No Flink, no ingestion change.
- Migration: **`ops/cpm-14-superadmin-role.sql`** against `traverse_auth` (one transaction). Choose the SuperAdmin username / email /
  password first; type the password on the VM only:
  `docker exec -i instrumental-postgres psql -U postgres -d traverse_auth -1 -v ON_ERROR_STOP=1 -v su_username=superadmin -v su_email=superadmin@local -v su_password='<secret>' < /tmp/v2.7.1/ops/cpm-14-superadmin-role.sql`
  → last line `cpm-14 OK | 1 | <keys> | <n> | Admin, Engineer…`. Every Admin / Engineer is logged out once; log in as the SuperAdmin
  and check Administration opens.
- Order: load images → swap `traverse-auth-service`, `cplm-api`, `display-service`, `ams-frontend` → run cpm-14 → check.
- Rollback: previous images; `ops/cpm-14-superadmin-role.rollback.sql` gives Admin its keys back (the SuperAdmin role / user stay, harmless).
- Plant check after deploy: an Admin login shows no Gate Configuration / Pipeline Health / Governance / Administration; a loop whose
  registry checkbox is unticked shows no "Degraded" for VP; Calculations row dialog centred; Trend pinned window keeps Zoom area.
- **Deferred (user, 2026-10-10):** Overview operating-picture KPIs ("Healthy 0": HEALTHY maps only NORMAL / NONE / HEALTHY, which the
  fusion never writes; STALE mixes "no fresh result" with "insufficient data") — more research first, then its own change.

## CHG-082 — Overview KPIs, Phase 1: one classification behind every KPI tile and its drill-down (2026-10-10)

**Source:** user, 2026-10-10 ("every kpi should have drilldown — prove why it is like this"); rules and evidence in
`kpi_calculation_logic/KPI-LOGIC.md` (Phase 0: commits 85aa39fe, 43a1ac87). **Scope:** **`cplm-api`** `Data/FleetKpiSql.cs`,
`Services/Kpi/FleetKpiModels.cs`, `FleetKpiClassifier.cs`, `FleetKpiRows.cs`, `Controllers/CpmFleetKpiController.cs`
(+ `tests/cplm-api.Tests/FleetKpiClassifierTests.cs`, `FleetKpiEndpointTests.cs`). **No schema, no UI yet** (Phases 2–5). Commit 38dc60d5.

**What it is.** `GET /api/v1/cpm/fleet/kpis` and `GET /api/v1/cpm/fleet/kpis/loops?kpi=` (plant scope, paging, search). Each
monitored loop is classified once from its newest LIVE 24 h result:
- state: assessed / not assessable (with reason) / stale (> 1 h) / never evaluated;
- outcome: acceptable / no fault but out of mode / finding (suspected + confirmed) / symptom only;
- conditions: in normal mode (≥ 95 % AUTO / CASCADE), oscillating, valve, effort, saturated (> 10 % at an OP limit).
Every tile count and its drill-down come from the same classification; each drill-down row carries the deciding value against its
threshold, the window and the inputs to reproduce it. Thresholds: config `Cpm:Kpi:*`, decided against published practice
(Emerson guidance, Bayer / PlantTriage, OPC UA, ISA-18.2, Horch) — `KPI-LOGIC.md` section 6.

**Tests.** Unit: every rule edge (95 % exactly, 10 % exactly, 1 h exactly, each not-assessable reason, each band) and reconciliation
(states sum to monitored, outcomes sum to assessed, each figure = its list). Lab DB: 7 probe loops → figures equal drill-down totals.
Lab-registry test classes `FleetStatusSqlTests`, `FleetLatestSqlTests`, `KpiConsistencyTests`, `FleetKpiEndpointTests` now run in the
existing `instrument-bindings-lab` collection (they failed when run in parallel with registry-writing tests). Full suite: the KPI and
fleet tests pass; two failures remain in code not touched here and fail alone too — `FleetPrioritySqlTests` (lab DB read timeout under
load) and `MethodRunLookupIndexTests` (plan assertion vs the lab's compressed Timescale chunk).
**Lab (rebuilt cplm-api):** 231 monitored → 165 stale (the lab feed is stopped), 65 never evaluated, stale drill-down 165 rows; query
0.27–0.59 s on a quiet DB (two probes per loop), behind the 15 s fleet cache.

## CHG-083 / CHG-084 / CHG-085 — Overview KPIs, Phases 2–3 and the redesign: cards, drill-down, change since yesterday (2026-10-10)

**Source:** user, 2026-10-10 (every KPI with a drill-down that proves it; then "design the KPIs like the attached image" and "properly
design the KPI detail page"). Rules: `kpi_calculation_logic/KPI-LOGIC.md` (sections 3, 6, 10). **Scope:** **`ams-frontend`**
`api/cpm/fleetKpis.ts`, `components/Cpm/kpi/*` (`fleetKpiView`, `kpiMeta`, `kpiProof`, `KpiCard`, `KpiRowsTable`, `useFleetKpis` + tests),
`overview/OperatingPicture.tsx`, `CpmKpiDrilldown.tsx` (route `/cpm/kpi`), `CpmOverview.tsx`, `cpaHref.ts`, `nav/cpmTasks.ts`, `App.tsx`,
`styles/cpm-loop-summary.css` (removed: `overview/operatingStates.ts` + test); **`cplm-api`** `FleetKpiSql` (`@asOf`),
`CpmFleetKpiController` (`previous`), classifier outcome `NoFaultLimited`. Commits f074a02e, 61620920, 2526efaf.

**What changed.**
- CHG-083 (Overview): the operating picture reads `GET /fleet/kpis` — six compact cards (performing acceptably, in normal mode,
  oscillating, valve, effort, saturated), each with icon, change since 24 h ago, count, label and share of a named denominator; the
  whole card opens its drill-down. Coverage row: not assessable (with reasons) / stale / never evaluated + the state bar (every
  monitored loop in one segment, legend links). Replaces the CHG-043 states ("Healthy" was always 0).
- CHG-084 (drill-down `/cpm/kpi?kpi=&reason=&site=`): back link, summary cards (number + change, threshold, basis, computed), proof
  panel (rule, formula, why + reference), the loops behind the number (server total = card count, "matches the card") with the
  measured value on a bar against the threshold, verdict, window, inputs to check next and proof links (Loop, Window, Calculations,
  Trend); reason filter for not assessable; search; paging; cards under 760 px.
- CHG-085 (design + change): KPI cards per the user's reference image (OpenBridge icons and tokens); cplm-api `fleet/kpis.previous`
  = the same classification as of now − 24 h; the card shows the change of the share in points, green / red by the KPI's good
  direction.
- Rule fix found in the lab: a no-fault loop at an OP limit (> 10 %) is not "performing acceptably" (outcome *No fault, but out of
  mode or at limit*). On KPI pages `NO_CALL` / `INSUFFICIENT_EVIDENCE` read "No fault found" (the app-wide vocabulary still says
  "Not evaluated yet" for `NO_CALL` — open, to decide).

**Tests.** Frontend: `fleetKpiView`, `kpiProof`, `kpiMeta` tests (bar sums to monitored, tones, wording, deciding value vs threshold,
"not measured" never 0, proof links, change direction per KPI); full suite 445 / 446 (the known EventDetail timing flake passes
alone); lint, tsc, build clean. cplm-api: `FleetKpi*` 24 / 24 (previous snapshot test added).
**Lab (2026-10-10):** demo site `kpi_demo` (`kpi_calculation_logic/sql/03-lab-kpi-demo-loops.sql`, removable with `-v action=cleanup`):
10 loops → acceptable 2, in normal mode 6 / 7 (−14 pts), oscillating 1 / 6 (−17 pts, green), valve 1 / 6 (+17 pts, red), saturated
1 / 7, not assessable 2 (incomplete 1, manual 1), stale 1, never 1; drill-downs list exactly those loops with "Sample completeness
66 % — below 95 %", "Time in AUTO 12 % — below 95 %", "Evidence score 96 — at or above 75"; Window link opens the Window Inspector on
that window. Checked at 1440 / 1000 / 768 / 390, day and night, no horizontal scroll.

**CHG-081 fix found here (same release, unreleased change):** the lab Admin had all 38 keys back — auth-service applies
`database/schema.sql` on every start and it granted Admin every key, undoing cpm-14. Every "Admin gets every key" grant (schema.sql,
database/scripts 17 / 33 / 37 / 47 / 59, migration/sql/03, cpm-08) now leaves the SuperAdmin-only keys out once a SuperAdmin role
exists and grants SuperAdmin every key; the Engineer / Supervisor `cpm.config.*` grants in 59 / cpm-08 skip too. Lab: cpm-14 →
auth-service rebuilt and restarted (schema applied) → Admin 0 platform keys; cpm-08 re-run → Admin 0, Engineer 0, SuperAdmin 10.
Commit 7d29e6cd. **Release v2.7.1** therefore also updates **`traverse-auth-service`** (schema.sql) — already listed for CHG-081.

## CHG-086 — Overview KPIs, Phase 4: per-loop KPI cards on the Loop Explorer (2026-10-10)

**Source:** user, 2026-10-10 ("start next phase"); `kpi_calculation_logic/KPI-LOGIC.md` section 3.3. **Scope:** **`cplm-api`**
`Controllers/CpmLoopKpiController.cs` (`GET /api/v1/cpm/loops/{id}/kpi-summary`) + `tests/cplm-api.Tests/LoopKpiEndpointTests.cs`,
`RouteUniquenessTests.cs`; **`ams-frontend`** `api/cpm/loopKpis.ts`, `components/Cpm/kpi/loopKpiView.ts` (+ test),
`explorer/summary/LoopKpiCards.tsx`, `explorer/SummaryTab.tsx`, `styles/cpm-loop-summary.css`. No schema. Commit 55157646.

**What it is.** Nine compact cards on the Explorer summary for the loop's newest 24 h window: time in normal mode, good-error time,
MAE and 2σ PV variability as % of the PV span, time at an OP limit (with the limit basis), OP travel, reversals, setpoint changes, data
coverage. Judged by the engine's gate (G0 / G1 / G3 / G4) or the fleet rule; "not measured" never 0; change vs the window 24 h earlier;
each card links to its proof (Calculations, trend over the window, Window Inspector). Icons: OpenBridge (same card as the Overview).
Also: the KPI change on every card is shown as a plain % (no "pts"), and each Overview KPI got an icon that depicts it (the valve KPI
uses OpenBridge's own valve symbol) — commit 5335ea1e.

**Found while testing (fixed before commit).** The first route, `GET /loops/{id}/kpis`, collided with the existing KPI stream
(`CpmAnalyticsController`) — both answered 500 (AmbiguousMatchException); the unit test called the controller directly and could not see
it. Renamed to `/kpi-summary`; new `RouteUniquenessTests` fails on any duplicate HTTP method + route template in cplm-api (proven to fail
on the collision).

**Tests.** cplm-api: `LoopKpiEndpointTests` 2 / 2, `RouteUniquenessTests` 1 / 1. Frontend: `loopKpiView.test.ts` (engineering values,
gate judgement, not measured, no span, change direction); full suite 449 / 449; lint, tsc, build clean. **Lab:** demo loop KDEMO_OK1
(`03-lab-kpi-demo-loops.sql`): 99 % normal mode (G1 pass, +6 %), good-error 86 % (+25 %), MAE 1.5 % of span (1.80 m3/h, G3 pass), 2σ
3.5 %, 0 % at limit, OP travel 640 %/day and 9.5 reversals/h (G4 warn), coverage 99 % (17107 of 17280, G0 pass); existing
`/loops/{id}/kpis` still 200.

## CHG-087 — Overview KPIs, Phase 5: 14-day trend on the KPI detail page, each day provable (2026-10-10)

**Source:** user, 2026-10-10 (Phase 5 approved; placed on the detail page, no Overview sparklines). `KPI-LOGIC.md` section 11.
**Scope:** **`cplm-api`** `Controllers/CpmFleetKpiController.cs` (`GET /fleet/kpis/trend`, `asOf` on `/fleet/kpis/loops`) +
`FleetKpiEndpointTests`; **`ams-frontend`** `api/cpm/fleetKpis.ts`, `kpi/useFleetKpis.ts`, `kpi/kpiTrend.ts` (+ test),
`kpi/KpiTrendChart.tsx`, `CpmKpiDrilldown.tsx`. No schema. Commit 07805bb7.

**What it is.** Each KPI's last 14 days as bars (same time of day, same rules, rows of that instant); click a day → the loop list shows
the loops that day counted ("matches that day"); "Back to now". Today's bar is the cards' live snapshot. A day with nothing to judge
is "no data", never 0 %.

**Found while testing (fixed before commit).** Today's point was first classified at the 15-min slot and missed rows written after it
(0 assessed while the card said 6); today now uses the cards' live snapshot.

**Tests.** cplm-api `FleetKpi*` 25 / 25 (every trend point = its own day's drill-down for every KPI; asOf outside 14 days → 400).
Frontend `kpiTrend.test.ts`; full suite 452 / 452; lint, tsc, build clean. **Lab:** whole-plant trend 2.9 s cold / 0.23 s cached;
kpi_demo Oscillating: today 1 of 6 ("matches the card"), click 9 Oct → 2 loops "as of 9 Oct 21:30" ("matches that day");
390 px night, no horizontal scroll.

**Release v2.7.1 — updated services so far:** `ams-frontend` (CHG-077..087), `cplm-api` (CHG-077, 078, 082..087),
`traverse-auth-service` (CHG-081, incl. the schema.sql restart fix), `display-service` (CHG-081); migration `ops/cpm-14-superadmin-role.sql`.

## CHG-088 — The engine reads the VP declaration: a loop without a valve position gets no NO_VP, G14 "not applicable", valve calls stay suspected (2026-10-10)

**Source:** engine follow-up of CHG-077 (ams-open-65 hand-over, user-approved: gates are this session's); decision on valve claims by the
user, 2026-10-10: "when we don't have VP we still calculate these, but label them suspected, not confirmed". **Scope:** **`cplm-api`**
`Services/Registry/CpmLoopRegistryService.Bulk.cs` (`EngineeringParameter`), `CpmLoopRegistryService.Evidence.cs` (both publish paths read
`command_path`) + `tests/cplm-api.Tests/EngineeringBroadcastTests.cs`; **`flink-jobmanager`** (jar) `CplmLoopDynamicsProfile.java`,
`CplmDynamicsParameterSetSupport.java`, `engine/LongDiagnosticsCalculator.java`, `fusion/Confirmation.java`, `CplmGateFusionEngine.java`,
`fusion/DiagnosisBands.java` + `src/test/.../fusion/VpApplicabilityTest.java`. **No schema.** **Number:** built and lab-tested as CHG-082 (commit a7b8f884 and its lab-proof commit carry that working number); renumbered CHG-088 at the merge because CHG-082..087 are the Overview KPI entries.

**What was wrong.** CHG-077 taught the registry and the UI that a loop can have no valve position by design, but the engine never heard it:
`cplm.loop.engineering` carried only OP/PV ranges (and nothing at all for a loop without a range), so the long and fusion jobs still raised
`NO_VP`, G14 read NOT_CONFIRMED / NO_VP and the advice said "Bind VP" / "Check VP/positioner data" on drives and valves without feedback.

**What changed.**
- cplm-api: the engineering record is sent for EVERY loop and carries `vpApplicability` = the declared value, else the command-path default
  (`OP_TO_VFD` / `OP_TO_PV` = NOT_APPLICABLE, else EXPECTED) — the same `OptionalInputs.VpApplicability` rule the registry uses. Range keys
  stay absent when undeclared, so the engine keeps its 0-100 defaults.
- Flink: the profile reads `vpApplicability` (unknown or missing = EXPECTED). Declared NOT_APPLICABLE / NOT_INSTALLED and no VP data:
  no `NO_VP` flag (long and fusion); G14 = NOT_APPLICABLE, confirmation reason `VP_NOT_APPLICABLE`; insufficient-evidence copy no longer
  says "valve position unavailable"; advice "Obtain a valid oscillation period" / "Perform an approved bump/stroke test (no valve position
  on this loop)".
- **Kept (user decision):** stiction / final-element nonlinearity are still ranked on these loops and top out at SUSPECTED (0.89): nothing
  can confirm a final-element fault without a measured VP (R02). The hand-over's "drop the 0.89 cap" item is therefore not done.
- Unchanged: EXPECTED (ticked) and unmapped keeps NO_VP, G14 NOT_CONFIRMED / NO_VP, 0.89; VP data arriving on a loop declared without one
  wins (normal VP path).

**Deploy.** Flink image (jar) + cplm-api. **Then bulk-republish every loop** (`POST /api/v1/cpm/loops/bulk-republish-evidence`, CHG-024)
so the broadcast state gets the field; until a loop is republished it reads EXPECTED (today's behaviour), so the order is safe.

**Tests.** Flink `VpApplicabilityTest` 6 new (RED 3/6 before the engine change: NO_VP still raised, G14 NOT_CONFIRMED, "Bind VP" advice;
GREEN 6/6) + `FusionVerdictV2Test`, `VpTrackingTest`, `FusionInteractionTest` 21/21; full Flink suite 341 run, 0 failures, 2 skipped. cplm-api `EngineeringBroadcastTests` 9 new;
EngineeringBroadcast + OptionalInputs(+Sql) + BulkRepublish + RegistryReads 44/44.
**Lab (2026-10-10/11):** cplm-api image a7b8f884 + Flink jar `c95fe39f` (all six CPLM jobs announce it in their CAPABILITY records); bulk republish of 243 loops (chunks of 20 - 100 timed out in the asset-model step on the loaded lab) -> FIC10503's `cplm.loop.engineering` carries `vpApplicability: NOT_APPLICABLE`. With the plant feed (161 loops, 5 s) on a temporary broker port 1885 (1884 is ProAct's), the first new-jar fused rows: FIC10503 flags `[NO_VALID_CYCLE, HEALTH_NOT_CONFIGURED, INSUFFICIENT_SAMPLES]` - no NO_VP; FIC10501 / 10502 / 10504 (EXPECTED, no VP) keep `NO_VP`; FIC10302 (VP published) no NO_VP. Broker and feed stopped after the test.

## Release v2.7.1 — bundle built (2026-10-11): CHG-077 … CHG-088 on top of v2.7.0

**Bundle:** `release-out/v2.7.1-20261011` (836 MB, head `d55667f8`, SHA256SUMS 30/30, all four images fingerprint PROD). Built with
`--allow-dirty` only because of another session's uncommitted record lines; the bundle ships `git archive HEAD` (`src-d55667f8.tar.gz`).
Files: ams-cpa-ams-frontend.tar.gz `572c2736…`; ams-cpa-cplm-api.tar.gz `17e01ec5…`; ams-cpa-traverse-auth-service.tar.gz `6917850b…`; ams-flink_1.0-SNAPSHOT.tar.gz `5439bbb8…`; src-d55667f8.tar.gz `59392966…`; ams-flink-1.0-SNAPSHOT.jar `5ad6d63e…`; 

**Services updated:** `flink-jobmanager` (+ TaskManager, same image; CHG-088), `cplm-api` (077, 078, 082–088), `traverse-auth-service` (081),
`ams-frontend` (077–081, 083–087). **Not shipped:** `display-service` (CHG-081's ownership rule) — Marun runs it under profile
`later-module`. No ingestion / gateway / asset-model / historian / Kafka topic change.

**Scripts to run (VM-STEPS.md, in order):** integrity → rollback image list → load → **Flink full swap** (cancel all, `rm -f` JM + TM,
`deploy.sh --prod`, 04b: 7 RUNNING; orphan sweep now requires all 7 listed) → `deploy.sh --prod` for the app images →
**6j `ops/cpm-14-superadmin-role.sql`** (traverse_auth, `-1`, `-v su_username/su_email/su_password` typed on the VM; logs every Admin /
Engineer out once; rollback `cpm-14-superadmin-role.rollback.sql`) → **6k `ops/republish-all-loops.py --apply`** (`ADMIN_PW`; chunks of 20;
the engine receives `vpApplicability` only after this) → post-checks.

**Notes.** CHG-088 keeps the 0.89 cap (user decision): a loop declared without a VP loses `NO_VP` / "bind VP", valve calls stay SUSPECTED.
The Flink swap restarts the jobs without state: 12 h / 24 h results refill in ~11 h / ~23 h (Overview shows those loops "not assessable
(incomplete data)" meanwhile) — deploy after the v2.7.0 refill is complete. Build-script fixes in this release: steps 6j/6k
(`migration/deploy/release_blocks.py`), `scripts/republish-all-loops.py` (lab 243/243), seven-job count / sweep guard (was `-ge 4` without a flag).

## CHG-089 — 12 h by default with a 24 h switch on every CPM page; "In auto mode" / "In manual mode" KPIs (2026-10-12)

**Source:** user, 2026-10-12 ("Overview page should be classified as 12 hours on default and 24h … Loop explorer … the kpi should
be on 12 hours by default … check all pages where by default 24 hours"; "Total Manual mode loops and auto mode kpis"). Manual
threshold decided by the user: MANUAL ≥ 50 % of the window. **Scope:** **`cplm-api`** `Controllers/CpmFleetKpiController.cs`,
`CpmFleetController.cs`, `CpmLoopKpiController.cs`, `CpmAnalyticsController.cs`, `CpmReadinessController.cs`, `Services/Kpi/*`
(+ tests); **`ams-frontend`** `components/Cpm/useWindowKind.ts` (new), Overview, KPI page, Explorer (+ tabs), Performance,
Investigation, Calculations, Historical, Replay, Pipeline, Evidence Workbench, `api/*` and `hooks/useCpm.ts` defaults (+ tests).
**No schema, no Flink.** Commits 991fa95c, b5388fce, 37edec71 (branch feat/chg089-window-12h).

**What changed.**
- API: `GET fleet/kpis`, `fleet/kpis/loops`, `fleet/kpis/trend` take `?windowKind=12h|24h` (default 12h, anything else 400);
  the window rides the thresholds record, so cache keys, rule texts, basis and drill-down rows follow it. Default 24h → 12h on
  fleet summary / rankings / heatmap, gates latest / history, the KPI stream and loop kpi-summary; the readiness VP probe reads the
  newest fused window of either kind.
- KPIs: new `manual-mode` "In manual mode" (MANUAL ≥ 50 % of a fresh window; config `Cpm:Kpi:ManualModeMin`); `normal-mode`
  shown as "In auto mode" (same key, AUTO / CASCADE ≥ 95 %). Drill-down orders by and decides on the manual share.
- UI: one 12h / 24h switch at the top of every page that shows fused results, kept in the URL (`?window=` on Overview, KPI page,
  Explorer, Performance, Calculations; `?kind=` on Historical / Replay / Evidence, whose `?window=` is a window END;
  `?profile=` on Investigation) and carried by the links between pages; a bad value falls back to 12h. Explorer: one switch for
  every tab (removed from the Summary panel); Calculations tab opens on the page window. Overview: seven performance cards in one
  row on a wide screen (2 columns at 390 px). KPI proof "Trend" link spans the row's own 12h / 24h window.

**Tests.** cplm-api 91/91 (classifier 23 incl. 12h default / window in rules / manual edges; endpoint 12h probes + 24h switch +
bad window). Frontend tsc 0, eslint 0, vitest 393/393 (Cpm + api + hooks). **Lab browser (2026-10-12):** Overview 12h → 24h
(stale 165 → 175, never 76 → 66 = the API), links carry the window, manual-mode card → KPI page keeps 24h with rule / threshold /
why; Explorer opens on 12h with one switch; day + night; 1440 (7 cards one row), 1000 (4+3), 768 (4+3), 390 (2 columns, no
horizontal scroll). Lab started only Postgres (host 5434, ProAct holds 5433) + Redis / ZK / Kafka / auth / cplm-api / gateway, then stopped.

## Release v2.7.2 — CHG-089 (cplm-api + ams-frontend)

**Services updated:** `cplm-api`, `ams-frontend`. **Not changed:** Flink (no swap, no job restart), auth, ingestion, schema.
**Scripts to run:** integrity → rollback image list → source extract → load the two images → `deploy.sh --prod` (recreates
cplm-api and ams-frontend; Flink untouched) → users Ctrl+F5. Check: `GET /api/v1/cpm/fleet/kpis` → `basis.windowKind = 12h`,
`?windowKind=24h` → 24h, `?windowKind=7d` → 400; Overview shows the 12h / 24h switch and "In manual mode".

## DEPLOYED - Release v2.7.1 (2026-10-11 06:40 UTC) and v2.7.2 (2026-10-11 21:16 UTC) at Marun

**v2.7.1 live:** CHG-077..088 - Flink (jar `5ad6d63e`), cplm-api, traverse-auth-service, ams-frontend; `cpm-14` run (SuperAdmin `superadmin`), `republish-all-loops.py --apply`. Proven: build `5ad6d63e` on every CPLM job's results; derived NOT_APPLICABLE loop without NO_VP; 0 SuperAdmin-only keys on Admin after an auth restart. **Trap found:** `cpm-14` inserts the SuperAdmin only when absent and never updates its password - the first run stored the literal `<your-secret>`; reset with `UPDATE users SET password_hash = crypt(:'pw', gen_salt('bf', 10)) WHERE username = 'superadmin'`. Fix cpm-14 (or its notes) before the next new server.

**v2.7.2 live:** CHG-089 - cplm-api + ams-frontend, no Flink change. Proven: `fleet/kpis` default 12h, `?windowKind=24h` 24h, `7d` 400; both containers on the new images; 7 jobs RUNNING; 0 error lines.

**Same evening:** the disk fell to 2.5 GB from a pgAdmin backup + dump copies + a SQL Server restore (not ours) - `prod_decision.md` section 6.

## CHG-090 — The IoTDB warm-up reads one device, never `root.**`; ams-api request logs muted (2026-10-12)

**Source:** plant investigation 2026-10-11 (user: "check iotdb issue"): IoTDB `log_datanode_warn.log` grew to 250 MB with
`MemoryNotEnoughException` stack traces, 11-12 a minute ("estimated 324102394 B, free 193080447 B"). Traced through the IoTDB REST
connections (8181) to `ams-historian-bff`. **Scope:** **`historian-bff`** `IoTDbWarmupService.cs` (+ `tests/historian-bff.Tests/IoTDbWarmupTests.cs`);
**`ams-api`** `Program.cs` (Serilog override). No schema, no Flink. Commit c74277ba.

**What was wrong.** The warm-up ran `SELECT count(*) FROM root.**` (every series of 141 loops) every minute; IoTDB refused it, and
since the 60 s rhythm started only after a FIRST success, it retried every 5 s for ever, logging at Debug (invisible at the plant).
User trends (200) and historian writes (ams-api: 0 refused, lag 61) were fine: no data lost — only IoTDB churn and log volume.
ams-api still printed ~90,000 `System.Net.Http` / `Polly` Information lines an hour: CHG-021 (which mutes `System.Net.Http`) was
built after v2.3 and never shipped.

**What changed.** Warm-up = one device found once with `SHOW DEVICES root.** LIMIT 1` (whitelisted path), the same GROUP-BY over the
last 5 min; fast retries only in the first minute after start, then 60 s whatever the outcome; a failure is a Warning at most once an
hour; the device is re-found after a failure. ams-api: `Polly` raised to Warning as well (a retry or failure still shows).

**Tests.** `IoTDbWarmupTests` 5/5 (one-device SQL, SHOW DEVICES parsing incl. empty / unsafe path, retry rhythm, hourly warning).
**Lab:** primed on one device; IoTDB memory warnings: 2,250 under the old warm-up, 0 since. ams-api / historian-bff build 0 warnings.

## Release v2.7.3 — CHG-090 (+ CHG-021): historian-bff + ams-api

**Services updated:** `historian-bff`, `ams-api` (profile `cpa-ams-api`, so `START_AMS_API=yes`). **Not changed:** Flink, cplm-api, frontend,
schema. **Scripts to run:** integrity → rollback list → source extract → load the two images → `START_AMS_API=yes deploy.sh --prod`
→ check: ams-api container recreated (its `Created` time moved), historian lag small, IoTDB warn log no new `not enough memory`,
ams-api log lines/hour down from ~90 k.

## CHG-091 — Response retention: unreviewed models age out, CENSORED events keep 3 days (2026-10-15)

**Source:** plant disk investigation 2026-10-14 (user: "note chg 91 for next release"). Rules confirmed by the user on 2026-10-15
with the plant's numbers. **Scope:** **`cplm-api`** `Services/ResponseRetention.cs`, `Services/EvidenceRetentionSweeper.cs`
(+ `tests/cplm-api.Tests/ResponseRetentionTests.cs`, new `ResponseModelRetentionTests.cs`); schema row in `database/scripts/55_cplm_response.sql`,
`migration/schema/03-traverse_cplm.sql`, `scripts/cpm-07-v25-schema.sql`; plant script `scripts/cpm-16-response-retention.sql`. Commit bf3afe81.

**What was wrong.** Every system model pinned the response event it was created from (and that event's ~50 metrics) for ever.
Marun 2026-10-15: 18,008 models since 26 Sep (~1,000 a day) on 53 loop-paths, **none reviewed** (VALIDATED is set by the engine,
not a person); 18,008 of 18,779 COMPLETE events pinned. Events 320 MB + metrics 738 MB + models 32 MB, growing ~16 MB/day
(~6 GB/year). CENSORED events (47,245, 73 %) were already bounded by the 14-day RESPONSE row.

**What changed.**
- **Models:** unreviewed system models older than the RESPONSE days (14) are deleted (their `model_validation` rows cascade).
  Always kept: `ACTIVE_BASELINE`, any model with `reviewed_by`, the newest model and the newest VALIDATED model of each loop and
  path (the Response page's current model; 4 of 53 loop-paths had only models older than 14 d), and any model another row's
  `superseded_by` names. User decision: VALIDATED counts as automatic.
- **Events:** unchanged rule (14 d, never an event a model was built from) — deleting a model unpins its event.
- **CENSORED events:** new `retention_policy` row `RESPONSE_CENSORED` = 3 days (user decision; matches STANDARD / SHORT_FEATURES).
  No row = they follow RESPONSE (14 d) as before. The row is on the evidence sweeper's not-an-evidence-class list.
- Sweep order every 15 min: models → events → CENSORED events. The log line now counts purged models too.

**Expected effect at Marun:** the first sweep deletes 4,744 models, ~4,700 events they pinned and ~35,000 CENSORED events older
than 3 days; afterwards the Response store holds ~14 days of models / events and ~3 days of rejections instead of growing.
Postgres reuses the freed pages; the files do not shrink (no VACUUM FULL needed - the tables stop growing).

**Tests.** `ResponseRetentionTests` + `ResponseModelRetentionTests` + the evidence sweeper / class tests: 12 / 12 on the lab DB
(keep rules per loop AND path, reviewed / ACTIVE_BASELINE / superseded_by kept, a deleted model unpins its event and metrics,
a censored-only pass leaves COMPLETE events). Full cplm-api suite 360 / 364; the 4 others need the gateway (8081) or current
lab findings (environment, same as before the change).

**Services updated:** `cplm-api`. **Migration: YES (one row).** **Script (plant), AFTER the cplm-api image swap, online:**
`docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-16-response-retention.sql`
(`scripts/cpm-16-…` in the repo). Rollback of the row: `DELETE FROM analytics.retention_policy WHERE record_class = 'RESPONSE_CENSORED';`
(deleted rows do not come back).
**Also done 2026-10-14 (plant, by hand, recorded in prod_decision):** `LONG_FEATURES` retention 30 → 14 days.

## CHG-092 — SME review 2, phase A: wrong or misleading information on the CPM pages (2026-10-14)

**Source:** `SME_review_2.md` points 6, 7, 8, 9, 13, 19, 20, 22, 29 (verdicts and plan: `SME_review_2_check.md`, phase A).
User decisions: change labels in percentage points; NO_CALL reads "No fault identified" everywhere.
**Commits:** part 1 `d3d6cfcf`; part 2 (this entry).

**What changed**
- **One diagnosis band everywhere (#6):** `bandOf()` / `BAND_WORD` in `vocabulary.ts`. Red only for CONFIRMED; SUSPECTED,
  CLASSIFIED and DETECTED are amber (ISA-101). The G15 cell shows the same band as the result: a frontend shim (`withBandG15`)
  covers rows written before the engine's CHG-094.
- **Evidence against vs not assessed vs not seen (#7):** a cause is "Evidence against" only with a disqualifier or
  contradiction. A missing input (no upstream links, no valid cycle, health not configured, `missing_inputs`) is
  "Not assessed". A cause with nothing scored is "Not seen in this window". cplm-api `HypothesisView.MissingInputs`.
- **Calculations on the verdict's own window (#8, #9):**
  - The short-tier metrics are read from the fused 12 h / 24 h row (`vw_*` columns in `KpiSql.cs`, taken from
    `payload.short_features`), not from a separate 60 min row.
  - Window shown as start – end (duration).
  - A missing value reads "Not measured — reason" and is never shown beside a green gate.
  - "Gates acceptable" is neutral.
  - `?metric=` opens that metric. KPI proof links carry metric and window.
  - The Loop Explorer KPI trend link uses 24 h on the 24 h window.
- **Changes in percentage points (#13):** "+8 pp", "−17 pp", "±0 pp".
- **No valve position (#19):** G14 on a no-VP loop reads "This loop has no valve position", and the confirmation step is a
  stroke / bump test.
- **Events (#20):**
  - The title is the peak ("Peak: …").
  - A "Now: …" pill shows when the latest window differs from the peak.
  - The severity pill uses the engine band, not the old 0.55 / 0.9 thresholds.
- **Green only where it means acceptable control (#22):**
  - Per-loop KPI cards are grouped into Control performance, Actuator activity and Evidence quality.
  - The cards that bear on the current finding are outlined.
  - A gate PASS beside a finding is neutral.
  - Coverage and saturation within limits are neutral; incomplete coverage is amber.
- **"24h" regression (#29):** Historical and Replay say the selected window kind.

**Services updated:** `ams-frontend`, `cplm-api` (read model only: new `vw_*` columns in the KPI read, `missing_inputs` passthrough).
**Not changed:** Flink, schema, retention. **No migration.**
**Script to run:** standard image load + `deploy.sh --prod` for the two images (release bundle when the batch ships).

**Tests**
- tsc and eslint (`--max-warnings 0`) clean.
- CPM vitest suite passes; new tests: `diagnosisBand.test.ts`, the loop KPI tone/group cases, the `calculationsHref` metric/window
  case, the EventDetail peak/current cases.
- cplm-api builds.

**Lab browser check:** pending (Docker Desktop stopped).

## CHG-093 — SME review 2, phase B: fleet numbers on a proper basis (2026-10-14)

**Source:** `SME_review_2.md` points 10, 11, 12 (`SME_review_2_check.md`, phase B). User decision 2026-10-14 for #12:
"what sme is saying - or standard and commonly used" → acceptable control needs its own performance criteria.

**What changed**
- **Performing acceptably (#12):** no fault identified (NO_CALL / INSUFFICIENT_EVIDENCE) is a diagnosis, not a performance
  verdict. K1 now also needs **G3 PASS** (good-error share at or above the profile floor) and **G4 not STRONG** (actuator
  activity), on top of normal mode ≥ 95 % and not saturated > 10 %.
  - A G3 that was not evaluated is not a pass.
  - A no-fault loop that misses a criterion is "No fault, but limited", and the drill-down names each one missed
    (`limitedBy`: OUT_OF_MODE, SATURATED, G3_BELOW_FLOOR, G3_NOT_EVALUATED, G4_STRONG).
  - `FleetKpiSql` reads `gates.G3` / `gates.G4`, `good_error_pct`, `mae` and the registry PV span.
- **Performance headline over the whole scope (#10):**
  - The page no longer averages the 50 most confident loops of a ranked page. `GET fleet/kpis` now returns `performance`,
    computed over every assessed loop in the scope (the Overview KPIs' classification).
  - Each tile states its denominator and the exclusions (not assessable, stale, never evaluated, not measured).
  - The tiles are neutral, not green.
  - Under a health filter the tiles say they cover the whole scope.
- **Error across loops (#11):**
  - "Median MAE · PV units" is replaced by "Median error (% of span)": MAE ÷ (pvMax − pvMin) per loop, then the median.
  - Loops without a registered span are counted as excluded, never mixed in.
  - `orderBy=mae` on `fleet/rankings` ranks by the same ratio; loops without a span rank last.
- KPI-LOGIC.md K1 is rewritten, with a change-log line.

**Services updated:** `cplm-api` (KPI read + classifier + `performance` block + rankings order), `ams-frontend`.
**Not changed:** Flink, schema, retention. **No migration.**
**Expected effect at the plant:** "Performing acceptably" can drop. Loops with NO_CALL but G3 WARN (good-error share under the
floor) or G4 STRONG move to "No fault, but limited". This is intended: the SME's point is that these were never shown to
control acceptably.
**Script to run:** with the CHG-092 images (the same two services).

**Tests**
- cplm-api builds.
- New unit tests: `FleetKpiClassifierTests` (G3 / G4 theory, every missed criterion named) and `FleetKpiPerformanceTests`
  (span normalisation, exclusions, empty scope). All 33 pass.
- The DB-backed endpoint tests (`FleetKpiEndpointTests`) are **pending the lab** (Docker stopped): the new SQL columns
  have not run against Postgres yet.
- Frontend: tsc and eslint clean; vitest 408 / 408 (new `performanceHeadline.test.ts`, the kpiProof "limited by" case).

**Lab browser check:** pending.

## CHG-097 — SME review 2, phase D: charts and data out (2026-10-14)

**Source:** `SME_review_2.md` points 15, 16, 17, 26 (`SME_review_2_check.md`, phase D). Number reserved with ams-open-e0 / -d5.

**What changed**
- **System Response model history (#15):**
  - Time axes fit the span: seconds for an event, minutes for a window, and the date with the time once the span reaches
    a day (a history across days repeated "12:00:00"). The change is in `CpmChart`, so every evidence chart benefits.
  - Parameters show engineering names ("Process gain", not `process_gain`).
  - Units are the loop's PV unit and the model's input (% OP / % VP), not the kernel placeholders `PV_EU` / `input_EU`.
  - The interval is drawn as grey caps and named for what it is: ± 1 standard error of the fit, or for a dead time the
    fit could not pin down, ± half the range of equally good delays (checked in `ResponseEvaluator`).
- **Loading and failures (#16):**
  - The trend keeps its last points while the next window loads (the live 8 h blanked every minute). It does so only
    for the same loop and signals, so a loop switch never shows another loop's trace.
  - Historical no longer refetches the trend, mode, KPIs and history when a window or signal is selected (its default
    range was rebuilt on every URL change).
  - Six load failures gained a Retry with the reason: historian slice, method-run lookup, Gate Configuration versions,
    Calculations KPI rows, Governance audit, RBAC.
  - The Performance capability tile is no longer green while loading.
- **Exports (#17):** Historical offers labelled downloads.
  - **Signal samples (CSV):** PV / SP / OP / VP / mode from the historian, at the loop's sample period. Read in
    2,000-bucket slices (historian-bff's cap) and limited to 60,000 rows; a longer range is coarsened and the file says so.
  - **Evaluated windows (CSV / JSON).**
  - **Evidence package (selected window, JSON):** verdict, every gate, the window's metrics, the evidence manifests and
    the samples over exactly that window.
  - Every file names its content, loop, plant, period and time zone, with time in ISO UTC plus the site clock and a unit
    per column.
  - Chart CSVs carry the same header and readable times, and are named `<loop>-<chart>-<start>.csv` (was `Output.csv`
    with epoch-ms).
- **Charts central to investigation (#26):**
  - A per-loop KPI card proven on the trend opens Historical on its own window: the right kind, the window shaded on the
    signal lane, the relevant signals, and what was clicked.
  - An episode has "Episode period ›" (opened → closed or now).
  - The evaluated-window view compares with the previous window or with now over the SAME length, on one y-scale (the
    old comparison put a 12 h or 24 h window over a live 8 h).

**Services updated:** `ams-frontend` only. **Not changed:** cplm-api, historian-bff, Flink, schema. **No migration.**
**Script to run:** with the next release's frontend image.

**Tests**
- tsc and eslint (`--max-warnings 0`) clean.
- vitest 418 / 418. New tests: `historyExports.test.ts`, `responseSupport.test.ts`, the `axisTimeFormatter` cases, the
  chart CSV context / file name, the `historicalHref` window / signals / focus link, and ModelHistory names and units.
- Production build: see the commit.

**Lab browser check:** pending (Docker).

## CHG-098 — SME review 2, phase E: layout and interaction on the CPM pages (2026-10-15)

**Source:** `SME_review_2.md` points 20, 21, 23, 24, 25, 27, 28, 29 (`SME_review_2_check.md`, phase E). Number reserved with ams-open-32.

**What changed**
- **#20 Compact loop summary:** diagnosis (once), severity, a one-line main reason and the next check sit at the top.
  - Basis, Not checked, Evidence seen, Data, Limitations and the readiness bar (when nothing blocks) are behind one
    "Basis and limitations" disclosure, closed by default and showing a one-line summary.
  - The tabs, trend and loop KPIs follow directly.
- **#21 No repetition:**
  - Explorer gives the quick condition, "Why and what to do › Investigation" and "Calculation proof › Workbench".
  - Investigation is the one full home of the limitations and shows the recommendation once (not also in the sticky
    strip).
  - The Explorer evidence-score note is short; the cap explanation stays on Investigation.
- **#23 Readability:**
  - One CPM type scale: captions ≥ 0.78 rem, secondary text 0.85 rem (CSS variables). This replaced 10 sizes from 0.66
    to 0.82 rem in 118 rules.
  - Reading paragraphs stop at about 80 characters.
  - Chart labels go from 10–11 px to 12 px.
  - Numbers: fractions at 2 decimals; engineering values at 4 significant figures, grouped from 1,000. Replay, G13 and
    Response no longer print 3-decimal noise.
- **#24 Gate matrix:** Performance opens on "Checks behind the result" (per loop, the gates that moved its result, by
  readable name). The full G0–G15 matrix is a toggle away (`?view=matrix`), with readable column names. Every mark has
  its own symbol, word and legend entry:
  - Not usable ⊘ vs Excluded ⊖;
  - Ruled out ◇ (no longer ✓);
  - Not evaluated —, N/A / Disabled `n/a`, Pending ….
- **#25 Tables:**
  - Events and Calculations have sticky headings and a clear selected row (selected background, accent edge,
    aria-current).
  - Calculations sorts on the client by ID, name, gate or result.
  - Events sorts only by the orders the server supports (`?sort=triage|recent`, CHG-063) and never sorts a page on the
    client.
  - Rows are denser.
- **#27 Feedback:**
  - Acknowledge, shelve, unshelve, note link and republish show a lasting confirmation line ("Acknowledged by … at …"),
    or the failure with its reason. This is inline `role=status`, not a toast (CLAUDE.md).
  - Panels open with a 160 ms ease, switched off under prefers-reduced-motion.
- **#28 Registry wizard:**
  - Steps are Identity, Classification, Signal mappings, Review. The empty "Windows & profile" step is now help.
  - Signal paths are full width, monospace, with the full path on hover and Copy (with "Copied" or the failure).
  - Continue is blocked, with the reason, for an empty required path, a path with spaces or control characters, a path
    the bulk import already rejects, a half-declared range, min ≥ max, a non-number or a bad PV unit. An unchanged stored
    path on an edit only warns.
  - Review lists the actual paths and, for an edit, a before → after diff of the changed settings only, each with its
    expected effect.
- **#29 Empty and disabled states:**
  - About 45 empty states on the main pages say what is unavailable and offer a next action that exists: pick a loop,
    widen the range, switch 12 h / 24 h, map a signal in the Loop Registry, Pipeline Health, or retry.
  - Every disabled button says why, on hover and as visible text where it fits: pagers, Review, exports, workbench links,
    arrows.
  - Technical wording ("Flink tier", "kernel", "JobManager") is replaced by plain words, with the detail kept secondary.

**Services updated:** `ams-frontend` only. **No migration.**
**Tests:** see the CHG-099 entry (one run for both): tsc / eslint clean, vitest 471 / 471, build OK; reviewed.
**Lab browser check:** pending (Docker). Look in particular at the sticky-heading offset, the selected-row colour in the
night theme, the readiness bar inside the summary card, and the wider full matrix.

## CHG-099 — SME review 2, phase F: an evidence reconstruction is stored BESIDE the original, never over it (2026-10-15)

**Source:** `SME_review_2.md` point 18. User decision 2026-10-14: as the SME says, mindful of performance, space and
retention. **Reverses CHG-076** (v2.7.0), which replaced the retained artifacts in place.

**Why:** the engine gives a rebuilt artifact the same evidence id as the original (uuidV5 of run, kind and role).
CHG-076 therefore overwrote the retained proof:
- an episode capture or the live arrays silently became other bytes, built by the current jar from the historian;
- the screen still showed the original run's identity.
The SME requires the original identity, configuration and input basis preserved, and the two distinguishable.

**What changed (cplm-api, no engine change)**
- **Store:** a reconstruction (provenance has `analysis_run_id`) is never written into the run's own set.
  - Different bytes go into a new row `ReconstructionId(original, analysis run)` (stable, so a redelivery lands on the
    same row), with `reconstruction_of` and `analysis_run_id`, class STANDARD.
  - This holds even when the original is EXPIRED, FAILED or was never kept, so a rebuild can never mix into the live set.
    This was the CHG-076 lab case: an uncapped rebuild of a capped run.
  - Identical bytes are not stored; their evidence ids are recorded once each on the analysis run (`identical_evidence`), so a
    redelivery does not inflate the count.
  - Only the newest reconstruction per original is kept.
  - The original row (EPISODE, PINNED, TRANSIENT) is untouched.
- **Chunks:** a chunk record carries only the original evidence id. It goes to the row (original or reconstruction) that
  declares that checksum at that position and does not hold that chunk yet; otherwise it is dropped (a redelivery). It is
  never appended to another row's chunks. A corrupt chunk fails the row that declared it.
- **Read:**
  - `GET /method-runs/{id}/evidence` returns the run's own set as `artifacts`, each with `basis`
    (RETAINED / RECONSTRUCTED for CHG-076-era rows) and `analysisRunId`.
  - Up to 5 reconstructions come back as `reconstructions[]`: state, time, source (historian or samples topic), build,
    differing and identical counts, and their artifacts.
  - A reconstruction reads PENDING until its run has ended; afterwards COMPLETE / IDENTICAL / FAILED, SUPERSEDED (a newer
    one replaced its rows) or NONE (it produced nothing).
  - The run's readiness counts its own set only; the ETag covers all rows and every run's state.
  - A run whose only evidence is a reconstruction still returns a manifest (batch and bundle).
  - The bundle takes `?set=<analysisRunId>`.
- **Analysis run:** records `source` (iotdb or kafka) in its manifest.
- **Schema:** `evidence_manifest.reconstruction_of` and `analysis_run_id` (nullable), a partial index on
  `reconstruction_of`, and an index on `analysis_run (manifest->>'reconstructs')` for the per-read lookup.

**What changed (ams-frontend)**
- An evidence-basis bar on the workbench:
  - "Retained proof", with the newest reconstruction summarised and "Show the reconstruction" (`?view=`);
  - "Reconstructed evidence", with its date, source, build and differing / identical counts, and "Show the retained
    proof";
  - "Rebuilt evidence" when no retained proof is complete, in which case the newest reconstruction is shown by default.
- Signal-context lanes built from rebuilt arrays say "rebuilt (original no longer held)", not "the run's own".
- Reconstruct is offered on every reconstructable run. The page polls the analysis run (which refreshes its state from
  Flink) and the manifest until that reconstruction settles, because the original stays COMPLETE. The poll belongs to the
  run it was asked for; moving to another window stops it. The copy no longer says "under the same identity".
- G12's disabled Reconstruct says why: event-keyed, rebuild from System Response.

**Services updated:** `cplm-api`, `ams-frontend`. **Migration: YES.**
**Not changed:** Flink, retention policy rows.
**Script to run (plant), BEFORE the cplm-api image swap:**
- `docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-15-evidence-reconstruction-beside.sql`
  (the file is `scripts/cpm-15-…` in the repo, `ops/` in the bundle)
- then `bash migration/02-apply-schemas.sh`

The new image names the two columns, so the swap must come after the script. The script is additive and re-runnable.
Fresh install: `database/scripts/64_…` and `migration/schema/03-traverse_cplm.sql`.

**Space:**
- At most one reconstruction per original, for STANDARD days (3 at the plant), and only the artifacts that differ.
- Most rebuilds happen when nothing is retained, so there is no duplicate then.
- The TRANSIENT 2 GiB budget is unaffected.

**Rows replaced under CHG-076 since v2.7.0** keep the rebuilt bytes; they read as "Rebuilt evidence" (their
`analysis_run_id` is set).

**Tests**
- cplm-api builds.
- `EvidenceReconstructionBesideTests` (replaces `EvidenceReconstructionReplaceTests`) covers:
  - beside, untouched original;
  - chunk routing;
  - EPISODE / PINNED kept;
  - identical counted;
  - lost / never-kept stored beside;
  - newest only;
  - live redelivery no-op;
  - stable id.
- `EvidenceApiTests`: the CHG-076 case is now "kept COMPLETE".
- These are DB-backed: **pending the lab** (Docker down).
- Independent code review of the combined E + F diff: 7 findings fixed. Among them, a run with only a reconstruction
  returned no manifest; a redelivered chunk could be appended to the original; and new gate meanings made N/A / pending
  values read as measured.
- Frontend for CHG-098 and CHG-099: tsc and eslint (`--max-warnings 0`) clean, vitest 471 / 471, production build OK.
**Lab check:** pending — reconstruct a G7 window and see both sets, the switch, the poll stop, and an expired run showing
"Rebuilt evidence".

## Lab verification 2026-10-15 — SME review 2 (CHG-092, 093, 097, 098, 099)

**Setup:**
- ProAct stopped and the full AMS stack started from the base compose file (Postgres back on 5433).
- cplm-api rebuilt from the branch; frontend via Vite on 5174.
- The engine had been down 4 days, so the newest fused results are from 10–11 October. Demo loops (`KDEMO_*`) and
  LIC30310 / FIC10301 were used.

**Schema:** `cpm-15` applied twice on the lab DB. Clean, re-runnable; the column add on 1.05 M evidence rows was instant.

**cplm-api tests:** 372 / 374 on the settled stack (a first run in the stack's first minute lost 42 to connection churn).
- The 2 left are lab-data dependent: FleetPrioritySql needs current findings; MethodRunLookupIndex sees a compressed
  long-tier chunk.
- Two seeds were updated for CHG-093 / CHG-099 (`c1ef763a`).

**Browser at 1440 px (day), with 502 px and night spot checks:**
- Loop summary (#20/#21): compact card, one disclosure.
- KPI groups and finding highlight (#22); ±pp labels (#13).
- Performance (#10/#24): whole-scope headline with exclusions ("0 of 0 assessed · excluded: 175 stale, 66 never
  evaluated"); checks-behind-the-result view; grouped legend.
- Calculations (#8/#9/#25): `?metric=` opens the drawer; sortable headings; "Not measured — reason".
- Events (#20/#25/#27): Peak / Now; sticky headings; selected row; server sort; the ack receipt "Acknowledged by
  superadmin at …".
- Historical samples export (#17): 8,640 rows at 5 s for 12 h, with the full header.
- Registry wizard (#28): 754 px path fields, Copy → "Copied", a space blocks Continue with the reason, review "Changes (0)".
- Narrow 502 px: no horizontal overflow. Night theme readable.

**Reconstruction (CHG-099), live:** LIC30310 G7, the 7 Oct run that CHG-076 had overwritten.
- The rebuild ran from the historian (source recorded) and stored 97 artifacts BESIDE.
- The run's own 84 rows are untouched.
- The rebuild landed under a NEW method run id: the configuration had changed since the run.

**Found and fixed during the pass:**
- `01737a99`:
  - CHG-076-era rows rebuilt in place read "Retained proof" (the marker is only in provenance), now "Rebuilt evidence";
  - a never-followed run read "still running", now "outcome not recorded";
  - listed pending runs are now polled.
- `d84ed4c6`: a rebuild under a new run identity is named on the old run ("Open the rebuilt run ›"); the new run listed no
  arrays, now "Rebuilt evidence · 97 artifact(s) rebuilt".
- `d7c5f2c5`:
  - the stale age was caution-yellow text, now a caution chip;
  - empty headline tiles now name their exclusions.
- `5944f8d1`: the samples export's `# series:` line was a placeholder, now the real path.

**Lab disk:** the 4-day catch-up took C: from 34.7 to 14.5 GB in about 30 min. The disk watch stopped Docker at 10:30.
The reclaim (run elevated, `-NoStart`) freed 12.9 GB (VHDX 112 → 99 GB). The stack was stopped again after the pass
(user rule).

**Width + night sweep (same day, `4a82a208`):** all 16 CPM routes at 1000 and 768 px in night (and day at 768), measured
in the page: horizontal overflow, text under 12 px, WCAG contrast.
- Found:
  - text under 12 px: the OpenBridge root font is 14 px, so the 0.78 / 0.85 rem scale was 10.9 / 11.9 px, now 12.25 / 13 px;
  - five night contrast faults: stale bar, Instrument-health facet, gate chips without a run, shared pager, legend n/a;
  - check chips broke mid-name at 768 px.
- All fixed. Result: 16/16 routes clean at both widths.

**Not covered:** the Explorer trend (no samples for the demo loops).

## CHG-094 — SME review 2, phase C (engine): G15 names the diagnosis band; one recommendation per diagnosis family (2026-10-15)

**Source:** `SME_review_2.md` points 6 and 14, hand-over `handover-engine-sme2.md` C1 + C3 (approved 2026-10-14). **Scope:** **Flink**
`fusion/DiagnosisBands.java`, new `fusion/Recommendations.java`, `CplmGateFusionEngine.java`, `CplmGateFusionStreamJob.java`
(+ `BandAndRecommendationTest`, `CplmFormulaContractTest`). Commit 774f5b0e.

**What was wrong.** G15 said SUSPECTED for every band below CONFIRMED, so "Detected oscillation" showed G15 = Suspected. Every
qualified family got the same valve text ("positioner / bump test before retuning"), oscillation and excessive effort included.

**What changed.**
- G15 = the diagnosis band: DETECTED / CLASSIFIED / SUSPECTED / CONFIRMED, INSUFFICIENT_EVIDENCE for NO_CALL (the strings
  ams-open-a0's UI accepts). The persistence cap renames both diagnosis and G15 to DETECTED.
- Two readers that took "G15 = SUSPECTED" to mean "any call" now accept any band: the persistence history
  (`elevatedFamilyForHistory`, else agreeing windows never build up) and the persistence cap.
- Recommendation per leading hypothesis: valve (stiction / final element: the CHG-088 VP-aware texts), tuning (gain and integral
  time; a step test confirms), external disturbance (trace the upstream / interacting loop), excessive effort (gain and
  derivative, PV filtering, OP travel). Urgency follows the band: DETECTED "Monitor: … If it persists - …", CLASSIFIED
  "Plan a review: …", SUSPECTED / CONFIRMED the action. The capped call gets the "Monitor" wording too.

## CHG-095 — SME review 2, phase C (engine): a missing input is "not assessed", not evidence against (2026-10-15)

**Source:** `SME_review_2.md` point 7, hand-over C2. **Scope:** **Flink** `fusion/Hypothesis.java`, `fusion/VerdictAssembly.java`,
`CplmGateFusionEngine.java` (+ `HypothesisStatesTest`, `FusionHealthLanesTest`). Commit 774f5b0e.

**What changed.** An unqualified hypothesis is `DISQUALIFIED` only with real contradictions or disqualifiers; `NOT_ASSESSED`
with `missing_inputs` (observability-flag codes) when a required input is missing - EXTERNAL_DISTURBANCE without peer links
(`NO_UPSTREAM_LINKS`), STICTION with neither VP nor a valid cycle (`NO_VP`, `NO_VALID_CYCLE`), SENSOR without a health source and
no freeze (`HEALTH_NOT_CONFIGURED`); `NO_EVIDENCE` otherwise. OSCILLATION_TUNING records `DISTURBANCE_CONTEXT` as a contradiction
when a disturbance explains the oscillation. `missing_inputs` rides the result JSON (cplm-api passes it on as `missingInputs`,
CHG-092). Contract agreed with ams-open-a0.

## CHG-096 — SME review 2, phase C (engine): G3 compliance threshold stored as the real fraction (2026-10-15)

**Source:** hand-over C4 (found during the SME check). **Scope:** **Flink** `config/BundleProfileMapper.java`, `config/FactoryLayer.java`;
`factory-layer.json` in `contracts/gate-config/v1/`, `src/services/cplm-api/Config/`, `src/flink/src/main/resources/cplm/gate-config/`
(+ `ComplianceUnitTest`). Commit 4f201784.

**What was wrong.** CFG-074 `G3.objective_compliance_min` is declared a fraction 0-1, but the factory value was 0.005 and the engine
read it ×100 (0.005 = 50 %). An engineer entering 0.5 for 50 % made the threshold 50: G3 always WARN.

**What changed (user decision 2026-10-15: "tolerant read").** Published bundles copy the factory + profile layers and are
content-hashed, so every stored bundle (lab and plant) holds 0.005 - rewriting them would change hashes results reference, and
the hand-over's plain fix would have made G3 PASS everywhere. Now: the factory layer holds 0.5 / 0.3; the engine reads a stored
value ≤ 0.01 as the old encoding (×100) and anything above as the fraction. Stored bundles, hashes and G3 results are unchanged;
new drafts from the factory show 0.5. A target under 1 % cannot be expressed (meaningless for compliance). No migration.

**Tests (094-096).** Flink suite 354 run, 0 failures, 2 skipped (was 341; new: `BandAndRecommendationTest` 6,
`HypothesisStatesTest` 4, `ComplianceUnitTest` 3; `CplmFormulaContractTest` and `FusionHealthLanesTest` updated to the new
G15 / SENSOR values). `FactoryLayerParityTest` proves the three factory-layer copies equal the engine export.
**Lab (2026-10-15):** jar b14ba7d0 announced by all 6 CPLM jobs (CAPABILITY), 13 lab jobs RUNNING; replay path runs on the new
jar. The lab historian holds no full day of samples (TIC20305: 2,424 on 8 Oct, none 9-10 Oct), so replays read 0 samples →
INSUFFICIENT_DATA / G15 INSUFFICIENT_EVIDENCE only; user chose to stop the lab and see the first real 12 h verdicts at the plant.
**Services updated:** Flink (jar, all CPLM jobs: full swap), `cplm-api` (factory-layer.json copy). No schema.
**After the plant swap:** the 12 h / 24 h windows refill (as every Flink swap); G15 shows the four bands; Investigation shows
"Not assessed: input missing" for disturbance on loops without peer links.

## Release v2.8.0 — BUILT 2026-10-15 (`release-out/v2.8.0-20261015`, src-072bb0de, 33/33 checksums, 974 MB; jar 655730a9116a6388) — SME review 2 complete: CHG-091 … CHG-099 (+ v2.7.3's CHG-090, never deployed). **DEPLOYED 2026-10-16 06:47 UTC** (daily check clean first: TM RestartCount 15, 17 GB free; proofs in prod_decision section 2)

One release so the plant gets one Flink refill. Branch `feat/v25-next-release` after the CHG-094 merge.
**Services updated:** Flink jar (full swap: CHG-094/095/096), `cplm-api` (CHG-091, 092, 093, 096, 099), `ams-frontend`
(CHG-092, 093, 097, 098, 099), `historian-bff` + `ams-api` (CHG-090 / CHG-021, from v2.7.3; `START_AMS_API=yes`).
**Plant order:** integrity → rollback image list → source extract → load images →
1. `cpm-15-evidence-reconstruction-beside.sql` (online, additive) → `migration/02-apply-schemas.sh` — BEFORE cplm-api;
2. Flink swap (cancel all, `rm -f` JM + TM, `deploy.sh`, `04b`), then `START_AMS_API=yes deploy.sh --prod` (cplm-api, frontend,
   historian-bff, ams-api);
3. `cpm-16-response-retention.sql` (online) - AFTER cplm-api;
4. checks: 7 jobs RUNNING on one jar (CAPABILITY), consumers 1 member each, first retention sweep logs purged models
   (~4,700) within 15 min, evidence workbench "Retained proof" bar, Performance headline "N of M assessed", IoTDB warn log quiet.
**Expect:** "Performing acceptably" drops (CHG-093: G3 PASS + G4 not STRONG required); 12 h / 24 h verdicts refill after the swap.

## CHG-100 — Readable selected rows, whole-row click, Performance checks header (2026-10-16, follow-up to v2.8.0)

**Source:** user review of v2.8.0 at the plant (screenshots of Overview, Performance and Loop Events). Number reserved with
ams-open-2a / -3b / -e7.

**What changed (ams-frontend only)**
- **Selected rows are a light tint, not dark blue.** The OpenBridge filled "selected" colour with inverted text made the
  secondary text and pills of a selected row unreadable.
  - Now one CPM style: `--cpm-selected-bg` (14 % of the accent colour over the surface), a 4 px accent edge, and the row's
    normal text colours. Pill outlines are dropped on the selected row.
  - Applied to Loop Events, the Overview priority queue, Calculations, the Performance matrix / checks rows, Gate
    Configuration bundles and gates, and System Response events. The HMI Designer's own accent is unchanged.
- **The whole row is clickable** on Loop Events (selects the episode) and the Overview priority queue (previews the loop),
  with a pointer cursor. The inner episode / preview button stays the keyboard and screen-reader control. The loop-id
  button still opens the Loop Explorer and no longer also selects the row.
- **Performance › Checks behind the result:** rows no longer show above the column header when scrolled.
  - The checks table has ONE header row, so the full matrix's second-row sticky offset (26 px) applied to it and left a
    26 px band above the header.
  - It now sticks at the top of its scroll box (measured: header top = scroll-box top).

**Tests**
- tsc and eslint clean; vitest 449 / 449 (new `PriorityQueue.test.tsx`: a click on the row body previews, the loop button
  only opens the Explorer).
- Lab browser check, 1440 px, day and night:
  - selected Overview queue and Loop Events rows: every text element ≥ 4.5:1 in both themes (measured in the page);
  - a click on a row's body text selects it; the loop button opens the Explorer;
  - Performance checks header flush with its scroll box; the selected matrix row is readable.

**Services:** `ams-frontend`. **No migration, no backend.**

## Release v2.8.0.1 — BUILT 2026-10-16 (`release-out/v2.8.0.1-20261016`, src-43d1948e, 28/28 checksums, 34 MB; image fingerprint PROD, CHG-100 CSS + whole-row click confirmed inside the image) — CHG-100 (ams-frontend) **DEPLOYED 2026-10-16 08:00 UTC** (05-validate passed, Flink jobs untouched; rollback list at /tmp/v2.8.0.1/pre-v2.8.0.1-images.txt)

**Build:** `python migration/deploy/build-release.py --release v2.8.0.1 --skip-jar` (manifest `migration/deploy/releases/v2.8.0.1.txt`).

**Services updated:** `ams-frontend` only. **Not changed:** cplm-api, Flink, historian-bff, ams-api, schema.
**Plant steps:** integrity → rollback image list → load the ams-frontend image → `deploy.sh --prod` (frontend only) → check:
- the Overview queue and Loop Events selected rows are light, with readable text;
- a click on a row body selects it;
- Performance › Checks behind the result: no rows above the header when scrolled.

## OPS — Marun feature retention made official: short features 6 h, long features 24 h (2026-10-18, no CHG: no service or image change)

**Found** during the 2026-10-18 stall (Instrumental's Kafka restarted ~22:00 UTC; Short / Long sources stuck until a TaskManager restart):
the 2026-09-26 interim prune still runs from its own drop-in `/etc/cron.d/cpa-prune-short-features` (every 30 min, root):
`DELETE … cplm_short_feature_results WHERE window_end < now() - 6 h` and `… cplm_long_feature_results … < now() - 24 h`. v2.6 (CHG-033) replaced
`cpa-capacity` only, so the records' "3 d / 14 d by partitions" was never true at Marun. Measured: short ~2.2 GB per full day, long ~245 MB/day;
9.3 GB free. **User decision:** keep 6 h / 24 h, official. **Repo:** `migration/prune-short-features.sh` and `migration/cron.d/cpa-prune-short-features`
restored (unchanged SQL), `cpa-capacity`'s comment corrected; `prod_decision.md` sections 3 and 6. **Plant:** nothing to run (the cron is already there).

## CHG-101 — Loop historian moves from `root.site1.cpm` to `root.hdpe.cpm`, zero data loss (2026-11-03, lab-rehearsed, unreleased)

**Why.** `root.site1` was a placeholder site name. The plant's UNS site is `hdpe`, and the historian should say so:
`root.hdpe.cpm.<loop>.<role>`. Analysis: `docs/historian/iotdb-namespace-current-and-plan.md`. IoTDB 1.3.2 cannot
rename a path or a database (path rename arrives in 2.0.8; a view is read-only), so the tree is copied, verified, then switched.
The old tree stays as the backup and is deleted by hand only after a 7-day soak. TTL stays 90 days.

**What changed**
- **One `.env` value, `LOOP_ROOT_PREFIX`, drives every reader and writer** (compose `infra/docker/docker-compose.yml`):
  - ams-api `IotDb__LoopRootPrefix` (raw sample writer);
  - cplm-api `IotDb__LoopRootPrefix` (KPI writer, replay / reconstruction device, signal-asset overrides);
  - iotdb-init `LOOP_CPM_PREFIX`;
  - the ams-frontend build arg `VITE_LOOP_ROOT_PREFIX` (`infra/docker/frontend/Dockerfile`), baked in at BUILD time.
- `IOTDB_LOOP_DB` sets the IoTDB database (the TTL unit) for iotdb-init.
- Unset = `root.site1.cpm`, database `root.site1`, so an image or compose deployed without the lines changes nothing. Code defaults are unchanged.
- New `migration/iotdb-move-loop-tree.py` (stdlib only), with subcommands `plan`, `prepare`, `copy` and `verify`:
  - `plan` checks the layout and refuses overlapping or nested databases.
  - `prepare` creates the database with the old TTL.
  - `copy` uses `SELECT INTO` per device, in 7-day chunks, with an fsync'd resume state file, a disk guard (exit 3) and retry/backoff on IoTDB timeouts.
  - `verify` compares per-series counts, old vs new; exit 1 on any shortfall.
  - It never deletes anything.
- New runbook `migration/IOTDB-LOOP-TREE-MOVE.md`; `migration/.env.example` documents the two lines.
- `scripts/verify-ot-loop-flow.ps1`, `scripts/test-ot-loop-ingestion-e2e.ps1` and `ams-sims` take the prefix from `LOOP_ROOT_PREFIX`.

**Tests**
- New unit tests:
  - cplm-api `LoopRootPrefixConfigTests`, 3 tests: the compose variable `IotDb__LoopRootPrefix` reaches the KPI writer options, the replay device and the signal-asset path; unset keeps `root.site1.cpm`.
  - Frontend `src/utils/loopSeries.test.ts`, 2 tests: the build-time prefix, and the legacy tree when unset. eslint is clean.
- Lab rehearsal 2026-11-03 on the full lab tree, with the sim feeding 10 loops throughout (timings in the runbook):
  - 27.0 M points bulk-copied in 17 min 42 s;
  - VERIFY OK before the switch, and again after the delta copy over the whole window (27,049,822 old points, all present);
  - the switch moved raw and KPI writes to the new tree within a minute (KPI: 1,572 vs 0 rows in 25 min);
  - iotdb-init re-asserted 90 d on `root.hdpe.cpm`;
  - 243 loops republished: 922 of 979 asset links re-pointed, and the 57 leftovers are orphans no display references;
  - the rollback copy-back returned VERIFY OK.
- UI (browser, :3000, new image) — CPM Historical:
  - before the switch it requested `series=root.site1.cpm.FIC10401`, after it `series=root.hdpe.cpm.FIC10401`;
  - PIC80105's 90-day trend shows its October history from the new path;
  - the 90-day data is identical on both paths, with no gap at the switch;
  - binding-resolver resolves Designer asset paths to `root.hdpe.cpm.*` (provenance `asset-model`).
- **Two findings from the rehearsal, written into the runbook:**
  - The bulk verify stops 10 min before T_COPY. KPI rows are stamped with their window end, and a row stamped
    just before T_COPY can land after its device was copied (280 rows in the lab); the delta copy covers them.
  - Results lag must be about 0 before T_COPY and T_FLIP.
- **Still open:** one IoTDB replay end to end (PIC80105, run `1ef31d13`). It was submitted with the new device, but the lab
  has no free Flink slot, because the supervisor double-submitted Condition and IoTDB Alarm Persistence after the
  Flink restarts the lab's memory pressure forced.
- **Full suites:** cplm-api 346 / 391 with the lab under load. All 45 failures are DB tests that hit a 5 s timeout; every one sampled passed alone. CHG-101 changes no cplm-api source.
- **Security fix (2026-11-03, after commit 912f80b5):** in `docker exec` mode the move script passed the IoTDB password
  to curl as `-u user:password`, which shows in `ps` and in docker exec events. curl now reads the credentials and the body
  as a config file on stdin (`-K -`). Lab check: queries, a SQL string with quotes and a backslash, and a wrong password
  (IoTDB 801) all behave correctly.
- **Layout v2 (2026-11-03, with CHG-102 / ams-open-11; plant move on hold until both land):** the move now lands in
  the CHG-102 layout. `--layout v2`:
  - raw loops go to aligned `cpm_raw` devices, with DOUBLE cast to FLOAT;
  - KPI devices move to `root.hdpe.kpi.<gate_*|long_*>.<loop>` and `root.hdpe.kpis.short_*.<loop>`.
  Target types are read from the template IoTDB has set on each path. A device or field the templates can't hold is
  refused, never auto-created. `verify` also compares min/max, within the FLOAT tolerance of 1e-6.
  `--layout v2-back` is the rollback copy-back into the legacy shape. The new module is `migration/iotdb_move_v2.py`.
  - Tests: 12 offline tests in `tests/ops/test_iotdb_move_v2.py` (`python -I tests/ops/test_iotdb_move_v2.py -v`).
  - Lab, on scratch databases with CHG-102's own `iotdb-layout-v2.sh`, all removed afterwards:
    - 3 loops over 90 days, 1,046,079 points: VERIFY OK.
    - `v2-back` into a fresh legacy tree and into existing DOUBLE series: VERIFY OK.
    - Round trip vs the original tree: VERIFY OK.
  - **Trap found:** IoTDB 1.3.2 keeps back-quotes literally in a cast `SELECT ... INTO` target list. Writing
    `` INTO dev(`pv`) `` created a series named `` `pv` `` and extended the template for every device.
    The tool now writes bare names only and stops if a template already holds a quoted node.
  - Runbook: a template step after `prepare` (on the still-empty raw database), `--layout v2` throughout, and a
    third `.env` line `IOTDB_LAYOUT=v2`.
  - **Flink:** the CHG-102 5c On-Demand Evaluation job also reads `LOOP_ROOT_PREFIX`. The CHG-102 release's full Flink
    swap picks it up. For a switch done on its own after that release: cancel that one job, then run `04b-submit-flink-jobs.sh`
    (runbook step 3.2).
  - **Full v2 move on the lab, 2026-11-04 (run by ams-open-11):** 28,113,236 points and 25,003 series VERIFY OK; the lab now
    runs on `root.hdpev2.*` and `root.hdpe.cpm` stays as the backup. Two `copy` stops on that run (`no available DataRegionGroup`,
    `301 NullPointerException`) are now retried by the tool. 15 offline tests pass; the retry is not yet seen live.

**Services updated:** `ams-frontend` (image rebuilt with the prefix); ams-api, cplm-api and iotdb-init are config only (same images).
**Migration:** IoTDB data copy with `migration/iotdb-move-loop-tree.py`; no Postgres schema change.
**Scripts to run (plant):** the runbook `migration/IOTDB-LOOP-TREE-MOVE.md`:
1. `plan`, `prepare`, bulk `copy`, `verify`;
2. set the `.env` lines, load the frontend image, `deploy.sh --prod`;
3. delta `copy`, then `verify`;
4. bulk republish (chunks of 20), then the asset leftover check;
5. soak 7 days, final `verify`, then `DELETE DATABASE root.site1` by hand.

The build box's `migration/.env` must carry the same `LOOP_ROOT_PREFIX` when `build-prod-images.py` runs.

## CHG-103 — Ingestion loop registry survives a timed-out refresh (2026-11-03, lab-proven, unreleased)

**Found** during the CHG-101 rehearsal. After a cold start, ingestion-service had received 44k MQTT loop messages and emitted 0
tuples, with the registry at 0 loops; every sample parked as `LOOP_NOT_REGISTERED`.

**Cause.** `LoopRegistryCache.RefreshAsync` caught `Exception ex when (ex is not OperationCanceledException)`. HttpClient's
own 15 s timeout throws `TaskCanceledException`, which IS an `OperationCanceledException`, while the service's token is not
cancelled. One slow `cplm-api` answer therefore escaped the catch and ended `RegistryLoopAsync` silently and for good:
no retry, no log, and the registry stayed empty until a restart. At Marun the same happens whenever cplm-api is slow, for example
during a deploy or a Postgres stall.

**Fix.** The filter is now `when (!ct.IsCancellationRequested)`: only a real shutdown propagates; a timeout or any other error is
logged ("Loop registry refresh failed: ... keeping previous map") and retried on the next tick (60 s).

**Tests**
- 3 new unit tests in `LoopRegistryCacheTests`: the service recovers on the next tick after a timeout, keeps the previous
  map when a later fetch times out, and still propagates a real shutdown. The two timeout tests FAIL on the old code.
- ingestion-service suite 240 / 240.
- Lab: rebuilt image, then `cplm-api` paused so the startup fetch timed out (10:34:30). The next tick (10:35:02) loaded all
  243 loops and tuples flowed by 10:35:30, with no restart (RestartCount 0).

**Services updated:** `traverse-ingestion-service` (image). **No migration, no config.**
**Plant:** load the image, `deploy.sh --prod` (ingestion-service only), then check `/api/ingestion/stats` shows `registryLoops` > 0
and `tuplesEmitted` rising.

## CHG-102 — Historian-first storage: IoTDB layout v2, PG hot window, evidence archive, on-demand evaluation, 3-year KPI history (2026-11-01..04, lab-proven, unreleased)

**Why.** The plant disk (96 GB, shared) bounded history to days: live evidence 6 h, verdicts 14 d, no KPI history beyond 14 d,
features deleted by a cron. The SME asked for 24 h evidence for years and every other window on demand. The plan and the
measurements are in `docs/next-release/plan-iotdb-postgres.md`, `docs/next-release/evidence-retention-current-and-target.md` and
`docs/next-release/storage-architecture-iotdb-postgres.md`.

**What changed, by phase (commits on `feat/v25-next-release`, unpushed):**
- **1-2 IoTDB layout v2 + LIVE-only KPI history** (9c974675): `infra/docker/iotdb-layout-v2.sh` (aligned raw template, KPI
  databases `root.hdpe.kpi` / `root.hdpe.kpis`; sourced when `IOTDB_LAYOUT=v2`); ams-api raw writer aligned / templated;
  cplm-api KPI history writes LIVE rows only. The plant switch rides on ams-open-cf's CHG-101 move (`--layout v2`).
- **3 Tiered reads** (9261bda5): cplm-api `/kpis` and `/gates?projection=summary` continue into IoTDB past the oldest Postgres row
  (`source` per row, `degraded` on an IoTDB failure).
- **4 Postgres hot window by DROP** (9c62583f): short features in hourly partitions kept 6 h, long 1 d; `retention_policy.hours`;
  migration **cpm-17**; the `cpa-prune-short-features` cron is removed by the release block.
- **6 Fleet KPI daily, 3 years** (545405f2, 6e83ec55, 1d20c449): `analytics.cplm_kpi_daily` (+ run ledger), hourly
  `FleetKpiDailyJob`, `/cpm/kpi` 14 d / 90 d / 1 y / 3 y with the loop drilldown; plant day from `PLANT_TIME_ZONE`
  (`local` | `UTC` | `IR` | IANA | `+HH:MM`); migration **cpm-18**.
- **5a Boundary evidence** (84ad288a, b3978f82): Long + Fusion jobs always emit the 12 h (local 00:00 / 12:00) and 24 h
  (00:00) windows with a `boundary_set_id`; the throttle no longer re-emits a flapping finding every tick.
- **5b-1 Evidence archive** (6b2b62a5): one packed, lossless row per boundary set in `analytics.evidence_archive` (daily
  partitions, 30 d / 12 GiB); the Workbench reads it when the live rows are gone (same bytes, same ETag); migration **cpm-19**.
- **5b-2 Trace references** (125e6865): raw columns proven bit-identical to IoTDB are archived as a verified reference
  (`cpax2`), AUTO only with `IotDb:Layout=v2`; rules in `prod_decision.md` (Loop historian namespace row).
- **5c On-demand evaluation + episode-kept sets** (7087cfea): Flink job "AMS - CPLM On-Demand Evaluation" + `POST
  /analysis-runs {purpose: EVALUATE}` + Workbench "Evaluate a window from the historian" (lab: 0.9-1.2 s warm);
  `analytics.evidence_archive_kept` keeps only pinned / episode-overlapped sets past their day; migrations **cpm-20**, **cpm-20b**.
- **8 Ops**: `migration/backup-iotdb.sh` (online per-device TsFile export, restore drill passed on the lab) + cron
  `migration/cron.d/cpa-iotdb-backup` (nightly 26 h, 30 kept); `migration/daily-check.sh` section 7b + 8 jobs / 5 slots;
  `migration/MARUN-DAILY-CHECK.md` 7b; release text EIGHT jobs.

**Services updated:**
- `cplm-api` (image) - phases 2-6, 8.
- `ams-flink` (jar + image: Long, Fusion and the replay change; NEW job "AMS - CPLM On-Demand Evaluation") - full Flink swap.
- `ams-frontend` (image) - KPI history ranges, plant-day labels, Workbench "Evaluate a window", evaluated-run verdict (`?analysisRun`) and basis label. Archived evidence needs no frontend change (served as the same manifest).
- `ams-api` (image) - phase 1 raw writer (only matters once `IOTDB_LAYOUT=v2`).
- Files from the source tarball: `migration/04b-submit-flink-jobs.sh` (8 jobs), `infra/docker/*` (iotdb-layout-v2.sh, compose
  env), `migration/daily-check.sh`, `migration/backup-iotdb.sh`, `migration/cron.d/cpa-iotdb-backup`, `migration/kafka/topics.txt`.

**Migrations (all online, before the image swap - release PRE_SWAP steps 4e..4h):**
`ops/cpm-17-hot-window-partitions.sql` (cplm-api STOPPED for this one; the block handles it) -> `ops/cpm-18-kpi-daily.sql` ->
`ops/cpm-19-evidence-archive.sql` -> `ops/cpm-20-on-demand-evaluation.sql` -> `ops/cpm-20b-evidence-archive-keep.sql`.
Each has a `.rollback.sql`. Fresh installs: `database/scripts/65_`..`68b_` and `migration/schema/03-traverse_cplm.sql`.

**New Kafka topics** (`04-create-kafka-topics.sh` from `topics.txt`): `traverse.cpa.clpm.evaluation.requests.v1` (4 p, 1 d),
`traverse.cpa.clpm.evaluation.status.v1` (2 p, 3 d). New consumer group `traverse-cpa-evaluation-status` (cplm-api, one member).

**`migration/.env` before the swap:** `PLANT_TIME_ZONE=IR` (Marun); `CPLM_EVIDENCE_BOUNDARY_KINDS` unset (= `12h,24h`);
`LOOP_ROOT_PREFIX` / `IOTDB_LAYOUT` only with the CHG-101 move.

**Run order at the plant:** build `python migration/deploy/build-release.py --release <name>` -> copy -> the generated VM steps:
backup (`backup-cplm-db.sh --gzip`) -> PRE_SWAP cpm-17..20b -> topics -> **full Flink swap** (cancel all, image, 04b submits 8 jobs)
-> `deploy.sh --prod` (cplm-api, ams-frontend, ams-api) -> install `cron.d/cpa-iotdb-backup` -> next morning: daily check 7b
(archive newest set <= 14 h, On-Demand job RUNNING, KPI daily day 0-1, IoTDB backup complete).

**Tests:** cplm-api suites for every phase (latest: 79/79 archive + keep + trace + evaluation; method-run 39/40, the known lab-data
flake); Flink 388 (one mini-cluster start failure under the build's memory cap, passes alone); frontend 146; release tests 63;
browser checks of KPI history, Evidence Workbench (archive, evaluation; day / night; 1440 / 768 px).

**Still open:** plant check that raw values are 32-bit before trace references (5b-2); SME D7 (compact archive after 90 d, not
built); D5 (whether backups carry the archive); the release build itself.

## CHG-110 — CPA redesign Phase 0: backup, live focus and login defects (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** CPA-UI-PRM-004 Phase 0, and DEC-002 RD12 defects that should not wait for the redesign.

**Fixed**
- Dialog footers unreachable by Tab: the focus trap searched the light DOM, so buttons inside `ObcButton` shadow roots were skipped. New `hooks/focusTrap.ts` walks shadow roots.
- Drawers did not trap focus and lost it on close. `useDialogA11y` now traps Tab and restores focus to the element that really held it.
- Every role permission read "Checkbox item". New `PermissionCheckbox` uses a native checkbox named by its permission key.
- Login: the IEC 62443 sentence is removed, "Secure sign in" is now "Sign in" (CD20). The authorized-use notice stays.

**Tests.** 23 new tests; suite 562 / 562.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-111 — CPA redesign Phase 1: Traverse tokens, Day and Night, one chart theme (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** CPA-UI-PRM-004 Phase 1 (PRM-002 Phases 1 and 2): every colour in CPA now comes from the Traverse tokens, and the app has two themes.

**Changed**
- `styles/traverse-tokens.css` is the R1.2 token file, verbatim. `styles/openbridge-bridge.css` maps all 132 OpenBridge colour variables to Traverse tokens. The packages stay; only their values change (`html:root[data-theme]` outranks the library's own selector).
- Themes are Day and Night. Bright and Dusk are removed. A stored `bright` or `light` becomes `day`, a stored `dark` becomes `night`.
- A blocking script in `index.html` sets the theme before first paint. Proof on a production build: 0 bright frames in a Night load, 37 with the script removed.
- `charts/chartTheme.ts` is the one chart theme builder. 11 charts now use it and rebuild on a theme switch without a reload. PV, SP, OP and VP keep fixed roles (CD12). Night tooltips and sliders no longer draw white (CD14).
- `check-tokens.mjs` (T1 to T11), `contrast.mjs` and `bridge-coverage.mjs` run with `npm run lint:theme`.

**Removed.** `styles/ag-theme-openbridge.css`, `styles/alarm-console.css`, root `Designer.css`, `hooks/useObcTheme.ts`; `cpmChartColors`, `cpmToneColors`, `resolveCssColor`, `PEN_TOKENS`.

**Pinned.** OpenBridge packages to exactly `1.0.1`: the bridge maps the variables of this version, so a new version needs a fresh coverage run.

**Verified.** tsc 0, lint 0, 583 tests in 118 files, build OK, `lint:theme` 0 matches on 329 live files, contrast 121 of 126 (min text 4.587, chart pairings 30 of 30), adapter probe 9 of 9, 0 unbridged variables. 24 routes captured in Day and Night, blocked 0, HTTP 429 0. No Content-Security-Policy exists on the image, so the inline script runs in production.

**Limits.** The box-zoom selection rectangle keeps the ECharts default colour. The pages still have their old layout: that is Phases 2 to 7.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15). **On release:** every user with a stored Bright theme moves to Day once.

## CHG-112 — CPA redesign Phase 2: shell, navigation, context and routing (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** CPA-UI-PRM-004 Phase 2 (SPEC §2, §6.1): one header, seven destinations, one URL context.

**Changed**
- New shell (`ui/shell/`): 64 px header with plant selector, search, time range with zone, environment indicator, Day/Night switch and user menu; 220 px sidebar, 64 px rail below 1280 px, drawer below 1024 px; skip link; one `main` (three nested ones removed).
- Sidebar: seven destinations replace 19 entries (RD1). Task-group labels are gone. Setup and System show only to holders of their permissions (RD4). Trend moves to the palette (RD6). Administration is reached from System and the user menu.
- New routes `/cpm/loop`, `/cpm/setup`, `/cpm/system`, and Evidence gains tabs. Each hosts its old pages until its phase replaces them. Old URLs still work.
- `cpa/redirects.ts` holds the whole SPEC §2.3 table. Every row is off until the phase that ships its destination.
- `cpaHref()` and `useCpaContext()` carry plant scope, time range, window kind and loop. `useContextCarry` bridges the old literal links until they are replaced.
- A refused route now says "Not available for your role" instead of redirecting silently, including Administration's tabs. **Who can open what is unchanged.**
- Old formatters print the resolved site zone, not the browser zone (39 files through `fmtDateTime`). 23 direct calls remain until their pages are replaced.
- `App.tsx` went from 819 to 323 lines. The old shell, guards and routes moved to `app/`.

**New gates.** `check-redirects.mjs` (18 SPEC routes, 24 cases), `check-geometry.mjs` (RD9, 7 viewports, both themes), T11 active on new code.

**Verified.** tsc 0, lint 0, 675 tests in 120 files, build OK, lint:theme 0 on 385 files, redirects 0 failures, geometry 14 of 14. Context walks: 24 tasks, 29 click hops, 0 lost, every sidebar selection correct. 3 task steps need lab findings that do not exist and were not walked. Restricted state: 6 of 6 refused routes, **simulated role**; the real viewer account check is pending (UI-027).

**Limits.** The header time range has no effect on old pages until they are rebuilt (UI-020). Loop shows two rows of tabs until Phase 5. No logo file exists, so the header uses text (UI-016).

**Services updated:** `ams-frontend` (when released). **No migration.** **Config:** optional build argument `VITE_ENV_LABEL`.
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-113 — CPA redesign Phase 3: shared components and replacements (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** CPA-UI-PRM-004 Phase 3 (SPEC §6.2 to §6.16): one component for each job, ready for the page rebuilds.

**Added.** In `src/ui/`: TrendPanel, Toggletip, TechnicalDetails, ContextHeader, MetricSummary, DataTable, Inspector, StatusBadge with the CD8 tone rules, Dialog, DataState, AssetPicker, Button, form controls. `src/help/`: 145 metric definitions, generated from the draft and proven verbatim by a byte-for-byte test. Documented in `docs/theme/redesign/components.md`.

**Changed**
- 45 uses of nine OpenBridge component types replaced in 19 files, keeping behaviour. Segmented groups and tabs now work with arrow keys and tell assistive technology which option is selected. The Performance dropdown now has a name, and the pager's buttons have names.
- 171 uses of OpenBridge alarm colour names renamed to neutral `--tone-*` names. Rendered colours do not change.

**Fixed**
- The PV legend chip used a different colour from the PV line.
- A stretched button had a clickable empty area far wider than the button.

**Visible changes on old pages.** The accordion is 40 px with a border. Numbered page jumps are gone from the pager (first, previous, next, last remain). Segmented groups wrap on narrow screens instead of scrolling. The reason a control is unavailable now shows on screen.

**New gates.** T5, T8, T9 and T10 active. `phase3-proof.mjs`.

**Verified.** tsc 0, lint 0, full test suite, build OK, lint:theme 0 on all live files with every gate active, contrast 121/126, probe 9/9, redirects and geometry unchanged. Gallery in Day and Night: 59 of 59 contract checks, **axe 0 violations in both themes**, 0 guard blocks. Real-canvas checks pass: themed tooltip by keyboard, cursor sync between connected panels, hatch over a gap, zoom label, undo, reset. The gallery is absent from the default build.

**Limits.** No page uses TrendPanel, MetricSummary or DataTable yet: that starts in Phase 4. Open items for page adoption are in UI-037.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-114 — CPA redesign Phase 4: Overview, Performance, Episodes (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** CPA-UI-PRM-004 Phase 4 (SPEC §5.1 to §5.3). The owner also directed that signal colours and gate icons be the same everywhere.

**Changed**
- Overview, Performance and Episodes rebuilt on the shared components, in `pages/cpa/`. `/cpm/kpi` redirects to `/cpm?review=`.
- **Overview** absorbs the KPI drill-down: one review table, a filter per KPI, the rule and daily trend in the inspector. Recent episodes now respect the plant scope, which the old trail ignored.
- **Signal colours** are one definition (`--signal-*`). PV moves to blue and OP to cyan. No published standard assigns them: ISA-101 asks for consistency, reserved alarm colours and a documented site style. The change was measured: PV/SP in Day went from 6.0 to 11.4, and from 1.3 to 11.1 for colour-blind users.
- **Gate icons** are one vocabulary, the SME-reviewed `gateMark`. A diagnosis carries the same symbol as its gate. Exclusion wording is fixed once, in `vocabulary.ts`, so old pages gain it too.
- D-08, D-15, D-20, D-23, D-37 and D-39 fixed.

**New gates.** `check-a11y.mjs`, `npm run lint:signals`, T13. Each proven on a real or planted failure.

**Verified.** tsc 0, lint 0, full test suite, build OK, lint:theme 0 with every gate active, contrast 121/126, probe 9/9, redirects with one row live, geometry 14/14, a11y 12 scans 0 critical or serious, R4 proof 45 of 45, signal gate lowest 5.4. Primary panel at 1440 × 1024: Overview 579 px, Performance table 904 px, Episodes table 505 px. First table in 161 to 320 ms, 5 to 11 API calls, no server error. Walks: 22 task hops and 7 sidebar hops, 0 context lost. Three steps not walked (EN3, RE5, RE6): EN3 and RE6 need data or pages from later phases.

**Limits.** **The header range does not filter Episodes** (UI-043): the endpoint takes no dates, and API changes are out of scope. The page says so. Other open items are in UI-048. 

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-115 — CPA redesign: core page design restored, colours only (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** Owner's direction: keep the core design and change colours only. **This supersedes the page rebuilds in CHG-114.**

**Changed**
- Overview, Performance and Episodes are back to their Phase 3 design. `/cpm/kpi` keeps its own page again, and no old URL redirects.
- Kept from Phase 4, because the owner asked for them or they are defects: one definition of signal colours (`--signal-*`), PV blue and controller output cyan; gate icons from one vocabulary; exclusion wording per cause (D-15); the checks T13 and `lint:signals`.

**Fixed**
- **Signal quality misread.** With no quality metric, the PV reading was read as an OPC code: a PV of 45 showed BAD and 250 showed GOOD. New `liveQuality` uses the quality metric or the PV sample's own quality, and otherwise says Unknown. **The same defect is on feat/v25-next-release, the code at the plant.**

**Set aside, not lost.** Phase 4 pages in history at 17a51062. The unfinished Loop page and KPI cards on local branch `wip/cpa-page-rebuilds`.

**Verified.** Against Phase 3, page code differs in 7 files only: colour roles, gate wording and the quality fix.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-116 — CPA redesign: core trend colours and removed functions restored (2026-11-04, branch feat/cpa-redesign, unreleased)

**Why.** Owner's direction: trend colours exactly as the core design, and no function removed.

**Changed**
- Trend lines are back to the core design in Day and Night: PV green, SP grey, Controller output amber, VP pink, overlay violet, tag pens in their original order. This reverses the Phase 1 pen remap and the PV/OP swap in 2963846b. Grid, axes, tooltips and lanes keep following the theme.
- Put back: numbered page jumps in the pager, Historical as a tab on Loop, Trend in the menu.

**Removed.** `lint:signals`, which no longer applies. A test pins the colours instead.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-117 — CPA: redundant text removed, `?` help added (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** Owner's direction: no repeating what is already on screen, such as the 12 h window below the control that selects it, and `?` help where it is useful. Layouts are unchanged.

**Changed.** About 40 text blocks across all pages. The full list is in `docs/theme/redesign/text-changes.md`, with every safety-relevant sentence. The page title sentence is now a `?` beside the title.

**Verified.** tsc 0, lint 0, 1,108 tests, build OK, lint:theme 0, geometry 14 of 14. 24 routes captured in both themes, blocked 0. In the diff, no control, link, input or handler was removed.

**Open.** Three defects found and left for the owner: see the end of `text-changes.md`.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-118 — CPA: remaining colours on Traverse (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The strict colour gates had run on new code only. Run across the whole live app, they found a few real colours outside Traverse.

**Fixed**
- **Dialog headers in Night.** The text was hard-coded white on the light cyan accent, about 1.7:1. It now follows the accent: 6.12:1 in Day and 10.84:1 in Night, measured on a real dialog.
- Three dialog backdrops were plain black. They now use the Traverse overlay.
- One hard-coded white on System Settings.

**Left as is.** Neutral shadows, which carry no hue. The login hero text, which sits on a photo in both themes. Unused `var()` fallbacks, since those variables are always set. Legacy modules, which are off in this build.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-119 — CPA: Overview KPI cards, "Times in" label, one site clock, four fixes (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the KPI card sample and the header label, and asked for the four defects left open by CHG-117 to be fixed.

**Changed.**
- **Overview:** ten KPI cards, five to a row, in the Instrumental layout. Every KPI, change, drill-down and the state bar stay. Drill-down and Loop KPIs keep the compact card.
- **Header:** "Times in {zone}" replaces the time range control, which is removed.
- **One clock:** range bars, chart axes, loop focus, Shelve until, Evaluate a window, Jump to date and the Trend page all use the zone the header names. **A typed time now means site time** where a browser's zone differs from the site's.
- **Fixed-offset zones:** "UTC+03:30" from cplm-api now reaches the browser as "+03:30". Without this, `PLANT_TIME_ZONE=local` or `+03:30` read as UTC.
- **Explorer:** the source line names an evaluated window when the trend is pinned to it.
- **Roles and Governance:** one true sentence: a role edit signs its users out within a few seconds.
- **Performance:** Window Inspector joins the header row.
- **Valve KPI icon:** neutral in Night, no longer amber.

**Verified.** tsc 0, lint 0, 1,130 tests in 140 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14. Browser, lab data: 10 cards, 10 links, 5 by 2 at 1440 and 1280, no overflow from 390 to 1440 px, both themes. Explorer checked on a real pinned window (B2_027PIC). Blocked 0.

**Not run:** the role-edit sign-out is read from the code, not tried in the lab, because it would sign real users out.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-120 — CPA: Loop page, one row of tabs (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The owner agreed the page plan and asked that pages only move: nothing added or removed inside a page, every filter still there. This is step 1 of `docs/theme/redesign/page-plan.md`.

**Changed.**
- **Loop:** Summary, Historical, Diagnosis, Model, Signals, History and Calculations sit in one row. The Explorer's own tab row moved up into it, with its counts. Signals shows Relationships under it, so Signals no longer appears twice.
- **12h / 24h:** the choice now stays when the tab changes. Before, 24h fell back to 12h on Historical and Diagnosis. The old pages name it `window`, `kind` or `profile`, and `cpa/tabKind.ts` translates it.
- **Tab row:** the selected tab stays in view when the row scrolls, which seven tabs need on a phone.
- **Redirect table:** corrected, still switched off. Loop Calculations and History keep their own tabs, because they are not the Evidence catalogue or Diagnosis.
- **Plan corrected:** "one loop picker in the header" is withdrawn. The picker is part of each page's filter row, so every tab keeps its row. Page headings stay too (UI-063, UI-064). Decision 4, one audit trail, is planned for step 4.

**Verified on lab data, in the same build as the old pages.**
- `docs/theme/tools/tab-parity.mjs` compared each tab with its old page: 502 headings, filters, options, inputs, buttons, links, columns and charts across 14 tab states, with and without a loop, filters folded and open. **Nothing lost, nothing added.** A planted wrong pair was caught. Results: `evidence/phase-5/loop-parity.json`.
- Clicked through in the browser, 37 checks: the loop stays on all seven tabs; Site stays on all seven; 24h travels; case chips still narrow the picker (162 of 162); the tree, Back and Forward work. Two real readiness links opened the right tab.
- No new request: the counts read the cache. 56 views (7 tabs, 4 widths, 2 themes) with no overflow. Blocked 0.
- tsc 0, lint 0, 1,145 tests in 143 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14, redirects 24 of 24. One earlier full run failed two Episodes tests, because a lazy panel took over a second under load. They passed alone 3 of 3 and in the next full run, and this change does not touch them.

**Not met:** `check-a11y` now scans the Loop tabs and fails with 10 serious findings. None comes from this change. The Calculations gate buttons and the Historical pen note fail the same way on their old pages, and the rest are on Performance and Episodes, which returned with the old design in CHG-115.

**Not exercised in the browser:** a Calculations readiness link, because no loop tried on the lab has one. It takes the same path as the Signals link and has a unit test.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-121 — CPA: KPI drill-down in place, accessibility clean, phone layout (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The owner agreed the Loop page and asked for the open issues to be fixed and tested through the UI. This also is step 2 of `docs/theme/redesign/page-plan.md`.

**Changed.**
- **Overview:** a KPI drill-down opens in place at `/cpm?review={kpi}`. The page is the same page: nothing added or removed. The old `/cpm/kpi?kpi=` address keeps working until the redirects are on in step 5.
- **Accessibility:** every finding of the gate is fixed: 10 serious scans and 20 moderate or minor ones. Names that screen readers and voice control use now start with the text on screen (Performance gate bars and chips, Episodes rows, Loop Calculations gate results). Two low-contrast texts are fixed (Episodes counts, the pen note on Historical). Window tiles have a valid list structure, heading levels no longer skip, and every side panel has a name. Nothing changes on screen except the slightly darker text.
- **Phone header:** menu, plant, theme and user were squeezed to about 18 px at 390 and almost 0 at 320, so they could not be tapped. All keep 40 px now. Below 480 px the header shows "CPA" without "Traverse", and below 340 px it drops the name. The screen-reader name is unchanged.
- **Phone pages:** the KPI page's 12h / 24h switch stacked and "Show another KPI" ran off the screen, and Historical's export row ran 71 px off the screen. Both wrap now. Wide screens are unchanged.
- **Dead CSS removed:** `.cpm-crumbs`, `.cpm-queue-rule`, `.cpm-signal-trend__note`. `.cpm-verdict__state` is in use and stays: the earlier note was wrong.

**Verified on lab data, on the final build.**
- Compared with the old pages: 165 items in 6 KPI states and 505 items in 14 Loop states. **Nothing lost, nothing added.** A planted wrong pair was caught.
- Clicked through in the browser: Overview walk 24 of 24, Loop 37 of 37. A KPI card keeps the plant scope and 24h, Show another KPI, range, search, back link, Back and Forward work, and an old `/cpm/kpi` bookmark opens.
- `check-a11y`: 34 scans, 0 findings of any level, Day and Night. It now covers the Loop tabs and the no-loop states.
- New `docs/theme/tools/control-edge.mjs`: 24 views at 390 and 768 px, no control off the screen. Page overflow alone reads 0 while a control is clipped. Overflow checks: 56 Loop views and 24 Overview views, none.
- tsc 0, lint 0, 1,147 tests in 144 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14, redirects 24 of 24.

**Simulated:** the lab has no loop with a Calculations readiness link and no not-assessable reasons, so one answer each was simulated in the test browser. The buttons, clicks and addresses were real, and both passed.

**Not run, and why:** the role-edit sign-out, because it would sign real lab users out and shared-lab writes need the owner's approval each time. The real viewer-account check needs an account from an administrator. The control-engineer review of `text-changes.md` is theirs.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-122 — CPA: Evidence tabs, a selection stays on its tab, Replay 24h works (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** Step 3 of `docs/theme/redesign/page-plan.md`. Tabs on one page share one address, and old pages use the same names for different things. Each defect below was shown in the browser before it was fixed.

**Fixed.**
- **Wrong loop's evidence on Gates:** after a loop change on Replay, the address held the new loop with the old loop's `methodRun`, and Gates reads that run. The same held for `event` on Loop › Model.
- **One rule for both pages:** a selection stays on its tab. `cpa/tabKind.ts` drops each tab's own parameters on a tab change: `methodRun`, `analysisRun`, `mode`, `view`, `before`, `event`, an evaluated `window`, `focus`, `metric`. The loop, plant scope, 12h / 24h and filters travel. Browser Back returns to the selection.
- **Calculations:** a gate picked on Gates narrowed the catalogue silently, and a catalogue filter became a gate selection. `gate` no longer crosses into or out of that tab. A link that sets the filter still sets it.
- **Windows and Replay:** a window picked on one read as a broken link on the other.
- **12h / 24h:** now travels through all four tabs, and a 24h choice on Overview reaches Gates and Replay.
- **Replay's 24h switch did nothing, on every page, since CHG-089.** Two address writes ran in one click, and the second dropped the first. It is one write now. **This bug is in the plant's v2.8.0.1 and in feat/v25-next-release.**
- **Accessibility, first scan of Evidence:** the gate filter and type filter had no name (critical). Gate chips now start with the text on screen. Heading levels no longer skip, and Gates has a page title for screen readers when no run is open. Nothing changes on screen.

**Verified on lab data.**
- Compared with the old pages: 269 items in 10 Evidence states, 505 in 14 Loop states, 165 in 6 KPI states. **Nothing lost, nothing added.** A planted wrong pair was caught. Gates has no separate old page: its address is the same one, and its component changed only as listed.
- Clicked through in the browser: Evidence 31 of 31, Overview 24 of 24, Loop 37 of 37. Every filter on all four tabs, 24h through all four, Back, old links, and no loop chosen.
- `check-a11y`: 50 scans, 0 findings of any level, Day and Night. `control-edge`: 32 views, none off the screen. 112 views with no overflow on Evidence, Loop and Overview.
- tsc 0, lint 0, 1,155 tests in 144 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14, redirects 24 of 24.

**Order of checks:** the Replay fix came after the full run. After it, the tests, lint, build, the Replay switch on both pages and the Evidence walk were repeated, not the other checks. It changes one click handler.

**Tested with a made-up value:** no loop tried on the lab has a response event, so Model was tested with a made-up `event` in the address. The tab change that drops it is real.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15). The Replay fix is not on feat/v25-next-release.

## CHG-123 — CPA: Administration moves into Setup and System tabs (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The first half of step 4 of `docs/theme/redesign/page-plan.md`. The owner's decisions: Plant model, Data sources and Tag aliases go to Setup; Users, Roles and Settings go to System. The one audit trail is the second half and waits for the owner to agree `samples/audit-trail.html`.

**Changed.**
- **Setup:** Loops, Configuration, Plant model, Data sources, Tag aliases.
- **System:** Pipeline, Governance, Users, Roles, Audit log, Settings. The Administration list of links is gone. Audit log stays a tab of its own until the one trail is built.
- **Each tab keeps the rule of the page it replaces.** `/cpm/system` needed `system.manage`, while an auditor could open Audit log and Settings without it, so the route now opens for both and each tab decides. Plant model and Tag aliases need `asset.view` plus an Administration permission, as they did. The menu follows: an administrator without `system.manage` sees System, and an ingestion viewer sees Setup.
- **Old addresses:** `/admin/*` and the user menu's Administration link keep working until step 5.
- **Accessibility, first scan of these pages:** the Users filters had no name (critical). The Governance permission cells and scroll area, empty table headings, and heading levels are fixed too. Nothing changes on screen.
- **Phone:** the Users table and the Plant model tree were cut off with no way to scroll, so Edit and Delete could not be reached. The old pages did the same. Both scroll sideways now. Wide screens are unchanged.

**Verified on lab data, on the final build.**
- Compared with the old pages: 307 items in 11 states on Setup and System. The only differences are the old "System Administration" title and its row of links, which the tabs replace. Evidence 269, Loop 505, KPI 165 unchanged: **nothing lost, nothing added.** Planted wrong pairs were caught.
- Clicked through in the browser: Setup and System 28 of 28, Evidence 31 of 31, Overview 24 of 24, Loop 37 of 37. One Setup check first failed on my own expected heading: the Data sources page is titled "Source Configuration". It was corrected and re-run alone.
- `check-a11y`: 72 scans, 0 findings of any level, Day and Night. `control-edge`: 54 views, none off the screen. 200 views with no overflow.
- tsc 0, lint 0, 1,163 tests in 145 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14, redirects 24 of 24.

**Permissions are proven by unit test, not by real accounts.** `pages/cpa/access.test.tsx` checks seven kinds of role with their permissions set by the test. The real viewer-account check still needs an account from an administrator.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-124 — CPA: one audit trail on System › Governance (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** The second half of step 4. The owner's decision 4: one page with the information of both. The owner saw `samples/audit-trail.html` and said to start next.

**Changed.**
- **One trail:** `components/Cpm/governance/AuditTrail.tsx` replaces Governance events and the Audit log tab. It keeps the entity buttons, Find, User, Event type, all six columns, Verify, the integrity line, both paging statements and both `?` texts. The timestamp shows the site zone, and the exact time stays on hover. The longer hash is kept.
- **Event type filter fixed:** the old list named `ALARM_ACKNOWLEDGED`, `ALARM_SHELVED`, `SECURITY` and `SYSTEM`. No record uses them, so **all four returned 0 of 4,825 on the lab**. The list now comes from the records: 18 types there. **The plant's Audit log has the same list.**
- **Readable labels:** "CPM loop", "Role permissions", "RBAC role permissions reset". The code stays on hover.
- **System:** Pipeline, Governance, Users, Roles, Settings. Governance opens for either old page's rule, and its other panels stay with `system.manage`, so an auditor sees the trail and nothing new.
- **Old addresses:** `/admin/audit` keeps working until step 5.

**Verified on lab data.**
- Trail walk 22 of 22 on real records: every event type tried returns rows, User reaches older records (4,710 for `admin`), Find asks nothing of the server, and paging states what is not fetched.
- Audit log compared with the trail: 61 items. The differences are the old title, its links, the old four filter options and renamed labels. `/cpm/governance` now shows the same trail, so Governance's old panel could not be compared. Its parts are covered by the walk and by `AuditTrail.test.tsx`.
- Setup and System 249 items in 9 states, with only the old title and links gone. Evidence 269, Loop 505, KPI 165: **nothing lost, nothing added.**
- Walks: Setup and System 26 of 26, Evidence 31 of 31, Overview 24 of 24, Loop 37 of 37.
- `check-a11y`: 70 scans, 0 findings. `control-edge`: 52 views, none off the screen. 192 views with no overflow.
- tsc 0, lint 0, 1,174 tests in 146 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14, redirects 24 of 24.

**Order of checks:** one sentence was restored behind a `?` after the full run. After it, the tests, lint, build, trail walk, trail comparison and `check-a11y` were repeated, not the other checks.

**Simulated:** Verify is a POST the test guard refuses, so its success and failure answers were simulated in the test browser. Verify has not been run against audit-service in this work.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-125 — CPA: old addresses open the new tabs (2026-11-05, branch feat/cpa-redesign, unreleased)

**Why.** Step 5, the last step of `docs/theme/redesign/page-plan.md`. After this, the 24 screens really are 8 menu entries.

**Changed.**
- **Redirects are on** (`SHIPPED_PHASE = 6`): every old `/cpm/*` address opens its tab, with its parameters. The seven `/admin/*` sections are new rows.
- **Plain `/admin`,** the user menu's Administration link, lands on the first section the role may open, and that redirects to its tab. An auditor lands on System › Governance, a role manager on Roles.
- **Old `/cpm/kpi` with no KPI** still opens Performing acceptably.
- **`/cpm/evidence` with no tab** now states `tab=gates`.
- **Bug fixed on Setup › Configuration:** picking a loop threw you to the Loops tab. The page wrote `tab` itself, which is the row's name, so its own tabs would have done the same. It now writes its own name. Shown in the browser first. This came in with the Phase 2 tabs, so the plant does not have it.
- **New checks:** `check-redirects` opens all 27 rows inside the app and fails if the app links to a `/cpm` address that does not exist. `docs/theme/tools/link-walk.mjs` follows the links in the app.

**Verified on lab data, on the final build.**
- All 27 old addresses land on the right tab in the browser, with their parameters.
- Link walk: 82 links on 28 pages followed, 0 problems. It follows each kind of link once per page, not every row of a table.
- Walks: Audit trail 22 of 22, Setup and System 31 of 31, Evidence 31 of 31, Overview 24 of 24, Loop 37 of 37. Configuration's editor tabs stay on their tab.
- `check-a11y`: 70 scans, 0 findings. `control-edge`: 52 views, none off the screen. tsc 0, lint 0, 1,187 tests in 147 files, build OK, lint:theme 0, contrast min text 4.587, geometry 14 of 14.
- The comparison with the old pages cannot run any more, because they now redirect. It last ran on CHG-124, and this change touches no page inside except Configuration's one fix.

**Dockerfile:** `infra/docker/frontend/Dockerfile` now accepts `VITE_ENV_LABEL`, as `prod_decision.md` already said it did. It is empty by default, so a plant build does not change.

**Kept on purpose:** the old page routes and Explorer's own tab row stay in the code, so `SHIPPED_PHASE = 2` brings the old pages back. Remove them after the first release proves the tabs.

**Not proven:** the role landings are by unit test, not by real accounts. The real viewer-account check still needs an account from an administrator.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-126 — CPA: header, help icon, quiet panels, Trend keeps the scope (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner's review of lab :3000 on 6 November 2026, approved on the sample `docs/theme/redesign/samples/one-filter-place.html`. With the page copies of the plant filter going (CHG-128), the header becomes the only scope control, so it has to be complete and reliable.

**Changed.**
- **Header:** "Times in {zone}" and the Lab tag are gone. The theme switch and user menu sit at the far right at every width. Times on the pages keep their zone: `setActiveZone` still runs, and only the label went.
- **Loop count beside the scope:** "All sites · 243 loops". It uses the loop list the shell already loads, so there is no new request.
- **Below 1024 px:** the scope control is an icon, so a slim line under the header names the scope and count, with a clear button. It shows only while a scope is set.
- **Help icon:** the `?` is a small quiet circle on the page colour with a light ring, teal on hover, everywhere a help tip is used. The owner tried a dark filled circle first and rejected it as too prominent. The ⓘ definition tips are unchanged.
- **Panel border:** `.cpm-surface` and accordion headers use the light Traverse border. Buttons, dropdowns and the loop control keep the strong edge, so what can be clicked still shows.
- **Trend keeps the scope:** the menu link dropped it, and `useContextCarry` skipped `/trend`, so going to Trend and back returned the header to All sites. Trend now takes the plant scope only. Its range and tags stay its own.
- **Reset to all sites** closes the panel. Before, the link vanished with focus inside it, so Esc no longer closed the panel.

**Build argument:** `VITE_ENV_LABEL` is still accepted by the Dockerfile but nothing reads it now.

**Proven by:** unit tests for the carry rule. The rest by the browser walk on lab data.
**Verified:** tsc 0, lint 0, 1,221 tests in 153 files, build OK, lint:theme 0. In the browser: the count beside the scope, 243 to 57 with a scope, Trend keeps the scope there and back, theme and user at the right, the tablet scope line names the scope and clears it.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-127 — CPA: Overview KPI cards and the state bar (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner asked for coloured KPI icons and no explanation on the cards, and supplied an image of the bar to use in place of the thin line bar.

**Changed.**
- **KPI cards:** label, coloured icon and number. The share, the change since 24 h ago and the rule appear on hover and keyboard focus. "View loops" is gone because the whole card opens the list. The change stays on the card only when it moved.
- **Icon colours by meaning:** green healthy, blue mode, amber a problem, slate no data. Performing acceptably stays slate at 0, because a missing result must not look healthy (UI-097).
- **State bar:** the owner's layout, order and labels, with each state's count and share. A click on a segment or legend entry opens exactly that state's loops. Day colours are read from the owner's image, in `styles/state-colours.css`, and a test pins them.
- **cplm-api:** `GET /api/v1/cpm/fleet/kpis` gains `segments`, and `GET /api/v1/cpm/fleet/kpis/loops` accepts `kpi=bar-*`. New file `Services/Kpi/FleetKpiBar.cs`.

**The rule.** A KPI card may overlap another; the bar may not. Each loop counts once, in the first state that applies: never evaluated, stale, a finding (oscillating, valve problem, excessive effort), manual, saturated, not assessable, then performing or needs review. So a segment and the card of the same name can differ, by design, and the `?` beside the title says so. **No card number changes.**

**Additive.** `segments` is a new field and every existing field is unchanged. Nothing is stored, so `RuleVersion` stays 1 and the daily KPI table is untouched. An older cplm-api gets the coarser states through the fallback in `stateSegments`.

**Proven by:** xUnit `FleetKpiBarTests`: every loop in exactly one state, the states sum to monitored, each list equals its count, the cards keep their counts, order and labels as the owner's image. Colours by `stateColours.test.ts`.
**Not proven:** the bar on real data end to end. The lab's cplm-api predates `segments`, so the browser walk fed the bar simulated counts from the owner's image. The 12 database tests of `tests/cplm-api.Tests` were not run: they write probe rows into the lab. No second cplm-api was started, because the CPLM consumer groups must have one member (UI-104).
**Verified:** cplm-api logic 63 of 63, including one state per loop, segments that sum to monitored, and a list equal to its count. On real lab data through the running cplm-api: the bar reads Stale 165 and Never evaluated 76, sums to the 241 monitored, and matches the cards. The nine-state look was checked with simulated counts. **Not proven:** the new `segments` field on a running server, because the lab still runs the old cplm-api; the 12 database tests were not run because they insert probe rows in the lab.

**Services updated:** `ams-frontend` and `cplm-api` (when released, together). **No migration, no config, no script.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-128 — CPA: each filter once: Site, Area and Unit in the header, one loop control (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** "We should not have repetitive filters." Measured on the lab, the Site, Area and Unit row was on 15 screens and behind Change on 3 more, and on Loop › Historical the chart started 930 px down a 1024 px screen. Tested first: the header scope already drives every page, because both write the same URL values.

**Changed.**
- **Site, Area and Unit** are in the header only. Every page row is gone (14 uses of `PlantScopeFilter`).
- **One loop control:** `context/LoopBand.tsx`, in the grey band under the tabs. It opens the Find loop box and tree from the old left list, and follows the header scope. A loop outside the scope stays selected and the band says so, in a readable colour. With no loop on the Loop page, the page still opens on the list.
- **The band holds what the tab needs.** Location and Period are gone from it. Location, type and criticality are in Open details and Summary › Loop model.
- **Tab row slot:** `cpa/tabEnd.tsx`. On a tab, `WorkspaceHeader` keeps its `h1` for screen readers only, and 12h / 24h, the page's buttons and the `?` sit at the end of the tab row.
- **Lists show the service without the tag:** `loopName.ts`, in the band, the loop list, Open details, Performance and the Overview queue. Display only: the registry keeps the full name.

**Removed:** `PlantScopeFilter`, `LoopCombobox`, `SelectionSummary`, the `LoopContextBar` component and their dead CSS. The old routes use the band too, so nothing was left to wait for. `fmtPeriod`, `fmtInstant`, `fmtLocation` and `useStickyOffset` stay.

**Rollback changes meaning.** `SHIPPED_PHASE = 2` still brings the old page routes back, but they now show this band and no page scope row, because the components are shared.

**Proven by:** `LoopBand.test.tsx`, `loopName.test.ts`, and the browser walk.
**Verified:** `check-a11y` 70 scans with 0 findings of any level, `check-redirects` 27 of 27, `check-geometry` 14 of 14, `control-edge` 52 views with 0 off the screen, link walk 75 links on 28 pages with 0 problems. The walk found no Site, Area or Unit on any page, one loop control, and the selected tab kept when the loop changes.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-129 — CPA: Loop tabs (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner's points 1 and 6: the loop summary belongs on Summary only, in one row with a details popup, and the band holds each tab's own controls.

**Changed.**
- **Summary:** one row in the band: label, result, window age and blocking count, then Open details. The popup holds the full card, next check, limitations, readiness, instrument health and location. The age and blocking count stay on the row so a stale or blocked loop cannot look fine without a click (UI-099).
- **Signals, History and Calculations:** the heading, summary card and readiness bar are gone, so each tab opens on its own content. This reverses SME #4 at the owner's word (UI-101).
- **Left list:** the empty column beside a chosen loop is gone.
- **Historical:** range dropdown, dates, Now and Export in the band; pens, overlay and Open in Trend above the chart; the historian line under it. From and To open from Custom or from the dates. One Export menu holds the four downloads and their reasons. The range dropdown is `TimeRangeBar`, so the Summary trend gets it too.
- **Diagnosis:** case, source, profile and historical window are dropdowns in the band. A case still narrows the loop list. The Window row stays, because the band no longer names the window (UI-100). Key facts become one line when all six say the same thing, and the tiles return as soon as any differs.
- **Model:** the three "no events" explanations become one, with the same two links. Open loop and Change loop are gone, because the tabs and the loop control do both.

**Proven by:** component tests, and the browser walk.
**Verified:** the walk on lab data: the row keeps result, age and blocking count, Open details holds the card and Esc closes it, no summary on Signals, History or Calculations, Historical's range, dates and four downloads work, and Diagnosis lists only the loops in the header scope.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-130 — CPA: Evidence tabs (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner's point 2: one dropdown instead of long filter lines, starting with the gates.

**Changed.**
- **Gates:** `GateMenu` is one list of the window's gates, with the real marks, grouped as ever, and the symbol key inside it. Closed, it shows the selected gate. The owner accepted losing the view of all 17 results at a glance (UI-102).
- **Window:** the evaluated window is a dropdown in the band, with Newer and Older beside it. More holds the window kind, Load older, Jump to date, Newest, Reconstruct evidence and Evaluate a window.
- **Gates page head:** the loop and gate title is hidden on screen, because the dropdown and the verdict card state it. The facts row shows the sample count, labelled Coverage. A verdict sentence that only repeats its heading and pill is dropped.
- **Replay:** window, gate and result pills in the band. The pipeline steps were labels, not controls, so they moved to a `?` with the normalise grid and the chart sentence.
- **Windows:** the profile dropdown in the band. The watermark line is removed; Pipeline has its own tile.
- **Calculations:** the Loop panel is gone. The band states the latest window, so the Window column shows only when rows differ. "Not measured" keeps its reason on hover and in a `?` on Value. The state pill and profile sit beside the result count.

**Proven by:** `EvidenceToolbar.test.tsx` and the workspace tests, and the browser walk. That walk found the gate list hidden under the sidebar before its styles existed.
**Verified:** the walk on lab data: the gate list shows all 17 gates with their marks and key, stays on a 768 px screen, More holds window kind, Jump to date, Newest and Reconstruct, and Evaluate a window stays open after a click elsewhere. A run the list does not hold still names its window (unit test).

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-131 — CPA: dropdowns on Performance, Episodes, Configuration and the audit trail, and the text cuts (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner's points 2 and 5, and "remove repetitive text, not useful explanation, repetitive loop info or loop name".

**Changed.**
- **Performance:** view, condition, rows and filter in one row. The symbol key moved into How to read this. When nothing could be counted, the exclusions are said once under the tiles.
- **Episodes:** state dropdown with its counts, order dropdown, Find and the count, in one row.
- **Configuration:** the gates are one dropdown beside Find a property.
- **Audit trail:** the entity buttons are one dropdown beside the other filters.
- **Setup › Loops:** the banner moved to the `?`.
- **Text:** every cut is listed in `docs/theme/redesign/text-changes.md`, with the sentences the control engineer must see.

**Kept as they are:** 12h / 24h, because a dropdown would double the clicks, and the PV, SP, OP and VP pens, because they show what is on and carry the trend colours.

**Before release:** control-engineer review of `text-changes.md`, and tell the SME about CHG-129.
**Verified:** tsc 0, lint 0, 1,221 tests in 153 files, build OK, lint:theme 0. `check-a11y` 70 scans with 0 findings of any level, `check-redirects` 27 of 27, `check-geometry` 14 of 14, `control-edge` 52 views with 0 off the screen, link walk 75 links on 28 pages with 0 problems. Walk on lab data 59 of 59, 0 server errors, 0 blocked. An independent code review found 12 issues; all that lost a function are fixed (see below). One earlier run logged 9 HTTP 500s while the whole lab stalled (Postgres read timeouts and a 45 s Kafka heartbeat loss, C: 94 %, D: 98 % full); the repeat was clean.

**Fixed after the code review:** a Performance condition that matches nothing no longer removes the control; Diagnosis follows the header scope; Calculations hides its Window column only when the band's dates are true for every row; a segment's list explains each row by the card it comes from, and shows no empty trend; panels scroll inside themselves and stay on screen from 641 to 900 px; `.cpm-field--compact` restored; Up and Down move through the gate list; a failed loop list says so instead of "not in the registry"; Export shows Preparing; Find shows All matching gates. KPI glyphs now take their colour, which needed `color` as well as the token. Tab counts on the Loop page are kept.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-132 — CPA: KPI drill-down, the number, its trend and its loops on one screen (2026-11-06, branch feat/cpa-redesign, unreleased)

**Why.** The owner: "we need to redesign same - remove extra text - move calculation logic to ? etc - remove unnecassry explanations", then "also remove heirarchy from under the loop name".

**Changed.**
- **Band:** Overview link, KPI dropdown, the number with its denominator and share, `?`, 12h / 24h. It stays on screen while the list scrolls. The dropdown names the KPI, so the heading is for screen readers only.
- **Behind the `?`:** rule, formula, threshold, basis, why this KPI, time computed and the change since 24 h ago. The four cards and the Proof panel are gone.
- **Trend:** the heading is Trend, the range is one dropdown, the day rule and the low and high moved to its `?`, and the chart is 140 px high. Click a day and Back to now work as before.
- **Loops:** count, the check against the KPI, reason dropdown and search share one row.
- **Rows:** tag and name on one line, with the hierarchy line removed. The measure every row shares is named once in the column heading. A stale verdict is the one word Stale. The window's age goes when the measured value is that age. The Measured column goes when the verdict says the same. Proof links sit on one line from 1280 px.
- **Narrow screens:** rows become cards at 900 px instead of 760 px, so a 768 px screen needs no sideways scroll.

**Moved, nothing lost.** Every KPI still lists the loops and the values behind it, with its trend, picked days, reason filter, search, paging and all proof links. The only facts removed are repeats. A loop's location stays under Open details on its Loop Summary.

**Before release:** control-engineer review of the CHG-132 lines in `docs/theme/redesign/text-changes.md`.
**Verified:** tsc 0, lint 0, all tests in 155 files passed, build OK, lint:theme 0, `check-a11y` 70 scans with 0 findings of any level, `check-redirects` 27 of 27, `check-geometry` 14 of 14. A walk of the page on lab data passed: first loop row at 498 px (was 988), `?` holds all seven facts and stays on screen, range dropdown, clicking a day and Back to now, another KPI, empty search, nothing off the side at 1000, 768 and 390 px, 0 server errors, 0 blocked. **Not proven in a browser:** the reason dropdown, because the lab has no not-assessable loops; it is covered by unit tests. The other checks on this commit: `control-edge` 52 views with 0 off the screen, link walk 75 links on 28 pages with 0 problems, walk 59 of 59 on lab data with 0 blocked. That walk logged 4 HTTP 500s on `/api/hist/trend` and three loop reads, none of them this page: cplm-api logged 29 Polly failures with 10 s HTTP timeouts, and Postgres logged no errors, the slowdown seen in CHG-131.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

**Lab :3000, 2026-11-06:** `ams-frontend` and `cplm-api` rebuilt from `7e5caf19`, previous images tagged `pre-chg132` for rollback. Proven on the running server: `segments` sent, summing to 241 of 241 monitored, Stale 165 and Never evaluated 76; each state's list equals its count, names its state and shows no trend; a bar segment opens its list. Environment names unchanged, one member in `traverse-cpa-cplm-results` and in `traverse-cpa-cplm-results-frames`. This closes the "not proven" note under CHG-127.

## CHG-133 — CPA: 17 pages on their own addresses, sidebar by section, links that carry the context (2026-11-07, branch feat/cpa-redesign, unreleased)

**Why.** The owner: multiple sections and pages were combined into single pages; separate them, and follow the SME reference for structure, flow and navigation, not for look. Design: `docs/superpowers/specs/2026-11-06-cpa-structure-and-flow-design.md`. Plan: `docs/superpowers/plans/2026-11-06-cpa-reference-redesign.md`.

**Changed.**
- **Sidebar:** six headings and 17 entries: Find problems, Check a loop, Understand the cause, Set up, Engineering, System.
- **Pages:** the Loop, Evidence, Setup and System tab hosts are gone. Every page is back on the address the plant uses. The lab-only addresses `/cpm/loop`, `/cpm/setup`, `/cpm/system` and `/cpm/evidence?tab=` redirect to them.
- **Loop Explorer:** its own five tabs. Relationships is its own tab again.
- **Links:** one set of helpers carries loop, window, gate and kind. The 12h / 24h choice moves under the name each page reads. An evaluated window end travels only through in-page links. Calculations reads `kind`.
- **Status words,** in one place: Pass, Symptom seen, Strong symptom, Insufficient evidence. Marks, colours and meanings do not change, and a pass on a diagnostic gate still reads Not seen.
- **Shared blocks** for later sections: gate dialog, gate tier row, page foot, short dates, compact gate key.
- **Accessibility:** the priority queue's preview button is named by the words on it.
- **Checks:** `size-check.mjs` and `control-check.mjs` compare a build with the running one, for sizes and for controls.

**Nothing lost.** Controls that moved are listed in `docs/theme/redesign/text-changes.md`.

**Before release:** control-engineer review of the status words in `text-changes.md`.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released (RD15).

## CHG-134 — CPA: Overview, clickable top finding and simple recent events (2026-11-07, branch feat/cpa-redesign, unreleased)

**Why.** Reference redesign Section 1, Overview. Structure and flow only; the look stays ours.

**Changed.**
- **Top finding** opens its loop. **Recent events** are a simple list.
- **Review** on the priority queue opens Investigation, as the reference does. The focused-loop drawer repeated the verdict and the 17 gates that Investigation shows, so its file is removed.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-135 — CPA: Performance tiles, gate summary and matrix (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- **Tiles** carry the reference's sub-lines. Every KPI tile opens the loops behind it.
- **Toggle** between the two views, a clean matrix, and a gate that opens a dialog with its summary.
- Page scroll replaces the matrix's own max-height.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-136 — CPA: Loop Events as the reference, severity filter and EVT search (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- **Loop Events** grid and strip as the reference lays them out.
- **Severity filter** (`?severity=high`) and **search by event number** (`EVT-n`; plain text also works). A row with no engine severity cannot be found by the severity filter.
- **Review** on a fast-condition event opens Loop Explorer at its gate.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-137 — CPA: Loop Explorer Summary (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** One signal row and a bigger trend. KPI buttons link to the gate behind them (variability G3, at-limit G10, setpoint changes G2) and say "Related gate" for context KPIs. The band shows the window end in short form. The loop button in the matrix is named by its visible text, and the Fusion column is no longer covered by Result.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-138 — CPA: Explorer Signals, Calculations, Relationships and History tabs (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** The four tabs follow the reference's order and content. Relationships stays its own tab.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-139 — CPA: Historical, evaluated windows and the selected window (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Evaluated windows list with the selected window in a panel beside it. A window that is not found is never replaced by the newest one.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-140 — CPA: every evidence page reads the same exact window (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Investigation, Workbench, Replay, Calculations and Historical open the window named in the address. Re-run rows, the event window size and the Historical fallback were corrected after review.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-141 — CPA: Investigation, latest result, why and the proof dialogs (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- Investigation shows the verdict first, then why, then the proof dialogs.
- A no-fault window reads as a result on every page. `conditionOf` was corrected at the source to agree with `diagnosisLabel`, so one vocabulary holds everywhere. Some Explorer words change; they are listed in `docs/theme/redesign/text-changes.md` for the control engineer.
- Related events carries the event.

**Before release:** control-engineer review of `text-changes.md`.
**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-142 — CPA: Workbench gate rail, run summary and tabs (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Gate rail and run summary; Proof, Rules, Signal and Identity tabs. Parameters wait for the manifest and come from the retained proof. The help sources name the Method row and Rules & parameters instead of Explain. A basis note stays for a reconstruction, and Reconstruct appears once.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-143 — CPA: Replay stages, cursor readout and re-run (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- Replay stages and a readout at the cursor (PV, SP, OP, Mode). No playback.
- **Re-run this window** sends the exact window as a new run and keeps the original, through the existing Evaluate request. It needs `cpm.analysis.create`. A finished re-run opens the new run in the Workbench.
- The evidence package zip holds `manifest.json` and `evidence-package.json`.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-144 — CPA: Window Inspector (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** The selected window sits beside the list. Sample density opens in a dialog from the selected-window panel. Previous and Next became Older and Newer. A named window that is not loaded selects nothing and offers Load older, Show the newest window or Clear filter.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-145 — CPA: Calculations by category and System Response (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- **Calculations** by category with the selected metric beside the list. Values show for older stored windows, pinned to the window's own values. A metric with no value beside a passed gate reads "<word> on other inputs". A shared no-value reason is stated once above the list. Record details sit in one closed disclosure.
- **System Response:** summary and four steps; the model tile shows the best model held. The gate rail's accessible name starts with its visible text.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-146 — CPA: retire and restore a loop, history kept (2026-11-07, branch feat/cpa-redesign, unreleased)

**Why.** The reference replaces Delete with Retire: a loop leaves monitoring and keeps its history.

**Changed (`cplm-api`).**
- `POST /api/v1/cpm/loops/{loopId}/retire` takes a required reason of at most 500 characters. `POST .../restore` takes none. Both need `cpm.manage`.
- Audit events `CPM_LOOP_RETIRED` and `CPM_LOOP_RESTORED`.
- Retire sets `is_active` false and `monitoring.enabled` false, and keeps the prior monitoring state in the JSON key `monitoring.enabled_before_retire`. Restore puts it back, so a loop that was off stays off.
- Retired loops leave the registry summary and overview counts. No broadcast and no evidence republish: engines lose input within the 60 s registry refresh and the loop goes STALE.

**Services updated:** `cplm-api` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-147 — CPA: Loop Registry and Loop Detail with edit and retire (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.**
- **Registry:** three columns; a pill beside the name only for Not monitored and Retired; limit counts, including degraded, link to filters (`?gap=vp|peers|degraded`); a row click opens the loop.
- **Loop Detail** is its own page with Edit, Retire and Restore. Copy works on plain http. Edit never revives or resets a loop.
- **Activate** answers 409 `LOOP_RETIRED` for a retired loop and keeps source tags, engineering keys and `monitoring.evidence` keys the request does not send.
- **Bulk import** refuses a retired loop with the row error `LOOP_RETIRED` (it used to set `is_active` true on conflict).

**Services updated:** `ams-frontend`, `cplm-api` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-148 — CPA: Gate Configuration (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Tiles and a clean property table. The gate role policy moved here unchanged. One APPLY acknowledgements disclosure replaces the line that repeated the Worker tile. A failed draft keeps its errors in the dialog; empty workers read neutral; a catalogue read error is shown.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-149 — CPA: Trend opens from a loop selector (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** `?loop=` opens the loop's pens by role; `roles=none` is an explicit empty chart. Pen removal and shared tags work. **LIVE** shows when the newest sample is within max(60 s, a tenth of the live range). A failed loop-list read shows the read error, not "Loop not found".

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-150 — CPA: Pipeline Health (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** All jobs are listed with real verification states. A job the engine lists under another spelling keeps reading MISSING, and its running copy shows as its own row marked Not on the required list. The page title reads Pipeline Health.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-151 — CPA: Administration tabs in the reference's order (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Tabs in the reference's order with honest settings. Plant model, Data sources and Tag aliases are under Administration, which reverses CHG-123. The Audit log tab is one line with Open Governance and needs `admin.audit.view`.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-152 — CPA: Governance, event dialog, honest verification and page titles (2026-11-07, branch feat/cpa-redesign, unreleased)

**Changed.** Governance holds the audit trail (the old audit explorer file is removed). Find searches the loaded rows only and says so; User, Entity and Event type reach the server. A person who cannot read loops sees no Open loop link. Page titles read as the sidebar.

**Services updated:** `ams-frontend` (when released). **No migration, no config.**
**Plant:** nothing yet. This branch is not released.

## CHG-153 — CPA reference redesign: release summary, acceptance and records (2026-11-07, branch feat/cpa-redesign, unreleased)

**What this release is.** CHG-133 to CHG-152: 17 pages on their own addresses under six sidebar headings, following the SME reference for structure and flow. Look, sizes and filters are the base app's. Acceptance: `docs/theme/redesign/acceptance.md`. Control-engineer review: `docs/theme/redesign/text-changes.md`.

**Final review fixes (`86fd3c2f`).** The exact window on back links, Replay kinds, the retired mark, permissions, and one KPI population: the Diagnostic capability count and its drill-down list now cover monitored loops only.

**Also in this release.**
- Two KPI drill-downs: every Performance KPI tile (CHG-135) and each Loop Registry limit count (CHG-147) lists its loops.
- Event severity filter and EVT search (CHG-136).
- Values on older stored windows in Calculations (CHG-145).

**Services updated:** `ams-frontend`, `cplm-api`. Nothing else.

**No database migration and no config change.** Retire uses the existing `is_active` and `monitoring.enabled`, plus the JSON key `monitoring.enabled_before_retire`.

**New `cplm-api` endpoints.**
- `POST /api/v1/cpm/loops/{loopId}/retire`, reason required, at most 500 characters. `POST /api/v1/cpm/loops/{loopId}/restore`. Both `cpm.manage`. Audit events `CPM_LOOP_RETIRED` and `CPM_LOOP_RESTORED`.
- Changed behaviour: activate answers 409 `LOOP_RETIRED` for a retired loop; bulk import refuses a retired loop with a row error; activate keeps source tags, engineering keys and `monitoring.evidence` keys the request does not send.

**Script to run for the release.** `python migration/deploy/build-release.py --release <name> --skip-jar` (`--skip-jar`: no Flink change). The manifest `migration/deploy/releases/<name>.txt` must hold two lines, `cplm-api` and `ams-frontend`; none exists yet for this release and the release name is not decided. The script builds and saves the images `ams-cpa-cplm-api` and `ams-cpa-ams-frontend` (`COMPOSE_PROJECT_NAME` default `ams-cpa`; compose carries no version tag) and writes the VM steps with `src-<commit>.tar.gz`. At the plant: integrity check, rollback image list, load the two images, `bash migration/deploy/deploy.sh --prod`, then the checks in `acceptance.md`. Same path as v2.8.0.1 (see its entry).

**Before release:** control-engineer review of `text-changes.md`; the owner signs off the "Not in this release" list and the SME is told; the final browser gates on the release build.

**Plant:** not deployed. This branch is not released.

## CHG-154 — CPA reference redesign: the open small items (2026-11-07, branch feat/cpa-redesign, unreleased)

**Why.** The owner asked to fix the small items left open after CHG-153.

**Changed.**
- **Link style:** every link or action that used `›` now reads `→` (next step) or `↗` (related page). Stepping arrows (Older, Live, wizard Continue) and `‹` back links stay.
- **Performance matrix:** the result link joins the grid's keyboard model, so Tab no longer stops on every row; it has the same focus ring as the loop link. The "last verdict" tooltip is gone (band and dialog hold it). A result filter resets when its band leaves the scope.
- **Explorer:** Inspect Gn → is disabled with "No Gn result in this window" when the window holds no result for that gate. Missing test for the stalled-live note added.
- **Counts:** "1 loop", "1 assessed loop" read in the singular. A stored day with no capability flag reads "Not stored for that day".
- **Evidence pages:** a no-verdict check uses `conditionOf` everywhere; a PENDING diagnosis is not a verdict. Workbench basis reads "Reconstruction failed" or "Reconstruction expired". Replay's cursor takes the nearest sample, shows a numeric mode, and labels a truncated slice's count as loaded. A 409 for another loop's run says trying again will not help.
- **Windows:** the window browser de-duplicates by instant, history-only tiles are not selectable and say why, and a read error reads as an error. Window Inspector's Open range in Historical and Open in Trend sit in the selected-window panel, once each.
- **Historical:** the Evidence package and Export reasons name the real cause (500-row cap, summary only).
- **Loop Registry and Configuration:** Edit can now clear the engineering range (an empty engineering object clears the seven form keys; no object keeps everything). The wizard's path Copy works over plain http. A failed draft's error clears when the dialog reopens. Loop Detail reads a retired loop's open episode once, with no polling.
- **Records and tools:** help entries repoint to the code that shows each value; theme tools no longer name deleted components; dead CSS removed; one duplicate CSS import removed.

**Services updated:** `ams-frontend`, `cplm-api` (the engineering clear in activate). **No migration, no config.**

**Plant:** not deployed. This branch is not released.

**Lab :3000, 2026-11-07 17:11 local:** `ams-frontend` and `cplm-api` rebuilt from `2f5ff876` (images `redesign-2f5ff876`, tagged `latest`); previous images tagged `pre-reference` for rollback. Proven on the running server: both containers on the new image ids, cplm-api healthy, gateway health 200, the new wording in the served bundle, one member in `traverse-cpa-cplm-results`. Browser gates not re-run on :3000: the lab disk watch stops Docker every 10 min while C: is under 20 GB.
**Lab :3000 browser gates, 2026-11-07 after the disk reclaim:** redirects 25 of 25, accessibility 74 scans with 0 critical or serious, geometry 14 with 0 failing, control edge 54 views with 0 off the screen, links 50 clicked with 0 problems, sizes 0 differences. Every baseline control has a place; Overview's "Not assessable" chip shows only when such loops exist.

## CHG-155 — CPA owner page review 1: Overview and KPI drill-down (2026-11-08, branch feat/cpa-redesign, unreleased)

**Why.** The owner started a page-by-page review on the lab build, beginning with Overview and its KPI drill-down.

**Changed.**
- **Overview:** the monitored count is a small note above the cards ("241 loops monitored", smaller than the card labels) with no `?`. The Loop state breakdown bar and its legend are gone; every state still opens from its KPI card.
- **All KPIs:** no change since 24 h ago (the "+67 pp" figure) on the Overview cards, in their hover tips, in the drill-down band, in the number's `?`, on the loop KPI cards or in the loop KPI dialog. The calculation that produced it is removed.
- **Help `?`, everywhere:** smaller (a 14 px ring, was 18 px) and no longer bold: it is a regular-weight `?` in the muted text colour instead of the OpenBridge help glyph, which reads bold at any size. The 40 px click area and the focus ring are unchanged.
- **KPI drill-down band:** "165 of 241 monitored loops · 68 %" on one baseline with the number; the icon and `?` sit centred beside it.
- **KPI drill-down table:** the loop column shows the tag only. A limit every row shares joins the column heading ("Age of the newest result · above 60 min") and the row shows the value alone. The Verdict column goes on Stale and Never evaluated, where the KPI's name says it. "Also check" goes when no row on the page has anything. Window times are short ("13 Aug · 19:30"). The "matches the KPI" and "matches that day" pills are gone.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

## CHG-156 — CPA owner page review 2: Performance (2026-11-08, branch feat/cpa-redesign, unreleased)

**Why.** The owner's page-by-page review, second page: Performance.

**Changed.**
- **Header:** no `?` on the Performance title.
- **Gate summary panel:** the Findings / Gate matrix toggle sits top right, beside How to read. The symbol row above the matrix and its Full key are gone (How to read holds the key). No "Showing 1–15 of 165" line; when the matrix serves fewer loops than the scope holds, one line says so.
- **Toolbar:** the loop search comes first, then Needs attention, Any result, Any condition and the sort.
- **How to read:** two titled parts, "Gate symbols" (the key as two aligned columns, also in every Gate status key dialog) and "Using this page"; the peer-link note set apart under a divider.
- **Gate dialog (Performance and Loop Explorer):** Prev / Next instead of "Previous gate G0" / "Next gate G2", the gate named on hover; Review → instead of "Review <loop> →"; a dialog's action labels stay on one line and the row wraps, so no button is two lines tall (every dialog). A last verdict that is the result already shown is not repeated (also in the selected-loop band, which keeps its age). More about this gate no longer shows the calculation and profile versions, the "Contract" label, Source or Emitted.
- **Pager, every page:** 32 px buttons instead of 40 px.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

## CHG-157 — CPA owner page review 3: Overview title and More about this gate (2026-11-08, branch feat/cpa-redesign, unreleased)

**Why.** The owner's answers to the questions left after CHG-156.

**Changed.**
- **Overview:** no `?` on the title.
- **More about this gate (Performance and Loop Explorer gate dialogs):** the three ways on are flat links with short names (Workbench →, Replay →, Loop ↗) set apart under a line; each part has space above it. The Loop Explorer dialog no longer offers the Workbench twice (its foot keeps Evidence Workbench →).

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

## CHG-158 — CPA owner page review 4: Loop Explorer (2026-11-10, branch feat/cpa-redesign, unreleased)

**Why.** The owner's review of the Loop Explorer, with the layout of the PRM-004 design image for the page and the Loop summary dialog.

**Changed.**
- **Title:** no `?`.
- **Loop list (Explorer and the loop control on every loop page):** flat, by tag. The header scope already narrows it to a site, area or unit.
- **Band:** a card on the page background (Loop Explorer only). The result and its age on one line, one fact line under it, Review evidence → and Open details outlined at the end. The window end is said once: its age when old (time on hover), else its time. "Latest 12h" went; the page switch says the window.
- **Summary tab:** Loop model & setup → at the end of the tab row. PV, SP, OP and Mode as one joined group, the unit beside the value and the source under each value again (live, last received …, from historian, last stored …), as before the redesign. The trend toolbar is a strip with Historical ↗ and the new Trend ↗ (this loop and period on /trend) after Live, and the evaluated-window buttons at its end. The gate key is no longer printed under the tiles; Gate key in the panel head opens it.
- **Loop summary dialog:** titled Loop summary. It no longer repeats the loop name, type, criticality, location or instrument health (the band names the loop; Loop model & setup holds type and criticality). Condition and age on one line, the last verdict and its window once, Next check with its buttons, then Not producing verdicts (closed, counts in its head, each cause's kind as a marked word) and Basis and limitations (closed, its summary inside the box).
- **No loop chosen:** the left Loops list went; the loop control sits in the band at the top, as after a loop is chosen, and the page under it says to choose one. "No loops in this scope" shows only when the header scope holds no loop (it showed whenever a scope was set).
- **Signals tab (the owner's design):** each signal's second line says what it is for this loop (the UNS path on its hover); the foot keeps Signal bindings → and Open signals in Trend ↗ only (the quality is on Summary, the binding check in the readiness).
- **Signals tab:** no Unit column; a unit is written with its value (35.10 %).
- **Calculations tab (the owner's image):** the head names the window and what is shown ("Latest fused 12h window · ended …" / Gate outcomes; for a short window "Latest 5m short window · ended …" / Per-window features), with one Window dropdown for every served window and Full catalogue → (filled) at its right. Fused 12h / 24h (choosing one moves the page's 12h / 24h switch): every gate by tier in compact rows, status at the end, the gate's name opens the gate dialog (no Inspect column), then the long metrics. Short 1m … 60m (`?calcWindow=`): the newest window's G0–G4 / G2r checks as small labels, then its metrics.
- **Shared pieces:** the accordion takes an optional one-line hint; the time-range bar takes controls right after Now / Live; the select takes option groups.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

| Where | Was | Now |
|---|---|---|
| Loop list | groups by site / area / unit | loops by tag |
| Band | Latest 12h · time · result · facts · age (one row) | result · age, then facts (two lines) |
| PV, SP, OP, Mode | one stored age beside the quality | the source under each value |
| Trend toolbar | — | Trend ↗ |
| Gate results | key under the tiles + Full key | Gate key |
| Loop summary dialog | name, location, type, criticality, instrument health at the top | none of them |
| No loop chosen | left Loops list | loop control in the band at the top |
| Signals tab | UNS path; quality and binding in the foot | what the signal is; two links in the foot |
| Calculations tab | page window only | Window dropdown (fused + short) and Full catalogue → |

## CHG-159 — CPA owner page review 5: Historical (2026-11-10, branch feat/cpa-redesign, unreleased)

**Why.** The owner's review of Historical, laid out as the owner's design image for the page.

**Changed.**
- **Title:** no `?`.
- **Band:** a card, as on Loop Explorer: the loop, a divider, the range, step ‹ ›, Now; Loop Explorer ↗ (now outlined) and Export at the end.
- **Chart panel:** one head row, edge to edge: PV, SP, OP, VP, a divider, Normalise and the KPI overlay on the left; Zoom area, Undo, Reset (and Apply zoom to range → while zoomed), a divider and Open in Trend ↗ on the right. The grey boxes round the toolbar and under the chart went. Under the chart, the captions, then a foot strip with the results count and Result key.
- **Sizes (Historical only, asked by the owner):** buttons and fields are 32 px, as the pager, with 12 px side padding (16 elsewhere); table rows 40 px; the selected window's KPI tiles have less padding. Text sizes are unchanged. Other pages keep 40 px.
- **Selected window:** Review this window → fills the panel (the button box stretched but the painted button did not); Replay ↗, Fit to this window and Evidence package ↗ in one row, first and last on the panel's edges.
- **Pager (every table pager):** in the middle of the table's foot, as the gate matrix pager; 4 px between its buttons.
- **Loop list:** flat by tag, already so since CHG-158 (the lab ran the 7 Nov build).
- **Loop named by its tag:** the empty-signal line on Historical and the empty PV / SP lane line on the Evidence pages no longer print the historian path.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

**Lab (10 Nov, at the owner's request):** `ams-frontend` on :3000 rebuilt from f3bd9702, so it carries CHG-155..159 (it ran 2f5ff876 from 7 Nov). Image `docker-ams-frontend:redesign-f3bd9702`, tagged latest, built from the worktree with `docker build -f infra/docker/frontend/Dockerfile --build-arg VITE_LOOP_ROOT_PREFIX=root.hdpev2.cpm src/frontend-ob`, then `docker compose -p docker up -d --no-deps --no-build --force-recreate ams-frontend` in AMS-open/infra/docker. Rollback: `docker tag docker-ams-frontend:pre-chg159 docker-ams-frontend:latest` and the same compose command. cplm-api unchanged (CHG-155..159 are frontend only).

| Where | Was | Now |
|---|---|---|
| Historical title | Historical `?` | Historical |
| Band | strip | card, Loop Explorer ↗ outlined |
| Chart | toolbar box; zoom box under the chart | one head row with the zoom tools; foot strip |
| Buttons and fields on Historical | 40 px | 32 px |
| Review this window → | content width | full width |
| Pager | right of the foot | middle of the foot |
| Empty signal line | root.site1.cpm.FIC10401 | FIC10401 |


## CHG-160 — CPA owner page review 6: Investigation (2026-11-10/11, branch feat/cpa-redesign, unreleased)

**Why.** The owner's review of Investigation: a search field for the loop, the page as steps an engineer follows, nothing repeated, every button where the earlier pages put it. Approved on the samples `docs/theme/redesign/samples/investigation-tabs.html` and `investigation-steps.html` (owner: "perfect - go ahead").

**Changed.**
- **Loop control (every loop page, shared `LoopBand`):** a search field (`LoopCombobox`): typing lists the loops that match, a click on the field or the arrow lists every loop in the header scope; one list with one scroll bar. The Find loop box, the Loop Registry link and Clear loop are gone (`LoopTree` deleted; `onClear` dropped from the ten pages that passed it, Trend included).
- **Investigation as five step tabs** in the engineer's order, in `?tab=`: Result (verdict, what it rests on, cause, severity, three facts, limits), Evidence (gates by stage, the trend unchanged, the gates of one stage), Windows (recent windows, previous against current), Hypotheses (mechanism cards with how a qualified cause is confirmed, observations beside G14), Review (next checks led by the result's next check, Related events, the review form). Each ends with Next: … →. A gate or card named in a link opens Evidence. Changing the loop or the 12h / 24h switch keeps the step.
- **Removed:** the title `?`, More (Case is in the band without a label; Older › on Windows loads older windows; Retry sits beside the window dropdown), Technical details & engine trace, the Numeric evidence panel and dialog (the Windows table holds those measures), the Compare windows and Hypothesis comparison dialogs (now tabs), the sticky result strip, Start with evidence ↓.
- **Dialogs:** the gate proof is titled by the gate ("G5 · Oscillation (ACF)"), without the loop's result and window rows, with Replay ↗ and Workbench ↗ as short links on one line (shared `GateDialog` gains `loopInView`; Loop Explorer and Performance unchanged). All gates is titled "All 17 gates". Mode context unchanged.
- **Window options (shared dropdown: Investigation, Replay, Evidence Workbench):** the end and the state alone ("18 Aug 06:45 · Not evaluated"); a window that cannot be opened (pre-v2.5, no run) is left out, a history-only one stays disabled ("· history only"); the open window is matched by its end too, so it is no longer listed twice. Note P2-13 (zone always named): the option drops the zone at the owner's request; the Windows table headers still name it.
- **N/A gate mark (everywhere, `gateStatus`):** glyph ∅ instead of "n/a", which read "n/a N/A" beside the word.
- **Sizes:** Investigation carries `.cpm-compact` (32 px buttons and fields), as Historical.
- **Loop notes (shared with Replay):** the count shows only when there are notes; the attach box no longer repeats the window (on hover).
- **Evidence, empty trend:** no historian path; the tag names the loop.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.**

**Plant:** not deployed. This branch is not released.

**Lab:** :3000 not rebuilt for CHG-160 (still redesign-f3bd9702, CHG-159). To rebuild: in the worktree `docker build -t docker-ams-frontend:redesign-<sha> -t docker-ams-frontend:latest -f infra/docker/frontend/Dockerfile --build-arg VITE_LOOP_ROOT_PREFIX=root.hdpev2.cpm src/frontend-ob`, then in AMS-open/infra/docker `docker compose -p docker up -d --no-deps --no-build --force-recreate ams-frontend`; tag the running image `pre-chg160` first for rollback.

| Where | Was | Now |
|---|---|---|
| Loop control | button → popover with Find loop, list, Loop Registry ↗, Clear loop | search field with one list |
| Investigation | one long page, More, Technical details | five step tabs, Case in the band |
| Window option | 12 h · ends … UTC · state: reason · age · pre-v2.5 | end · state |
| Gate proof | FIC10401 · G5, loop result, window, Evidence Replay ↗ / Evidence Workbench → | G5 · Oscillation (ACF), Replay ↗ / Workbench ↗ |
| N/A mark | n/a N/A | ∅ N/A |
| Buttons and fields on Investigation | 40 px | 32 px |

## CHG-161 — CPA owner review: the sidebar (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner: reduce the sidebar's labels and icons; on a small screen the collapsed sidebar got stuck with no way to open it.

**Cause of the stuck menu.** The collapsed rail did not scroll (`overflow: visible`, so its tips could stand out to the right), and Collapse / Expand was the last item of the list. On a 1366 × 768 laptop (650 px of page) the button sat at 1050 px: unreachable, as were the last entries.

**Changed (every page, `ui/shell`).**
- The list scrolls on a short screen, rail or not; Collapse / Expand sits under it, outside the scroll, with a divider, so it is always on screen.
- A rail tip is placed beside its entry with fixed positioning, so the scrolling list cannot clip it.
- Sizes (asked by the owner): rows 32 px (40), icons 16 px (20), labels 13 px (14, between the body and metadata sizes), tighter gaps. The expanded width stays the design guide's 220 px: a trial at 200 px failed the shell geometry gate (220 at 1280 px and wider), so it was put back.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

| Where | Was | Now |
|---|---|---|
| Collapse / Expand on a 1366 × 768 laptop | at 1050 px of 650, unreachable | pinned at the foot, always on screen |
| Collapsed rail | did not scroll | scrolls; tips beside the entry |
| Row / icon / label | 40 px / 20 px / 14 px | 32 px / 16 px / 13 px |
| Expanded width | 220 px | 220 px (unchanged; the design guide's width) |

## CHG-162 — CPA owner review: Evidence Workbench (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the Workbench sample (`docs/theme/redesign/samples/workbench-proposal.html`): the same pattern as Historical and Investigation.

**Changed.**
- **Band (a card):** loop, Window kind dropdown, window, ‹ ›, Newest, Go to date … Investigation ↗ (outlined; it was "Back to …" in the header). More is gone from the Workbench: Older › past the loaded list loads older windows, Evaluate a window moved to the gate head. 32 px controls (`cpm-compact`).
- **One panel:** the gate head (tier, gate, mark … run id to copy, Reconstruct evidence ↗, Evaluate a window) replaces the run bar and the verdict card's heading; the loop's result (in the window dropdown) and the versions (now on Identity & raw) left it; the Run id ↗ link went (Identity & raw is a tab). The foot strip says the window and its samples once, with Evidence Replay ↗.
- **Proof:** no window line, no links repeating the tabs; "not retained" is one line; the loading box is labelled and 200 px, and it does not dim, so its words keep their contrast (a11y gate); the decision's evidence is two lines and Hypotheses ↗ (Investigation, `?tab=Hypotheses`); the probability note once.
- **Fix:** opening a gate whose own run loads slowly (G5) emptied the gate list, showed a blank box and "no verdict recorded"; the list now keeps the window's gates and runs while the run loads.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

## CHG-163 — CPA owner review: Evidence Replay (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner: after the Workbench, "follow the same thing for next 2 pages and build them, I will review it after". Built without a sample, in the approved pattern; the owner reviews it with CHG-164.

**Changed.**
- 12h / 24h in the header; the band a card: loop, window, result, ‹ › (› past the loaded list loads older windows; More is gone) … Workbench ↗ (outlined, the chosen check's run, else G15's) and Evidence package. 32 px controls.
- The run facts row became the chart panel's foot strip (window span, samples, original run / re-run, Run details); the versions are in Run details.
- No historian path on the Raw historian stage or in its empty state.
- The right column is one Evidence check panel: no verdict pill (the window dropdown says it), no Open retained proof ↗ (the band's Workbench ↗), Re-run at its foot with what it does behind a ?.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

## CHG-164 — CPA owner review: Window Inspector (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The second of the two pages the owner asked to be built in the approved pattern without a sample, for review with CHG-163.

**Changed.** No `?` on the title; the band a card (loop, window size, ‹ › … engine state, Pipeline Health ↗); no "n matching / m loaded" line; the Sample count filter named by its options; Load older windows centred; the selected window's samples in one row; its dialogs as short buttons apart from the two pages (Historical ↗, Trend ↗); the Metric dropdown in the compare panel's head row; 32 px controls.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** 2035/2037 in the full run; the two EventDetail shelve tests time out under full-suite load and pass alone (36/36): a timing flake in a page CHG-160..164 did not change.

## CHG-165 — CPA owner review: System Response in six tabs (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner accepted the proposal `docs/theme/redesign/samples/system-response-proposal.html` (+ `system-response-steps.html`): the page is data- and trend-rich, and its three columns said the result, steps and quantities twice.

**Changed (`/cpm/response`).**
- **Band (a card):** loop, Response event (time · type · path · state; censored ones only when shown), ‹ › newer / older (past the oldest loaded, › loads older) … Workbench ↗ (the event's G12 run), Open loop ↗. No header `?` or site-zone sentence.
- **Six tabs in `?tab=`** (a link with an event or a G12 run opens Response): Events (the three counts once; the events as a table with the model each produced, from the loop's models already loaded; censored on request), Response (the result in one row, the response chart full width, the reported quantities), Fit quality (residuals beside their autocorrelation; candidates beside the delay curve), Frequency (magnitude beside phase; margins always listed, "not claimed" when the reason is given once), Steps & data (A–H as cards, the event's identity, every quantity with Reported / All), Models (the trends side by side, the table, Export models CSV, Review unchanged). Next: X → and the event once in the foot.
- **Once:** the arrays not kept → one note per tab with Reconstruct in the Workbench ↗ (was four empty panels); units in the loop's PV unit and the input (as the model history already did); one legend entry per interval.
- Removed components: EventList, EventAside, QuantityCatalogue (their content is on Events and Steps & data).

**Rulings (to confirm at review).** The model trends sit three in a row only from about 1800 px (two plus one at 1440): three CPA charts with their tools and legends do not fit a third of a 1440 px screen. The table export is named "Export models CSV" because every chart has its own "Export CSV".

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** vitest 2057/2057, lint and lint:theme clean, build clean. Browser gates on dist: redirects 0, a11y serious 0, geometry 0, edge 0, links 0, size 0 (after recording the 32 px controls on response), controls only the known data-dependent items. Checked at 1440, 1000 and 390 px and in night: no sideways overflow.

## CHG-166 — CPA owner review: Calculations (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/calculations-proposal.html` (+ `calculations-steps.html`) and answered its four questions on 11 Nov: add the window list with ‹ › to the band, show values in the loop's own units, trim Run details on Calculations and Replay, open Record details as a dialog. The page answers one question (what the engine computed on this window, and how), so it gets no tabs.

**Changed (`/cpm/calculations`, and Run details on `/cpm/replay`).**
- **Header:** eyebrow and title only; no `?`, no 12h / 24h, no Back to Investigation ↗.
- **Band (a card):** loop, "12h fused / 24h fused" (it was the header toggle), the window list the Workbench, Replay and Investigation read, with ‹ › (‹ newer, › older; past the oldest loaded › loads older windows) … Investigation ↗ (outlined). The verdict is said once, in the window dropdown, as on the Workbench and Replay; "Verdict unavailable" still shows when it cannot be read. The window span and the versions left the band. A kind change opens that kind's newest window; picking the newest window follows the newest again (no `?window=`), as Investigation does; the chosen calculation stays. `?loop= ?kind= ?window= ?metric= ?gate=` links work as before.
- **List head:** one row named by its options (screen-reader names only): Name, ID or unit · All categories (the category toggle as a dropdown, same six choices) · All gates (each option with its gate name, "G5 · Oscillation (ACF)") · All results · Clear filters. The "n shown / m available" count went. All 19 rows, the sorting, the window-wide reason and the empty and error states stay.
- **Units:** PV-unit values in the loop's PV unit (1.988 kg/h, 85,666 kg/h·s, 250,412 (kg/h)²·s), as System Response does; PV units stays when the loop has none. The search finds a row by either unit.
- **Foot strip of the list:** "12 h window · 6 Nov 10:45 → 6 Nov 22:45 UTC · 8,221 samples · Original run" (or Re-run …) and Run details, as on Replay.
- **Panel:** the id beside the title; Value, Unit (the signal engineering unit merged in), Gate with a `?` that tells the gate's own result from the window verdict (the sentence went), Method; the stale-version warning stays; Record details (a dialog), Rules & parameters ↗ and Identity & raw ↗ (the Workbench tabs they open; they were Inspect parameters ↗ and Retained value & identity ↗, and the Original configuration `?` heading went); Open G3 proof → stays the primary.
- **Record details (dialog):** Window qualification, Evidence-score band (the fused score only), Gate Gx in stored results, Stored in. Engine, Emitted, Catalogue note and Kind went.
- **Run details (shared with Replay):** Window, Result and Samples went (each foot says them); Computed reads "6 Nov 22:48 UTC".
- 32 px controls (`cpm-compact`). The Inspector takes an optional id beside its title (`meta`).

**Rulings (to confirm at review).** No verdict pill in the band: the steps file's answer 1 puts the verdict in the window dropdown, a pill beside it repeated it ("6 Nov 22:45 · Oscillation confirmed ▾ … ● Oscillation confirmed") and pushed Investigation ↗ to a second line at 1440 px on a "Not evaluated: not enough data" window. On this page the window dropdown keeps the band's 320 px, so "Oscillation confirmed" is not cut; the other compact pages keep 250 px. The foot repeats the date on both ends ("6 Nov 10:45 → 6 Nov 22:45"), as Replay's and the Workbench's feet do (the sample wrote the end's date once). At 1000 px the band takes two lines (Investigation ↗ on the second): the steps file's "about 830 of 950 px" was measured before the window list and ‹ › joined the band, and one line would need a narrower loop control. At 390 px the list head holds two controls a line.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** vitest 2092/2093 in the full run: the one failure is the EventDetail shelve test (Loop Events, not touched here) that times out under full-suite load and passes alone (16/16), as recorded for CHG-164. New and rewritten: `CpmCalculations.page.test.tsx` (21), `CpmCalculations.band.test.tsx` (15), `calc/CalcPanel.test.tsx` (14), `calc/calcView.test.ts` (7), `calc/recordRows.test.ts` (5), `replay/RunDetailsDialog.test.tsx` (4). lint (max-warnings 0), lint:theme, `tsc --noEmit` and build clean. Size gate on dist: 0 differences after recording the 32 px controls on calculations in `size-exceptions.json`. Browser on dist (lab, FIC10401, the evaluated 12 h window ending 6 Nov 22:45 and the newest, not evaluated, ending 7 Nov 11:45): checked at 1440, 1000 and 390 px and in night; no sideways overflow; band and list-head controls 32 px.

## CHG-167 — CPA owner review: Loop Events (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/loop-events-proposal.html` (+ `loop-events-steps.html`) and answered its questions on 11 Nov: the layout as drawn; rename the panel links, not the column ("Investigation →" for an episode, "Loop Explorer →" for a fast condition; the Review column keeps its name); no counts on the toggle; add a search, an All / Open / Closed dropdown and the pager to Fast conditions. Not approved, so not built: the All windows / 12h / 24h filter, any change to the unshelve sentence for an expired shelf (every shelve and unshelve safety sentence stays word for word), the evidence-strip drill-down. Each view answers one question (which episodes need a response, and what this one is), so the page gets no tabs.

**Changed (`/cpm/events`).**
- **Header:** eyebrow and title only, no `?`; top right the toggle "Episodes | Fast conditions" without counts and How to read beside it: a dialog in four titled parts (Review, Condition, Rows, Fast conditions), each a key in two aligned columns, replacing the title `?`, About availability, About fast conditions and the stale hover text.
- **Episodes list (a card):** one filter row inside it, search first ("Loop, EVT, family or diagnosis"), then the state with its counts (the only place a count stays), All severities, Triage / Newest, the loop chip from a link; the "n event(s)" note and the "Open episodes" title went. Same columns and rows; "Opened · UTC" (the site zone) over "5 Oct 07:45"; review pills as tone + glyph + word (the severity keeps its dot). The shared pager (32 px), centred. No match reads "No episode matches “zzz”" with Show all events, and no panel stands beside an empty list. Deep-link notes: "EVT-829 is not in this list; its details are open." / "EVT-999999 does not exist (retention may have removed it). Showing the first episode."
- **Found on the way, fixed:** the "Shelf expired · unreviewed" pill ran into the Opened date; the Review column is wider and a long pill wraps inside it (measured: 61 px clear at 1440 px, 21 px at 1280 px).
- **Episode panel:** heading = peak diagnosis with its severity; Latest (only when it differs), one Condition row ("⊘ Open · Unobservable", "○ Closed · recovered"; "? Availability unknown" beside it on a pre-v2.5 row), Review ("! Unacknowledged" / "✓ Acknowledged", the `?` for a closed, unacknowledged episode kept word for word), Shelf ("◐ Shelved until … · expires in …" / "! Returned expired … · … ago"), Period ("5 Oct 07:45 → now"); the evidence strip as before; Record details (a dialog replacing Technical details: Fault family, Calculation and profile versions in one row, Support until, each with its copy button; Resolution dropped) · Historical ↗ · Loop ↗; the note ("Note (optional)") with Acknowledge / Shelve… / Update shelf… / Unshelve… / Save note; Shelve and Unshelve open as dialogs (Cancel · Shelve; the expiry stated before sending, refusals in place); Activity & notes the one place for who, when and why ("Shelved · superadmin · until 11 Nov 21:30 — maintenance planned"), Full history a dialog with an Actions table (Time · UTC, Action, By, Until, Reason) and the Notes part ("Link a loop note…" · Link). A foot strip "PIC40102 · EVT-2231 · 24h" holds Investigation → (it was "Review PIC40102 →" under the peak). An episode with no action record of a kind (written before CHG-032), or a failed history read, keeps who / when / the note on its rows.
- **Fast conditions:** the same card: search ("Loop or description"), All / Open / Closed with the counts, pages of 10 with the shared pager, all on the client (`GET /conditions` returns every row and has no search or paging); a linked `?condition=` opens on its page. Rows: "◌ Open · stale", the tag over what the loop is, "Limit high" over "G10 · Valve / saturation", Started · UTC "7 Nov 10:24", Duration, Close reason; a row only selects. Panel: heading the condition with its state, Gate, Started, Duration, Last update (with "not updated for 10 min or more" when stale), Close reason; Workbench ↗ and Window Inspector ↗ at 15m; foot "TIC20607 · Temperature controller (FCS0102)" with Loop Explorer → (the Summary at the gate). The conditions are read only while this view is open (the toggle no longer needs their count).
- **Below 1280 px** both panels open as a drawer (the shared Inspector, as on Calculations), from a row or a link that names an item.
- **Behaviour kept:** Acknowledge, Shelve, Update shelf, Unshelve, Save note and Link send the same calls with the same payloads, permission (`cpm.manage`), receipts and error handling; server paging (10, 30 s refresh), Triage / Newest, severity and state filters, search, the loop chip, `?view= ?condition= ?filter= ?severity= ?sort= ?loop= ?event=`; every disabled action still says why.
- **Shared, small:** `TonePill` takes an optional glyph (`.cpm-pill__glyph`); `useDialogA11y` lets only the newest open dialog take Tab and Escape, so a dialog over a drawer (Shelve from the sub-1280 px panel; also Calculations' Record details) keeps focus and Esc closes only it; the lint:theme T9 list names `ShelveDialog.tsx` in place of the removed `ShelvePanel.tsx`.
- Files: `CpmEvents.tsx` is now the page shell; new `events/EpisodesView`, `EpisodeFilters`, `EpisodeFacts`, `EpisodeActions`, `ShelveDialog`, `UnshelveDialog`, `EventRecordDialog`, `EventsHowToRead`, `ConditionsView`, `ConditionList`, `conditionRows`, `eventTime`; removed `ShelvePanel`, `UnshelvePanel`, `ConditionsPanel` (+ its test, replaced by `ConditionsView.test.tsx`).

**Rulings (to confirm at review).** How to read uses the sample's sentences (the old toggletip ones without "Still open:" and the capitals: the pill already says Open). The fault family reads as the sample drew it, the engine code in words ("Oscillation", "Final element nonlinearity"); the app's diagnosis vocabulary would say "Sustained oscillation". Record details keeps a copy button on each value ("copy stays") and copies the text shown. The Shelve expiry line and the site-limit refusal take the page's time format ("Shelved until 11 Nov 21:30 UTC · expires in 8.0 h", as drawn); their words are unchanged. History glyphs the sample did not draw: Shelf updated ◐, Unshelved ○, Shelf expired !. Shelve and Unshelve use the wide dialog (720 px; at 480 px the For options wrapped and the Unshelve placeholder was cut); Record details keeps the default size, as on Calculations. The condition search matches the tag and the full registry name, not the gate or kind (its placeholder says "Loop or description"); the condition search and state stay out of the address, as the episode search does. The dialogs load with the panel (no lazy import): they are small, and the lazy load was what made the EventDetail shelve tests time out under a loaded full run. On a phone (600 px and below) rows stack and the column head hides, as on Calculations. A drawer opened by a deep link stays open after a resize below 1280 px, as on Calculations.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** vitest 2135/2135 in the full run (273 files), no timeouts: the rewritten shelve / unshelve tests are synchronous (13 in `events/EpisodeActions.test.tsx`, 2.5 s for the file under full load). New or rewritten: `CpmEvents.page.test.tsx` (15), `events/EventDetail.test.tsx` (18), `events/EpisodeActions.test.tsx` (13), `events/ConditionsView.test.tsx` (14), `events/EpisodeActivity.test.tsx` (4), `events/EventHistory.test.tsx` (2), `events/EpisodeNotes.test.tsx` (3), `events/EpisodeList.test.tsx` (3), `events/eventTime.test.ts` (3), additions to `shelfState.test.ts`, `eventsState.test.ts` and `hooks/useDialogA11y.test.tsx` (nested dialogs). lint (max-warnings 0), lint:theme (0 matches), `tsc --noEmit` and build clean. Size gate on dist: 0 differences (no size-exceptions entry needed: the page keeps 40 px filters and buttons; the pager is the shared 32 px one). Browser on dist (lab, read-only: every non-GET `/api/` call outside auth blocked, none attempted): default, an acknowledged episode, the expired shelf (EVT-829), the five dialogs opened and not sent, filters, no match, page 2, deep links (off the list, missing), the loop chip, Fast conditions with search, state, pager and a closed condition, night, 1000 px drawers (Esc over the Shelve dialog closes only the dialog), 1280 px, 390 px: no sideways overflow anywhere. Not on lab data: an active shelf (the lab has none) and Medium severity (none); writes are proven by unit tests only.

## CHG-168 — CPA owner review: Loop Registry (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/loop-registry-proposal.html` (+ `loop-registry-steps.html`) and answered its questions on 11 Nov: the layout as drawn (the loop in a panel beside the list, one dropdown for Show retired and the three limit counts, signal paths under the plant path, ranges on the Signals tab, editor and import steps as tabs with "Next: X →", the long Re-project label kept); with no loop in the address the panel says Choose a loop and nothing is read for a loop (no new eager fetch, no first loop selected); add a Monitored switch, three valve-position choices and Export CSV, frontend only. The page answers two questions (which loops are set up and ready, and how this one is set up) and holds three tasks (add, import, edit or retire): the list finds the loop, the panel says how it is set up and holds its actions, the editors stay dialogs with tabs.

**Changed (`/cpm/registry`).**
- **Header:** eyebrow and title only, no `?`; top right How to read (a dialog in three titled parts, State, VP and Readiness, holding what the title `?` and the limits `?` said; the limit sentences come from the fleet summary the page already reads), Bulk import, Add loop (each still says "Needs the cpm.manage permission" when disabled).
- **List card:** one filter row inside it, 32 px: search first ("Loop, service, unit or type"; it still matches site and area), ONE dropdown "Not retired n · With retired n · VP expected, not mapped n · Peer links expected, missing n · Degraded n" (VP and peer counts from the fleet summary, the rest from the list, all within the plant scope; `?retired=1` and `?gap=vp|peers|degraded` as before; "Configuration limits unavailable · Retry" beside it), Export CSV. The limits line, the "Loop assets" title, the "243 loops · 2 retired hidden" note, the Show retired box and the "Loops with … Clear" line went. Same three columns and two-line rows; row pills "○ Not monitored", "⊘ Retired"; the selected row marked. The shared pager (32 px), centred. No match: "No loop matches “zzz”" with Show all loops ("No loops registered" with Add loop only when the registry is empty).
- **Panel (a drawer below 1280 px, the shared Inspector):** it replaced the loop's own page (‹ Loop Registry, a second title). Heading the tag, the service under it, the state badge in the list's word (✓ Active, ! Degraded, ○ Not monitored, ⊘ Retired; the page said "Registered" for a loop the list called Not monitored). Rows Plant path, Loop type, Criticality, Gate profile, Model (a retired loop's open episode marked, as before). Readiness: Valve position (G14) and Peer links (G13) once each with the server's advice behind `?` ("! Mapped · no samples" when the VP carried none), any other observability flag, every other unmet check with its message, ✓ Nothing missing; loading and error as before. Signals: each role with its pen colour (`--signal-*`), "…/fic10401.pv" (the whole path on hover and in Copy), a required role "! Not mapped" with its advice. One actions row: Edit configuration, Retire / Restore, Re-project links & republish evidence (word for word), the receipt under them. Record details (a dialog: objective · topology · command, acquisition, how the model was set) · Workbench ↗ · Effective rules ↗ · Plant tree ↗; the foot's Loop Explorer →. `?loop=` deep links open the loop, and the list opens at the page that holds it.
- **Add / Edit loop:** a dialog titled "Add loop" / "Edit configuration" with tabs Identity · Classification · Signals · Review and "Next: X →" (a tab ahead is reached only through Next; back by Back or an earlier tab); no eyebrow and no "Step 1 of 4"; sentence-case labels under short titled parts; the paragraphs behind `?` (Plant location, Loop model, Acquisition with its four hints, Signal paths, Ranges, Valve position, Interacting loops, All settings = the pipeline windows); "preset (FLOW)" in each model select (the "Preset for FIC: …" sentence and the Classification source row went); acquisition placeholders "undeclared"; ranges on the Signals tab beside the paths; the review shows Changes (edit) and All settings open in two columns; after saving, Readiness with ✓ OK / ! Missing and the message behind `?`. **Added (owner answer 3):** a Monitored checkbox under Ranking (the request always carried `enableMonitoring`; the editor only sent back what was stored), and Valve position as Expected / Not installed / Not applicable (the API's three values; the checkbox could not save Not installed); Interacting loops no longer offers Not installed unless the loop has it.
- **Bulk import:** a dialog "Bulk import" with tabs File · Review · Activate and "Next: X →"; the source rules behind `?` with every column; each count once ("3 rows: ✓ 2 ready (1 updates an existing loop) · ✕ 1 needs correction. Rows that need correction are skipped." / "2 loops to activate: 1 new, 1 updates an existing loop · 1 row skipped"); Status before the paths (it was cut off at 1440 px), the paths under the location ("…/fic10499 .pv .sp .op .mode"); "Activate 2 loops"; failures first, Fix and re-import.
- **Retire / Restore:** "Retire loop" / "Restore loop" (the tag is in the panel heading), "Reason (required)", a disabled Retire loop says "Write a reason first".
- **Export CSV (owner answer 3c):** the loops the list holds (every page, under the scope, the search and the dropdown) in the bulk-import columns, built in the browser with `downloadTextFile` from the list the page already read; declared values only, so a re-import keeps derived applicability and undeclared ranges as they are. File `cplm-loop-registry-YYYY-MM-DD.csv`.
- **Found on the way, fixed:** the no-match message; "OP rangenormalises" (the text is now behind the Ranges `?`, with its space); "Registered" vs "Not monitored"; Add loop's "— no areas modelled —" before a site is picked (now "— choose a site first —"); the empty VP field showed the derived path as a grey value (now "Not mapped", with + add VP as …/fic10401.vp); a valve-position change between Not installed and Not applicable was missing from the review's change list (both read "none on this loop"); the Download template's sample rows had 17 cells for 20 columns, so the template failed its own import.
- **Behaviour kept:** activate (save), bulk activate (one request), retire, restore and republish send the same calls with the same payloads (plus the approved `enableMonitoring` and `vpApplicability` values), with the same `cpm.manage` checks, validation, duplicate / forbidden-character / historian-collision tag checks, path and range checks, the unmodelled-location override, receipts and errors; every editor field stays; every disabled action says why.
- **Shared, small:** `ui/Tabs` takes an optional `disabled` per tab (aria-disabled, not selectable). Files: `LoopRegistry.tsx` is the page shell; new `registry/LoopPanel`, `LoopReadiness`, `LoopActions`, `LoopRecordDialog`, `RegistryFilters`, `RegistryList`, `RegistryHowToRead`, `loopPanelFacts`, `registryView`, `registryExport`, `registry/wizard/IdentityTab`, `ClassificationTab`, `SignalsTab`, `SavedReadiness`, `editorParts`, `registry/import/ImportFileTab`, `ImportReviewTab`, `ImportActivateTab`, `importText`; removed `registry/LoopDetail` (+ its test, replaced by `LoopPanel.test.tsx`), `registry/loopDetailFacts`, `overview/ReadinessStrip` (only the registry used it).

**Rulings (to confirm at review).** A tab ahead is unreachable in Edit as well as Add (the approved text says forward only through Next; the sample's script let Edit jump ahead). The editor and import use the shared wide dialog (720 px, as Loop Events' Shelve; the sample drew 820, the old modal was 860), so a signal path's label sits over the full-width path (CHG-098's rule) instead of beside it, where every 70-character path was cut. Footers read Cancel · Back · Next, right-aligned, primary last (the Dialog contract; the sample put Cancel at the left). The panel keeps the shared Inspector width (374 px at 1440 px; the sample drew 480), so its four links take two lines. A row still links to its loop (push): Back returns to the list and a row opens in a new tab; a loop named from outside the list opens the list at its page. The dropdown's counts are within the plant scope, not the search (as drawn). Show all loops clears the search and the dropdown. The Monitored control is the checkbox the sample drew. The valve-position help was rewritten for three choices (the old text said "Untick"). The empty VP field reads "Not mapped" (the + add VP button already names the derived path); an empty required path reads "Derived: <path>". The other observability flags share one Observability row. An explicit model reads "Model set by: Declared in the registry". The review heading is "Changes" without its count; a new loop's All settings starts with its tag. The import result reads "Completed in 1.2 s." Export CSV is never disabled (an empty list exports the header).

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** vitest 2183/2183 in the full run (278 files). New or rewritten: `LoopRegistry.test.tsx` (21), `registry/LoopPanel.test.tsx` (20, replacing `LoopDetail.test.tsx`), `registry/wizard/AddLoopWizard.test.tsx` (20), `registry/import/BulkImportDialog.test.tsx` (7), `registry/loopPanelFacts.test.ts` (8), `registry/registryExport.test.ts` (6, including a round trip through the import parser), `registry/registryView.test.ts` (5), `plantLocation.picker.test.tsx` (2); additions to `RetireLoopDialog.test.tsx` (6), `ClassificationStep.test.tsx` (3), `wizardForm.test.ts` (11), `optionalInputs.test.ts` (7), `csvImport.unit.test.ts` (7, the template imports cleanly). lint (max-warnings 0), lint:theme (0 matches), `tsc --noEmit` and build clean. Size gate on dist: 0 differences after recording registry in the two 32 px entries of `size-exceptions.json` (its filter row; the pager is the shared 32 px one). Browser on dist (lab, read-only: every non-GET `/api/` call outside auth blocked, none attempted): no loop (Choose a loop; the page read only the fleet summary, no readiness or events), FIC10401 from a link (the list opened at page 3), EVAPI_12F4CB (Not monitored, the enableMonitoring advice), FIC10302 (VP mapped), FIC10503 (no VP), AIC30601, NO-SUCH-LOOP, the dropdown's options (Not retired 243 · With retired 243 · VP expected, not mapped 234 · Peer links expected, missing 239 · Degraded 241), VP expected, no match, page 2, How to read, Record details, Retire, every editor tab (opened, never saved), Add loop (choose a site first, a duplicate tag), Bulk import's three tabs with a typed CSV (never activated; Status right edge 824 px inside the dialog's 1080 px), Export CSV (243 loops + the header, the template's columns), night, 1000 px drawer, 390 px: no sideways overflow anywhere; filter row and pager 32 px, header buttons and panel actions 40 px, rows 51 px (57 with a pill, as before). Not on lab data: an Active, a retired loop, Restore and Nothing missing (the lab has none); the readiness read is slow and once answered HTTP 500 (FIC10302), server-side. Writes (save, import, retire, restore, republish) are proven by unit tests only.

**CHG-168 follow-up (owner, 11 Nov).** Export CSV writes the bulk-import format, which has no monitoring column, so re-importing a loop that is not monitored turns its monitoring back on (unchanged import behaviour). The owner chose a warning: Bulk import › Review now says once "Monitoring turns back on for n loop(s) that are not monitored now: TAG, …" (up to five tags named) when the file holds such loops. No change to what is sent. Tests: 2 new (warning shown once; none when every matched loop is monitored).

## CHG-169 — CPA owner review: Gate Configuration (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/gate-configuration-proposal.html` (+ `gate-configuration-steps.html`) and answered its questions on 11 Nov: the layout as drawn (two views Effective | Bundles in place of the overview page, the loop page's tiles and the Editor tab; How to read in five titled parts holding the five `?` and the Gate role policy card; the band naming the open bundle with Record details; every list with a panel, a drawer below 1280 px; one bundle as five tabs in lifecycle order with "Next: X →", each action on its step's tab; every field, validation, permission, four-eyes rule, confirmation and reason sentence kept); add a confirmation before Roll back, "Starts from" with the draft starting from the level's active version, a governed dropdown on the every-loop list, and Diff & impact against the layers below, frontend only; fix the found-on-the-way bugs. The page answers three questions (what each loop runs under, where each value of this loop comes from, which versions exist at its levels) and holds one task done in order (change a value, validate, shadow, approve, activate, roll back).

**Changed (`/cpm/config`).**
- **Header:** eyebrow and title only, no `?`; top right Effective | Bundles (no counts) and How to read (a dialog: Levels, Change class, Flags, Bundle state, Gate roles, the sentences of the five `?` and the role policy word for word; the gate roles are the build's gate catalogue, read when the dialog opens). No overview page, no tiles, no Technical details, no Gate role policy card on any view.
- **Band:** the loop (32 px) · in a bundle "LOOP v6 ✓ Active (verified)" and Record details (a dialog: content hash and catalogue hash short and copyable, etag, created by · at, updated, note) · Open loop ↗. "‹ Bundles" went (the toggle); "hash / etag" went into Record details.
- **Effective, no loop:** one list card: search first ("Loop, service, profile or unit"), one dropdown "All loops 243 · Governed bundle 1 · Factory layer 242" (owner answer 2c, counted in the browser from the fleet read the page holds) in place of the count sentence; Loop (the service under the tag) · Profile in words · Runs under (✓ Active (verified) over LOOP v6, or ○ Factory layer) · Effective from · UTC; 20 a page, governed first then by loop id, the shared pager; a row opens the loop; the foot holds Build details (a dialog: catalogue hash short and copyable, properties, workers announced). The fleet read runs only while this list is open.
- **Effective, a loop:** one layer strip (FACTORY Shipped defaults 57 properties · PROFILE Flow, fast self-regulating 47 overrides · SITE hdpe no bundle · LOOP v6 ✓ Active (verified) 1 override) replaced the tiles and layer cards; search first, then the gate dropdown ("G4 · Actuator effort · 3 set above factory"; "All matching gates" while searching); rows name over class (Policy / ◆ State boundary), value with its unit ("3600 s", "0.5 pp", "No value"), source in words (LOOP v6, PROFILE, FACTORY, Unset), in catalogue order; the selected property in a panel (it replaced the property dialog): Value, Source (LOOP · bundle v6 …), Class `?`, Unit, Type, Factory default, What it does, Not read by this build; the foot "Workers ✓ 5 of 5 applied · one jar · catalogue matches" opens Workers (APPLY acknowledgements, a Jar / Catalogue column only when a worker differs, then the build identifiers short and copyable). `?gate=` opens that gate.
- **Bundles:** a loop's versions in one list grouped LOOP / PROFILE · class pack / SITE · site (Version with its note, By, Updated · UTC, State in words), "no bundle at this level - the layer below applies" kept; a row selects, the panel (class, created, effective from, validation errors, content hash) opens it with "Open v6 →"; Prepare bundle draft at the list's head (cpm.config.draft). With no loop the list holds the bundles in progress of the scope (Scope, Version, State, Updated, By). The callout moved into the draft dialog and the Draft → Review → Publish strip went.
- **Prepare bundle draft:** the callout, Level `?` as a table with the version each level starts from (owner answer 2b: "v6 ✓ Active (verified)", "First version at this level"), Note; a disabled Create draft says why under it ("Loading the LOOP versions…", "The LOOP versions could not be read, so a draft cannot start from the right one.", new "The PROFILE reference is not known yet."); the error kept in the dialog with the note typed.
- **One bundle:** tabs Properties · Diff & impact · Shadow · Approval · Deployments (`?tab=` gains approval and deployments) with ✓ done / ● current from the state (they replaced the six-step strip), "Next: X →" at each foot; the frozen reason once under the tabs in the state's word ("This version is Active (verified) - create a new version to change it."), not repeated under the disabled actions. Properties: search, the gate dropdown in place of the 17 chips ("· 1 invalid" in its option), Property · Value · from · Flags, the editor in a panel (class and flags, what it does, Effective, Inherited, Catalogue start, Bounds, Depends on, Read by, Type · unit, the field, Set and Reset to inherited with their reason under each). Diff & impact: Affects, Rollout, the class sentences, the diff, the validation (✓ Valid / ✕ Rejected), Validate under it. Shadow: "Shadow evaluation ○ Not run `?`", Loop, Hours, Run shadow, the report. Approval: the approvals (Decision · Approver · Content · Expires · Note), then Approve `?` with Approval note and Valid for (h). Deployments: Effective from, Activate and Roll back once at the head; the deployments as a list, the selected one in a panel (the state text, Effective · by, Epoch, Rolls back, Probe, the ACK matrix with the shared jar in its heading, the semantics, the observers).
- **Added (owner answers 2a-2d, frontend only, no backend change needed):** (a) Roll back asks first: "Roll back to the previous bundle" · Rolls back "The activation of v6, 25 Sept 18:37 UTC" · Active again "v4 ⊘ Superseded / The bundle that ran before it" · Cancel · Roll back; the version is named by the server's own rule (the most recently updated SUPERSEDED or ACTIVE_VERIFIED bundle of the same scope, other than this one), read from the scope's summary rows only when the dialog opens, "The bundle that ran before it" until then or when none qualifies. (b) A draft starts from the level's ACTIVE version (`parentBundleId`, which the server copies the layers of), else its newest; before, always the newest by number (FIC10302's next LOOP draft would have carried v7's rolled-back value). (c) the governed dropdown. (d) A version without a parent is compared with the layers below its level, computed in the browser from the bundle's own layers (the rule of the editor's "inherited"): v6 reads "1 property differs from the layers below" (G4.activity_warn_ratio 3 → 4.5) and the empty draft FIC10301 v1 "0 properties differ"; a version with a parent is still compared with that parent ("… from v5").
- **Found on the way, fixed:** `?gate=` ignored (System Response's Check G12 settings landed on G0); Roll back offered twice on one screen; the Actions "Shadow" button that only switched tabs; an active version's Shadow tab saying "Validate the bundle first"; a missing bundle showing "Could not load this data" instead of "Bundle not found" (with ‹ Bundles); raw codes on the loop views (ACTIVE_VERIFIED, FLOW_FAST_SELF_REG, POLICY, NO_VALUE) now the words the overview used, tone + glyph + word; Effective alphabetical while the editor used catalogue order (catalogue order on both); "rolls back 617f2e13-2ef" (now the id short and copyable); "approved by admin (expired)" on an activated version read as a warning (now a muted "Expired"; "✕ Expired" while the version still waits for activation); "catalogue start NO_VALUE" when the catalogue has none ("No value"); long names breaking mid-word (they break after "_" and "."); the loop's Technical details staying open on another loop (gone; the loop's view remounts); "1 property differ" grammar; "until a bundle is published" (no step is called Publish: "activated").
- **Behaviour kept:** Save (Set), Reset to inherited, Validate, Run shadow, Approve, Activate, Roll back and Prepare draft send the same calls and payloads as before (plus the approved parent change in 2b and the confirmation step in 2a), with the same permissions, four-eyes and approval-validity rules, If-Match etag conflicts ("Conflict: …"), refusals ("Refused: …") and errors; deep links `?loop=`, `?view=effective|bundles|editor`, `?bundle=`, `?gate=`, `?tab=` work; the first landing replaces the address, every move pushes. The effective-configuration drawer of Loop Explorer and the Workbench (`EffectiveView`, `EffectivePropertyDialog`, `EffectiveConfigDrawer`) and Governance's approval queue (`ConfigApprovalQueue`) are unchanged.
- **Files:** `config/GateConfigurationWorkspace.tsx` is the page shell and `config/EditorView.tsx` the one-bundle view (both keep their T9 entries in `check-tokens.mjs`); new `EffectiveLoops`, `LoopEffective`, `WorkersDialog`, `DetailsDialog`, `ConfigHowToRead`, `BundleVersionPanel`, `PropertiesTab`, `ApprovalTab`, `DeploymentsTab`, `RollbackDialog`, `configBits`, `configWords`, `configLists`, `configTestData` (test data); rewritten `BundlesView`, `DraftBundleDialog`, `PropertyTable`, `PropertyForm`, `DiffImpactPanel`, `DeploymentStatus` (now the deployment's panel body), `ShadowComparison`, `styles/cpm-config.css`; `lifecycle.ts` gains the tab marks, the frozen sentence and the refusal text; `configSupport.ts` gains `resolveBelow`; removed `ConfigOverview`, `LoopConfigHeader`, `LifecyclePanel`, `GateRolePolicy` (+ the tests of the first three).

**Rulings (to confirm at review).** The rollback dialog names the version that runs again by applying the server's rule to the scope's summary rows (one extra GET, only when the dialog opens; the list endpoint returns the 200 newest of a scope); the server still decides. A version with a parent keeps its diff against the parent (question 9 was about first versions); without one, "the layers below". The approval and activation fields show on their tab whatever the state (as drawn), disabled while their action is. The frozen sentence shows for every state that cannot be edited, whatever the user's draft permission, so each disabled action has its reason on screen. "Active bundle on this job" and a jar per cell show in the matrix only when a job differs from the deployment (the shared jar is in the APPLY heading). The panel heading of a version reads "LOOP v6" (the shared Inspector has no eyebrow). Job names drop the shared "AMS - CPLM " prefix in the matrix. The selected property, version and deployment are page state, not in the address (the address list was kept as approved). Changing the loop in the band keeps Bundles when on Bundles, else opens Effective. The units read with a value: s, days, samples, pp, PV units, samples / cycle, cycles, °; other units are in the panel only. "Nothing changes for a loop until a bundle is activated." (was "published").

**Needs a control engineer's review:** the rollback confirmation (a new step before a live-configuration action, and the version it names) and the draft base version (which version a new draft's layers are copied from) change live-configuration behaviour.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** vitest 2228/2228 in the full run (281 files). New: `GateConfigurationWrites.test.tsx` (9: every write path's method, path, body and If-Match through the page; Roll back sends nothing until confirmed; the draft parent is the active version; a 403 reads "Refused:"; four eyes), `EffectiveLoops.test.tsx` (6), `DiffImpactPanel.test.tsx` (5), `ShadowComparison.test.tsx` (4), `configWords.test.ts` (8), `configLists.test.ts` (5); rewritten `GateConfigurationWorkspace.test.tsx` (12), `BundlesView.test.tsx` (9), `DraftBundleDialog.test.tsx` (6), `PropertyTable.test.tsx` (2), `DeploymentStatus.test.tsx` (3); `lifecycle.test.ts` +2 (tab marks, frozen sentence; one reason now reads "Active (verified)"). Removed with their components: `ConfigOverview.test.tsx`, `LoopConfigHeader.test.tsx`, `LifecyclePanel.test.tsx`. Mutation check: reverting the parent choice, the confirmation, the `?gate=` read or the layers-below diff fails 10 tests. lint (max-warnings 0), lint:theme (0 matches), `tsc --noEmit` and build clean. Size gate on dist: 0 differences after recording config in the two 32 px entries of `size-exceptions.json` (the band and filter rows; the pager is the shared 32 px one). Browser on dist (lab, read-only: every non-GET `/api/` call outside auth blocked, none attempted): every loop (dropdown All loops 243 · Governed bundle 1 · Factory layer 242, Governed, no match, Build details), FIC10302 Effective on G4 with a selected property, `?gate=G12` (the dropdown reads G12), FIC10401 (factory layer), Workers, How to read, Bundles of FIC10302 (v6 selected), Prepare bundle draft (LOOP starts from v6 ✓ Active (verified)), the bundles in progress, v6 on each of the five tabs, the Roll back confirmation (opened, cancelled: "Active again v4 ⊘ Superseded"), Record details, a missing bundle, the empty draft FIC10301 v1 (Properties ●, "0 properties differ from the layers below"), 1000 px drawer, 390 px, night: no sideways overflow anywhere; header buttons 40 px, band, filter fields and pager 32 px, rows 51 px (57 with a pill). Not on lab data: a PROFILE or SITE bundle, a shadow report, a validation error, an approval waiting or in force, an in-flight or refused deployment (the lab has none); writes are proven by unit tests only.

**CHG-169 review fix.** The property table's Flags cell was a flex `<td>`, so it stopped being a table cell: its row line sat ~13 px higher than the other columns' and the selected row's highlight stopped short there. The flex moved to a wrapper inside the cell; rows now share one top and bottom (measured 435–486 … 689–740 px on all three columns). Test: "keeps every cell a table cell".

## CHG-171 — Auth service security fixes (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The Administration page audit (`docs/theme/redesign/samples/administration-steps.html`, "Audit findings") found the access rules enforced only in the browser or not at all. The owner approved five server-side fixes on 11 Nov 2026. Server only: the Administration page is rebuilt later as CHG-172.

**Changed** (`src/services/auth-service`; same routes, same success responses, same token, keys and gateway contract; only new refusals):
1. **Own account and last administrator.** The server refuses a user changing their own role, deactivating or deleting their own account, and any change that would leave no active user holding `rbac.manage`, or none holding `admin.users.edit`: a role change, deactivation or deletion of a user, a bulk-import overwrite, a role losing the key (Save or Reset), or a role deleted with its users moved to a role without it. A change that takes the key from nobody is never refused, so a broken state can still be repaired. These changes run one at a time under a transaction advisory lock. Refusals, **409**: "You cannot change your own role." / "You cannot deactivate your own account." / "You cannot delete your own account." / "This change would leave no active user with the rbac.manage permission. Give it to another active user first." (the same with `admin.users.edit`). Saving your own record with role and active unchanged still works.
2. **Role-assignment escalation.** Assigning a role (Add user, Edit when the role changes, bulk import create or overwrite) whose permissions are not all the assigner's own needs `rbac.manage`. Refusal, **403**: `Assigning the role '<role>' needs the rbac.manage permission, because the role has permissions you do not hold.` In bulk import a refused row is listed in `errors` (skipErrors on) or aborts the import with its status (skipErrors off; the route answered 500 for every error before).
3. **Reset to default = the seeded defaults.** `permission-catalog.ts` now lists the ten `cpm.*` keys of `59_cpm_v25_permissions.sql` with the roles the seeds give them (CHG-081 world): `cpm.analysis.create` and `cpm.context.manage` Engineer and up, `cpm.model.review` Admin and SuperAdmin, `cpm.config.*` SuperAdmin only. Defaults: SuperAdmin 38 keys, Admin 25, Engineer 24, Operator 14, Viewer 9. `schema.sql` lists the ten keys in its `permissions` seed (keys only; no new grant: Admin and SuperAdmin already receive them through its catch-alls). `scripts/verify-permission-catalog.mjs` knows the SuperAdmin tier (it failed on HEAD: the ten keys missing, "Admin does not hold every permission"; it passes now).
4. **A deleted user's session ends at once.** A deleted user is listed on `GET /internal/revocations` as `is_active: false` for the access-token lifetime plus 5 min (in memory, `revocation-tombstones.ts`), so the gateway rejects their token within one poll (5 s). Limit: a restart of auth-service inside that window forgets the entry, and the user's last access token then lives until it expires (at most `JWT_EXPIRES_IN`, 1 h), as before; refresh is impossible either way (the refresh tokens go with the row).
5. **Audit trail for user changes.** `USER_CREATED`, `USER_UPDATED` (before/after of the fields that changed: email, full name, role, active), `USER_DELETED` and `USER_BULK_IMPORTED` (users created and updated, with role and active) on `traverse.cpa.audit-events`; never passwords or hashes. Every auth-service event (the RBAC role events too) now names the actor by user name: `UserId` is the user name, as the .NET services do (`preferred_username`), and `AfterState.actor` holds `{ user_id, username }`. Older role events keep their user id.
- **Files:** new `access-guard.ts` (the rules), `user-admin.service.ts` (create / update / delete, moved from `auth.service.ts`), `user-query.service.ts` (the reads, moved unchanged), `token-revocation.ts`, `revocation-tombstones.ts`, `routes/revocations.route.ts` (the feed, moved out of `auth.routes.ts`), `utils/actor.ts`; changed `auth.service.ts` (756 → 445 lines), `permission.service.ts`, `bulkImportService.ts`, `audit-emitter.ts`, both controllers, `auth.routes.ts`, `types/index.ts`, `config/database.ts` (no connection probe under tests), `package.json` (scripts only).

**Gateway:** no change (`RevocationCache.cs` read only: it rebuilds its snapshot from each poll and treats `is_active: false` as revoked; the feed's shape is unchanged). **Frontend:** no change; until CHG-172 it shows today's words where it decides them: the 409 refusals are shown as the server words them (Users and Roles pages pass non-403 errors through), a 403 on Users still reads "Admin access required.", and "You cannot delete your own account." is still the client toast before the server is asked.

**Services updated:** `auth-service`. **Migration:** none. **Script to run:** none required. **OPTIONAL, owner approval needed before running in production:** `database/optional/69_auth_restore_seeded_role_defaults.sql` (traverse_auth, one transaction, idempotent, additive: it re-grants the seeded default keys a system role is missing, prints a preview first, removes nothing, signs nobody out; by the audit's evidence it would give the lab's Engineer back `cpm.analysis.create` and `cpm.context.manage`, lost to a Reset on 4 Nov; not checked on the lab). It also runs on a fresh lab database init, where it adds nothing. **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** The service had no tests (`npm test` called jest, which was never installed). `npm test` now runs Node's `node:test` with `ts-node` (both available; adding jest would have put package.json out of step with the untracked package-lock.json the image build's `npm ci` uses): **56/56** in 7 files, against an in-memory database that throws on any statement it does not know: `user-admin` (21), `seed-defaults` (10: reads every seed script that writes `role_permissions` and fails if any system role's catalog default differs from what the seeds grant, and if the repair script differs), `role-permissions` (9), `bulk-import` (6), `revocations` (6), `audit-emitter` (4). Mutation check: removing the own-account guard, the tombstone, the feed's tombstone rows, the escalation check, the last-holder count, the role guard or the bulk escalation, or moving one catalog default, fails 2 to 11 tests each. New `npm run typecheck` (src + tests) clean; `npm run build` clean. `npm run lint` cannot run (the service has no ESLint config, before and after); with the typescript-eslint recommended rules applied ad hoc, `src` has 43 problems against 46 on HEAD, all of kinds already there (38 `no-explicit-any`), none in the new files. Not run against a database or the lab.

**Rulings (to confirm at review).** Own-account and last-administrator refusals are 409 (the account's state forbids the change; today's pages show 409 words), escalation 403 as approved. The escalation check reads the actor's permissions from the database, not the token. An unchanged role in an edit is not an assignment. The seeded default is the steady state with the SuperAdmin role present (the plant since v2.7.1), so Engineer's default has no `cpm.config.*`. `schema.sql` (applied at every auth-service start) gains keys, not grants, so the deploy repairs nothing by itself. Deleted users are remembered in memory, not in a table (no migration); a durable version needs a `user_tombstones (user_id uuid primary key, deleted_at timestamptz)` table in traverse_auth. **Open, not approved here:** a user changed by bulk import keeps their session (the Edit dialog's change ends it); a user administrator without `rbac.manage` can still deactivate or delete a more privileged user who is not the last administrator.

## CHG-170 — CPA owner review: Pipeline Health (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/pipeline-health-proposal.html` (+ `pipeline-health-steps.html`) and answered its questions on 11 Nov: the layout as drawn (header without `?`, Jobs | Checkpoint history and How to read top right; four tiles; one grouped list with the selected job in a panel and the verification under it; the chart as the second view; the Telemetry card gone); Last fused verdict by the Overview's rule (newest 12 h result, Stale above 60 min) from one additive field on the fleet KPI read, which Performance's stale line reads too, so the two pages agree; add Verified only when the run wrote results, the newest-verdict loop as the verification's default, Stale and Never evaluated links under the verdict tile, and the jobs off the required list as rows; fix the audit's bugs. The page answers four questions: is the pipeline up, is data arriving on time, which loops are affected, what do I do.

**Changed (`/cpm/pipeline`).**
- **Header:** eyebrow System and the title, no `?`; top right Jobs | Checkpoint history (`?view=history`, no counts) and How to read: a dialog in five titled parts (Job state, Numbers, Not exposed, Where a sample becomes a verdict, End-to-end verification) holding the four `?` texts and the five Telemetry rows once. Corrected: the title's `?` called the view read-only; Run end-to-end verification submits a recompute, and How to read says so. "an A8 recompute" reads "a recompute".
- **Tiles (Overview card style, tone + glyph + word):** Required jobs (value and tone from the same rows the list shows, one read; "✕ 6 missing · analysis engine answering"; ◐ starting when only transitional jobs are down; "✕ analysis engine not answering" when the engine is down), Last fused verdict (moved in from the Telemetry card; "96 h · window ended 7 Nov 11:45 UTC", ◐ Stale tone above 60 min), Checkpoint age (the oldest job's), Checkpoints ok / failed ("✓ none failed · since job start"). Each selects the job behind its number (the first not running, the oldest checkpoint, the most failures) or moves to the list; the three used to scroll to the table, all text underlined.
- **Jobs:** one list grouped Alarm · CPLM · Platform (the supervisor's order inside each), then Not on the required list; ✓ Running / ◐ Starting (INITIALIZING, CREATED, RESTARTING, RECONCILING, amber, was red) / ✕ Missing / ✕ Failed, Cancelled, Finished…; "Not listed by the engine" once on a missing row (it read "Not exposed" three times); numbers right-aligned; the heading stays in view. The list foot holds Engine details (JobManager address ⧉, the jobs the engine runs that are not required; "JobManager answering" went, the tile says it).
- **Selected job:** the panel beside the list (it was a dialog; a drawer below 1280 px): the role as eyebrow, the job once, its state; Uptime, Checkpoints ok / failed, Last checkpoint age, Last checkpoint duration, State size; Record details (engine job name, id short and copyable, "Started · UTC 11 Nov 10:36"). A missing job: "The engine does not list this required job, so it has no numbers. If it stays missing, ask the system administrator to check the analysis engine." The page opens on the first running job.
- **End-to-end verification:** under the panel; the state once in its head (○ Not run / ◐ Running / ✓ Verified / ✕ Not verified / ✕ Failed / ✕ Cancelled / ? Unknown; was VERIFIED / FAILED (state) / STATE UNKNOWN); Loop (tag and name), Round trip, Results; Record details (analysis run, replay id, engine job id, copyable; "Run id not returned" kept) and Run end-to-end verification in the foot. The setup dialog in titled parts: Loop and What it does.
- **Checkpoint history:** the same chart, series, colours and zoom tools as the second view; "CPLM jobs · held only while this page is open · n readings" (it covers the CPLM jobs only); the axis names sit under the legend (they were cut); readings are taken whichever view shows.
- **States:** the engine-down empty state ("The analysis engine did not answer …" with Retry) now shows when the engine is down; it never could while the status read worked, because the rows came from the supervisor's list (13 MISSING rows, 39 "Not exposed"). A failed metrics read after a good one keeps the last numbers and says once how old they are ("◐ Engine metrics could not be read · the numbers are from 11:52 UTC, 3 min ago · Retry"); a first read that fails keeps "Analysis engine metrics unavailable". A value not read is "—", explained once in How to read ("Not exposed" meant three things).
- **Added (owner answers 3a-3d):** (a) Verified only when the finished run wrote results: the replay status already returned `gateResults`, the client type dropped it; a finished run with 0 results reads ✕ Not verified with "Results: None written: no verdict reached the database". (b) The verification's default loop is the loop with the newest verdict in the ranking the page reads (FIC10301 on the lab; was AIC30601, the first monitoring-enabled loop, which has no verdict); the disabled reason says what is checked ("Finding the loop with the newest verdict…" while the ranking is read, about 6 s on the lab; "Reading the loops…"; "No loop is registered yet"; was "No loop has a verdict to use as the reference yet"). The button waits for that read; if it fails, the first monitoring-enabled loop is the default, as before. (c) Under the verdict tile "◐ Stale · 165 loops ↗ · Never evaluated 76 ↗" open the Overview's own drill-downs (`/cpm?review=stale&window=12h`, `?review=never-evaluated`), counts from the same fleet KPI answer. (d) The jobs off the required list as rows with their state, finished on-demand runs left out (the "Not on the required list" row was dead code).
- **Performance:** the stale line ("Stale · Newest fused window emitted … ago (…) · Pipeline Health ↗") reads the same field and rule as the verdict tile (newest 12 h result of the page's window, Stale above `basis.freshSeconds`, 60 min); it was the heatmap's newest window and 3 h, so the two pages disagreed (96.3 h against 108 h on the lab). Its words are unchanged.
- **Found on the way, fixed (all `.cpm-matrix` tables):** a ONE-row sticky header matched both `thead tr:first-child th { top: 0 }` and `tr:last-child th { top: 26px }`, so it sat 26 px down over the first row; the second-row offset now applies only to a second row (`tr:last-child:not(:first-child)`). Performance's two-row gate matrix keeps 0 / 26 px; Governance, Investigation's hypothesis and window tables lose the same blank band.
- **Behaviour kept:** the verification POSTs the same request (`POST /api/v1/cpm/loops/{loop}/recompute`, no body) with the same permission (cpm.manage, "Needs the cpm.manage permission"), Start / Cancel, "Verifying…" until the run reports finished, Check again, "Failed to start: …", frozen round trip and the gate and KPI refresh when it finishes; pipeline-status every 15 s, pipeline-metrics every 20 s, the fleet reads every 60 s, the server caches unchanged; the page never starts or stops a job.
- **Files:** frontend `CpmPipeline.tsx` (page shell), `pipeline/PipelineTiles.tsx`, `pipeline/VerificationCard.tsx`, `pipeline/mergeJobs.ts` rewritten; new `pipeline/JobList.tsx`, `pipeline/JobPanel.tsx`, `pipeline/CheckpointHistory.tsx`, `pipeline/PipelineHowToRead.tsx`, `pipeline/jobState.ts`, `pipeline/verificationState.ts`, `pipeline/defaultLoop.ts`, `pipeline/pipelineTestData.ts` (test data), `verdictFreshness.ts`; removed `pipeline/JobDialog.tsx`, `pipeline/TelemetryCard.tsx` (+ their tests); `CpmPerformance.tsx` (stale line), `ui/Inspector.tsx` (an optional eyebrow), `api/cpmApi.ts` and `api/cpm/fleetKpis.ts` (additive types), `styles/cpm-pipeline.css`, `styles/cpm.css` (the header rule), `ui/components.css` (eyebrow). Backend `Controllers/CpmFleetKpiController.cs`, `Services/Kpi/FleetKpiClassifier.cs` (`NewestResultAt`), `Controllers/CpmReadinessController.cs`, new `Services/PipelineOtherJobs.cs`. No file on the T9 list changed.

**Rulings (to confirm at review).** The selected job is page state, not in the address, and the page opens on the first running job (as the sample). Below 1280 px only the job panel becomes the drawer; the verification card stays on the page under the list (the sample's drawer held both, which would hide the verification until a job is picked). A job off the required list is a row with its state and "—" numbers that opens nothing (as the sample's row); Engine details still names those jobs, as drawn. "Finished on-demand run" = a job whose name ends in "[run id]" in FINISHED, FAILED or CANCELED; "AMS - CPLM On-Demand Evaluation" is an always-running supervised job (CHG-102), not a finished batch as the steps page guessed, so it is listed with its state. "Engine answering" is the metrics read's word (the JobManager answered) when it has one, else the status read's (it listed a job): `jobManagerReachable` on pipeline-status keeps its meaning, the audit's "not answering means listed no job" is fixed in the client. Required jobs counts from the rows the list shows (`allRequiredRunning` is no longer read). The verdict tile and its two links honour the plant scope in the address, like the Overview, so the counts equal the Overview's for the same scope; the jobs are the engine's, not scoped. Performance reads the field for its own 12h / 24h switch and scope. Without the new fields both pages keep their earlier reads. Head words: ✕ Not verified (finished with no result, or aged out of the engine with none), ✕ Failed, ✕ Cancelled, ? Unknown (state not readable); the engine code is not repeated in brackets. A Results row says what the run wrote (the sample's dashed row). The start waits for the ranking to know the default loop; if the ranking fails, the first monitoring-enabled loop is the default. "Needs the cpm.manage permission" kept (the app's wording on every page). The shared Inspector gained an optional eyebrow (no change for other pages). Checkpoints with failures read ◐ "n failed" and select the job with the most. The verification sentence stands in How to read and in the setup dialog's What it does, as the sample draws both. Times read "7 Nov 11:45" with the zone beside them where nothing else names it.

**Needs a control engineer's review:** none of the changes alter a write; the verification's default loop changed (the newest-verdict loop instead of the first monitoring-enabled one), the request is the same.

**Services updated: `ams-frontend`, `cplm-api`.**
- `GET /api/v1/cpm/fleet/kpis` gains `newestResultAt` (ISO time or null): the newest result of the window kind across the monitored loops in scope (each loop's newest LIVE row of any diagnosis, the row the Stale KPI judges). Existing fields unchanged.
- `GET /api/v1/cpm/pipeline-status` gains `otherJobs` (`[{ name, state, running }]`): the jobs the engine lists that the required list does not name, by name, leaving out finished on-demand runs (a name ending in "[run id]" in FINISHED, FAILED or CANCELED). Existing fields unchanged; `unexpectedJobs` still names every job off the list.
- `GET /api/v1/cpm/replays/{id}` unchanged (it already returned `gateResults`; only the client type gained it).

**No migration, no config change.** **Plant:** not deployed. **Lab:** not rebuilt (the lab's cplm-api has neither new field).

**Tests.** vitest 2292/2292 in the full run (290 files). New: `CpmPipeline.page.test.tsx` (12, through the real hooks with the API mocked: header, grouped list beside the first running job, a tile selects its job, `?view=history`, the engine-down state though the status read works and its tile moving to the list, the stale line after a failed metrics read with the last numbers kept, the verification's POST unchanged on the newest-verdict loop, Verified / Not verified from `gateResults`, the cpm.manage reason, the wait for the ranking, a ranking failure on an older service, the fallback without the new fields), `CpmPerformance.stale.test.tsx` (4), `verdictFreshness.test.ts` (6), `pipeline/JobList.test.tsx` (6), `JobPanel.test.tsx` (3), `CheckpointHistory.test.tsx` (4), `PipelineHowToRead.test.tsx` (6), `jobState.test.ts` (5), `verificationState.test.ts` (4), `defaultLoop.test.ts` (3), `styles/cpmMatrixHead.test.ts` (3: a one-row header at 0, a two-row header at 0 / 26 px; it reproduced the 26 px bug before the fix); rewritten `PipelineTiles.test.tsx` (8), `VerificationCard.test.tsx` (9), `mergeJobs.test.ts` (9); removed with their components `JobDialog.test.tsx`, `TelemetryCard.test.tsx`. lint (max-warnings 0), lint:theme (0 matches), `tsc --noEmit` and build clean. Size gate on dist: 0 differences from the baseline (no new exception). Backend: `dotnet build` cplm-api 0 warnings, 0 errors; `dotnet test` cplm-api.Tests without the Integration trait 383/389: new `PipelineStatusOtherJobsTests` (9) and `FleetKpiNewestResultTests` (3) pass; the 6 failures are not this change's (5 `ConfigLifecycleTests` need the lab database and stop before connecting; `ReadinessJobsTests` reports that the supervisor submits "AMS - CPLM On-Demand Evaluation", which the required list does not name). The Integration tests (lab database) were not run; `FleetKpiEndpointTests` gained a `newestResultAt` assertion that has not run.

**Browser (dist on :4173, the lab, read-only: every non-GET `/api/` call outside auth blocked, none attempted).** 1440 × 900: the lab now (7/13, the first job, Alarm State Machine, below the header: header 329–361, group 361–392, row 392–431), a selected job, a missing job, Record details, How to read, Engine details, the setup dialog opened and cancelled (default FIC10301 Flow controller (FCS0101); never started), Checkpoint history after 6 readings (axis names under the legend); simulated by replacing GET answers: the new fields (CPLM On-Demand Evaluation ✓ Running as a row; verdict 98 h, window ended 7 Nov 11:45 UTC), healthy (13/13, 18 min, 115,492 / 0), engine down (the empty state, 0/13 ✕ analysis engine not answering, checkpoint tiles — not read), metrics failed after a good read (◐ Engine metrics could not be read · the numbers are from 13:31 UTC, … · Retry, the last numbers kept); Performance's stale line on the lab, with the field (both 7 Nov 11:45, 98.1 h) and with a fresh field (30 min: no line, though the heatmap's newest window is 98 h old - the field decides); Performance's two-row gate-matrix header (rows at 0 and 26 px, the first loop row at the header's bottom); 1000 px (the panel as a drawer, the verification under the list); 390 px (no sideways scroll: 390 / 390); night. Lab facts on the way: the CPLM jobs restarted about 13:29 UTC during the captures; by 13:44 the JobManager no longer answered, and the page, with the real status and metrics answers, showed the engine-down state (0/13 ✕ analysis engine not answering, The analysis engine did not answer …), the state that could not show before; pipeline-status and pipeline-metrics then took about 20 s each; the lab answered 500 for `capabilities`, `fleet/rankings` and `calculations` for a while (the app's error banner shows in some shots). None of it came from this change: every call was a GET; on a cold server cache the 200-loop ranking took 6–16 s, so the start waited that long for its default loop.

**Deploy note.** Ship both images together. The page degrades without the new fields (an older cplm-api): the verdict tile and Performance's stale line keep their earlier reads (the ranking's newest window; the heatmap and 3 h), so the two pages disagree again, and no row lists the jobs off the required list (Engine details still names them). A newer cplm-api with an older frontend is unaffected (additive fields).

**CHG-170 review notes.** `check-redirects` flagged `/cpm/loops`: a test-data file (`pipeline/pipelineTestData.ts`) matched the loop API with a bare `'/cpm/loops'` string, which the static scan reads as a page address; it now matches `'/v1/cpm/loops'` (same request). The 6 failing cplm-api unit tests predate this change: 5 `ConfigLifecycleTests` need the lab database, and `ReadinessJobsTests` reports the supervisor's "AMS - CPLM On-Demand Evaluation" missing from the required list (the required list is unchanged by CHG-170). Lab during the checks: the Flink JobManager reported "ongoing leader election" (engine down); no write was sent.

**CHG-170 follow-up fix (found by the Governance audit, 11 Nov).** The Pipeline Health rewrite deleted `.cpm-pipeline-open` from `cpm-pipeline.css`, but the Governance audit trail (row dates) and the event dialog (Copy) still used it, so they fell back to grey browser buttons. They now use `.cpm-audit-open`, defined in `cpm-audit.css` (the stylesheet the trail imports); `styles/cpmAuditOpen.test.ts` keeps the class and its rule together. **Services updated:** `ams-frontend` (same release as CHG-170).

## CHG-172 — CPA owner review: Administration (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/administration-proposal.html` (+ `administration-steps.html`) and answered its questions on 11 Nov: the layout as drawn with its client-only additions (header eyebrow and title without `?`; the open tab's actions top right beside How to read, which took the tabs' lone `?` texts; plain tabs with Audit log ↗ as a link at the end of the row; each tab one list with a 32 px filter row, search first, counts inside the dropdowns, the shared pager, and a panel for the selected item, a drawer below 1280 px; editors as dialogs in titled parts); System settings hidden until a settings service exists (answer 2); fixes 3a–3f. The server-side guards behind this page shipped as CHG-171. The page serves five jobs: let the right people in, decide what each role allows, connect the OT data, model the plant, map the DCS tags.

**Changed (`/admin/*`).**
- **Shell:** System · Administration (no `?`); How to read (a dialog for the open tab: Status and Role; Type and Permissions; Data sources, State and MODE map; Levels and Marks; Tag aliases) and the open tab's actions top right (they sat in a bar inside each card): Bulk import · Add user / Add custom role / Add data source / Import CSV · Add site / Import CSV · Add alias. Tabs Users · Roles & permissions · Data sources · Plant model · Tag aliases, then **Audit log ↗** (opens Governance; shown with admin.audit.view as the tab was; the Audit log tab page, which never rendered, is gone). A bare /admin opens the first tab the role may see, else Governance for an auditor (as before), else the home page.
- **System settings hidden (answer 2):** the tab, its route and `SystemSettingsConfig.tsx` (+ test) removed (nothing else used it); `/admin/system` falls to the first tab the role may see; the old `/cpm/system?tab=settings` now opens Governance like any other unnamed System tab (redirect row, `check-redirects` case and `cpa/context.test.ts` case updated); `adminHref('system')` and the `/admin/system` slice entry removed; the sidebar tooltip no longer says "and settings". To bring it back: restore the three files from CHG-171's tree and the tab row entry.
- **Users:** one list: User name, name or email · All roles N (each role with its count) · All statuses N / Active N / Inactive N (the line "20 users · 20 active · 0 inactive" went into the dropdowns; the counts are those of the users the search finds, before the role and status choices, so choosing a role does not turn the others to 0); User (name, full name under) · Role (a word) · Status (✓ Active / ⊘ Inactive); the shared pager; fixed column widths. Panel: user name, full name, status; Email, Role (Permissions ↗ for rbac.manage holders, opening `/admin/roles?role=`), Created "10 Oct 2026"; Delete and Edit in the foot; on your own account Delete disabled with "You cannot delete your own account." (it was a toast after the click). `?role=` opens the list on a role (Users with this role ↗). Add user / Edit user in two parts (Account, Access), the password hint behind `?`, the `<form>` boundary kept; on your own account Role and Active account disabled with "You cannot change your own role or status.". Delete user asks in a dialog with the same words. Bulk import: tabs File · Preview · Result, Columns with Download template, ".csv · up to 5000 rows", the counts in one line, Options, Rows with tone pills; Import users off with "Every row has an error." when nothing can be imported.
- **Roles & permissions:** list Role / Type (the description under the name, System / Custom); panel: System role / Custom role, the role, "22 of 38 · unsaved changes"; Description; Users with this role ↗ (admin.users.edit) · Permissions by role ↗ (Governance); every permission with what it allows on screen (it was a hover title), grouped with All / Clear, two columns; foot: Reset to default or Delete role, Discard changes, the sign-out sentence once beside Save permissions (off with "Tick or clear a permission first"); the save notice is "Saved N permissions for X." (the sentence is not repeated). Reset to default asks first (the role's default comes back; everyone with the role is signed out). Delete role picks "Reassign users to" from a list (Viewer first, then the other built-in roles from the least privileged, then custom roles); the message kept as drawn. Add custom role is a small dialog (Create off with "Write a role name first"). `?role=` opens a role.
- **Data sources:** list (name, profile under it, ✓ Active / ○ Off; "MQTT" on every row went; the search, "Name, type or broker URL", also matches the profile shown). Panel: profile as eyebrow, the name, the state once; Connection URL, Username, Topic filter(s) (every one; only the first was shown), Feeds, QoS · keepalive, Timeout, Last connection test · UTC "✓ 25 Sep 19:45", Last data received · UTC (site zone, named once; they were browser-format times); Loop ingest (✓ MODE map · 4 values / ✕ NO MODE MAP, the facts as rows, both warnings word for word); Test · Edit · Turn off / Turn on (answer 10a) · Delete (a dialog, the same question); Record details (configuration id ⧉, client id ⧉, version; they were Technical details). Edit MODE map is a dialog with the same rows, preset, warning and Save MODE map. The editor is a dialog (it replaced the whole tab): Add data source / Edit data source, tabs Profile · Name · Connection · Advanced, "Next: Name →", Cancel / ← Back, Create data source / Save changes; a tab's problem shows only once something on it was typed or Next was pressed (no "Name is required" before typing); help behind `?`, warnings in view; the emoji went (🗑 → a Remove topic icon, 🛡 and 💾 removed); the stale texts went (answer 10b): "Polling and timeouts", "(step 4 …)" (now "Advanced"), "2. The ingestion runtime arrives in a later phase …" (the list renumbered), and the timeout help reads "Used by the connection test and the subscriber's connect attempt." (the subscriber does use it: `OtLoopSubscriber.cs:87`).
- **Plant model:** the onboarding strip above the tree, read with the page (it was behind a `?` and read only when opened; "Each stage feeds the next." went); Add site and Import CSV in the header; the tree: level, the name with its path under it, CPM on the loop's device only (it was on the device and its four signals), no buttons in the rows; the node panel: Path ⧉, Description, Template, Managed by (CPM nodes), a measurement's unit and limits; Add <child level> · Edit · Delete; Loop Registry → for a CPM node. The editor: Add Area / Edit Site with Place (Under, Full path / Path), Names (the identity sentence under Path segment, its rule behind `?`), Type (template, unit, limits) and a disabled reason ("Display name is required" or the segment error); delete asks "Delete Device" with the same question, ending in Delete (was Confirm). The CSV importer: tabs Source · Review · Import with "Nothing is written until the last step." once, Columns with Download template, File contents, Validate → off with "Paste the file contents first".
- **Tag aliases:** search "Tag or path" and a Source dropdown with counts (answer 12c; from one read of every alias in pages of 1000, cached a minute); Tag → UNS path (the path under the tag) · Source; ⊘ Inactive only on an inactive row; the shared pager, 100 a page, replacing "Showing 500 of 703 — narrow with search." (answer 12a). Panel: the tag, its state, Canonical UNS path, Source, Plant model ↗ (the tree searched by the path), Delete in the foot (it was on each of 500 rows). Add tag alias: one Mapping part, hints behind `?`, Create alias off with "Enter the tag and its UNS path first"; Import: Columns with Download template, File contents; Delete alias ends in Delete.
- **Fixes (answer 3):** (a) Add user sends Active account, and auth-service stores it (it was dropped by the page and ignored by the INSERT; an unticked account was created active); (b) Edit user sends only the fields that changed, and closes without a request when nothing did: the server ends a user's sessions whenever role or is_active is in the request (`user-admin.service.ts`, rule kept), so an email fix no longer signs the person out; (c) the server's own refusals show (CHG-171's 409s, and 403s such as "Missing required permission: admin.users.edit" and the role-assignment refusal); "Admin access required." only for a 403 without a message; your own Delete is the disabled button with its reason; (d) the user search finds user names (auth-service); (e) the alias search ignores case (asset-model); (f) Plant model and Tag aliases open with asset.view: the /admin route, the sidebar, the user menu and the Plant tree ↗ link on Loop Registry follow it (`ADMINISTRATION_PERMISSIONS` = the administration keys + asset.view; Governance keeps its own list); writes inside still need asset.edit; no server check changed.
- **Behaviour kept:** every create / update / delete / import / test / turn-on-off request has its endpoint, method and body (except 3a and 3b); permission checks, validation and error words as before; the MODE-map read-modify-write; the plant CSV import's rules. Write actions stay hidden without the write key, as before.
- **Files:** frontend `components/Administration/`: `Administration.tsx` (shell), new `adminTabs.ts`, `AdminActions.tsx`, `AdminHowToRead.tsx`, `AdminConfirmDialog.tsx`, `adminTime.ts`, `ModeMapDialog.tsx`, `users/` (`UserPanel`, `UserEditorDialog`, `userForm`), `roles/` (`RolePanel`, `RoleDialogs`), `wizard/` (`wizardForm`, `WizardBasics`, `WizardAdvanced`), `plant/` (`plantModel`, `PlantTree`, `NodePanel`, `AssetEditorDialog`), `aliases/` (`AliasPanel`, `AliasDialogs`); rewritten `UserManagementConfig`, `BulkImportModal`, `RolesConfig`, `PermissionCheckbox`, `DataSourcesConfig`, `DataSourceDetail`, `DataSourceWizard` (605 → 133 lines), `LoopIngestPanel`, `PlantModelConfig`, `PlantModelStatus`, `PlantModelImport`, `AliasConfig`; removed `AuditLogLink.tsx`, `SystemSettingsConfig.tsx` (+ test), `UserRowDialog.tsx`, `adminUi.tsx`; `api/usersApi.ts`, `cpa/destinations.ts`, `cpa/redirects.ts`, `app/AppRoutes.tsx`, `components/nav/navItems.ts`, `ui/shell/UserMenu.tsx`, `components/Cpm/access.ts`, `components/Cpm/cpaHref.ts`, `productSlice.ts`, `styles/cpm-administration.css`; `scripts/theme/check-tokens.mjs` (T9 also covers `roles/RolePanel.tsx` and `roles/RoleDialogs.tsx`, the code moved out of `RolesConfig.tsx`, which stays listed), `scripts/redesign/check-redirects.mjs` (the settings case). Backend: auth-service `user-query.service.ts`, `user-admin.service.ts`, `utils/validation.ts`, `types/index.ts`, tests; asset-model `Program.cs`, new `Services/AliasQuery.cs`; new test project `tests/asset-model.Tests`. Docs: `docs/theme/redesign/text-changes.md`, `baseline/size-exceptions.json`.

**Rulings (to confirm at review).** Each tab opens with its first row in the panel (as Roles and Data sources did); the selection is page state, except `?role=` (the Users filter, the selected role), which the links need. The Users dropdown counts are those of the users the search finds, before the role and status choices (a second light read with the search only; with no role or status chosen it is the list's own read, one request). Write actions stay hidden without the write key, as before; nothing is newly disabled for a permission. Edit user with nothing changed closes without a request and without a toast. 3a needed a server change: auth-service ignored `is_active` on create; it now stores an optional, validated boolean (not a loosening: an inactive account cannot sign in, and the CHG-171 checks are unchanged). 3e: there was no asset-model test project; `tests/asset-model.Tests` was created like the other service test projects (xunit 2.7.0, FluentAssertions 6.12.0, restored from the local cache). The Delete role list: every other role, Viewer first, then the built-in roles from the least privileged, then custom roles by name; the sentence kept as drawn (see the control engineer's note). `/cpm/system?tab=settings` opens Governance (the row's rule for a tab it does not name) rather than `/admin`, which would land on a tab that depends on the role. 3f: a separate `ADMINISTRATION_PERMISSIONS` (the administration keys + asset.view) for `/admin/*`, the sidebar, the user menu and Plant tree ↗; Governance keeps `ADMIN_PERMISSIONS`, so an asset viewer gains Administration (Plant model and Tag aliases, read-only) and not Governance. Viewers and Operators hold asset.view in the seeded roles, so they now see Administration. The data-source editor keeps Next enabled: a tab's problem shows after typing on it or pressing Next on it (the Add loop editor shows the reason under a disabled Next, which would show "Name is required" before typing); Save checks every tab and opens the first with a problem. New disabled reasons, for the rule that every disabled action says why: "Every row has an error.", "Write a role name first", "Tick or clear a permission first" (the sample's hover title, on screen), "Display name is required", "Enter the tag and its UNS path first", "Paste the file contents first". Import N asset(s) off at 0 keeps the review's own sentence ("Nothing to create — every referenced asset already exists.") as its reason, not repeated. The Tag aliases Source counts come from one read of every alias in pages of 1000 (at most 10), over all aliases, not the search. Plant model: "Add Measurement" capitalised like the other levels (the sample reads "Add measurement"); a CPM signal's panel also shows Managed by and Loop Registry → (the tree marks only the device); the editor's template, unit and limits sit in a part titled Type. The data-source search also matches the profile shown under each name (the placeholder says "type"). The confirmations use one dialog on the app's Dialog (the shared modal ended in Confirm); a refusal of a user or data-source delete stays in the dialog; plant and alias deletes keep their toasts, as before. Dialogs keep the app's sizes (480 px, wide 720 px; the sample drew 600 / 820). Permissions ↗ on a user shows to rbac.manage holders, Users with this role ↗ to admin.users.edit holders; Plant model ↗ on an alias is the sample's dashed client-only addition. The `?` beside a field is named like the field, as in the Loop Registry editor.

**Not fixed, reported:** the plant CSV import still refuses a file that only adds aliases ("Import 0 asset(s)" stays off when only `ot_tag` aliases are planned, `PlantModelImport.tsx`): the audit lists it, the sample does not mark it, so it was left for the owner. Times in this app's shared formatter read "25 Sept" in current Chrome (en-GB ICU), the sample draws "25 Sep"; the formatter is shared with Loop Events and Pipeline Health and was not changed.

**Needs a control engineer's review:** the Delete role sentence is drawn word for word ("… enter a role to reassign them to (leave blank to cancel if there are users)."), though the target is now a list with no blank; a rewording such as "Users who hold this role move to the role chosen below." would match the control.

**Services updated: `ams-frontend`, `auth-service`, `asset-model`.**
- `auth-service` `GET /api/auth/users/page`: `search` also matches `username` (one more `LOWER(username) LIKE` clause beside full name and email); the counts follow the same match. `POST /api/auth/users`: an optional boolean `is_active` is validated (`is_active must be a boolean`) and stored (default true, as before; an older client that never sends it is unaffected).
- `asset-model` `GET /api/aliases`: `search` compares lower-cased text (`lower(legacy_path)` / `lower(canonical_path)` against the lower-cased term); same parameters, paging and answer. A substring match never used an index, before or after: no index or migration needed.

**No migration, no config change.** **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt (the lab's auth-service and asset-model have neither search fix, so on the lab "fcs0102" still finds no alias and a user name alone still finds no user; the frontend sends the same requests).

**Tests.** vitest **2394/2394** in the full run (**300** files; 2292 / 290 before the change, plus CHG-170's follow-up test committed meanwhile). New: `UserManagementConfig.test.tsx` (19, rewritten: list, counts in the dropdowns, `?role=`, pager, panel, own account, delete dialog and its refusal, Add user with Active account, the checks word for word, the role-assignment refusal, Edit sending only the email / the role and status / nothing, own role and status locked), `api/usersApi.test.ts` (5: 409 and 403 words, the 403 fallback, the two requests), `users/userForm.test.ts` (8), `BulkImportModal.test.tsx` (7), `RolesConfig.test.tsx` (11: list order, `?role=`, panel, description commit, Save words and request, All / Clear and Discard, Reset asking first, Delete role from a list, a refusal, the two links, Add custom role), `PermissionCheckbox.test.tsx` (+1), `DataSourcesConfig.test.tsx` (10, rewritten), `DataSourceWizard.test.tsx` (8), `wizard/wizardForm.test.ts` (7), `LoopIngestPanel.test.tsx` (6), `PlantModelConfig.test.tsx` (9), `PlantModelImport.test.tsx` (3), `AliasConfig.test.tsx` (10), `Administration.landing.test.tsx` (15, rewritten). Each new test file was run against the old code first and failed (the wizard: 8/8 failed on the old wizard), except `wizard/wizardForm.test.ts`, which pins the checks and the request moved out of the wizard unchanged. Changed for approved changes only: `pages/cpa/access.test.tsx` (an asset viewer sees Administration), `LoopPanel.test.tsx` (Plant tree ↗ with asset.view alone), `cpa/context.test.ts` and `check-redirects.mjs` (the settings row), `cpaHref.test.ts` (no `adminHref('system')`), `ui/forms/replacements.test.tsx` (the Description label; a router around the role panel's links); removed with its component `SystemSettingsConfig.test.tsx`. lint (max-warnings 0) clean, lint:theme 0 matches (616 files), `tsc --noEmit` clean, build clean, `check-redirects` 0 failures (43 cases, and all 25 rows opened in a browser). Size gate on dist: one new value, select.height = 32 px on users, settings (the old address, now Users) and tag-aliases (the approved 32 px filter row), added to the existing 32 px select entry in `size-exceptions.json`; then 0 differences. Backend: auth-service `npm test` **65/65** (56 before; new `user-search.test.ts` 5, failing 2/5 before the fix for the right reason: a user name found nothing; `user-create-active.test.ts` 4, failing 2/4 before: the unticked account was active and the validation let any value through), `npm run typecheck` and `npm run build` clean (the FakeDb learned the Users page reads and the new INSERT). asset-model `dotnet build` 0 warnings, 0 errors; `tests/asset-model.Tests` `dotnet test` **5/5** (3 failed on the old matching: "fcs0102" and "U1005_CATALYST" found nothing, and the SQL had no lower()). Not run against a database or the lab.

**Browser (dist on :4173, the lab, read-only: every non-GET `/api/` call blocked after login; none was attempted).** 1440 × 900 (captures in `scratchpad/admin-build/after/`): Users with the first user, your own account (Delete disabled, "You cannot delete your own account." under it), another user, Edit on your own account (Role and Active account disabled with the reason), Edit another user, Add user, Delete user dialog (cancelled), Bulk import (File), How to read, a search; Roles with Engineer (22 of 38 on the lab, the full panel), Reset to default (opened, cancelled), Add custom role, How to read, a custom role and Delete role with its list (illustrative: one invented custom role added to the roles GET answer, as the lab has none; cancelled); Data sources with a source, Record details, Edit MODE map, the editor's four tabs, Add data source on Name (no "Name is required"), How to read; Plant model with the strip read on arrival (3 / 8 / 29 → 273 / 1102 → 703 → 243 (241 monitored) → 8), FC10711's panel (Loop Registry →), Add Area, Delete Site (cancelled), Import CSV, How to read; Tag aliases with the pager (8 pages of 100 for 703), All sources 703, "FCS0102" and "fcs0102" (the lab's asset-model is not rebuilt, so the lower case still finds none there), Delete alias (cancelled), Add tag alias, How to read; 1000 px (the user and role panels as drawers); 390 px on every tab (no sideways scroll: 390 / 390); night. Header 88–142, tabs 170–211 with Audit log ↗ after the last tab, filter row 248–280 (32 px). Lab facts on the way: the lab's auth-service has no user-name search (a search for "superadmin" matched the email); no write was attempted (0 blocked requests).

**Deploy note.** Ship `ams-frontend` with `auth-service` and `asset-model`. With the older services the page works and sends the same requests; only the two searches keep their old matching, and an unticked Active account is still created active until auth-service is updated (an older auth-service ignores the field).

## CHG-173 — Audit service: rechain locked and audited (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The Governance page audit (`docs/theme/redesign/samples/governance-steps.html`, "Remove or lock the chain re-hash?") found `POST /api/v1/audit/rechain` (through the gateway also `/api/audit/rechain`) recomputing and overwriting every hash of the audit chain on `admin.audit.view`, the read permission: anyone who could read the trail could make an altered trail verify again. The owner approved "Lock it + audit it" on 11 Nov 2026. Server only.

**Changed** (`src/services/audit-service`; same route, same response `{ total, rehashed, note }`; only the permission changes, plus the new event):
1. **Rechain needs `system.manage`** (`RequireAuthorization("system.manage")`, a policy the shared `TraverseAuth.cs` already builds for every key; that file is unchanged). A caller with only `admin.audit.view` gets **403**, no identity **401**. `POST /api/v1/audit/verify` (a POST, not a GET) and `GET /api/v1/audit` keep `admin.audit.view`, unchanged.
2. **Every rechain is recorded in the chain.** After the rehash, in the same save, the service appends `AUDIT_CHAIN_RECHAINED`: `UserId` = the caller's user name (gateway `X-Auth-Username`, else the subject), `EntityType` `AuditChain`, `EntityId` `audit.immutable_events`, `TimestampUtc` = when, `AfterState = { total, rehashed, actor: { user_id, username }, at }` (`total` = rows recomputed, the record not included). It is hashed under the new chain (its `PreviousHash` is the new tail), so it verifies and shows in the trail (`GET /api/audit?eventType=AUDIT_CHAIN_RECHAINED`). A repeat call is recorded too (rehashed 0).
3. **One transaction under the chain lock.** The rehash and the record run in one transaction holding `pg_advisory_xact_lock(101010)`, the lock the Kafka consumer's append already takes (now one constant, `ImmutableAuditRepository.ChainLockSql`), so no event lands between them; the rechain took no lock before. On any failure the transaction rolls back: no hash rewritten, no record, an error log line naming the caller, and the call answers 500 as before.
4. If a row is dated ahead of the server clock, the record is stamped 1 ms after it so it stays last in the chain's order; `AfterState.at` keeps the real time.
- **Files:** new `Verification/RechainRecord.cs` (the event and `RechainActor`); changed `Program.cs`, `Verification/ChainIntegrityVerifier.cs`, `Persistence/ImmutableAuditRepository.cs` (the lock constant only), `AMS.AuditService.csproj` (`InternalsVisibleTo audit-service.Tests`, no runtime change).

**Gateway:** no change. The four audit routes (`api-audit`, `api-audit-bare`, `api-audit-native`, `api-audit-native-bare`, `src/services/gateway/appsettings.json`) carry `"AuthorizationPolicy": "default"` (signed in, any method) and the gateway forwards every permission in `X-Auth-Permissions`; it neither blocks nor grants by key, so the service check is the authority. **Frontend:** no change; nothing in `src/frontend-ob` or `scripts/` calls rechain.

**Who can rechain now:** holders of `system.manage`. By the seeds that is SuperAdmin (Admin where no SuperAdmin role exists), the same tier that holds `admin.audit.view`, so on seeded roles the change is that a role customised to read the trail can no longer rewrite it, and every call is visible. No X-Service-Key caller: audit-service has no `Auth__ServiceKey` in compose.

**Services updated:** `audit-service`. **Migration:** none (the record is an ordinary row of `audit.immutable_events`). **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** The service had no tests. New `tests/audit-service.Tests` (xUnit, the conventions of `tests/cplm-api.Tests`): the real host on TestServer (`Microsoft.AspNetCore.Mvc.Testing`) with the shared header-trust auth, EF in-memory in place of Postgres, the Kafka consumer removed. **11/11**: rechain with only `admin.audit.view` 403 and the chain unchanged; no identity 401; with `system.manage` 200, the same response keys, exactly one `AUDIT_CHAIN_RECHAINED`, last in the chain, naming the actor; a repeat call recorded with rehashed 0; verify on `admin.audit.view` fails on legacy rows and passes after a rechain, record included; verify still 403 on `system.manage` alone; the record in the trail query; and below HTTP: a failing save writes neither the rehash nor the record, a future-dated row, an empty chain, the actor from the gateway claims. Written first: 5 of the 7 endpoint tests failed on the old code (the other two pin behaviour that must not change). Mutation check: the endpoint back on `admin.audit.view`, no record, the rehash saved before the record, no timestamp guard, or the actor not named fails 1 to 6 tests each. `dotnet build` of the service: 0 errors, only the two warnings already on HEAD (NETSDK1086, NU1903 System.Text.Json 8.0.4). Not run against a database or the lab: the transaction and the advisory lock run only on Postgres (the in-memory provider has neither).

**Rulings (to confirm at review).** The endpoint stays (the owner chose lock and audit, not removal). The record shares the rehash's save and transaction, under the consumer's lock, so a rechain cannot end up unrecorded and an append cannot fork the chain between them. A failed call records nothing (no failure event): it rolls back and is logged with the caller. `UserId` is the user name with `AfterState.actor = { user_id, username }`, as CHG-171 set for governance events. The response stays `{ total, rehashed, note }` (no event id added). **Open, not approved here:** a `system.manage` holder can still re-hash an altered trail; it is now recorded in the chain, but removing the endpoint once no pre-canonical rows remain would close it.

## CHG-174 — CPA owner review: Governance (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/governance-proposal.html` (+ `governance-steps.html`) and answered it on 11 Nov: (1) the layout as drawn: header eyebrow and title (no `?`, no sentence), How to read top right (the page's `?` texts and the approval rules word for word, ControlAuthority in the server's words), Verify audit chain on the Audit trail with its last run in one line under it (the Audit integrity card goes), four tabs in `?tab=` without counts, a user without system.manage sees the trail only; (2) add only a time range, server-side paging through every event (audit-service) and the same access everywhere (system.manage or admin.audit.view); (3) not approved: Export CSV, Full history, filters in the address, before / after values from audit-service, expired approvals shown apart, the rechain endpoint; (4) fix the audit findings that need no new capability. The page serves five jobs: who changed what and when, is the trail intact, what waits for approval or activation, who may do what, which formula produced the verdicts.

**Changed (`/cpm/governance`).**
- **Header and tabs:** System · Governance, no `?` and no sentence; top right How to read and, on the Audit trail tab, Verify audit chain with one line under it ("Not verified in this session." / "Walking the full chain…" / "Last run 11 Nov 14:18 UTC" / "✕ Verify failed · …" / "✕ audit-service not reached · …"). Tabs Audit trail · Approvals · Separation of duties · Change traceability (`?tab=approvals|duties|traceability`; the trail has no parameter), no counts; without system.manage no tab row and the trail whatever the address says. It was one long scroll.
- **How to read** (a dialog for the open tab): Actor, Action, Filters, Audit chain · State, Rules · Marks, When a permission change applies · Why versions are stored. It holds the four `?` texts (the title's sentence went, as drawn) and the approval rules word for word ("Needs cpm.config.approve (by someone other than the author)." · "An approval is bound to the content hash and expires. …" · cplm-api's "a site-wide or objective / test-permission change needs an approver with the ControlAuthority role", stated nowhere before); a test reads the three sources so the words cannot drift.
- **Audit trail:** one 32 px filter row: Find event "Actor, action, entity" (the rows fetched; it also matches the words shown) · User "Exact user name" (the server ignores case now) · All entities (every type the emitters write: 11, was 3) · All events (every event type, grouped by entity, narrowed to the chosen entity; was the types seen in the rows fetched) · the time range (All time / Last 24 hours / Last 7 days / Last 30 days / Custom range with From and To, in the site zone; answer 2). Columns When · UTC "4 Nov 13:04" · Actor (user name / System / Not recorded by name) · Action in words with tone and glyph (✓ ◐ ✕; a bulk activation of 0 loops has no good tone) · Entity by short name ("FIC10503", "20 loops", "EVT-2230", "FIC10302 · v7", a raw id cut to 8 characters) with its type under it. The shared pager pages through every event on the server, 25 a page, "4,825 events" at its end; no pager and no count under "No audit events match". The selected event is in a panel (a drawer below 1280 px), the newest first: the entity type as eyebrow, the action once; Actor (an id-only actor says the id is in Record details), When · UTC with seconds and year, Entity ("… is not in the loop registry." kept), "Before and after values: Not available" (kept); one flat ↗ link where one exists and the user may open it (a loop in the registry → Loop Registry; a bundle → Gate Configuration on Approval / Shadow / Properties as the step needs; a deployment → its bundle's Deployments tab; a role → Administration › Roles for rbac.manage; a user → Administration › Users for admin.users.edit; an HMI display: none in the CPA build, the designer is outside the slice); Record details (Event · Actor · Entity · Chain, each ⧉; the hash shows 12 characters and copies whole).
- **Approvals:** its own tab "Waiting for approval or activation": Bundle ("FIC10301 · v2", "Loop · v2" under it, the site where sites differ, ◆ State boundary when not Policy) · State in words (◐ Validated / ◐ Shadow evaluated / ◐ Approved / ✕ Activation failed / ✕ Partially acknowledged) · Author · Updated · UTC; the selected bundle in a panel (Site, Scope, Change class, Author, Updated · UTC, Waits for; FIC10301 ↗; Record details; Open approval → or Open deployments → landing on that Gate Configuration tab; Open → landed on Properties). Read from the summary projection (it read every bundle in full, about 188 KB for hdpe's 8). Without cpm.config.read: "The approval queue needs the cpm.config.read permission" (each site answered 403 and the raw message showed). The same states, every site the user sees, newest update first, the two empty sentences word for word.
- **Separation of duties:** its own tab, full width, every role in view, the permission column kept in place when the matrix scrolls; cpm.config.draft, cpm.config.approve, cpm.config.activate and admin.users.edit added; one description per permission, the catalog's words as Administration › Roles reads them (`GET /api/auth/permissions`, rbac.manage, as the matrix); "5 role(s) · live" and the route-guard sentence went.
- **Change traceability:** its own tab: Calculation engine, Dynamics profile, Threshold profiles in use ("—" while the loops are not read); Build details (a dialog: cplm-api build; engine builds observed, the commit cut to 12 characters with "-dirty"); a failed read says so with the service's words and Retry (it showed "v— · —"). Registered loops went (the top bar shows it).
- **Access (answer 2):** Governance opens with system.manage or admin.audit.view in the sidebar (`navItems.ts`), the route (`AppRoutes.tsx`) and the palette and CPA menu (`destinations.ts`, new `GOVERNANCE_PERMISSIONS`); they disagreed (the sidebar system.manage only; the route and palette any administration key). The other tabs still need system.manage; no server check changed.
- **Fixes on the way (answer 4):** the user filter ignores case (server); dates in the redesigned style everywhere on the page (list, panel, Verify, Approvals); a rollback reads "Rollback scheduled" naming its bundle (and an activation "Activation scheduled") when the page can read the deployment list (cpm.config.read; on the lab FIC10302 v4 / v6 read as rollbacks), else "Deployment scheduled" with the id; "VERIFY FAILED" is "✕ Verify failed", a request that never reached the service says "audit-service could not be reached, so the chain was not checked." (it read as a 500), "A 500 here means …" only on a 500, the not-served sentence once; the wrong texts (filters text without Entity, "The trail records logins", "emit here from now on", "The enforcement points below are route guards in this build.", "(A13)", "5 role(s) · live", "Registered loops", the two words for no actor, raw codes and lower-case headings in the queue, action words repeating the entity code); the approvals queue reads summaries; the duties matrix fits and keeps its first column.
- **Behaviour kept:** Verify sends the same request (`POST /api/audit/verify`, no body) on the same permission (admin.audit.view, "Needs the admin.audit.view permission"), only on a click, once; the button then reopens the answer and Run again asks again; the trail polls every 30 s, 25 rows a page, back to page 1 on a new filter; Entity, User and Event type ask the server; the 403 and unreachable states and their words; approving, activating and rolling back stay on Gate Configuration; the RBAC empty and error states.
- **Files:** frontend `components/Cpm/CpmGovernance.tsx` (shell, tabs), `governance/AuditTrail.tsx`, `VerifyDialog.tsx`, `ChangeTraceability.tsx` rewritten; new `governance/auditCatalog.ts`, `auditTime.ts`, `auditLinks.ts`, `useAuditTrail.ts`, `useConfigNames.ts`, `AuditFilters.tsx`, `AuditEventPanel.tsx`, `AuditRecordDialog.tsx`, `RecordDialog.tsx`, `ApprovalsTab.tsx`, `ApprovalPanel.tsx`, `DutiesTab.tsx`, `GovernanceHowToRead.tsx`; removed `governance/AuditEventDialog.tsx` (+ test), `governance/auditLabels.ts`, `config/ConfigApprovalQueue.tsx` (only Governance used it); `api/auditApi.ts` (`offset`, `AuditPage`), `hooks/useAudit.ts` (the page on screen stays while the next is read), `api/cpm/capabilities.ts` (`shortIdentity` keeps "-dirty"), `cpa/destinations.ts`, `components/nav/navItems.ts`, `app/AppRoutes.tsx`, `cpa/redirects.ts` (comment only), `styles/cpm-audit.css`. No file on the T9 list changed. Backend `src/services/audit-service/Program.cs`; tests `tests/audit-service.Tests/AuditQueryEndpointTests.cs` (new), `AuditServiceFactory.cs` (`SeedAsync`). Docs `docs/theme/redesign/text-changes.md`, `baseline/size-exceptions.json` (governance on the 32 px select entry), `baseline/moved-controls.json` (the permission-row names).

**Rulings (to confirm at review).** Find stays in the browser over the rows fetched, now the page shown ("What stays exactly": Find searches the rows fetched; a server search is not in the approved additions); How to read says so. Paging is `offset` with the answer echoing it (not a cursor), 25 a page as before; the client tells an older service by the missing `offset` and falls back to today's read. The case-insensitive user match changes `userId` on the server rather than adding a parameter: today's callers still find their exact names, and an older service keeps filtering exactly instead of ignoring an unknown parameter; no other caller of the endpoint exists in the repo. The time range is the sample's dropdown with the question's spans (24 hours, 7 days, 30 days) plus Custom range showing From and To (the owner's "from/to"), days in the site zone, `to` up to the day's last millisecond; a span counts back from when it was chosen. Event type is grouped by entity and narrowed to the chosen entity; choosing an entity that does not own the chosen event clears it. Entity also offers Audit chain (CHG-173's AUDIT_CHAIN_RECHAINED), beyond the sample's ten. Tones: ✓ activated, acknowledged, approved, verified (Data source activated too); ◐ shelved and shelf updated; ✕ deleted and rejected (CONFIG_REJECTED), so How to read says "Deleted or rejected.". A bulk row reads "20 loops" under the plural type "CPM loops" (as drawn); a bulk activation of 0 loops has no tone. One flat ↗ link and no exit button in the foot (the sample drew both; the owner listed the link, and each fact once); a link shows only when the user may open its target (role: rbac.manage, user: admin.users.edit, bundle and deployment: cpm.config.read); a user opens Administration › Users, which has no user in its address (adding one is not approved); an HMI display has none in the CPA build (the designer routes are off in the slice). Bundle and deployment names come from the bundle summaries and the deployment list (plain reads, never `GET deployments/{id}`, which advances a deployment), only with cpm.config.read and while such rows are on screen; data sources, displays and users are not looked up (the page does not read those lists) and show their id cut to 8 characters. An empty or "unknown" actor also reads Not recorded by name (one wording for no name); "system" and "traverse-service" read System; `audit.immutable_events` reads Whole chain. Approvals: Updated · UTC kept in the panel (drawn) beside the owner's listed fields; FIC10301 ↗ opens Loop Registry; Diff & impact ↗ / Shadow ↗ and the ControlAuthority box in the panel (dashed in the sample) not built, not in the approved additions; the card is titled "Waiting for approval or activation" (the sample's list name); without cpm.config.read a new empty state says what is needed. Separation of duties adds the sample's three cpm.config keys (draft, approve, activate) and admin.users.edit; read, validate, shadow and rollback were not drawn and are not added; descriptions come from `GET /api/auth/permissions` (the Roles page's source), and without that answer a key shows alone. Threshold profiles in use reads "—" while the loops are not read (it said "defaults only" on a failed read). Record details shows the hash's first 12 characters and copies it whole, as drawn; Recorded at is the timestamp as recorded. The line under Verify is hidden without admin.audit.view (the disabled reason says why); "A 500 here means …" shows on a 500 only. Tabs push history (Back returns); the trail has no `?tab`. The old `/cpm/system` address still lands on Governance; a role that cannot open it meets the route's refusal. Below 600 px each list row stacks in two lines (When · Actor, then Action · Entity), headings kept for screen readers: four columns did not fit 390 px. The page on screen stays while the next page is read.

**Not fixed, reported.** Before and after values are not served (answer 3), so "Data source tested" cannot say whether the test passed, a user change cannot show its fields, and a rollback reads as one only for cpm.config.read holders. An expired approval still reads Approved (needs cplm-api, later per answer 3). Bulk loop events do not record which loops (the emitter records counts only). No emitter sets a correlation id: the row stays in Record details and reads Not recorded. Four eyes is author against approver by user name, invisible in a role matrix; How to read states "by someone other than the author". Dates read "25 Sept" in current Chrome (en-GB ICU) where the sample draws "25 Sep": the shared formatter, as CHG-172 reported. Find does not match the rollback or bundle names looked up from the configuration lists (it matches the event's own words and codes). Found on the way, not changed: verification loads the whole table into memory (`ChainIntegrityVerifier.cs`); the queue reads every site the user sees, test sites included on the lab.

**Needs a control engineer's review:** ControlAuthority stays open: cplm-api refuses a SITE bundle, or one that edits G3.objective_type or G14.allowed_evidence_types, unless the approver holds a role named ControlAuthority (`ConfigStore.cs:224-225`); no seeded role has that name and a user has one role, so today no site-wide bundle can be approved. How to read now states the rule in the server's words; creating the role or making it a permission is the control engineer's decision (backend).

**Services updated: `ams-frontend`, `audit-service`.**
- `audit-service` `GET /api/v1/audit` (through the gateway `/api/audit`): new optional `offset` (rows to skip, newest first; default 0, a negative value reads as 0); the answer gains `offset` (the rows skipped), so a client can tell the service pages; events at the same instant keep one order (event id, descending), so pages never overlap; `userId` matches the whole user name ignoring case ("Superadmin" finds superadmin; it was exact and case-sensitive). Every other parameter (`entityType`, `entityId`, `eventType`, `from`, `to`, `take` default 100, capped at 500) and field (`total`, `count`, `events` with the same eight fields) unchanged; the read keeps admin.audit.view. The case-insensitive match compares `lower(user_id)`, which the `user_id` index does not serve: a scan of the filtered rows, fine at thousands of rows; an index on `lower(user_id)` would serve it if the trail grows large (not added: no migration in this change).

**No migration, no config change.** **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt (the lab's audit-service has neither `offset` nor the case-insensitive match, and its auth-service does not have CHG-171).

**Tests.** vitest **2457/2457** in the full run (**307** files; 2394 / 300 at CHG-172). New: `governance/auditCatalog.test.ts` (10: every entity and event type the emitters write, the words, tones, bulk 0, deployment kind, actor, short names), `auditTime.test.ts` (5), `api/auditApi.test.ts` (4: today's request unchanged, `offset` and the range sent, the Verify POST unchanged), `AuditEventPanel.test.tsx` (9, replacing `AuditEventDialog.test.tsx` with its loop and copy rules), `ApprovalsTab.test.tsx` (8), `DutiesTab.test.tsx` (6), `ChangeTraceability.test.tsx` (5), `cpa/governanceAccess.test.ts` (4: one rule in the sidebar, the route and the palette); rewritten `AuditTrail.test.tsx` (20: columns in words, panel, Record details, links, every filter type, case, range, Find, no match, server paging, the older-service fallback, no permission), `VerifyDialog.test.tsx` (7), `CpmGovernance.test.tsx` (12: header, How to read and the rules word for word against `lifecycle.ts`, `ApprovalTab.tsx` and cplm-api's `ConfigStore.cs`, tabs and `?tab=`, the auditor view, Verify unchanged, the disabled reason), `styles/cpmAuditOpen.test.ts` (3, was 1: the class now only on the trail's dates, the page imports the stylesheet, the sticky permission column); `api/cpm/capabilities.test.ts` +1 (the dirty commit). Changed for the approved access rule only: `pages/cpa/access.test.tsx` (a role manager or an ingestion viewer no longer sees Governance). Written first and run against the old code: `AuditTrail` 18 of 20 failed, `CpmGovernance` 10 of 12, `VerifyDialog` 5 of 7, `ChangeTraceability` 5 of 5, `auditApi` 2 of 4, `governanceAccess` 4 of 4, the dirty commit 1 of 1; `ApprovalsTab` and `DutiesTab` failed on the missing module; the catalog, time and panel tests were written with their modules. lint (max-warnings 0) clean, lint:theme 0 matches (626 files), `tsc --noEmit` clean, build clean, `check-redirects` 0 failures (43 cases). Size gate on dist: one new value, select.height = 32 px on governance (the approved filter row), added to the existing 32 px select entry in `size-exceptions.json`; then 0 differences. Controls gate: every Governance baseline control has a place (the three old `?` labels in the text-changes rows; the six permission-row names, whose descriptions changed, by one pattern in `moved-controls.json`); it lists four names on other pages, "fit to data" (overview, explorer, investigation) and "replay cursor position" (replay): those controls render only when the historian returns samples for the loop, their files (`SignalTrend.tsx`, `ReplayChart.tsx`) are unchanged by this work, so they reflect the lab's data at the time of the run (not investigated further). Backend: `dotnet build` audit-service 0 errors, only the two warnings already on HEAD (NETSDK1086, NU1903 System.Text.Json 8.0.4); `dotnet test tests/audit-service.Tests` **22/22** (11 before; new `AuditQueryEndpointTests` 11: today's parameters and fields, `offset` echoed, every event paged without gaps or repeats, the second page, past the end, a negative offset, equal timestamps, the user filter ignoring case and still whole, filters + range + offset with the filtered total, the 500 cap, the permission kept; 8 failed on the old endpoint, 3 pin behaviour that must not change). Not run against Postgres or the lab: `lower()` and the event-id tie-break run on EF in-memory only.

**Browser (dist on :4173, the lab, read-only: every non-GET `/api/` call blocked after login).** 1440 × 900 (captures in `scratchpad/governance-build/final/`, the paging set in `scratchpad/governance-build/paging/`): the trail on the lab with the newest event selected (the 4 Nov role reset recorded by user id: Not recorded by name, the id in Record details; header 88–150, tabs 166–207, filter row 244–276 = 32 px, first row 320–372, panel 227–602); a deployment, a bundle event, a loop, a display and a data-source event in the panel; Record details; Last 7 days and a custom day; user "superadmin" and "Superadmin"; Find "zzz" (no match, no pager, no count); How to read on the trail and on Approvals; Verify with its POST blocked (✕ Verify failed · audit-service could not be reached …, and "✕ audit-service not reached · 17:53 UTC" under the button; the app's own "Cannot reach the API" banner shows, as before); Approvals on the lab (nothing waiting) and with two hdpe states changed in the browser (FIC10302 · v4 ◐ Approved → Open deployments →, FIC10301 · v1 ◐ Validated); Separation of duties (five roles, ten rows in view); Change traceability and Build details (commit 072bb0de656c-dirty); night (trail, duties); 1000 px (the panel as a drawer; the matrix scrolled sideways with the permission column in place); 390 px on all four tabs (no sideways scroll: 390 / 390; the list rows in two lines). Simulated in the browser, nothing sent: the new audit-service answer in a fresh session (Page 1 / 2 / 193 of 4,825, "4,825 events", `offset` 0, 25 and 4800 answered from the real newest 500) and its case-insensitive user match ("Superadmin" → the 55 superadmin events). Lab facts: on the real reads the deployment list names the rollbacks (FIC10302 v4 and v6 read "Rollback scheduled", their activations "Activation scheduled", the verifications "✓ Active (verified)" by System); calculations and capabilities answered 200; the one blocked request was the Verify POST; no other non-GET request was attempted.

**Deploy note.** Ship `ams-frontend` and `audit-service` together. With the older audit-service the page degrades: the first page's answer has no `offset`, so the trail reads the newest 200 and pages them in the browser with "Newest 200 of 4,825" at the pager's end (as before), and the user filter stays exact and case-sensitive. A newer audit-service with an older frontend is unaffected (additive parameter and field).

## CHG-175 — CPA owner review: Trend (2026-11-11, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/trend-proposal.html` (+ `trend-steps.html`) and answered it on 11 Nov: (1) the layout as drawn, the Historical CHG-159 pattern: one band card, one head row over the chart, a foot strip; (2) the fixes found in the audit (one zone, › never into the future, the vanishing tooltip, the run colour on "No new samples", "Loop not found" once, "Select a loop" on the empty page, the cut date digit, one time format); (3) the chart-reading fixes (dates on the axis, a broken line where nothing was stored, 24h / 7d); (4) four additions (Signals ▾, Historical ↗, ‹ › on a fixed period, the address following the screen); (5) not approved: units on the pens or axes, any export, renaming pens or changing how `?tags=` links behave. On 12 Nov the owner added: a loop pen whose binding the resolver only derived from its path (provenance "fallback") reads as not read. The trend itself keeps its design: chart, pens, `--signal-*` colours, SP dashed, the axis rule, slider, zoom area / undo / reset, cursor and legend behaviour.

**Changed (`/trend`).**
- **Band (a card, 32 px controls, `.cpm-compact`):** the loop field (CHG-160, unchanged) · the range drop-down named by its options, 15m · 1h · 8h · 24h · 7d · Custom (was five time-bar buttons with 1d / 1w; old `range=1d` / `range=1w` links still open 24h / 7d) · the stepper "‹ 6 Nov 10:45 → 22:45 ›" (half a period per step as before, for live, paused and fixed periods; › stops at now and is disabled when the period ends now) · Pause / Resume (disabled once stepped away from now, absent on Custom) · Now (back to the live range; "Live ›" and the time bar's Now went) · at the far end Loop Explorer ↗ (outlined) and Historical ↗ (flat; Historical on the same loop and period), only for a loop the registry knows. Custom, or a click on the dates, opens From · To · Apply inside the band under the row (site zone; the two error lines unchanged; the fields no longer cut their first digit). Without analytics.view the same card without the loop field.
- **Head row:** the legend exactly as before (value at the cursor, a click hides, × removes), Signals ▾ (PV, SP, OP, VP with their swatch, ticked while drawn; ticking brings a removed pen back by writing the same `roles=` the × writes; a role not mapped reads "unmapped", VP as Historical's chip, and cannot be ticked; not offered for tags from a link), Zoom area · Undo · Reset at the right end, live and fixed (the two clocks went).
- **Foot strip:** "● Live" (success tone) / "◐ No new samples" (caution tone; it was green capitals in the run colour) / "‖ Paused" / "○ Fixed period" (HISTORICAL and PINNED WINDOW both), "· times in UTC" (the site zone's short name) once; at the right "Zoomed · Reset to follow live" and "◐ OP not read · the values shown may be incomplete" (several roles listed once).
- **What the chart says with no pens:** "Select a loop" where the plot would be (no empty axes, slider or time bar); a loop not in the registry: the band's line only ("Loop not found" in the chart went); "KDEMO_EFF has no signal tags mapped." once; without analytics.view and no tags "No tags selected".
- **Times:** every time on the page in the site zone (`siteZone()`): the band, the axis, the cursor; ticks without seconds ("11:00", seconds only under ten minutes on screen), "5 Nov" where a day starts (a 7 d window read "00:00:00" seven times); the cursor's time "6 Nov 20:32" (was "2026-11-06 20:32:41" in the browser zone).
- **Address:** a range choice and Now write `?range=`; a step and Custom write `?from=` / `?to=` (pushed, so Back / Forward reopen what was drawn); a `?range=` link opened while on Trend applies at once.
- **Loop pens: a fallback binding reads as not read** (owner, 12 Nov): a pen built from a registry loop whose binding the resolver answers with provenance "fallback" (derived from the path string, never where loop signals live) or `resolved: false` asks the historian nothing and keeps its live tail off; the legend keeps the pen ("--"), the foot names it. Pens from `?tags=` links and the Designer's pens keep today's behaviour. On 11 Nov the lab answered FIC10401's PV this way (`root.hdpe.section_600…fic10401.pv`, SP and OP from the asset model, `root.hdpev2.cpm.FIC10401.*`); on 12 Nov it answered all three from the asset model, so the not-read state was captured by answering "fallback" in the browser.

**Shared chart engine (`TrendCore`), also used by the Designer's trend dialog and canvas trend symbol.** The option keeps its identity until its inputs change, so a cursor move no longer re-applies it (`notMerge` cleared the tooltip ~30 ms after the pointer stopped); after a live tick re-draws the chart the tooltip is shown again where the pointer rests; every time in one zone (the page's site zone; the Designer keeps its display zone, "local" = the browser's), ticks placed on UTC unless the zone is the browser's; ticks and the cursor time follow the span on screen; a tick label that would overlap its neighbour is left out (`hideOverlap`, as on Evidence Replay; the labels ran together at 390 px); the line breaks where an interval exceeds five times the series' own sample period (the median interval; one or two missed samples stay joined); a driven live window holds still while a zoom rectangle is drawn; the history read and live tail moved to `useTrendHistory` (unchanged reads). The Designer's dialog and symbol keep their time bar (15m 1h 8h 1d 1w, the clocks, LIVE / PAUSED / HISTORICAL) and their failed-pen line; no layout change there.

**Files.** Frontend (`src/frontend-ob/src/`): `components/Designer/TrendPage.tsx` (rewritten), `TrendCore.tsx`, `Designer.css` (the old head's rules went), `trend/trendOption.ts`, `trend/trendSupport.ts` (`needsModelBinding`, `unread`; the unused `AXIS_OPTS` went), `trend/loopPens.ts`, `cpa/siteTime.ts` (`zoneAxisTick`; `siteAxisTick` unchanged in behaviour), `styles/cpm-trend.css`; new `trend/useTrendPeriod.ts`, `TrendPeriodBar.tsx`, `SignalsMenu.tsx`, `TrendFoot.tsx`, `trendWindow.ts`, `trendTime.ts`, `trendGaps.ts`, `useTrendHistory.ts`, `useStickyTip.ts`. No file on the T9 list changed. Docs: `docs/theme/redesign/text-changes.md`, `baseline/size-exceptions.json` (trend on the 32 px button and select entries).

**Rulings (to confirm at review).** The page owns the period and drives the engine with a controlled window (2 s tick while live, as the engine's own tick); Pause is not written to the address (only range, from, to are named in answer 4). A step writes `from` / `to` and drops `range`; the drop-down then names the span when it equals a range (a stepped 7 d still reads "7d", Pause shown disabled as the time bar had it) and reads Custom otherwise (Pause absent); Now returns to live on that span, else on the last `range`, else 15m. › on a fixed period clamps the end to now and keeps the span; "ends now" means within a minute. Every period change (range, step, Custom, Now) resets the zoom; Pause and Resume keep it. The Custom row is Historical's markup (FROM / TO labels above 206 px fields), placed under the band row so the two links stay on it (the sample drew a divider line above it, Historical has none). Signals ▾ uses the "More ▾" trigger pattern (ghost control with the chevron) and sits right of the legend before the zoom tools, as drawn; unticking a role there removes the pen like ×. Loop Explorer ↗ and Historical ↗ need the loop in the registry (Open loop ↗ showed for any `?loop=`); with a tags link and a registry loop they open that loop, as Open loop did (tag-link behaviour unchanged). Historical ↗ on a live range carries the period on screen at the click. The cursor time carries seconds only where the ticks do (under ten minutes on screen). The gap threshold is 5 × the median interval of the samples drawn (stated in `trendGaps.ts`, tested). Ticks go on UTC's round hours unless the chart's zone is the browser's (`useUTC`), so a UTC site gets "5 Nov" at its midnight in any browser zone. The Designer keeps "1d / 1w" in its time bar (its display time bar says 1d too; renaming one of the two would split the Designer). "No tags selected" (old words) where the plot would be for a user without analytics.view, so that page has no empty frame either. A fallback binding is checked only when the batch answer has arrived; a failed batch read leaves the pens empty, as before; "not read" uses the foot line the owner named, and the legend keeps the pen at "--". On a narrow chart an overlapping tick label is left out (`hideOverlap`): not in the approved list, but the new tick words ran together at 390 px; it is the app's own rule on Evidence Replay and changes nothing at 1000 px and up.

**Not built (answer 5) / reported.** Units on the pens and axes, the kg/h and % chips, export: not built. Tag links (`?tags=`, the Designer's "Open in full page ↗"): unchanged; finding kept: a `?loop=…&tags=…` link draws other loops' tags while the band shows the loop and its links open that loop, and the same tag is coloured by role as a loop pen and by palette as a tag pen. The menu still calls the page "Any tags on one chart" (`destinations.ts`, not in the approved list). Found on the way, not changed: the datetime-local fields follow the browser's locale (12-hour "AM/PM" in an en-US browser), as on Historical; the lab's live feed stopped on 7 Nov, so "● Live" and the MQTT tail were not seen on the lab.

**Tests.** vitest **2530/2530** in the full run (**313** files; 2457 / 307 at CHG-174). New: `Designer/TrendCore.test.tsx` (12: the option keeps its identity while the cursor moves, the tooltip shown again after a re-draw and not after the pointer left, the zone given vs the display zone, the frame's head row and foot, a failed pen in the foot, the empty text, the zoom reset key, the held live window, a fallback loop pen not read while an asset-model pen and a tag pen read, the Designer's time bar and failed-pen line kept), `trend/TrendFoot.test.tsx` (5), `trendGaps.test.ts` (7, incl. the 7 d case), `trendOption.test.ts` (11), `trendTime.test.ts` (10), `trendWindow.test.ts` (13); `TrendPage.test.tsx` rewritten (32, was 18); `loopPens.test.ts` +1. Written first and run against the old code: `TrendPage` 22 of 31 failed (the 9 passing pin kept behaviour), `TrendCore` 8 of 10 (the zone test passed by coincidence, this machine's zone being Asia/Dubai; the Designer pin passed), `trendOption` 7 of 10, the fallback tests 2 of 3 (the tag-pen pin passed), `hideOverlap` 1 of 1; `trendWindow`, `trendGaps`, `trendTime` and `TrendFoot` failed on the missing module. lint (max-warnings 0) clean, lint:theme 0 matches (635 files), `tsc --noEmit` clean, build clean, `check-redirects` 0 failures (43 cases). Size gate on dist: two values, button.height and select.height = 32 px on trend (the approved 32 px band), added to the existing 32 px entries in `size-exceptions.json`; then 0 differences. Controls gate: every Trend baseline control has a place (Apply window, ◀, ⏸, ▶▶ and the range words in the text-changes rows; Zoom area, Undo, Reset and Now still on the page); it lists four names on other pages, "fit to data" (overview, explorer, investigation) and "replay cursor position" (replay), as CHG-174 reported (lab data; files unchanged).

**Browser (dist on :4173, the lab, read-only: every non-GET `/api/` call aborted after login; the batch binding resolve answered in the browser from one `GET /api/bindings/resolve` per path).** 1440 × 900 (captures in `scratchpad/trend-build/final/`): empty ("Select a loop", head row with the zoom tools, no foot); FIC10401 live 15m ("◐ No new samples · times in UTC", › disabled); 6 Nov 10:45 → 22:45 fixed (the band "6 Nov 10:45 → 22:45" as Historical's "06 Nov, 10:45 → 06 Nov, 22:45"; ticks 11:00 … 22:00; 1,168 points per pen; "○ Fixed period"); the cursor tooltip "6 Nov 17:10 PV 77.91 SP 77.78 OP 33.50" shown at 30 ms, 630 ms and 2.6 s with the pointer still; Custom row (fields 206 px for 204 px of text); ‹ writing `from=2026-11-06T04:45…&to=…16:45`; SP removed, Signals ▾ open (PV ☑ SP ☐ OP ☑ VP unmapped), SP ticked back (`roles=PV,SP,OP`); 7d (ticks 5 Nov … 11 Nov, one break per pen at 5 Nov ~19:30 between the 5 Nov 08:00 and 6 Nov 07:30 blocks); 7d paused ("‖ Paused"); Historical ↗ landing on `/cpm/historical?loop=FIC10401&from=2026-11-06T10:45:00.000Z&to=2026-11-06T22:45:00.000Z`; FIC99999 (the band's line only, no exits); KDEMO_EFF ("KDEMO_EFF has no signal tags mapped." once); OP history aborted in the browser ("◐ OP not read · …"); FIC10302 four pens; night; 1000 px and 390 px, fixed and Custom (no sideways scroll: 1000 / 1000, 390 / 390). Fallback: the lab answered FIC10401's PV, SP and OP from the asset model on 12 Nov; with PV answered "fallback" in the browser the PV history was not asked (2 reads, SP and OP), the legend kept "PV --", the foot read "◐ PV not read · the values shown may be incomplete"; the same answer on a `?tags=` link still read the series. Designer (the routes are off in the CPA build): the real `TrendDialog` and canvas `TrendChart` mounted on the worktree's dev server with the token of a :4173 login (login through the dev proxy answers 500): the dialog's time bar unchanged ("15m 1h 8h 1d 1w ◀ ⏸ ▶▶ Now … LIVE"), 1w with one break per pen, the tooltip and cross label "7 Nov 08:06" (its display zone, the browser's), still shown after 2 s; the symbol following a 6 Nov display window, 1,098 points per pen, ticks "15:00 … 7 Nov". Requests blocked: token-refresh POSTs only.

**Services updated: `ams-frontend`.**

**No migration, no config change.** **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt.

## CHG-176 — HMI displays flag fallback bindings (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** The binding resolver answers `provenance: "fallback"` when the asset model is slow, down or does not know a path; the binding is then derived from the path string and still says `resolved: true`. The derivation follows the asset model's naming rules, so most tags land right, but it cannot see per-asset overrides, and CPLM loop signals never live at the derived address (FIC10401's PV: derived `root.hdpe.section_600…fic10401.pv`, real `root.hdpev2.cpm.FIC10401.pv`). Every Designer display trusted `resolved` only: `useBindingResolver` dropped `provenance`. CHG-175 already stopped the CPA Trend page's loop pens reading a fallback. Owner's decision, 12 Nov, "Value marked Uncertain": (1) a fallback value is still shown, its NE107 quality at best Uncertain (Bad, Out of service, Maintenance stay); (2) a fallback on a registered loop's signal is not read: Uncertain, no value; (3) the loop registry is read only once a fallback appears, through the shared `['cpm','loops']` query; a failed read falls back to (1), quietly; (4) bindings from the asset model are unchanged everywhere; (5) a short reason once in the value's tooltip, no banner, no new layout, sizes kept.

**Changed (frontend only).**
- **Binding hook:** `useBindingResolver` now returns `provenance` and `trust`: `asset-model` (as before), `fallback` (read, Uncertain) or `loop-unread` (no MQTT subscription, no snapshot, no value). The batch-resolving components use `useBatchBindingTrust` (per path, aligned with the batch). Rules in `utils/bindingTrust.ts` (pure); the quality under a trust is `qualityWithTrust` in `utils/quality.ts` (Good or none → Uncertain; worse kept; reason attached).
- **Loop registry, lazily:** `useLoopSignalLookup` creates its query observer only while a fallback is present (no observer, no request, no cache entry otherwise), on the definition `useCpmLoops` now shares (`cpmLoopsQuery` in `hooks/useCpm.ts`: same key, read, 30 s staleness). Every value of every loop's `tags` map counts (PV, SP, OP, MODE, VP …), compared trimmed and case-blind. While the registry has not answered, a fallback is not read. No `analytics.view` → no read (it would be refused) → rule (1). The read carries `meta.quietOnError`; the app's QueryCache error handler (`App.tsx`) now skips such reads (no console line, no API-health report).
- **How each component shows Uncertain (the existing NE107 badge, glyph ? on `--ams-caut`, label and NE107 category in its tooltip, + the reason):** value symbols (readouts, gauges, OBC and custom SVG symbols): the symbol's corner badge, worst over all its bound slots; the badge now always shows when a reason is present (Maintenance / Out of service are otherwise opt-in). Bar chart, sparkline, pie, XY plot, value table, custom symbols, the canvas trend: they resolve their own bindings and report the least trusted one to the symbol (`trustReport.ts`), so the same corner badge shows it; the per-value tooltip gets the reason (bar title, sparkline title, pie slice title, trend legend entry; the value table's value cell, the comparison table's cell, the time-series table's column head get a tooltip only when not trusted). Time-series and comparison tables (drawn without the wrapper): the same badge beside them, only while a binding is not trusted. Ad-hoc trend dialog (no symbol): the badge after the pen's legend value. A loop signal's fallback shows as an unavailable value does today ({tag} placeholder, "--", empty bar/slice, no sparkline/XY points, CHG-175's "not read" for a trend pen: no history, no live tail, named in the Designer's failed-pen line); its derived history is not asked either (table summaries, time-series table, trend).
- **Moved, look unchanged:** `SymbolFxWrap` and its badge moved from `SymbolRenderer.tsx` (1,048 → 1,018 lines) to `SymbolFxWrap.tsx`; the badge's dead colour fallbacks (`#535353`, `#1f1f1f`) went (`openbridge-bridge.css` always defines both tokens).
- **CPA Trend page:** unchanged. `TrendCore` flags fallback only with `flagFallback` (the Designer's `TrendChart` and `TrendDialog`); tag pens from `?tags=` links read a fallback as before.

**Files.** Frontend (`src/frontend-ob/src/`): `hooks/useBindingResolver.ts`, `hooks/useCpm.ts`, `utils/quality.ts`, `App.tsx`, `components/Designer/SymbolRenderer.tsx`, `BarChart.tsx`, `Sparkline.tsx`, `PieChart.tsx`, `XYPlot.tsx`, `TableSymbol.tsx`, `TimeSeriesTable.tsx`, `AssetComparisonTable.tsx`, `CustomSymbolInstance.tsx`, `TrendCore.tsx` (423 lines), `TrendChart.tsx`, `TrendDialog.tsx`, `trend/TrendLegend.tsx`, `trend/trendSupport.ts`; new `utils/bindingTrust.ts`, `hooks/useBindingTrust.ts`, `components/Designer/SymbolFxWrap.tsx`, `components/Designer/trustReport.ts`, test data `components/Designer/trustFixtures.ts`. No file on the T9 list changed; no token or class added.

**Rulings (to confirm at review).** A fallback with no value yet already shows Uncertain (the binding itself is unconfirmed; without it a wrong derived path would leave a bare placeholder with no hint). A symbol shows one badge: the worst over all its values' bindings, with the worst reason (loop signal over fallback); the per-value tooltips say which value. The badge goes on the nearest owner of the value: the symbol's corner on a display, the legend entry in the ad-hoc dialog (no symbol there); a tooltip was added only where a value had none and only while it is not trusted. Until the loop registry answers, a fallback is treated as a loop signal (not read) — a loop value is never shown wrong, even briefly. Without `analytics.view` the registry is not asked and rule (1) applies (operators without that key see a loop signal's derived value, Uncertain — the owner's failure rule; see "Reported"). Registry and display paths compared trimmed and case-blind (a near miss must not unhide a loop signal). The trust code lives outside the CPA Trend page's import graph where it touches the NE107 colour table (lint:theme T5: `utils/quality.ts` names `--ams-crit`), hence `utils/bindingTrust.ts` without the quality import and the dialog passing its own badge to `TrendCore` (`penMark`). The two reasons are tooltips, not CPA page text: `docs/theme/redesign/text-changes.md` not changed.

**Reported, not changed.** (a) An operator without `analytics.view` cannot read the loop registry (`GET /api/v1/cpm/loops` requires it), so for them a loop signal's fallback shows its derived value, Uncertain; if that matters, the registry's signal list needs a read the display role has (backend, not in this change). (b) Pre-existing: on a display's first open the per-slot `GET /api/bindings/resolve` and the batch `POST …/resolve/batch` (H10) both go out — priming starts after the symbols mount (`usePrimeBindings` initial state); left as is (normal-operation requests unchanged by rule). (c) The frontend type `history.iotDbPath` in `useBindingResolver` does not match the resolver's `ioTDbPath` (components read the right name); untouched.

**Tests.** vitest **2567/2567** in the full run (**320** files; 2530 / 313 at CHG-175). New: `utils/bindingTrust.test.ts` (11: trust per provenance and registry state, case-blind match, every tag role, worst-of, Good → Uncertain, worse kept, the owner's words), `hooks/useBindingResolver.test.tsx` (5: provenance carried; asset-model reads as before with no registry read; fallback tag read with one registry read; loop signal: no subscription, no value; registry failure → read, query marked quiet; no `analytics.view` → no read), `Designer/SymbolRenderer.trust.test.tsx` (5), `BarChart.trust.test.tsx` (6, bar chart + sparkline), `TableSymbol.trust.test.tsx` (4, value table incl. summaries + time-series table), `DisplayViewer.trust.test.tsx` (2: the exact request list of a normal display, captured on the old code; fallback batch → badge, no value for the loop signal, its derived topic never subscribed, one registry read after the batch), `TrendCore.trust.test.tsx` (4: dialog, canvas symbol with one badge, Trend page tag pens unchanged). Written first and run against the old code: hook 5 of 5 failed, SymbolRenderer 4 of 5 (the asset-model pin passed), the four component files 10 of 16 (the six asset-model / Trend-page pins passed), `bindingTrust` on the missing module. lint (max-warnings 0) clean, lint:theme 0 matches (638 live files), `tsc --noEmit` clean, build clean, `check-redirects` 0 failures (43 cases).

**Browser (read-only; the Designer routes are off in the CPA build).** The real `DisplayViewer` mounted on the worktree's dev server (5175, stopped afterwards) with the token of one gateway login (the only POST sent); the display's content (config only: four readouts, a value table, a bar chart on `dallas/blend1/pump201.speed`, `dallas/blend1/tank02.level`, FIC10401 PV and SP) answered in the browser; every other GET to the lab; every non-GET aborted (token refreshes only); the batch resolve answered in the browser from one `GET /api/bindings/resolve` per path, with the fallback SIMULATED there (tank02.level: provenance only; FIC10401 PV: provenance and the path-derived device). The lab's live feed is stopped (snapshots empty), so live samples were injected into the page's MQTT store, including a decoy 999.99 at the loop signal's derived device. 1440 × 900, day and night (captures in `scratchpad/designer-fallback/final/`): (a) asset model: every value, no badge, no tooltip, no registry read; compared with the committed HEAD served the same way: identical stage HTML, **0 differing pixels** day and night, the same API reads (only the device order inside the batched snapshot query varies run to run); (b) tank02.level: 63.40 with ? "Uncertain — NE107: Out of Specification · Binding not confirmed by the asset model", the table cell and bar tooltips carry the reason; (c) FIC10401 PV: `{fic10401.pv}` with ? "… · Loop signal not resolved: the asset model did not answer", table "--", empty bar, the decoy never shown; table and bar chart badges Uncertain; night: the badge in the caution tone.

**Services updated: `ams-frontend`.**

**No migration, no config change.** **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt.

## CHG-179 — Loop-signal paths for display users (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** CHG-176 makes Designer displays treat a `fallback` binding as NE107 Uncertain, and a fallback on a CPLM loop signal as not read at all, because the path-derived address is known wrong for loop signals. To know which paths are loop signals, the frontend reads `GET /api/v1/cpm/loops`. That endpoint needs `analytics.view`, which operator and display roles usually lack, so for them a loop signal's fallback showed its wrong derived value (Uncertain). Owner approved on 12 Nov 2026: a minimal read any display user can make that returns only the set of loop-signal paths.

**Changed (backend only).**
- **Endpoint:** `GET /api/v1/cpm/loops/signal-paths` (cplm-api, `CpmLoopsController`; the literal segment wins over `loops/{loopId}`). The gateway's existing `api-cpm` route (`/api/v1/cpm/{**rest}` → `cplm-api`, policy `default` = any signed-in user) already forwards it. No gateway change.
- **Fields:** `{ "paths": [...], "count": n, "generatedAt": "<ISO-8601 UTC, Z>" }` and nothing else. `paths` holds every active tag-map path (every role the registry stores: PV, SP, OP, MODE, VP, …) of every registered loop, **retired loops included** (retiring keeps the tag map, and a display may still be bound to those signals). The paths are trimmed, lower-cased (invariant), stripped of blanks, de-duplicated and sorted (ordinal). They are the same rows `GET /loops` shows as `tags`. No loop ids, roles, descriptions or states. One query (`SELECT DISTINCT t.uns_path FROM cpm.loop_tag_map t JOIN cpm.loop_registry r … WHERE t.is_active`), no per-loop calls.
- **Permission:** `display.view` OR `analytics.view` (either is enough). This is a new cplm-api-only policy `display.view|analytics.view` in `Auth/CplmPolicies.cs`, registered in `Program.cs` after `AddTraverseAuth()`. It uses `RequireAuthenticatedUser` + `RequireClaim("permission", display.view, analytics.view)`, with keys compared exactly as the per-key policies compare them. No identity → 401; an identity with neither key → 403. `TraverseAuth.cs` is untouched and still identical in all 11 copies. `GET /loops` and every other route keep `analytics.view`.
- **Caching:** the existing single-flight `FleetReadCache` serves the set, key `loop-signal-paths`, TTL `Cpm:FleetCacheSeconds` (default 15 s; 0 = off). So every display asking at once when the asset model goes down costs one registry query per period. The response carries `X-Cpm-Cache: HIT|MISS`, `Cache-Control: private, no-cache` and a weak ETag over the paths. `If-None-Match` (weak comparison) → 304.

**Files.** cplm-api: `Controllers/CpmLoopsController.cs` (376 → 401 lines), `Program.cs`, `Services/Registry/CpmLoopRegistryContracts.cs` (`GetSignalPathsAsync`). New: `Auth/CplmPolicies.cs`, `Services/Registry/LoopSignalPaths.cs` (SQL, normalisation, ETag), `Services/Registry/CpmLoopRegistryService.SignalPaths.cs`. Tests: new `tests/cplm-api.Tests/LoopSignalPathsTests.cs`; `cplm-api.Tests.csproj` gains `Microsoft.AspNetCore.TestHost` 8.0.5 (test only; already in the repo through `audit-service.Tests`).

**Services updated: `cplm-api`.**

**No migration, no config change** (it reuses `Cpm:FleetCacheSeconds`). **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** 17 unit tests through TestServer: the real routing, the shared header-trust module and the new policy, against a registry stub. They cover 401 without identity (also with a permissions header and no subject); 403 for four sets without either key, near misses included (`Display.View`, `analytics.viewer`); 200 with `display.view` alone, `analytics.view` alone and both; `GET /loops` still 403 for `display.view`; trimmed, lower-cased, de-duplicated and sorted paths with blanks dropped; exactly `paths`/`count`/`generatedAt` with UTC `Z`; an empty registry; one registry read per cache period, 304 on the weak ETag (also on a strong form and in a list), a tag that changes only with the set; the query reads `uns_path` only with no filter on the registry row's `is_active`/`monitoring`; `Program.cs` registers the policy. One lab test (`Category=Integration`, not run): a retired probe loop keeps its paths and an inactive tag-map row is left out. Written first. On the old code they failed to compile; with bare type skeletons, 10 of 16 failed. The 401/403 pins passed there because the path fell into `loops/{loopId}` (analytics.view). Full run `dotnet test tests/cplm-api.Tests --filter "Category!=Integration"`: **406 total, 400 passed, 6 failed** (the 6 that already fail on HEAD: 5 `ConfigLifecycleTests` need the lab DB, `ReadinessJobsTests` required-list drift; HEAD was 389 / 383 / 6). `dotnet build src/services/cplm-api`: 0 warnings, 0 errors.

**Follows.** Frontend wiring (separate step): `useLoopSignalLookup` reads this endpoint instead of `GET /loops`, gated on `display.view || analytics.view`, so the loop exception also protects operators.


## CHG-177 — CPA owner review: Overview v2 (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** The owner approved the proposal `docs/theme/redesign/samples/overview-v2-proposal.html` (+ `overview-v2-steps.html`) as drawn on 12 Nov and answered its questions: (1) remove the "2 shelved ↗" link from the head of Loops requiring review ("remove shelve link"; View all → stays); (2) remove Top-priority finding (it repeated the queue's first row); (3) Calculation basis (a page-foot dialog) and the chart's `?` move into a How to read dialog top right beside 12h | 24h, in titled parts; the page-foot Calculation basis and Configuration & coverage → go; (4) Recent events list only the page window's episodes, client side; (5) the one-line empty trend, "No PV, SP or OP values in the last 8 h", without "the feed may have stopped", on every page that draws the shared trend, and no PV / SP / OP / MODE "—" pills when nothing live arrives. The KPI drill-downs are unchanged.

**Changed (`/cpm`, frontend only).**
- **One grid:** the cards and the panels share five columns with the 16 px panel gap. "241 loops monitored" once (the small note), then the ten cards in today's order with their icons, 94 px, with no card around them; five to a row down to 960 px (labels wrap to two lines at 1000 px), two to a row below (a phone). The panels stack below 1100 px, as `cpm-grid-2` did.
- **Header:** Find problems · Overview (no `?`, no sentence), How to read, 12h | 24h. **How to read** (`overview/OverviewHowToRead.tsx`, the CHG-167 dialog pattern): The cards (Each monitored loop / In auto mode / Saturated / at limit / Findings, from the served basis: `basisRows` replaces `basisText`), Loops requiring review (Order, Shelved loops: `PRIORITY_ORDER`, `SHELVED_RULE` replace `PRIORITY_RULE`), The trend (Shaded band: `BAND_MEANING`; `BAND_NOTE` is built from it, unchanged in words).
- **Loops requiring review** (columns 1–3): the head is the title and View all → (now flat, like All events →); no `?` (the order rule is in How to read), no shelved link. With no rows it is one 74 px line: "No current findings" / "Every current finding is shelved" / "Loading…" beside the title (the block, its sentence and View all loops / Review shelved loops went). A failure keeps its box with Retry. Rows: a heading line PRIORITY · LOOP · DIAGNOSIS · IN BAND (`.cpm-event-head`, as Loop Events), then one 53 px line per row: priority level (High / Medium / Low), the tag → (Investigation, unchanged), ✓ Acknowledged in Loop Events' tone, glyph and word (CHG-167; an `ackState` SHELVED row, which the server only returns once its shelf has run out, reads "! Shelf expired · unreviewed"), the diagnosis, the in-band bar with its %, the row's `?` (Why X is here, unchanged). The name and section went. The rows are one CSS grid with subgrid rows, so Priority and Loop are as wide as their widest entry and every column lines up under its word. At 600 px and under the heading hides and "priority", "Diagnosis" and "in band" come back on the row (visually hidden on wider screens, still read by a screen reader); the row wraps.
- **Chosen loop** (columns 4–5; `LoopFocus` no longer takes `displayName`): the tag as the title and Review → on one line (the name and "Review FIC10301 →" went); Signal quality alone while nothing live arrives, PV / SP / OP / MODE back with the first value; the "live · source … · feed … · envelope …" line went; the trend with Fit to data | Engineering range, pens, colours, axes and legend at 260 px, without Zoom area / Undo / Reset, the wheel zoom and the `?`. Nothing stored: one line "No PV, SP or OP samples stored in the last 8 h · Signal mapping ↗ · Pipeline Health ↗" (Pipeline Health for system.manage, as before; the historian path went). With no rows, a loop from `?loop=` takes the full width under the queue's line; the empty "Select a loop" panel went; a loop that does not exist is one line, "No loop ZZZ999" (the block with Open Performance went).
- **Removed:** Top-priority finding (`overview/TopFinding.tsx` and its test deleted); the page foot, Calculation basis and Configuration & coverage → (`blocks/PageFoot.tsx`, used only here, deleted with its `.cpm-page-foot` rule).
- **Recent events:** last, full width; heading OPENED · UTC · LOOP · EVENT; times "5 Oct 07:45" (`eventTime.stamp`); the twelve newest episodes read (was three) and the first three of the page's window listed, so the 12h page no longer lists PIC40102's 12h and 24h episodes twice. All events → and the row links unchanged.

**Shared trend (`trend/SignalTrend.tsx`, also Loop Explorer and Investigation).** With no signal values it says one line, "No PV, SP or OP values in this range" (with a caption, "Trend: no PV, SP or OP values in this range"; the Overview passes `rangeText="in the last 8 h"`), instead of the block "no signal values in this trend range · The historian returned the time range but no PV, SP or OP samples in it — the feed may have stopped. …". New prop `tools` (default true): `false` (the Overview only) drops the zoom bar, the box and wheel zoom and the `?`. Loop Explorer and Investigation keep their tools and `?`.

**Files.** Frontend (`src/frontend-ob/src/`): `components/Cpm/CpmOverview.tsx`, `overview/PriorityQueue.tsx`, `overview/LoopFocus.tsx`, `overview/OperatingPicture.tsx`, `overview/RecentEvents.tsx`, `overview/GoodErrorBar.tsx`, `overview/priorityReason.ts`, `kpi/fleetKpiView.ts`, `trend/SignalTrend.tsx`, `trend/trendOption.ts`, `styles/cpm-overview.css` (rewritten), `styles/cpm.css`, `styles/cpm-loop-summary.css`, `styles/cpm-blocks.css` (the old queue-row, top-finding and page-foot rules went); new `overview/OverviewHowToRead.tsx`; deleted `overview/TopFinding.tsx`, `overview/TopFinding.test.tsx`, `blocks/PageFoot.tsx`. `trend/SignalTrend.tsx` is on the T9 list: changed in place, no replaced control added (lint:theme 0). Docs: `docs/theme/redesign/text-changes.md`.

**Rulings (to confirm at review).** How to read sits before 12h | 24h, as drawn (Loop Events and Pipeline Health put it after their toggle). Queue rows keep the app's list-row look (divider lines, the selected tint and edge, dense 6 px padding) rather than the sample's boxed rows with priority-coloured edges: the sample drew today's rows the same way in its "before" frame, so the box is its rendering, not an asked change. All three column words ("priority", "Diagnosis", "in band") come back on a row at 600 px and under (the steps name the three; the sample drew two); the phone breakpoint is the app's list breakpoint (Loop Events). Both heading lines use `.cpm-event-head` (uppercase, as Loop Events' "OPENED · UTC"); the sample drew the events heading in sentence case. Cards five to a row from 960 px, two below (the spec gives 1000 and 390 only; at 768 px five would squeeze labels to three lines, two leaves no card alone); the panels stack at 1100 px and under, where `cpm-grid-2` stacked (the sample stacked at 1000). The queue's columns: a CSS grid with subgrid rows, Priority and Loop at their widest entry (a long tag no longer wraps its arrow), Diagnosis the rest, In band 6rem with the % in 2.25rem (was 46 px), the `?` in 24 px. A queue row's state: ACKNOWLEDGED → "✓ Acknowledged" (success); SHELVED → "! Shelf expired · unreviewed" (the brief named the shelved state; in the queue a SHELVED row is always a shelf that ran out); nothing for an unacknowledged row. All shelved: "Every current finding is shelved" without its count (the count was on the removed link). The PV / SP / OP / MODE pills return when any of the four has a value (quality or VP alone do not bring them back). "Loading trend…" is one line too, like the queue's Loading…, so the panel does not shrink from a block to a line. A missing loop's line sits in a panel in the chosen loop's slot. Recent events: an episode with no window kind recorded counts as the page's (its link already used the page window); the tag keeps today's weight (the sample drew it bold); the empty block "No recent events" unchanged. The basis rows say the page's window as served ("newest 12h result" / "newest 24h result"); the sample's "(24h when chosen)" is not written. The one-line style is one new shared class, `.cpm-empty-line` (page surface, secondary text, the bold part primary; tokens only), used by the Overview and by the shared trend; with a caption the line reads "Trend: no PV, SP or OP values in this range". The Overview's panel heads centre the title on its button or link (the sample's head row); other pages unchanged. `blocks/PageFoot.tsx` deleted with the page foot: no other page used it.

**Reported, not changed.** (a) The shared trend's left axis name "PV / SP (unit not set)" loses its first letter on the 459 px chosen-loop panel when the registry has no PV unit (FIC10301), and at 390 px its legend touches the time-axis labels; the same chart option on Loop Explorer and Investigation at those widths, not changed. (b) Investigation: when the trend has points but no values, the empty line replaces the chart and its foot (Evidence Replay ↗) is not shown — as the old block did. (c) `docs/theme/tools/lib/journey-steps.mjs` still lists ov-top-finding, ov-config and ov-basis (untouched since CHG-153; not run here). (d) The citations in `src/help/registry.json` that point at CpmOverview.tsx and LoopFocus.tsx line numbers are now stale (documentation). (e) During the first capture run the lab's cplm-api answered GET fleet/rankings with 500 several times (the queue showed its error box with Retry); later runs answered.

**Tests.** vitest **2608/2608** in the full run (**322** files; 2567 / 320 at CHG-176; a first full run had one Designer timing failure in CHG-176's `DisplayViewer.trust.test.tsx` that passed alone 2/2 and in the second full run). New: `CpmOverview.test.tsx` (11: no page foot, no Top-priority finding, How to read before 12h | 24h, its three parts and their rows, no chosen-loop panel with an empty queue, the chosen loop full width under the line from `?loop=`, beside the rows by default, a row click keeps `?loop=`, a missing loop one line, View all with the window, the page order), `overview/LoopFocus.test.tsx` (8), `trend/SignalTrend.test.tsx` (5: the one line, its range, its caption, the tools kept by default, none with `tools={false}` and no zoom in the option); rewritten `overview/PriorityQueue.test.tsx` (16, was 3) and `overview/RecentEvents.test.tsx` (10); `OperatingPicture.test.tsx` +1, `priorityReason.test.ts` +1, `fleetKpiView.test.ts` `basisRows` (was `basisText`), `displayConsistency.test.ts` on `PRIORITY_ORDER`; `TopFinding.test.tsx` deleted with its component. Written first and run against the old code: 39 failed for the reason under test (CpmOverview 10 of 11, PriorityQueue 11 of 16, LoopFocus 6 of 8, SignalTrend 4 of 5, RecentEvents 5 of 10, OperatingPicture 1 of 5, `priorityBadge` level 1, `basisRows` 1 on the missing export); the passes are behaviour pins (row click, tag route, failure boxes, the four pills with a live value, the default trend tools). lint (max-warnings 0) clean, lint:theme 0 matches (637 live files), `tsc --noEmit` clean, build clean, `check-redirects` 0 failures (43 cases). Size gate on dist (`THEME_PHASE=reference-chg177 VIEW_H=1500`): **0 differences from the baseline**. Controls gate: every Overview baseline control has a place (How this is ordered, How to read this trend, Zoom area, Undo, Reset, Calculation basis, Configuration & coverage in the text-changes rows or still on another page); it lists one name, "replay cursor position" (Evidence Replay, lab data, as CHG-174 and CHG-175 reported; not this change).

**Browser (dist on :4173, the lab, read-only: every non-GET `/api/` call aborted after login; three token refreshes were blocked, nothing else).** 1440 × 900 (viewport and full page; captures in `scratchpad/overview-build/final/`, before in `scratchpad/overview-v2-agent/before/` and `scratchpad/overview-build/before/`). Lab now: header, note, ten 94 px cards (each a link to `/cpm?review=<kpi>&window=12h`), the queue one 74 px line "Loops requiring review · No current findings · View all →", Recent events last; the content ends at 700 px (the sample's last panel at 702 px, page end 734 px with its 32 px foot padding; today 1003 px). `?loop=FIC10301`: the chosen loop full width under the queue line, "FIC10301" · Review →, "SIGNAL QUALITY No signal" alone, "No PV, SP or OP values in the last 8 h"; content ends at 872 px (sample 911 with padding; today 1165). How to read: three parts with the served thresholds. 12h and 24h: PIC40102, PIC30325, LIC20402 each once, links `profile=12h` / `profile=24h` (the 12h page listed PIC40102 twice). `?loop=ZZZ999`: "No loop ZZZ999". The Never evaluated card opened its drill-down (`/cpm?review=never-evaluated&window=12h`). Busy queue SIMULATED (six rows answered in the browser for GET fleet/rankings, the historian trend for the chosen loop answered with synthetic points): rows 53 px, one line each, except LIC20402's "! Shelf expired · unreviewed" + diagnosis (68 px, wraps in its cell); FIC10301 ✓ Acknowledged + Oscillation confirmed on one line; heading words over their columns; the chosen loop in columns 4–5 (459 px) with the 260 px chart, Fit to data | Engineering range and the legend, no zoom tools, no `?`; queue and chosen loop end at 853 px, inside 1440 × 900 (sample 866); a click on PIC40102 chose it (`?loop=PIC40102`, its row highlighted). 1000 px: cards five to a row (labels on two lines), panels stacked, rows one line; 390 px: cards two to a row, the words back on the rows; no sideways scroll at 1440, 1000 and 390 (page width = viewport). Night: lab, chosen loop and busy with the chart. All 40 px buttons. Requests blocked: three token-refresh POSTs per run, nothing else.

**Services updated: `ams-frontend`.** The one-line empty trend also reaches Loop Explorer and Investigation (the shared trend).

**No migration, no config change.** **Script to run:** none. **Plant:** not deployed. **Lab:** not rebuilt.

**CHG-177 owner follow-up (12 Nov, after the build).** The chosen-loop panel shows the PV · SP · OP · MODE pills always (— until a value arrives) and no longer shows the Signal quality pill (Loop Explorer keeps it). `overview/LoopFocus.tsx` + its test.

## CHG-180 — Session-ended dialog on the Traverse dialog (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** The owner: the session-expired dialog's colour was wrong; redesign it, to the point. It used the old shared warning modal (amber accent bar and warning icon); amber is reserved for process alarms and a session ending is not one.

**Changed.** `components/shared/SessionTimeoutDialog.tsx` now uses `ui/Dialog` (the neutral Traverse dialog every redesigned page uses): "Signed out" / "Session ended", one short sentence each, and a "Sign in" button (was "OK"). Same trigger, same dismissal (`clearSessionEndReason`), shown on the login page as before. New `SessionTimeoutDialog.test.tsx` (3 tests).

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

## CHG-178 — System Response: charts-not-kept note and event times (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** The note on a System Response event whose arrays were not stored offered "Reconstruct in the Workbench ↗". That link did not work: the engine refuses to reconstruct an event-keyed G12 run, so a response event's charts can never be rebuilt. The Events tab also still showed the old time format ("2026-10-07 05:43:24") while the band's event options read "7 Oct 05:43".

**Changed.**
- `src/frontend-ob/src/components/Cpm/response/ResponseNotes.tsx`: `ArraysNote` drops the Workbench button, its `useNavigate`, and the `loopId`/`methodRunId` props. Headings now say "Charts" instead of "Arrays": "Charts not kept" (was "Arrays not kept for this run"), "Charts removed by retention", "Charts failed verification". The line reads "The result and every value stand. Charts are kept {A} for accepted events and {C} for censored candidates; they cannot be rebuilt." {A} is `retention.acceptedDays` ("30 days", "1 day", or "for ever" when null) and {C} is `retention.censoredChartHours` ("6 h"). When the answer has no `retention` (today's cplm-api), the line reads "The result and every value stand. Charts are not stored for this event and cannot be rebuilt." The look is unchanged (`cpm-gate-state cpm-gate-state--note`, role="note").
- `src/frontend-ob/src/api/cpm/response.ts`: new `ResponseRetention` type, and an optional `retention` field on `ResponseEventPage` (the answer of `GET /api/v1/cpm/loops/{loopId}/response-events`; the cplm-api side is being added on another branch).
- `src/frontend-ob/src/components/Cpm/response/ResponseWorkspace.tsx` reads `retention` from the first page of `useResponseEvents`. `EventPanes.tsx` passes it on to `ArraysNote`. `EventPanes` drops its now-unused `loopId` prop.
- `src/frontend-ob/src/components/Cpm/response/EventsTab.tsx`: the Time column uses `fmtInstantBare` in the loop's site zone ("7 Oct 05:43"). The heading names the zone once, as "Time · UTC", using `zoneAbbr`, the short name the Loop Events headings use.

**Services updated:** ams-frontend only. No migration. No backend change. The frontend works without the new field, and the full sentence appears once cplm-api sends `retention`.

**Plant:** not deployed. **Lab:** not rebuilt.

**Tests:** `ResponseNotes.test.tsx` (the note has 4 cases: retention in days, for ever, field absent, removed/failed headings; it checks that no button or Workbench text is shown) and `EventsTab.test.tsx` (checks the time "7 Oct 05:43" and the "Time · UTC" heading). `npx vitest run src/components/Cpm/response`: 13 files, 59 tests pass. ESLint on the touched files is clean (--max-warnings 0), and `tsc --noEmit` is clean.

## CHG-179 (frontend) — Designer displays read the loop-signal paths (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** CHG-176 knew the loop signals only from `GET /loops`, which needs `analytics.view`; operators usually lack it, so for them a fallback on a CPLM loop signal showed the wrong derived value marked Uncertain instead of not reading it. The CHG-179 backend added `GET /api/v1/cpm/loops/signal-paths` for `display.view` OR `analytics.view`.

**Changed.**
- New `src/api/cpm/loopSignalPaths.ts` (`getLoopSignalPaths`).
- `src/hooks/useBindingTrust.ts`: the lookup reads the new endpoint (query `['cpm','loop-signal-paths']`, quiet meta, 30 s stale). Still lazy: no observer and no request until a fallback binding appears; asset-model bindings untouched. Asked only with `display.view` OR `analytics.view` (neither: rule 1, no request). An older cplm-api answering 404: with `analytics.view` the CHG-176 `GET /loops` read is used, inside the same query (no retry wait); without it, or on any other failure, rule 1 (value shown, Uncertain).
- `src/utils/bindingTrust.ts`: `signalPathSet` (paths trimmed and lower-cased, as before). `src/hooks/useCpm.ts`: comment only.

**Services updated:** `ams-frontend`, shipped with `cplm-api` (CHG-179 backend). **No migration, no config.** **Plant:** not deployed. **Lab:** not rebuilt.

**Tests.** `useBindingResolver.test.tsx` +5 (a `display.view`-only operator gets the loop exception from the new endpoint and never calls `GET /loops`; that operator's plain-tag fallback reads Uncertain; 404 + `analytics.view` falls back to `GET /loops`; 404 without it gives rule 1; no request without a fallback); `bindingTrust.test.ts` +1; `trustFixtures.ts` fakes the new endpoint (ok / fail / 404); the BarChart, SymbolRenderer and DisplayViewer trust tests fail the new read. Full suite: see the go-live note under CHG-182.

## CHG-181 — Loop trend: axis names and legend never clip (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** The shared CPA loop trend (Overview chosen-loop panel, Loop Explorer, Investigation) centred each y-axis name on its axis line. Inside the fixed 52 px side margin a long name spilled past the chart edge: on the 459 px Overview panel a loop with no PV unit read "V / SP (unit not set)" instead of "PV / SP (unit not set)". At 390 px the legend under the time axis wraps to a second row, and that row touched the time-axis labels.

**Changed.**
- `src/frontend-ob/src/components/Cpm/trend/trendOption.ts`
  - Axis names: `nameTextStyle.align` is `'left'` on the PV / SP axis and `'right'` on the OP (/ VP) axis. Each name now starts or ends at its own axis line and reads into the plot, so it never crosses the chart edge, whatever the unit's length. Pens, colours, the 12 px size, axes, ticks and the grid margins are unchanged.
  - Legend room: an ECharts `media` rule. Below the legend's estimated one-row width (ECharts legend defaults, 7 px per character: 342 px, or 396 px with VP), `grid.bottom` grows from 56 to 80 px, one legend row. A rule with no query puts 56 back when the chart gets wider again. The chart height, legend style and position are unchanged. Wide charts, including the 459 px Overview panel, keep the old layout.
- `src/frontend-ob/src/components/Cpm/trend/trendOption.test.ts`: 3 new tests under "axis names and legend never clip (CHG-181)".
- Not affected: the CHG-175 Trend page and the Designer trend (`components/Designer/trend/trendOption.ts`, their own builder). `historical/chartOption.ts` and `replay/ReplayChart.tsx` only import `pvAxisName`, which is unchanged.

**Services updated:** ams-frontend.
**Migration:** none.
**Plant:** not deployed.
**Lab:** not rebuilt.

**Tests.** `npx vitest run src/components/Cpm/trend src/components/Cpm/overview src/components/Cpm/explorer`: 30 files, 191 tests passed. The 3 new tests failed before the fix (2 failed; the pen-colour guard passed). `investigation/WindowTrend.test.tsx`: 5/5 passed. `npx eslint` on the touched files with `--max-warnings 0`: clean. `npx tsc --noEmit -p tsconfig.json`: clean. Visual check on the built app (Loop Explorer, FIC10401, 2 to 4 Nov, read-only): at 390 px both axis names are whole and the legend wraps to a second row clear of the time labels; at 560 and 1440 px the legend stays on one row.

## CHG-182 — Delete-role sentence matches the list (2026-11-12, branch feat/cpa-redesign, unreleased)

**Why.** Owner list item 5: CHG-172 replaced the free-text "reassign to" box with a list of roles but kept the old sentence ("enter a role … leave blank to cancel"), which no longer described the dialog.

**Changed.** `components/Administration/roles/RoleDialogs.tsx`: the Delete role dialog says "Users who hold this role move to the role you pick." Nothing else changed (same list, same default Viewer, same server call). `RolesConfig.test.tsx` asserts the new sentence and that the old words are gone.

**Services updated:** `ams-frontend`. **No migration, no config, no backend change.** **Plant:** not deployed. **Lab:** not rebuilt.

**Go-live check for CHG-178..182 (one pass, 2026-11-12).** `npm run build` clean (tsc + vite); `npm run lint` clean; `lint:theme` 0 matches; full vitest 2622/2623: the one failure, `Designer/TrendCore.trust.test.tsx`, passed 4/4 alone and the Designer folder passed 124/124 three runs in a row (a `waitFor` timing flake under full-suite load, not a defect). Browser gates on the build: redirects 0 failures, a11y 0 critical or serious, geometry 0 failing, edge 0 off-screen, links 0 problems, size 0 differences; controls lists only the data-dependent "replay cursor position".

## Deferred to a later deployment (owner, 2026-11-12)

The owner chose to go live with CHG-160..182 and to leave these for a future release. None blocks the release; none is built.

| # | Item | Why it waits | Who |
|---|---|---|---|
| 3 | A ControlAuthority role / permission for control actions | Needs the control engineer to define who may act on the DCS | Control engineer, then build |
| 4 | Run `database/optional/69_auth_restore_seeded_role_defaults.sql` on the production auth database | Restores the seeded roles' default permissions; changes live access, so it needs the owner's approval before ops run it | Ops, after owner approval |
| 8 | Administration plant CSV import refuses files that carry only aliases | Found in the Administration review; a change to the import rule, not to the page | Build in a later release |
| 9 | Split `components/Designer/SymbolRenderer.tsx` (about 1,018 lines) below the 500-line rule | Pure refactor with no visible change; risky the day of a release | Build in a later release |
| — | Housekeeping: leftover `investigation-flow.html`, `components/Cpm/_body.txt`, the `overview-review-*` samples, stale page names in `docs/theme/tools/lib/journey-steps.mjs` and `src/help/registry.json` | Not shipped code; tidy with item 9 | Build in a later release |

## CHG-104 — Signal quality no longer read from the PV value (2026-11-05, frontend only, unreleased)

**Why.** With no quality metric, `qualityLabel(live.quality ?? live.pv)` passed the PV sample in, and its value was read as an OPC quality code. A PV of 45 showed BAD, 100 showed UNCERTAIN and 250 showed GOOD, whatever the signal was doing. Seen on Loop Explorer (Signal quality) and the Overview loop focus panel.

**Fixed.** New `liveQuality(live)` uses the quality metric, else the PV sample's own quality field, and otherwise says UNKNOWN. A loop that was showing a wrong quality now shows its real one, or Unknown.

**Tests.** `hooks/useLoopLive.test.ts`.

**Services updated:** `ams-frontend` only. **No migration, no config.**

**Script to run:** release v2.8.0.2, built from the plant source (43d1948e) plus this fix on branch `release/v2.8.0.2`, not from this branch: its head also carries the undeployed v2.9.0 frontend. `python migration/deploy/build-release.py --release v2.8.0.2 --skip-jar`, then the generated VM steps (integrity, rollback image list, load the frontend image, `deploy.sh --prod`). Users: Ctrl+F5 once. v2.9.0 gets the fix through this branch.

**Built, not deployed:** `release-out/v2.8.0.2-20261104` (src-2ef184bb, 28/28 checksums, 34 MB). Checked on the plant source: tsc 0, lint 0, 530 tests.

**Build trap.** `build-prod-images.py` wants the Flink jar on disk even for a frontend-only release, and a fresh worktree has none, so copy `src/flink/target/ams-flink-1.0-SNAPSHOT.jar` and `migration/.env` in first. The jar is not shipped.

## CHG-105 — System Response charts kept with their event: 30 days (2026-11-12, unreleased, for v2.9.0)

**Why.** The System Response charts (response chart, residuals, candidate models, delay curve, parameter uncertainty, Bode)
are G12 evidence arrays. They arrived as live evidence (`TRANSIENT`) and were deleted after 6 h, while the event stayed listed
for 14 days. Marun 2026-11-12: only 563 of 17,773 accepted events still had charts. Every older event opened with empty chart
panels that said "reconstruct the evidence", but nothing can rebuild G12 (it is event-keyed), and the Workbench pointed at a
System Response rebuild that does not exist. The CHG-102 archive (boundary windows) and episode capture never covered G12.

**Decision (user, 2026-11-12):** keep 30 days; censored candidates keep their quantities (the trim was offered and declined).
Cost measured at the plant: ~4.9 KB of charts per accepted event (~13 KB on disk), ~21 KB per event for the event row and its
52 quantities, ~1,250 accepted events a day (1,800-2,000 recently): about +0.9 GB at 30 days (+1.5 GB at the recent rate).
Plant disk 194 GB, 81 GB free.

**What changed:**
- **cplm-api** `Services/ResponseEvidenceRetention.cs` (new): every 15-min sweep moves the `TRANSIENT` G12 manifests of accepted
  events (`capture_state` other than `CENSORED`) to class **`RESPONSE`**; deletes `RESPONSE` charts whose event is gone; trims the
  class to row `RESPONSE` `max_bytes` (oldest first, never the charts of a reviewed / baseline / newest / newest VALIDATED model).
- **cplm-api** `ResponseRetention.PurgeAsync`: the event purge deletes the event's `RESPONSE` charts in the same transaction, so an
  event a model was built from keeps its charts while it is kept. `EvidenceRetentionSweeper` calls the new steps and logs
  "N response chart(s) kept, M orphaned or over-cap response chart(s) deleted".
- **cplm-api** `GET /api/v1/cpm/loops/{loopId}/response-events` returns `retention: { acceptedDays, censoredDays,
  censoredChartHours }` from `retention_policy` (null = for ever) and `Cplm:EvidenceTransientHours`.
- **ams-frontend** System Response: when an event has no charts, the Response panel says once how long charts are kept, that
  they cannot be rebuilt and that the result and quantities are complete; residuals / candidate models / frequency response say
  "not stored" instead of "no model was fitted". Workbench G12: "Charts not stored for this response event", no Reconstruct, and
  the refusal text and the Explain panel no longer point at a rebuild; the "Evidence readiness: NONE ... refreshes while
  artifacts arrive" line is hidden when nothing is stored. Layout unchanged.
- **Ops:** `migration/daily-check.sh` section 7 gains a `RESPONSE charts` line (within the cap / no cap set / above the cap);
  evidence-tables thresholds 1536 / 3072 -> **2560 / 4096 MB** (the disk doubled; the kept charts add up to ~0.8 GB).
  `migration/MARUN-DAILY-CHECK.md` 7 (the class, the thresholds, the truncate lever now also drops the kept charts).

**Services updated:** `cplm-api` (image), `ams-frontend` (image). No Flink change, no jar.

**Migration (online, BEFORE the cplm-api swap, release PRE_SWAP step 4i, directive `!chg105-cpm21`):**
`docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-21-response-charts.sql`
(last line `cpm-21 OK | RESPONSE=30d/2GiB`). Rollback: roll cplm-api back first, then `ops/cpm-21-response-charts.rollback.sql`
(14 d again; the kept charts return to `TRANSIENT` and the next sweep deletes them). Fresh installs: `database/scripts/69_cplm_response_charts.sql`
and `migration/schema/03-traverse_cplm.sql` (both move only the shipped 14 d / no-cap default).

**After the swap (within ~20 min):** `docker logs --since 30m traverse-cplm-api 2>&1 | grep 'Evidence retention:'` shows
"N response chart(s) kept"; `select count(distinct method_run_id), pg_size_pretty(sum(total_bytes)) from analytics.evidence_manifest
where retention_class = 'RESPONSE'` grows by ~1,250 events a day and levels off after 30 days.

**Tests:** cplm-api `ResponseChartRetentionTests` (5: promote accepted-only and lookback, delete with the event + chunk cascade +
model event kept, orphans, byte cap never trims a kept model) + `ResponseEventsListTests` retention block, with the existing
Response / sweeper / evidence-class suites: 19/19 on the lab database; frontend 166 (response + evidence), tsc 0, lint 0;
release tests 64. Browser (lab data, frontend from this branch on Vite 5174 against the lab's running cplm-api): an accepted
event without charts reads "Charts not stored for this event" + "not stored" panels (the older API has no `retention`, so the
generic sentence shows); FIC10302's stored charts still draw (8 charts); Workbench G12 shows "Charts not stored for this
response event" with no Reconstruct; day / night, 1440 / 1000 px. The lab containers were NOT swapped: they run the CPA
redesign branch's builds; this branch's images are tagged `docker-cplm-api:chg105` / `docker-ams-frontend:chg105`.

**Full cplm-api suite (lab, 2026-11-12): 533/534.** It also found two CHG-102 gaps, fixed here (same cplm-api image):
- `CpmReadinessController.RequiredJobs` lacked "AMS - CPLM On-Demand Evaluation", so Pipeline Health never flagged that job
  missing (the supervisor submits it since 7087cfea). Added with role `cplm`.
- The legacy reference queries in `GateReadSqlTests` / `FleetLatestSqlTests` did not filter `purpose = 'LIVE'`, so they picked up
  the lab's FIC10401 EVALUATE rows that the production reads correctly ignore. Test-only.
The one remaining failure, `FleetPrioritySqlTests` ("the lab carries current findings"), is lab state: the lab pipeline has produced
no fresh window since ~7 Nov (Overview: 165 loops stale, 76 never evaluated).

**Release:** added to the draft `migration/deploy/releases/v2.9.0.txt` (`!chg105-cpm21`; cplm-api and ams-frontend are already in it).

**Not built (proposed later phases, not yet approved):** key response parameters (K, θ, τ, overshoot, settling, IAE, margins) per event in
IoTDB for 3 years with long Model history ranges; "Rebuild this event" from IoTDB through the On-Demand Evaluation job (90 days of raw).

## Release v2.9.0 + CPA redesign — what ships to the plant (2026-11-12)

**Scope.** Everything since the plant's v2.8.0.1 (src 43d1948e, deployed 2026-10-16): v2.9.0 from `feat/v25-next-release` (CHG-101..105) and the CPA redesign (CHG-110..182), merged on `feat/cpa-redesign` (merge 1d4a3c2f). The redesign frontend already needs v2.9.0's cplm-api and schema, so the two cannot ship apart. **Build from `feat/cpa-redesign`**, manifest `migration/deploy/releases/v2.9.0.txt`.

**Images (8).** Owner 2026-11-12: the CHG-101 IoTDB move and CHG-103 are IN; name stays v2.9.0; no gate-status backfill; On-Demand Evaluation parallelism 1.

| Service | Why it changes |
|---|---|
| `ams-frontend` | Every CPA page redesigned (CHG-110..182); HMI displays mark fallback bindings Uncertain and read the loop-signal paths (CHG-176/179); KPI history 14 d / 90 d / 1 y / 3 y and "Evaluate a window" (CHG-102); System Response charts note (CHG-105/178); signal quality fix (CHG-104); historian prefix `root.hdpe.cpm` baked in (CHG-101) |
| `cplm-api` | CHG-102 (IoTDB tiered reads, hourly short partitions, 3-year KPI history, evidence archive, on-demand EVALUATE); CHG-105 (charts kept with their event); Overview state bar + fleet KPIs (CHG-127/153/154); retire / restore a loop (CHG-146/147); Pipeline Health `newestResultAt` + `otherJobs` (CHG-170); `GET /loops/signal-paths` (CHG-179) |
| `flink-jobmanager` (TaskManager same image, jar rebuilt) | CHG-102: plant-day boundary evidence, flapping fix, NEW job "AMS - CPLM On-Demand Evaluation" (full swap: 8 RUNNING) |
| `ams-api` | CHG-102 raw writer (changes behaviour only with `IOTDB_LAYOUT=v2`) |
| `traverse-auth-service` | CHG-171 security guards (own account / last admin, role escalation, real seeded defaults, deleted user's session ends, USER_* audit events); CHG-172 Active on create, username search |
| `audit-service` | CHG-173 rechain needs `system.manage` and is audited; CHG-174 server-side paging |
| `asset-model` | CHG-172 case-insensitive tag-alias search |
| `traverse-ingestion-service` | CHG-103 registry refresh survives a timeout (retried, not dropped) |

**Database scripts** (Postgres `traverse_cplm`, `ops/`, all online, all BEFORE the swaps, each with a `.rollback.sql`): `cpm-17-hot-window-partitions` (stops cplm-api until the new image starts), `cpm-18-kpi-daily`, `cpm-19-evidence-archive`, `cpm-20-on-demand-evaluation`, `cpm-20b-evidence-archive-keep`, `cpm-21-response-charts`. The redesign adds none. **Optional, owner approval only:** `database/optional/69_auth_restore_seeded_role_defaults.sql` (deferred).

**Kafka topics:** `traverse.cpa.clpm.evaluation.requests.v1`, `traverse.cpa.clpm.evaluation.status.v1` (`04-create-kafka-topics.sh`).

**Plant `migration/.env` (add before the swaps):** `PLANT_TIME_ZONE=IR`, `LOOP_ROOT_PREFIX=root.hdpe.cpm`, `IOTDB_LOOP_DB=root.hdpe.cpm`, `IOTDB_LAYOUT=v2`. Build box `migration/.env`: `LOOP_ROOT_PREFIX=root.hdpe.cpm` (the frontend bakes it).

**Run order:** day before: IoTDB move pre-steps (`migration/IOTDB-LOOP-TREE-MOVE.md` 0-2, copy, `VERIFY OK`). Window: schema 4e-4i → topics → Flink full swap → cplm-api, ams-api, ams-frontend, traverse-auth-service, audit-service, asset-model → IoTDB switch. After: cron `cpa-iotdb-backup`, next-morning daily check 7b. The generated `VM-STEPS.md` holds the exact commands.

**Roles:** every display role needs `display.view` (CHG-179 loop-signal paths).

**Carry to the plant:** the `release-out/v2.9.0-<date>` folder from `python migration/deploy/build-release.py --release v2.9.0` (images, jar, source archive, ops scripts, `VM-STEPS.md`, checksums), this file, `prod_decision.md`, and `docs/next-release/v2.9.0-PROD-CHECKLIST.md` (in the AMS-open checkout, not committed).

**Deployed at Marun: 2026-11-13** (bundle v2.9.0-20261112, src 7ba43a0e): IoTDB tree flip T_FLIP 12:18:22 UTC, IoTDB delta VERIFY OK, 175 / 175 loops republished, all 6 Flink workers on jar 88ffd109.

**Lab (2026-11-12):** runs this release candidate: `ams-frontend` + `cplm-api` built from 1d4a3c2f, `traverse-auth-service` / `audit-service` / `asset-model` from 0d0262b3 (identical for these services); `cpm-21` applied (RESPONSE 30 d / 2 GiB); cpm-17..20b were already there. Rollback tag `pre-golive` on all five images. The lab keeps its own prefix `root.hdpev2.cpm`.

**Deferred (not in this release):** see "Deferred to a later deployment" above.

## CHG-183..203 — CPA owner production review 2026-11-14 (2026-11-15, branch feat/cpa-redesign, unreleased, proposed v2.9.1)

**Why.** v2.9.0 + the CPA redesign went live at the plant (bundle v2.9.0-20261112, src 7ba43a0e). The owner reviewed the live UI with plant data and sent items 0-17 (`docs/theme/redesign/owner-review-2026-11-14.md`), then answered Q1-Q7 on 15 Nov 2026: remove technical details on Pipeline Health and Administration too (Q1), one grid of nine Loop KPI cards (Q2), neutral / amber + word / no green (Q3), "↗" links stay links (Q4), **no time display changes in this batch** (Q5), remove "Record details" everywhere (Q6), a "Compare window sizes" dialog (Q7); buttons "Secondary A" and dialogs "solid cyan header" (Look 1 of `17-buttons-SAMPLE.png`). Plan `docs/superpowers/plans/2026-11-15-owner-prod-review.md`; per-task reports in `docs/superpowers/plans/owner-review-reports/`; every text change in `docs/theme/redesign/text-changes.md` under its CHG.

| CHG | Commit | Items | What changed for the user |
|---|---|---|---|
| 183 | 4be28b72 | 2, 7, 17 | One button standard: Primary filled cyan; every other action Secondary A (tint + strong border, set on the OpenBridge button host); "↗" controls are links (`ui-link`, guarded by a source-scan test); close buttons ghost. `ui/Dialog` header is a solid cyan band with an optional subtitle; the drawer Inspector and the legacy Modal follow. |
| 184 | 69c7a399 | 0, 1, 9, 11.3, 12, 15 | Ids, hashes, versions, run / job / model ids, CPLM / CFG codes and Flink / Kafka / Postgres wording removed across CPA, Pipeline Health and Administration; "Record details" removed everywhere (the Governance audit record stays); Workbench Identity & raw tab removed (old links land on Proof), no run id; Reconstruct without the Run UUID; "unit not set" gone (axis reads "PV / SP"). Sweep: `owner-review-2026-11-14/item0-sweep.md`. |
| 185 | 5ed4d487 | 4, 5, 6 | Loop Explorer: nine KPI cards in one grid, Overview card layout, group name on each card, explanation behind "?"; PV / SP / OP / Mode as four spaced boxes, OP amber "At limit" at a registered bound, abnormal mode amber with its name, PV neutral; History tab as one compact table (Period, Finding, Episodes, Peak score, Review state) with inline episodes. |
| 186 | 177e1345 | 8 | Investigation in the owner's design: Result headline, "Confirmed from" chips, Cause + Engine severity card, three KPI tiles, limits as cards; Next step as the primary in every foot strip; Windows pager on the heading line; Hypotheses score sentence behind "?". |
| 187 | 421e8c71 | 9, 11 | Evidence Workbench gate results: each fact once; one retention label ("Evidence kept / not kept / arriving"); "Measured vs required" as a head button + cyan dialog; KPI tiles per gate (G5, G8 from the run's own calculation, no "0" from a missing record); Proof as the shared table; G15 hypotheses table, G14 decision cards; Rules & parameters in plain words. |
| 188 | 6c8725e2 | 10, 15 | Evaluate a window and Reconstruct evidence are dialogs with progress (Queued, Running with elapsed time, Done), auto-close on Done, failure with reason + Retry; Reconstruct gives up waiting after 5 min with "may still finish" + Retry. Evaluated windows show one "Re-evaluated" label with a "?" tip. |
| 189 | 2e948a93 | 12 | Evidence Replay: "PV / SP" axis name no longer cut; Evidence check card with headline and even rows; Loop notes as a "Loop notes (n)" button + dialog (Replay and the Investigation Review tab); package message "Downloaded <file>.zip"; cursor readout in the Loop Explorer reading style. |
| 190 | a137da0f | 13, 14, Q7 | Window Inspector selected-window panel and the Calculations panel in the owner's reference panel design (`Inspector variant="reference"`, `ui/DetailsGrid`); Compare window sizes moved into a wide dialog; Calculations: code in the title's "?", value + unit on one row, Method as a formula with a small dialog, "Open G0 proof" as the full-width primary. |
| 191 | 9c819969 | 3 | Performance gate dialog (also Loop Explorer Summary / Calculations): wide, two columns from 1000 px, one window line, no Gate role, no caps labels, no "More about this gate"; foot grouped Prev / Next · Workbench ↗ Replay ↗ Loop ↗ Window Inspector ↗ · Review →. |
| 192 | de86e0b1 | 16 (+0, 17) | Every remaining dialog in the standard (object under the title, rows, "?" tips, one primary, destructive confirms in the destructive look); inventory `owner-review-2026-11-14/item16-dialogs.md`. Carried fixes: Loop notes Save secondary; Details grid falls back to one column; wide dialog 880 px; no Hypotheses revision pill; "Calculated values" as a plain heading; KPI card "?" stays on the title's last line. |
| 193 | 197bb3ef | owner 15 Nov, final review, sweep | Secondary buttons quieter (regular weight, subtle border, tint kept; Primary semibold; `ui/obcButtonVariant.ts` reflects the OpenBridge variant so CSS can tell them apart); technical text removed (Governance "audit log", Window Inspector band without engine job / checkpoint age, Workbench chart titles / legends / rows in plain words, display only: CSV columns unchanged); Window Inspector "Calculated values" dialog back; Evaluate keeps the window sent at the click; Reconstruct "Keep waiting" after 5 min, stops checking after 30 min, still switches the view if closed at Done; dialog subtitle read by screen readers; Mode "Not normal"; Gate Configuration "Rollback" word; gate dialog foot laid out at narrow widths; Loop Events one primary; passing gate tile neutral; Compare table overflow cue; Evaluate timestamps unbroken; one mode word ("Manual", "Auto"); sentence-case labels. |
| 194 | 1dea1d4f | 18 | Sidebar without the "CPA" label, bold section headings, Engineering before Set up; header plant selector and search narrower and starting at the sidebar edge. |
| 195 | a8ddaa35 | 19, Q8 | System Response: no foot line under the tabs; Events counts as KPI cards that open the events table, events / reported quantities / margins / all quantities / models as standard tables; Response result row designed; Steps & data step cards with an outputs dialog in plain words, the Event panel removed, no Method column; Models and Fit quality and Frequency one trend per row, Export CSV in each chart head, no estimator column, Review dialog in plain names; a censored event's Fit quality says no model was fitted; the hover readout stays inside every chart (shared helper, also the Designer trend); wide tables scroll inside their panel at 390 px. |
| 196 | 74e2f71a | Q9 | **cplm-api:** censored response events keep their G12 charts as long as the event (3 days, row `RESPONSE_CENSORED`) instead of 6 h: `ResponseEvidenceRetention.PromoteSql` no longer skips CENSORED, so the censored purge deletes the charts with the event; censored charts share the 2 GiB `RESPONSE` cap; API `censoredChartHours` now reports `censoredDays` x 24 (older frontends stay right). Frontend: plain wording; a deep link to a censored event now shows it. Only censored events recorded after the deploy keep charts. |
| 197 | efd6c6a5 | Q10 | System Response tab as separate trends, one per row, linked time axis: Measured response, Input, Dead time and time constant, Rise time and settling, Overshoot, Slope, Error, Model fit; each only when the engine produced what it draws, response times drawn on the curve from the engine's values (settling band and Error only when the stored arrays reproduce the engine's number; decay ratio not drawn: engine fault on noisy data); per-trend "?" tip, zoom, Export CSV; Fit quality technical text removed and its tables standard. |
| 198 | c5831434 | 20 | System Response: an event whose stored charts are gone gets "Redraw from historian": a dialog in the Evaluate style (window, signals, trends; Reading the historian, Drawing, Done, auto-close; failure + Retry; Cancel stops the read), then Measured response, Input, Dead time and time constant, Rise time and settling, Overshoot, Slope and Error redrawn from the historian (GET `/api/hist/raw/cursor`, 120 s before the step to the event end; VP instead of OP on a VP to PV path) with every number from the engine's stored values, under one "Redrawn from the historian" line. Marks that need the engine's own number (setpoint, settling band, Error) only when the samples reproduce it. Model fit, Fit quality and Frequency say they exist only with the stored charts. Disabled past the historian's 90 days. Nothing is stored. |
| 199 | a21c64d5 | Q11 | **cplm-api + SQL:** accepted response events keep their record and quantities **90 days** (row `RESPONSE` 30 to 90) and their stored charts **30 days** (new row `RESPONSE_CHARTS`; the sweep deletes older RESPONSE charts while the event stays; never a kept model's or a pinned chart; no row = charts live with the event). Unreviewed system models age out with `RESPONSE` days, so 90 d too. API `retention.acceptedChartDays`. Plant `scripts/cpm-22-response-redraw-retention.sql` (+ rollback), fresh installs `database/scripts/70_cplm_response_redraw_retention.sql` + `migration/schema/03-traverse_cplm.sql`; release tooling directive `!chg199-cpm22` (VM-STEPS 6m). |
| 200 | 58fa0f56 | final browser test | Fixes from the final test of the changed pages (`docs/superpowers/plans/owner-review-reports/final-test.md`, 32 findings, + the controller's 9): redraw dialog shows Done and closes itself, lists only trends that will draw; trend labels never on a line or another label (labels move under the chart on a crowded / narrow chart), fewer value steps on charts of 200 px or less; Review dialog fits at 390 px; one number / unit format on System Response (no exponents, "(PV unit)²·s", 1,000 and up as whole numbers, below 0.0001 as "< 0.0001"); plain words on Fit quality / Frequency (no step codes, "Loop gain" / "Loop phase", log frequency axis), Export CSV in every chart head; every tab strip wraps at 600 px and below; Performance table readable at 390; Workbench gate head no longer clips the result, chart-missing title in words; every gate dialog titled "G8 · <gate>" with the loop under it; Historical Mode lane neutral for normal modes with the word ("Auto"); Replay package message without the error class. Not fixed (larger rework, next round): #24 Calculations repeats one sentence and mixes pill styles; #25 Historical empty range. |
| 201 | b37d0228 | 21 | Loop Registry: a full-width list of every loop (Loop with its description, Type in words, Plant unit by name, Valve position, Ready for analysis, ›) and a **Loop detail page** `/cpm/registry/<loop>` (Where it is, How it is controlled, Signals with source tag / unit / range / data, Ready for analysis checklist, Analysis settings, Linked loops, Changes; Edit loop, Retire / Restore loop, Resend to analysis). No ids, slugs, paths or codes; the editor uses the same words; old `?loop=` links open the loop's page. **cplm-api (additive read):** the loop record also carries `createdAt`, `updatedAt` and `sourceTags` (DCS source tag per signal). |
| 202 | e853c25a | owner 15 Nov | Governance in plain words: no event / entity / correlation ids, hashes, service names or permission keys on screen; "Record details" removed (the event panel is the one plain record: who, what, when, on what, before → after); entity and action labels in words ("Loops", the bulk resend in the "Resend to analysis" words). There is no audit-trail export: the full records stay in the audit service (owner question below). |
| 203 | 0de5a665 | follow-ups | Gate Configuration uses Governance's approval wording; "Resend to analysis" everywhere, including **cplm-api**'s linked-loops readiness message; the shared error panel shows plain words by status (permission, not found, no answer) instead of the server's text; Loop Registry valve-position "?" reachable on phone-width cards; three Governance layout fixes at 768 px. |

**Services updated:** `ams-frontend` and `cplm-api` (CHG-196, CHG-199). **One online SQL step after the cplm-api swap:** `ops/cpm-22-response-redraw-retention.sql` (CHG-199). No topic, no config, no Flink change (the jar is not rebuilt).

**Release (proposed v2.9.1):** manifest `migration/deploy/releases/v2.9.1.txt` (`ams-frontend`, `cplm-api`, directive `!chg199-cpm22`); build with `python migration/deploy/build-release.py --release v2.9.1 --skip-jar` from `feat/cpa-redesign` (build box `migration/.env` keeps `LOOP_ROOT_PREFIX=root.hdpe.cpm`); `--dry-run` prints the plan. Plant steps: load the two images, `deploy.sh --prod` recreates them, then (VM-STEPS 6m, after cplm-api is healthy) `docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < /tmp/v2.9.1/ops/cpm-22-response-redraw-retention.sql` (last line `cpm-22 OK | RESPONSE=90d RESPONSE_CHARTS=30d`). Users press Ctrl+F5 once. After the deploy run the chart-cap check query in `docs/superpowers/plans/owner-review-reports/task-13.md` and the accepted-charts query in `task-12.md`. Rollback: `cpm-22-response-redraw-retention.rollback.sql`, then the v2.9.0 `ams-frontend` and `cplm-api` images.

**Verification (0de5a665).** Full vitest 367 files / 3060 tests pass (CHG-203 run; earlier: 58fa0f56 controller run 2983 / 2984, only the TrendCore.trust flake); CHG-201 / 202 / 203 browser checks of their pages (107 screenshots, Day / Night, 1440 / 1000 / 768 / 390, no blocked call, no ids in a text scan); cplm-api build 0 warnings, CHG-201 `RegistryLoopFactsTests` 3 / 3, readiness tests 32 / 32. Before that (58fa0f56): Full vitest 360 files / 2984 tests (controller run, see below); `tsc --noEmit` 0; `npm run lint` clean; `lint:theme` 0 matches; `npm run build` clean; cplm-api build 0 warnings / 0 errors; cplm-api integration `ResponseChartRetention` + `ResponseEventsList` 12 / 12 on the lab database (it listens on host port 5436: set `CPLM_TEST_DB`, the helper defaults to 5433); release tooling `python -m pytest migration/deploy/test_release_blocks.py` 16 / 16; `build-release.py --release v2.9.1 --skip-jar --dry-run` shows 6m after the swap. **Final browser test (owner: once, at the end, changed pages only):** 617 screenshots of the changed pages at 1440 / 1000 / 768 / 390, Day and Night, read-only against the lab (no blocked call); 32 findings (3 high, 11 medium, 18 low) fixed in CHG-200 except #24 / #25 and parts of #8 / #20 / #21 / #22 / #26 (task-17.md); every fixed view re-shot (`docs/theme/redesign/evidence/final-2026-11-15-fixes/`). The redraw was run against the REAL lab historian on four events (needs the build prefix: lab `root.hdpev2.cpm`, plant `root.hdpe.cpm`; a plain `npm run build` bakes `root.site1.cpm` and reads nothing). Known flakes on a busy machine: `Designer/TrendCore.trust.test.tsx`, `config/GateConfigurationWrites.test.tsx` first case (pass alone).

**Not verifiable on the lab (no data there):** a real evaluation's evidence after Done; the Calculations 1.00-ratio value; G13 peers; Replay raw samples for FIC10401; the disabled Workbench ↗ state; System Response with real accepted-event charts (the lab's newest accepted events are from 2026-10-07, before CHG-105; since then only censored events), so the Response trends and the redraw were checked with mocked engine arrays, and a real Frequency (Bode) result.

**Open owner questions (not built):** an "Export CSV" of the audit trail for auditors (Governance no longer shows raw records); an "Open in Loop Explorer" link on the Loop detail page (the old panel links were not in the approved mockup); green still used for "Validated" / "Estimated" / "Good" / "Acknowledged" / "Active" (#22); how linked loops are added (no screen adds a plant-model relationship today); a `cplm-api` field for PV colouring (G3 band); the remaining Task 2 questions in `owner-review-2026-11-14/item0-sweep.md`. **Next round (technical text still on screen, app-wide, already in v2.9.0):** "Needs the cpm.manage permission" / "Needs cpm.config.validate …" hints, the connectivity banner's server detail ("Npgsql timeout", "gateway"), `ui/DataState` error text, the Approval note placeholder "hash-bound", the Governance Entity column repeating itself, filter dropdowns cutting long choices. **For the engine owner (not changed here):** model family chosen by loop type only; only three event types produced live; decay ratio wrong on noisy data; holdout prediction on the previous event's times and no live prediction band.

**Bundle built and verified (2026-11-15), not deployed (waits for the owner's go):** `D:/HMI_Project_Usama/AMS-release-v291/release-out/v2.9.1-20261115` (release worktree at 7e4b8f69; 177 MB, 43 checksums OK); images `ams-cpa-ams-frontend` 296645028b8e, `ams-cpa-cplm-api` 705f1255d7bf (both fingerprint PROD); the frontend bakes `root.hdpe.cpm` (no `root.site1.cpm` / `root.hdpev2.cpm`); source archive `src-7e4b8f69.tar.gz`; `ops/cpm-22` byte-identical to `scripts/`. Plant commands: AMS-open `docs/next-release/v2.9.1-VM-COMMANDS.md` (commit ab077a69 on `feat/v25-next-release`). **Lab :3000:** not rebuilt.

## CHG-204..211 — System Response engine fixes that need no SME decision (2026-11-17, branch feat/sr-engine-fixes, unreleased)

**Why.** The plant read-only checks of 17 Nov (`docs/system-response-prod-prechecks.md`) and the SME document (`docs/system-response-fixes-for-sme.md`) found engine gaps. The owner asked to fix the ones that need no SME decision. Plan: `docs/superpowers/plans/2026-11-17-system-response-engine-fixes.md`; each task test-first and reviewed.

| CHG | Commits | What changed |
|---|---|---|
| 204 | 08f88d51, 64aeb30b | PV-side tolerances scale with the loop's declared PV range (k = span / 100, so a 0–100 loop is unchanged): setpoint-step floor, ramp slope, settle stable band, minimum response, settling abs band, target band, noise floor, gain bound. The settle bands widen to the loop's own noise: σ = MAD of successive pre-step PV differences / (0.6745·√2), measured once when the event is detected and inherited by a superseding event; stable band = max(0.5·k, 1.5·4σ), noise floor = max(0.05·k, 0.5·1.5·4σ). Output-side (OP %) thresholds unchanged. Values a bundle sets in EU (`G12.step_min_input_eu`, `G12.settling_abs_band_pv_eu`, `G12.gain_abs_max`) are never scaled. A capture is never replaced while its event is open. |
| 205 | d3f40dd1 | Servo-step events are resampled to an even time grid (median spacing; PV linear, SP and OP zero-order hold) before the closed-loop estimator, which refused every plant setpoint step (historian 4–6 s apart). Subgate D output `resampled_grid_s`. Metrics, evidence and validation keep the raw samples. |
| 206 | 17d44a83 | Decay ratio by the textbook definition: a second peak only after the PV crosses back through its final value, both peaks above max(settling band, 4σ); otherwise not applicable. |
| 207 | 864d5d04 | Open events censored `ACTUATOR_CONSTRAINT` (applied input within 1 % of either end of the OP range for ≥ 10 s) or `REGION_EXIT` (PV outside `regionPvMin`/`regionPvMax` for ≥ 10 s); a bad sample neither starts nor breaks a dwell. **ams-frontend:** labels "Valve at its limit" and "PV left its operating region". |
| 208 | bf652744 | Model family from the declared process behaviour (registry EXPLICIT with a non-null class, or a per-sample override); otherwise the LIC tag rule. No plant loop declares one yet. |
| 209 | 585c7c2e, 1369987b | 95 % prediction band on the model check (G12 `prediction_interval` on the holdout's times; the page already draws it): linearised parameter standard errors + dead time by a secant over ±`thetaUncertaintyS` (u = h/√3) + the training free-run residual σ. Computed in a try/catch with a 2 s budget; a failure keeps `y_predict` and notes `prediction_band = NOT_COMPUTED`. |
| 210 | 33871e35 | Closed-loop (PEM) servo-step fits are centred on the pre-step steady state (was the event means, which over a step are not a steady state): the regression uses deviations from the pre-step means and y0 = yPre − K̂·(uPre − u0). The fit, holdout prediction, validation and band are no longer offset, and the gain bias is gone (test: y0 error 8.31 → 0.00, gain 1.951 → 1.9994 for a true 2.0). PEM method version 1.1.0. Found while building CHG-209; matters because CHG-205 turns this path on. |
| 211 | c6c0db48, bc07b423 | The model check (and `y_predict`, and the band) replays the previous accepted event from **that event's own pre-step state**, not from the current event's fitted level: self-regulating models start at the median of its valid pre-step PV (drift 0); integrating models start on its pre-step line (Theil-Sen slope, used only when |slope| > 2 × its standard error). The flat-line reference uses the same level; the band adds the start's own uncertainty. Subgate E records `holdout_start`; validation method `HOLDOUT_FREE_RUN_V2`. Fallback to today's start with fewer than 3 pre-step samples. Plant: 41-45 % of models are REJECTED `NO_IMPROVEMENT_OVER_BASELINE`, partly from this offset, so verdicts will shift after the deploy. |

**Final whole-branch review fixes (9f5b1096, 1d801e32, 1bef3126):** the valve-at-limit / region guards now see the event from its step (the first ~30 s before detection were unchecked); a region with min ≥ max is ignored (it would have censored every event); each result's identity names its own settings (evaluator cache keyed by the settings hash + PV span); new job arguments `g12-settle-noise-multiplier`, `g12-actuator-limit-band-fraction`, `g12-actuator-limit-dwell-s`, `g12-region-exit-dwell-s`; a drifting level holdout is judged against its pre-step trend (`baseline = TREND_BASELINE_PRE_STEP_LINE` in subgate E) instead of a flat line; closed-loop dead-time uncertainty = one grid step. Expect more `ACTUATOR_CONSTRAINT` / `REGION_EXIT` censors after the deploy (events that saturate right after the step).

**Owner decision 22 Nov, added to this batch (no new CHG number; System Response plan Phase 1, approved 22 Nov):** System Response captures events in **AUT only** (`docs/next-release/system-response-owner-decisions.md` §2). `ResponseCapture` now detects only when `ResponseJobConfig.capturesIn(mode)` is true: job argument `--response-capture-modes` (comma list, default `AUT`; Auto spellings AUTO / A / AUTOMATIC count as AUT, CAS / CASC / CASCADE as CAS; manual modes are refused; blank keeps AUT). The modes are part of the settings hash. Leaving a capture mode during an event censors it `MODE_TRANSFER`, so AUT → CAS behaves like AUT → MAN. `CplmNormalizedSample.isAutoMode()` is **not** changed: the short features, the authority artifact and the Overview "in auto mode" KPI keep counting CAS. Cascade and master/slave analysis are the next phase (add `CAS` + its own event type). Tests: `ResponseCaptureModesTest` (9); response package 185, config package 37, all pass. Expect fewer events on loops that run in CAS.

**Services updated:** Flink jar (`CplmResponseAnalysisJob`); `ams-frontend` (two labels, CHG-207). No migration, topic or config change (the five new job arguments are optional; the defaults apply without them).

**Deploy (when released):** build a release WITH the jar (`python migration/deploy/build-release.py --release <next>`, no `--skip-jar`). On the VM, cancel "AMS - CPLM Response Engine" and resubmit it **without state** with `migration/04b-submit-flink-jobs.sh`: `ResponseCapture`, `ResponseJobConfig` and `ResponseEvent` gained fields in keyed state. G12 identities (settings hash, `event_id`, `method_run_id`) change for loops without a bundle. The band and the model check start from **each loop's second accepted event after the deploy**: the stateless resubmit drops the stored previous event, so a loop's first accepted event has nothing to check against (E = waiting). Keep this in mind when comparing the verdict mix before and after. **Do not use `scripts/flink-upgrade-job.ps1` (savepoint upgrade) for this jar, and on the lab cancel the job rather than relying on a ZK-HA restore:** the capture's serialized form changed. Under a governing bundle the PV span, OP range and region are not part of the result identity (the bundle hash is), so a range edit changes results without changing their ids.

**Verification.** Response package 176 tests (87 before), plus the profile tests; `npx tsc` clean and vitest `src/components/Cpm` 1989 pass (CHG-207); every task passed a task review. Not yet: a lab replay (lab Flink down, lab data ends 7 Nov).

**Known limitation (found, not fixed):** on jittered historian data, after the CHG-205 resampling, a servo-step model's dead time comes out about one grid step short (test: 5.0 / 5.1 s for a true 10 s; exactly 10.0 s on an even grid). Interpolating SP/OP linearly did not change it (attempt reverted); the cause is open (likely the closed-loop estimator's delay search on the resampled grid). Servo steps are rare at the plant and the model check still validates them. For the engine owner.

**Not in this batch:** item 2 declarations, operating regions (SME); item 4 P / I / D in the engine and "tuning changed" (owner 22 Nov: P / I / D arrive over MQTT like PV / SP / OP; ingestion already maps them, the Flink sample and the response job's `ControllerSnapshot` are to build); λ and the averaging loops (SME); item 5b servo steps on integrating loops (engine owner); Cascade capture (next phase). Item 1 is settled: no bump-test capture in Manual (owner 22 Nov).

## CHG-212..215 — System Response Phase 2: controller tuning from P / I / D (2026-11-22, branch feat/sr-engine-fixes, unreleased)

**Why.** Owner decisions of 22 Nov (`docs/next-release/system-response-owner-decisions.md` §3) and the approved plan (`docs/next-release/system-response-implementation-plan.md`, Phase 2; "use the defaults now, the SME confirms later"): the plant publishes each loop's P, I and D over MQTT with PV / SP / OP. Until now the response job passed "tuning unknown", so the margins, the Bode plot and the tuning advice never ran.

| CHG | What changed |
|---|---|
| 212 | **2b + 2c.** `CplmNormalizedSample` reads the extra fields `p`, `i`, `d` (ingestion already maps P / I / D; anything not a finite number is null, never 0; the class stays a Flink POJO, so the Long Diagnostics state restores with the added fields). `controller/CentumTuning`: CENTUM ideal-form PID, Kc = (100 / P) x (OP span / PV span) in % output per PV unit, I and D in seconds (0 = off); no PV range = recorded but not usable. `ResponseCapture` keeps the loop's P / I / D changes (as long as the ring); each event carries the tuning in force at its step; a change of P, I or D after the step censors the event `TUNING_CHANGED` (live, at detection and on a supersede); first sight or a stop of the feed is not a change; a replacement capture keeps the history. New job argument `--g12-controller-scan-s` (default 1, CENTUM basic scan). |
| 213 | **2d, engine side.** Every result whose event had a known P carries `controller_snapshot` (form, kc, ti_s, td_s, action null, scan_s, raw_p, raw_i, raw_d, pv_span_eu, op_low_eu, op_high_eu, effective_from, source DCS, adapter_version CENTUM_PB_1.0, usable, reason) and `controller_snapshot_ref` = "ctl:" + hash of the values. cplm-api stores it (CHG-107, session "system response Updates", branch feat/sr-mine). |
| 214 | **2e.** Subgate F: the margins and Bode with the event's tuning; the plant does not publish the action, so the loop is taken as correctly acting (the gain carries the process gain's sign) and a reverse-acting process no longer reads as unstable; `controller_p_band_pct` (current P read back). Subgate H: an approved λ wins, else the **DEAD_TIME** rule (SIMC tight, λ = the model's dead time; owner default until the SME names averaging loops); outputs `lambda_source` (APPROVED / DEAD_TIME_RULE) and `p_band_pct` (the advice as a CENTUM band); a zero dead time waits with `DEAD_TIME_ZERO`. New job argument `--g12-lambda-rule DEAD_TIME|APPROVED_ONLY` (default DEAD_TIME). Both new arguments are in the settings hash. |
| 215 | **2f, ams-frontend.** Frequency tab: "Controller tuning" (the P, I, D the event ran under, since when), "Tuning advice" (never applied, λ and where it came from) and "Tuning history" (`GET /api/v1/cpm/loops/{loopId}/controller-tuning`, CHG-107; read only on that tab; an older cplm-api without the route shows no history). Labels: censor "Controller tuning changed"; `CONTROLLER_FORM_UNKNOWN` now reads "Tuning not received from the DCS". |

**Services updated:** Flink jar (`CplmResponseAnalysisJob`; `CplmNormalizedSample` is shared by every CPLM job, the change is additive); `ams-frontend`. cplm-api side in CHG-107 (merge feat/sr-mine before the release). No migration from this side.

**Deploy (when released):** as CHG-204..211: the Response job is resubmitted **without state** (`ResponseCapture` gained the tuning history). The other jobs restore from their savepoints: the sample's three new fields are nullable POJO fields. Until the plant publishes P / I / D every loop runs as before ("tuning not received"), nothing breaks.

**Verification.** Flink: 25 new tests (`CplmNormalizedSampleTuningTest` 4, `CentumTuningTest` 7, `ResponseCaptureTuningTest` 7, `ResponseTuningEvaluatorTest` 7); response package 210, full Flink suite run before the commit. Frontend: `TuningPanel.test.tsx` 7; `src/components/Cpm` 1997 pass; `tsc` clean; eslint clean on the changed files. Not yet: lab replay with P / I / D (the lab gateway does not publish them; a lab simulator field would be needed).

**Open:** whether the historian also keeps P / I / D (cpm_raw has no p, i, d) — cplm-api's tuning history covers the analysis need. The PID algorithm (PID / PI-D / I-PD) is taken as PID; it affects only the setpoint-response advice (I&C to confirm).

## CHG-106 — Plant day start setting: KPI days and evidence boundaries can follow the shifts (2026-11-22, branch feat/sr-mine, unreleased)

**Why:** Marun works 06:00–18:00 and 18:00–06:00 shifts. Since v2.9.0 the saved 12 h evidence sets end at 00:00 / 12:00 plant time, and the 24 h set and the daily KPI history run 00:00–00:00, so no saved set matches one shift. Proposal: `docs/next-release/shift-time-change.md` (AMS-open). Owner, 22 Nov: build it with the defaults; the SME confirms later.

**Change:** one setting, `PLANT_DAY_START` (HH:MM, a whole quarter hour; default `00:00` = no change).
- Flink: `PlantClock.withDayStart` / `dayStart()`; `isBoundary` puts 24 h at the day start and 12 h at the day start and twelve hours later. `EvidencePolicy` job argument `--plant-day-start` (default `00:00`; a bad value fails the submit, like an unknown zone); the startup log line names the day start.
- Submit scripts pass it to the long and fusion jobs: `migration/04b-submit-flink-jobs.sh`, `infra/docker/flink-submit-cplm.sh`, `infra/docker/flink-job-supervisor.sh`, `scripts/ensure_flink_jobs.py`.
- cplm-api: `Services/Kpi/PlantClock.cs` reads `Cpm:PlantDayStart` (compose `PLANT_DAY_START`). A plant day runs from one day start to the next and is **named by the date it starts on**; a bad value stops startup. `GET fleet/kpis/trend` and `GET fleet/kpis/loops` report `plantDay.dayStart`. The daily KPI job needed no change: it already re-stores every kept day whose stored end differs from the current day end.
- Compose: `Cpm__PlantDayStart` for cplm-api, `PLANT_DAY_START` for the two Flink submitters. `migration/.env.example` documents it.
- ams-frontend: the KPI history label reads "Asia/Tehran day from 06:00 (UTC+03:30)" when the day does not start at midnight (`kpiTrend.plantDayLabel`).

**Services updated:** Flink jar (long + fusion jobs), cplm-api, ams-frontend; compose. No migration, no topic.

**Tests:** Flink `PlantClockTest` 11 (+3), `EvidencePolicyTest` 8 (+2), `LongBoundaryEmissionTest` 3 (+1): 22 pass. cplm-api `PlantClockTests` + `FleetKpiDailyTests` (new: a 06:00 day and its naming; configuration and `Describe`; bad values; a day-start change re-stores the kept days at 06:00): 28 pass on the lab database. Frontend `kpiTrend.test.ts` 6 pass.

**Deploy:** ships in the System Response release (one jar). With the default nothing changes. To switch the plant: add `PLANT_DAY_START=06:00` to `migration/.env` **before** the Flink swap and `deploy.sh`. The long and fusion jobs must be resubmitted to take it (a full swap does that; their 12 h / 24 h verdicts refill within a day). cplm-api re-stores the kept KPI days on its first daily pass: only days whose gate results are still kept (14 d) can be recomputed; older days keep their midnight end and stay readable. Record the switch date in `prod_decision.md`.

**Confirmed 23 Nov (owner):** the shifts are exactly 06:00–18:00 / 18:00–06:00 every day and the daily production report runs 06:00–06:00. **Marun deploy step:** add `PLANT_DAY_START=06:00` to `migration/.env` before the System Response release's Flink swap and `deploy.sh` (no extra restart). Still open with the SME: whether a day is named by its start or its end date (default: start date).

## CHG-107 — Controller tuning history from the System Response results (2026-11-22, branch feat/sr-mine, unreleased)

**Why:** System Response plan Phase 2d. The plant will publish each loop's P / I / D on MQTT like PV / SP / OP (owner, 22 Nov). The response engine (CHG-212/213, CPA Redesign) puts the tuning on every G12 result whose event had a known P; cplm-api keeps it as a dated history and records which tuning each model was estimated under.

**Change (cplm-api):**
- `Services/ControllerSnapshotStore.cs` (new), called from `ResponseResultStore.ApplyAsync` in the result's transaction: reads `controller_snapshot_ref` + `controller_snapshot` and writes `cpm.controller_snapshot` (table from the v2.5 schema, already on the plant). One row per loop and tuning, from `effective_from` (the first sample with those values) until the next different tuning starts. A result whose tuning equals the row in force changes nothing (also after a stateless resubmit moves `effective_from` later); A → B → A gives three rows; a late result for an older tuning is closed by the newer row. Row id = v5 UUID of loop, ref and `effective_from` (idempotent re-delivery). `native` = the CENTUM values as received (P band %, I s, D s, PV span, OP range); `normalized` = ref, Kc, Ti, Td, action, scan, usable, reason. `vendor` CENTUM, `source` DCS, `imported_by` response-engine.
- `analytics.system_model.controller_snapshot_id` is set to the row the event ran under (a re-delivery without tuning keeps the link).
- New read API `GET /api/v1/cpm/loops/{loopId}/controller-tuning?limit=50` (`analytics.view`): `{ loopId, count, current, history[] }`, newest first, each row with `validFrom`, `validTo` (null = in force), `form`, `native`, `normalized`, `adapterVersion`, `source` (`Controllers/CpmControllerTuningController.cs`).

**Services updated:** cplm-api. No migration (the table and the model column exist; `ams_user` has ALL on schema `cpm`), no topic.

**Tests:** `ControllerSnapshotStoreTests` (6: stored once and linked; same tuning later continues the row; A → B → A; late older result; no tuning = no row; history API) + `ResponseResultStoreTests` (3) pass on the lab database.

**Depends on:** the engine's CHG-212/213 result fields. Until the plant publishes P / I / D (and that jar runs), results carry an empty ref and nothing is written.

## CHG-216..219 — System Response Phase 4 (2026-11-23, branch feat/sr-engine-fixes, unreleased; in progress)

Plan: `docs/next-release/system-response-implementation-plan.md`, Phase 4 (owner go 22 Nov; this session's user confirmed). Numbers reserved with session "system response Updates" (its CHG-108 bulk regions API, CHG-109 review queue).

| CHG | What changed |
|---|---|
| 217 | **Servo dead time about one read short on jittered data (known limitation of CHG-205/210) — fixed, with a trade-off.** Cause, measured on the lab bench (FOPDT Kp 2, theta 10 s, tau 30 s under PI, reads every 4-6 s): the resampler held the controller output from its last read, so on the even grid OP lagged by about half a read spacing, and the closed-loop fit could report the dead time only in whole grid steps. Fix: `EventDataset.resampledUniform` interpolates the input linearly (the setpoint stays held); servo events are resampled at **half** the median read spacing; `ClosedLoopPemEstimator` 1.2.0 carries two input terms on first order, so the dead time includes the fraction of a step (theta = (nk + f) ts from b1 / (b1 + b2)). Result (8 seeds, true 10 s): dead time mostly 7-10 s, was 5 s (sometimes 0); dead-time uncertainty stays one (now half-spacing) grid step. **Trade-off:** interpolating the input between reads borrows its next read, which in closed loop already contains the controller's reaction to PV noise, so the gain comes out about 3 % high (mean 2.06 for the true 2.0, was 2.00), and on this bench 4 of 8 servo models stay CANDIDATE on the model check's 2 % residual-bias rule (was 1 of 8). Kept because the dead time drives the margins and the SIMC advice far more than a 3 % gain error (advice gain ∝ 1 / (K · theta): a halved theta doubled the advised gain). Servo steps are rare at the plant. |
| 216 | **Setpoint steps on integrating (level) loops get a model** (SME item 5b; before, the legality table refused them: `PEM_NOT_INSTALLED_FOR_INTEGRATING`, 11 of the 44 plant setpoint steps since September). New `ClosedLoopIntegratingEstimator` (method `PEM_ARMAX_RATE` 1.0.0): the closed-loop prediction-error method on the **rate of change of the PV** on the same uniform grid as CHG-217, where an integrating process behaves like a self-regulating one; IPDT has no lag term, integrating-with-lag one; two input terms carry the fraction of a grid step in the dead time; the free run starts on the pre-step line. `EstimatorRegistry`: OP→PV servo steps of IPDT / INTEGRATOR_LAG loops go to it (legality `PEM_RATE_FOR_INTEGRATING`). Bench (`ResponseIntegratingServoTest`): IPDT Ki 0.02 PV/(%·s), dead time 10 s, under PI (Kc 2.5, Ti 80 s), reads every 4-6 s, 4 seeds: each estimated, mean Ki within 0.02 ± 0.004 and mean dead time within 10 ± 4 s. Excitation still has to come from the setpoint. |
| 218 | **Review shortlist on System Response** (about 600 models a day at Marun, 0 of 22,179 ever reviewed). With no loop chosen, the page keeps "Pick a loop" and lists **Models to review** under it, from the CHG-109 queue (`GET models/review-queue?site=&limit=200`, the header's site; area / unit filtered on the page): one row per loop and path - Loop, Path, New model (family and gain / time constant / dead time), Baseline (or "None yet"), Waiting (unreviewed models of that loop and path), Since; loops without a baseline first, then the oldest; 20 a page, a search when there are more. A row opens the loop on the Models tab, where the review happens as before; a review refreshes the list. Files: `api/cpm/reviewQueue.ts`, `response/ReviewShortlist.tsx`, `useReviewQueue` in `useResponse.ts`, `ResponseWorkspace.tsx`. Tests: `ResponseWorkspace.test.tsx` +1; all 27 System Response test files (171 tests) pass; tsc and eslint clean. |
| 214 (follow-up) | Lab end-to-end run, 23 Nov: a loop that sends P / I / D but declares no PV range had its tuning advice say `CONTROLLER_FORM_UNKNOWN`, which the screen reads "Tuning not received from the DCS" - wrong, the tuning was received. The unusable tuning now carries its reason (`ControllerSnapshot.unknown("PV_RANGE_NOT_SET")`, set by `CentumTuning`) and the advice reports it ("No PV range recorded"); with no tuning at all it still reads `CONTROLLER_FORM_UNKNOWN`. `ResponseTuningEvaluatorTest` +1; full Flink suite passes. |
| 215 (follow-up) | Lab browser check, 23 Nov, Frequency tab: "Tuning advice" and "Tuning history" now start after a gap (the rule the Fit quality tab uses after the candidates table), and the gain / phase crossing frequencies read rounded ("0.00422", was "0.0042220015595964555"). `responseSupport.crossings` + test. |
| 207 / 212 (follow-up) | Lab end-to-end run, 23 Nov: one output step whose event was censored early (the PV left its region, or the tuning changed) came out as **two** censored events 5 s apart. The historian grid caught the move part-way (OP 40 -> 42.5 -> 45), and the first event closed about 35 s after its step, still inside the detection window, so the detector found the second half of the same move one sample after the excluded step time. `ResponseCapture.alreadyCaptured`: a candidate within the step dwell (`eventDwellS`, 15 s) of the last event's step is that same move. `CensoredStepReopenTest` (2) reproduced it before the fix; full Flink suite passes. |
| 219 (engine part) | The property catalogue lists the Response job as a consumer of `G2r.pv_region_min / max` (`scripts/gen-property-catalogue.py` EXTRA_CONSUMERS): since CHG-207 it censors events on REGION_EXIT, but its CAPABILITY record did not name the region, so a region deployment did not wait for its ACK. Catalogue regenerated (4 copies), catalogue_hash 8bbcbbbb → aee93593; `factory-layer.json` regenerated by `FactoryLayerParityTest -Dfactory.layer.write=true` and copied to contracts/ and cplm-api Config/. |

| 219 (screen) | **Gate Configuration: Per-loop settings**, the owner-approved design `docs/next-release/gate-configuration-per-loop-design.md`, on the CHG-108 API. The view toggle becomes Effective \| Bundles \| Per-loop settings (`view=per-loop&batch=`); Effective and Bundles are unchanged. One table per site (the header's site, the open loop's, or the only one), filtered by the header's area / unit: Loop, Type, PV range, Region min, Region max, Source (Own / Plant-wide / None), Pending (the open batch's state for the loop). "Edit regions" turns the region cells into inputs; Save sends only the changed rows as one batch (both empty clears a loop's own region; one value, text or min ≥ max is refused on its row; a region outside the PV range is flagged). The batch opens in a panel above the table: each loop with its draft / deployment state; "Approve" (someone else's batch), "Approve alone (Admin)" (the author as Admin / SuperAdmin), disabled "Needs a second person" (the author otherwise), then Deploy; while a deployment runs the panel re-reads every 4 s. After a plant-wide change: "N loops have their own settings on the previous plant-wide settings." with "Prepare their new versions" (re-stack, the batch opens in the same panel). Files: `api/cpm/configRegions.ts`, `config/PerLoopSettings.tsx`, `RegionBatchPanel.tsx`, `regionEdit.ts`, `useConfigRegions.ts`, the workspace toggle, `styles/cpm-config.css`. Tests: `regionEdit.test.ts` 8, `PerLoopSettings.test.tsx` 5; all 20 Gate Configuration test files (120 tests) pass; tsc and eslint clean. Follow-up from the Gate Configuration end-to-end check (23 Nov): approve / deploy answer 200 with per-row errors (expired approval, no worker, self-approval refused) - each now shows on its row; a re-stack that prepared no draft lists its reasons and opens no batch; a batch row without a region reads "No region" (was "Cleared", wrong for re-stack rows); the table and the stale notice are read again when the batch's deployments finish. Lab browser check (23 Nov): cplm-api leaves null fields out of its answers, so a loop with its own bundle but no region came back without `regionMin` / `regionMax`, and "Edit regions" counted it as a change at once ("Save 1 change" with nothing edited); the client now fills absent fields with null for regions and batch rows (`configRegions.ts`), and the test fixtures send rows the way the server does. |

**Services updated so far:** Flink jar (Response job; catalogue resources), cplm-api (catalogue + factory-layer copies), ams-frontend (generated catalogue module; Per-loop settings view; review shortlist). Deploy as Phase 2: one release, Response job resubmitted without state; cplm-api and the jar must ship together (catalogue hash).

## CHG-108 — Per-loop settings apart from the plant-wide ones: bulk operating regions and re-stack on a new plant-wide base (2026-11-22, branch feat/sr-mine, unreleased)

**Why:** owner, 22 Nov: operating regions for many loops at once (System Response plan Phase 4), a way to update them later, and a proper place for per-loop settings that stays apart from the plant-wide settings. Exactly one bundle governs a loop (its LOOP bundle over its PROFILE over the SITE bundle; `EffectiveBundleSelector`, by design, so every result names one configuration). Two consequences were wrong: a new LOOP draft started from the build's factory layers, not from the plant-wide bundle the loop ran under; and a later plant-wide change never reached a loop that had its own bundle.

**Change (cplm-api):**
- `ConfigStore.CreateDraftAsync`: a LOOP / PROFILE draft started from a bundle of another scope gets its own empty layer on top (`WithOwnLayer`), so it can start from the active PROFILE / SITE bundle; optional `layersOverride` for an exact layer stack.
- `Services/Config/RegionBulkService.cs`: one validated LOOP draft per row (`G2r.pv_region_min` / `_max`; both null clears), built on the bundle the loop runs under now; errors per row (unknown or retired loop, listed twice, one bound, min ≥ max); a warning when the region reaches outside the declared PV range. `CurrentAsync`: every active loop's region now, its source bundle and its PV range.
- `Services/Config/LoopSettingsService.cs`: the loops whose own bundle sits on another plant-wide base than the one they would run under without it (`StaleAsync`), and their re-stack: a new LOOP draft = the current plant-wide layers + the loop's own LOOP layer, unchanged (`RestackAsync`).
- `Services/Config/ConfigBatchService.cs`: drafts created together carry `[batch <id> regions|restack]` at the start of their note; the batch is approved by a second person (self-approval refused per draft; owner, 22 Nov: an Admin or SuperAdmin may approve their own drafts, recorded as `[self-approved as <role>]` in the approval note and `selfApproved` in the audit) and deployed (one deployment per bundle, active on the workers' ACKs) in one call each.
- API (`Controllers/CpmConfigRegionsController.cs`, base `/api/v1/cpm/configuration`): `GET regions?site=`, `POST regions` `{regions:[{loopId,pvMin,pvMax}], note}` (≤ 200 rows), `GET loop-settings/stale?site=`, `POST loop-settings/restack` `{site, loopIds?, note}`, `GET batches/{batchId}?site=`, `POST batches/{batchId}/approve?site=` `{note, validityHours}`, `POST batches/{batchId}/deploy?site=`. Policies: `cpm.config.read` / `.draft` / `.approve` / `.activate`, as for one bundle. Audit: `CONFIG_DRAFT_CREATED` / `CONFIG_DRAFT_APPROVED` per draft, `CONFIG_REGION_BATCH_CREATED` / `CONFIG_RESTACK_BATCH_CREATED` per batch.

**Services updated:** cplm-api. No migration (the batch is marked in the existing `note` column), no Flink change: a deployed region reaches the running jobs through the existing gate-config broadcast (no restart).

**Tests:** `RegionBulkServiceTests` 8 (rows and errors; batch approve by another user and deploy; Admin / SuperAdmin self-approval recorded, an Engineer refused; update on the active LOOP bundle and clear; a loop under an active PROFILE bundle keeps that content; the current table; a new plant-wide profile makes a loop with its own region stale and the re-stack keeps both; named re-stack and an unchanged base) plus `ConfigLifecycleTests`, `ConfigEffectiveSummaryTests`, `EvaluationApiTests`, `LoopRetireTests`: 32 pass on the lab database.

**Screen:** CPA Redesign, CHG-219 (Gate Configuration: "Plant-wide" and "Per-loop" areas, the bulk region table, the re-stack prompt after a plant-wide change).

## CHG-109 — Model review queue: one row per loop and path to review (2026-11-23, branch feat/sr-mine, unreleased)

**Why:** System Response plan Phase 4. About 600 models arrive a day at Marun and none has ever been reviewed (0 of 22,179). The CHG-218 review shortlist (CPA Updates) needs one row per loop instead of every model.

**Change (cplm-api):** `GET /api/v1/cpm/models/review-queue?site=&limit=100` (`analytics.view`, limit 1-500), `Services/ModelReviewQueue.cs` + `CpmModelsController.ReviewQueue`. One row per active loop and path that has a VALIDATED model with no review decision: `candidate` (the newest such model: id, revision, family, state, createdAt, createdFromEvent, gain = process_gain or integrating_gain, timeConstant, deadTime from the model parameters; fitImprovement and validationRmse from the metrics of the event it was estimated on), `baseline` (the ACTIVE_BASELINE of that loop / path, or null), `pendingCount` (unreviewed VALIDATED models of that loop / path), `lastReviewedAt`. Loops without a baseline first, then the oldest candidate. Retired loops are left out. The per-loop page keeps `GET loops/{id}/models`.

**Services updated:** cplm-api. No migration (reads `analytics.system_model`, `analytics.response_metric`, `cpm.loop_registry`; the model table holds ~16-22 k rows at Marun after the 14-day purge of unreviewed models, so the per-loop DISTINCT ON is cheap).

**Tests:** `ModelReviewQueueTests` 2 (newest unreviewed candidate per loop, baseline, pending count, last review, metrics; no-baseline first; reviewed and retired loops left out; site filter and limit) pass on the lab database.

## CHG-108 follow-up — Gate Configuration gaps #5 and #8a (2026-11-23, branch feat/sr-mine, unreleased)

**Why:** the Gate Configuration end-to-end check (CPA Updates, `docs/next-release/gate-configuration-e2e-check.md`) found that Approve was refused or impossible where the owner wants it allowed, and that a batch was looked up among only 200 bundles. Owner, 23 Nov: fix #3 (UI, CPA Updates), #5 and #8a in this release; Admin / SuperAdmin self-approval applies to **every** Gate Configuration approval; a **SuperAdmin** counts as ControlAuthority.

**Change (cplm-api):**
- #5: `CpmConfigurationController.Approve` (the editor's single-bundle path) now follows the same rule as the batch path: a second person, except an Admin or SuperAdmin may approve their own draft, recorded as `[self-approved as <role>]` in the approval note and `selfApproved` / `role` in the `CONFIG_DRAFT_APPROVED` audit. `ConfigStore.ApproveAsync`: a SuperAdmin (or the ControlAuthority role, which no user held) may approve site-wide / objective / test-permission changes, an Admin may not; an APPROVED bundle whose approval has expired can be approved again (a valid approval still refuses a second one). `ConfigStore.SelfApprovingRoles` / `ControlAuthorityRoles` hold the two role lists; the batch path re-approves expired approvals too.
- #8a: `ConfigStore.ListByNotePrefixAsync` selects a batch's drafts by their marker in the database; `ConfigBatchService` no longer filters the 200 newest LOOP bundles.

**Services updated:** cplm-api. No migration.

**Tests:** new `GateApprovalRulesTests` 3 (editor: Admin self-approval recorded, Engineer refused, a second person allowed; site-wide: Admin refused, SuperAdmin allowed, alone too; expired approval re-approved, a valid one refused) and `RegionBulkServiceTests` +1 (a batch found whole behind 205 newer LOOP bundles); with `ConfigLifecycleTests`, `ConfigEffectiveSummaryTests`, `ConfigLibraryTests`: 29 pass on the lab database.

## CHG-220 — Gate Configuration gaps #3 and #5, the screens (2026-11-23, branch feat/sr-engine-fixes, unreleased)

**Why:** the same Gate Configuration check. #3: a loop's (or class's) first own bundle started from the factory layers, so activating it dropped the plant-wide changes the loop ran under, silently. #5: the editor offered Approve where the server refuses it. Owner, 23 Nov: fix both in this release; the server side of #5 and #8a is the CHG-108 follow-up above.

**Change (ams-frontend):**
- #3: `DraftBundleDialog` - a level with no version yet starts from the active bundle of the nearest level above (LOOP: PROFILE, else SITE; PROFILE: SITE), the same base the per-loop re-stack uses; the factory layers only when nothing above is active. "Starts from" says it ("PROFILE v2" + its state); Create draft waits until the levels above are read.
- #5: `approvalRules.ts` (new) holds the one approval rule for the editor and Per-loop settings: a second person, or the author as Admin / SuperAdmin ("Approve alone (Admin)"); a SITE bundle, or the bundle's own change to `G3.objective_type` / `G14.allowed_evidence_types`, needs a SuperAdmin. Approve stays off with that reason where the server would refuse. An expired approval can be given again and reopens Edit. Governance's approval rules say the new rules.

**Services updated:** ams-frontend. No migration, no Flink change.

**Tests:** `DraftBundleDialog.test.tsx` +5 (first version from the active PROFILE, else SITE, else factory; says it; waits for the levels above), `approvalRules.test.ts` 3, `lifecycle.test.ts` +3; the new ones fail on the old code. All 276 CPM test files pass; tsc and eslint clean.

**Follow-up, same day (owner: every Gate Configuration fix goes into this release; the API side is the system response Updates session's):**
- Gap 2: the worker tile reads "N of M run another version" and the Effective view names the version each such worker runs (cplm-api `workers[].runs`); a deployment waiting for a later effective time says "takes effect …" in its row.
- Gap 4: Roll back only on the scope's current deployment, labelled "Roll back to vN" from cplm-api's `rollbackTarget`; the dialog no longer works the target out itself; otherwise it says why ("Only the version running now can be rolled back." / "There is no earlier version to go back to now.").
- Gap 6: when a version's deployment stops moving, the version, the level lists and the effective views are read again (state and Activate change without a reload); a rollback re-reads every version.
- Gap 7: the shadow comparison is read again until the run ends (it stopped at "Submitted"), kept per run, and a run of other content is not shown as the draft's comparison.
- Minors: Effective from must be an ISO date and time (said before sending); a 400 without an error shows the server's title, not "HTTP 400"; a saved edit's new ETag is cached at once, so two quick edits are no longer refused as stale.
- Governance: a validated version "Waits for approval." (not "an independent approver").
- Lab retest: until the deployments are read, Roll back says "Reading the deployments…" (it read "Only the version running now can be rolled back." for the running version in the first seconds).

**Tests:** `useConfig.test.tsx` 2 (new), `DeploymentsTab.test.ts` 2 (new), `ShadowComparison.test.tsx` +2, `lifecycle.test.ts` +1, `configSupport.workers.test.ts` +2, `GateConfigurationWrites.test.tsx` rollback case updated; the new ones fail on the old code. All config + Governance tests pass; tsc and eslint clean.

## CHG-108 follow-up 2 — Gate Configuration gaps #1, #2, #4, #7, #9, server side (2026-11-23, branch feat/sr-mine, unreleased)

**Why:** owner, 23 Nov (relayed by CPA Updates): every gap of the Gate Configuration end-to-end check goes into this release. Screens: CPA Updates (gaps 2, 4, 6, 7 and the two minors).

**Change (cplm-api):**
- #1: `Services/Config/LoopEffective.cs` resolves a loop's values the engine's way: FACTORY with the loop's class pack over it, then the bundle's SITE / PROFILE / LOOP layers (pack values reported with source PROFILE). Used by `GET configuration/effective` (was the bundle's own resolution: a SITE bundle, or a LOOP bundle stacked on one, read FACTORY values for 36-42 of 48 properties) and by the shadow run of a draft.
- #2a: `GET configuration/effective` gives each worker `runs: { bundleId, version, scopeKind } | null` = the bundle it applied last for the loop's scopes (newest APPLY ACK per scope, LOOP over PROFILE over SITE), which differs from the active bundle while a deployment is partial (`ConfigDeploymentService.WorkerRunsAsync`).
- #2b: a deployment scheduled for the future is never ACTIVE_VERIFIED before its effective time, and the probe window counts from the later of its last move and that time.
- #4: rollback only from the scope's CURRENT deployment (config_active) with no rollback of it in flight, to the bundle of the newest ACTIVE_VERIFIED deployment of the scope created before it with another bundle (`RollbackTargetAsync`; 409 otherwise, also for a first version). The deployment shape: `active` = the scope's current deployment (an older one keeps ACTIVE_VERIFIED), `rollbackTarget: { bundleId, version } | null`, non-null exactly when a rollback is accepted.
- #7: the shadow comparison refreshes the run's state from Flink first (it stayed SUBMITTED until something read the run). A draft edit already cleared the old comparison.
- #9: a deployment left SCHEDULED or PREPARED by a failed Kafka publish is swept after a minute: the PREPARE / APPLY message is sent again; past the ACK window it is ACTIVATION_FAILED "the workers could not be reached" (was: stuck for ever, bundle uneditable).
- `ConfigDeploymentService` is split in two files (state machine; rollback and worker runs) to stay under the file-size limit.

**Services updated:** cplm-api. No migration, no Flink change.

**Tests:** new `GateDeploymentGapsTests` 6 (class pack under a SITE bundle; partial deployment runs; future effective time; rollback current-only / first version / no second click; lost PREPARE re-sent then failed; comparison refreshes the run); with the approval, region, review-queue, tuning and config tests: 43 pass on the lab database.

**Follow-up (lab retest, 23 Nov):** gap #7's comparison took 13-30 s and sometimes failed (read timeout): TimescaleDB's ColumnarScan estimated ~100,000 SHADOW rows for one run (0 actual), the 2.3 M plan cost crossed `jit_above_cost` and JIT compilation alone took ~8.7 s. `ShadowComparison` now reads the shadow rows by run id, then the LIVE rows of exactly those windows (`unnest` join), with `SET LOCAL jit = off` for that transaction only (the database setting is unchanged). Also fixed on the way: the projection reads `created_at`, which the "before" row never carried, so every compared window threw. `GateDeploymentGapsTests` +1 (one shadow window compared with its LIVE window, one without a LIVE window not compared); 27 config / approval / region / gap tests pass. **Second follow-up (lab, 23 Nov, cplm-api sr-20a97e05 still 6-11 s with 0 shadow rows):** the shadow read's `ORDER BY window_end` made TimescaleDB walk and decompress every chunk in time order (7.3 s for 0 rows; 18 ms without it), so the rows are now sorted in C#; the LIVE read now repeats the loop list (`loop_id = ANY`) and the window_end range as plain filters, because the `unnest` join alone gave no chunk exclusion and decompressed every chunk's LIVE rows (5.9 s for 8 windows; now 5 ms for one loop today, 13 ms in compressed August chunks, 121 ms for the worst case spanning every chunk; same rows). 27 tests pass again.

## CHG-223 — "Use plant-wide settings": remove a loop's own gate settings (2026-11-23, branch feat/sr-engine-fixes, unreleased)

**Why:** owner, 23 Nov. Clearing a loop's operating region left the loop with its own LOOP bundle that only restated the plant-wide values; nothing could drop a loop's own settings, and such a loop no longer followed later plant-wide (PROFILE / SITE) changes (it showed up on the re-stack list after every plant-wide change).

**Change:**
- Flink: a LOOP version whose resolved block carries `"inherit": {"loop_id": ...}` is stored and acknowledged like any bundle, but `EffectiveBundleSelector` passes over it to the PROFILE (else SITE) bundle in force, else the class pack; a newer own version governs again. `GateConfigBundle.inherits`; a marker on another scope is refused at PREPARE.
- cplm-api: `POST /api/v1/cpm/configuration/loop-settings/inherit` {site, loopIds (1-200), note} makes one batch of validated drafts holding the plant-wide layers (the re-stack's base rule, `LoopSettingsService.PlantWideAsync`), approved and deployed through the existing batch endpoints; once a marker verifies (probe window, ~5 min) the loop's `cpm.config_active` LOOP row is deleted and its previous own version SUPERSEDED, so regions / effective / stale / summary read the loop under the plant-wide bundle. A marker cannot be edited; `inherits` on drafts, summaries and batch rows; a later own version supersedes a marker; rolling back a later own version re-deploys the marker.
- Screen: the Gate Configuration redesign (CHG-221, system response Updates session) adds "Use plant-wide settings" on Operating regions and the loop page.

**Services updated:** Flink jar (every CPLM job; the marker must be understood by every worker before one is deployed) and cplm-api, shipped together. No migration.

**Tests:** `EffectiveBundleSelectorTest` +3 (marker falls back to the PROFILE bundle and a newer own version governs again; no plant-wide bundle -> class pack; only a LOOP version can be a marker), `LoopInheritTests` 7 (marker content and hash, no edit, endpoint rows and reasons, deploy drops the loop's row and every read shows the profile bundle, factory base without a plant-wide bundle, later region edit on the plant-wide base, rollback re-deploys the marker) on the lab database; with the region / approval / deployment-gap tests 26 pass.

## CHG-224 — Gate property values: what is really used, and where it is set (2026-11-23, branch feat/sr-engine-fixes, unreleased)

**Why:** owner, 23 Nov. The Gate Configuration page listed 165 properties per loop: 60 read "No value / unset" although the system used a value from elsewhere (Loop Registry, evidence retention, a fixed or worked-out rule), 40 showed a number nothing used, a few showed a number other than the one applied (G12 step / settling band / gain limit are scaled to the PV range), and edits to 55 properties were accepted although they changed nothing. Design and owner decisions: `docs/next-release/gate-property-values-design.md` (section 0); per-property detail: `docs/next-release/gate-property-sources-inventory.md`.

**Change (cplm-api):**
- New embedded source map `Config/property-sources.json` + `Config/PropertySources.cs`: one entry per catalogue property - kind (EDITABLE 61, DECISION 2, REGISTRY 3, RETENTION 17, AUTOMATIC_FIXED 43, AUTOMATIC_DERIVED 17, NOT_APPLIED 22), editable, plain sentence, where it is set. EDITABLE + DECISION = exactly the properties the engine applies, minus the G6 / G7 / G9 copies of G5 values and the unused G7 / G8 / G10 roles.
- `GET configuration/effective` adds `entries[]` {property, gate, kind, editable, value (in use for the loop), configured, level, setIn, registryField, basis, unit} (`Services/Config/EffectiveEntries*.cs`, `LoopValueReads.cs`: registry, retention rows, latest validated dead time, latest sample interval; the G12 span scaling shown as applied). `GET configuration/catalogue` adds kind, editable, setIn, registryField.
- Edits: a draft cannot set a non-editable property (plain reason with where it is changed); `reset` removes such a stored value; every new draft drops non-editable values from its non-factory layers; Validate names any left; the cleanup never raises the change class; the re-stack "stale" check compares after cleanup.
- Approval: only a site-wide bundle needs a SuperAdmin (the control goal and the accepted proof are no longer edited here). Governance How-to-read says so (frontend).
- Screens: the Gate Configuration redesign (CHG-221) lists only editable properties, with the value in use and where it comes from.

**Services updated:** cplm-api (+ ams-frontend for the Governance sentence and the redesign). No migration, no Flink change, the catalogue file is unchanged.

**Tests:** `PropertySourcesTests` (no database) and `GatePropertyValuesTests` (lab database), 15 new; the config filter (Config, RegionBulk, GateApproval, GateDeploymentGaps, LoopInherit, PropertySources, GatePropertyValues, PropertyCatalogue) 70 pass.

**Re-check follow-up (23 Nov):** a value below 0.01 in Values in use and its hover text is now written as a plain decimal with two significant digits (`0.000000001`, `0.0035`), never `1E-09`; `EffectiveEntries.Fmt`, new `EffectiveNumberFormatTests` (11, no database). Services updated: cplm-api.

**Found, not changed here:** the class packs TEMP_SLOW_SELF_REG and PRESSURE_VAPOUR_SLOW set `G9.role` PRIMARY, which validation forbids (R07), so no loop or class bundle for temperature or vapour-pressure loops passes Validate - decision pending (owner / SME).

## CHG-225 — Valve geometry never decides alone on slow temperature and vapour-pressure loops (2026-11-23, branch feat/sr-engine-fixes, unreleased)

**Why:** owner, 23 Nov, found during CHG-224. The class packs TEMP_SLOW_SELF_REG and PRESSURE_VAPOUR_SLOW set `G9.role` PRIMARY with "geometry alone" allowed, so valve geometry (the PV-OP plot) could be the only evidence of a valve diagnosis on those loops - against rule R07 ("phase geometry can never be decisive on its own"), which Validate enforces, so no loop or class bundle for those loops could be approved. On a slow loop the PV-OP plot loops for almost any oscillation cause, so geometry is weakest exactly there; valve diagnosis needs independent evidence and confirmation. Plant impact (read-only query `docs/next-release/chg225-geometry-impact.sql`, 23 Nov): only TEMP_SLOW_SELF_REG is used (15 active TIC loops, no vapour-pressure loop); over 14 days 2.4 % of the 12 h and 3.5 % of the 24 h temperature verdicts rested on geometry (8 / 7 of 35 loops), 576 / 1,056 of them without qualified stiction evidence; one loop's current verdict changes (TIC80105, suspected final element nonlinearity 0.89 -> no valve diagnosis).

**Change (Flink + the pack copies):** both packs now `G9.role` SUPPORTING with geometry alone forbidden, like every other pack: `CplmLoopDynamicsProfilePacks.java`, `loop-dynamics-profiles.yaml`, and `factory-layer.json` (contracts, Flink resources, cplm-api). A geometry-only verdict on those loops becomes "insufficient evidence" (no valve diagnosis); verdicts with stiction, shape, cross-correlation or cycle evidence are unchanged.

**Services updated:** Flink jar (all CPLM jobs) and cplm-api (its factory layer), shipped together. No migration.

**Tests:** Flink `CplmLoopDynamicsAwareTest.geometryAloneCannotSelectOnSlowTemperatureOrVapourLoops` (failed before the fix); cplm-api `ClassPackValidityTests` (every pack as a new draft starts passes Validate; the two slow packs are SUPPORTING); config filter 79 pass on the lab database.

**Also (owner, 23 Nov):** the UNKNOWN pack (loops of an unrecognised type) allowed G5 / G6 periods up to 24 h with 5 cycles, which needs 5 days of history while the long windows keep 24 h (87,000 s), so Validate and the workers refused any bundle for such a loop; its longest period is now 17,280 s (4.8 h, 5 cycles fit 24 h) in the Java pack, the YAML and the three factory-layer copies. Nothing detectable is lost: 5 cycles of a period above 4.8 h never fit a 24 h window.

**Guards:** Flink `everyPacksCyclesFitTheKeptHistory` (every pack's period x cycles within the kept history) and cplm-api `ClassPackValidityTests` over all seven packs.

## CHG-222 — "Try on past data" (shadow run): always linked to its change, and its windows meet the live ones (2026-11-23, branch feat/sr-mine, unreleased)

**Why:** lab retest of the Gate Configuration gaps (cpa updates, 23 Nov): (a) starting a shadow run takes ~29 s (Flink submit); a browser that gave up at 30 s cancelled the request after the run existed, so the change was never linked to it and the run held a Flink slot (an orphan); (d) the historical replay evaluates 24 h tumbling windows at an offset taken from the data's own start, so a 2 h shadow over 04:53-06:53 became one window 22 Nov 11:28 -> 23 Nov 11:28 while the loop's LIVE 24 h windows end on quarter hours (06:00): the comparison never had a window to pair, "0 compared" for every shadow shorter than a day, and the approver saw no before / after.

**Change (cplm-api):**
- `CpmConfigurationController.Shadow`: once the run is requested, the Flink submit and the link to the change use a token the client cannot cancel.
- `Services/Config/ShadowWindow.cs` (new): `Plan(newestLiveEnd, now, hours)` ends the run on the loop's newest LIVE 24 h window end (fallback: now floored to the quarter hour), covers whole days (hours rounded up, 1 to 7 days) and passes `offset = end mod 24 h`, so every shadow window ends exactly where a LIVE window ends.
- `ShadowComparison.NewestLive24hEndAsync`: `max(window_end)` of the loop's LIVE 24 h rows in the last 8 days, JIT off for that transaction (lab: 31 ms planning, 1.6 ms execution). `GetWindowOffsetMsAsync` is no longer used by the shadow action.

**Services updated:** cplm-api. No migration, no Flink change, no new setting.

**Script to run:** none (cplm-api image only).

**Tests:** `ShadowWindowTests` 4 (newest end, whole days capped at 7, quarter-hour fallback, offset inside a day), `ShadowRunTests` 2 (a client giving up during the submit still gets the run linked; the run is planned on the newest LIVE 24 h window) plus the Gate Configuration sets: 30 pass on the lab database.

## CHG-221 — Gate Configuration as a guided journey (2026-11-23, branch feat/sr-mine, unreleased)

**Why (owner, 23 Nov 2026):** Gate Configuration had two loop searches, lost the loop context between its views (Effective | Bundles | Per-loop settings) and hid the lifecycle of a change. The owner approved the mockups for one guided journey.

**What:**
- Routes: `/cpm/config` (start page: one loop search, four cards, changes in progress, running now), `/cpm/config/loops/:id`, `/cpm/config/types/:profile`, `/cpm/config/plant/:site` (scope pages), `/cpm/config/changes/:id?step=` (change page with five steps: Edit, Check, Try on past data, Approve, Deploy), `/cpm/config/regions` (Operating regions).
- Dialogs: Change settings, Edit region, Edit regions, Use plant-wide settings, Update them.
- The old workspace is removed (GateConfigurationWorkspace, EffectiveLoops, BundlesView, BundleVersionPanel, LoopEffective, EditorView, DraftBundleDialog, PerLoopSettings, WorkersDialog, DetailsDialog). The rule for where a new version starts from now lives in `startChange.ts`.
- Old `?loop=` / `?view=` / `?bundle=` addresses redirect to the new routes; `configHref` builds the new routes.
- Permission reasons in plain words, shown once per group of buttons ("Needs permission to prepare changes", "…to check changes", "…to try changes", "…to deploy changes", "…to roll back"); no permission codes on screen (a text guard test checks every page state). How to read is five plain lines. Every removed or reworded text is listed in `docs/theme/redesign/text-changes.md` (CHG-221).
- Start page: the four cards became one filter bar like the other pages (loop search, Loop type, Whole plant, Operating regions) — owner, 23 Nov.
- Re-check of 007eebcc (cpa updates): a bare `?loop=` (the loop the app carries between pages) no longer counts as an old link, so Gate Configuration opens its start page with that loop in the search instead of jumping to the loop page, and the back link from a loop page reaches the start page again. A loop chosen in the search becomes the carried loop. "Whole plant" offers only the header's plant when one is chosen; the Operating regions button fills its row on a phone; the start-page tables fill their card below 900 px.
- Re-check items 5 and 6 (owner, 24 Nov, "fix all of them"), cplm-api + ams-frontend: (5) the Check step's Now and New columns are both worked out the engine's way, the loop type's class pack under every layer: GET `configuration/drafts/{id}` gains `below` (what the scope's loops run without this version) and `effective` (with it) (`BundleBelow.cs`; a loop version takes its pack from the registry's loop type; a plant version keeps FACTORY alone), and the page compares `below` with `effective` (or, with an earlier version of the same level, that version's `effective` with this one's) - never one side each way (`checkSides`). Before, a first loop-type version compared with factory values and listed the pack values its loops already run as changes; mixing the two ways would list the pack as changes on a type version started from the plant's version (it holds no copy of the pack; review finding, fixed before commit). The Check table waits while the earlier version is read. (6) GET `configuration/drafts/{id}/shadow` gains `unchanged` (the compared windows that kept their result, per diagnosis), and "Same result" names them ("Same result in all 12 compared windows: No problem found 10 · Oscillation confirmed 2"). No migration, no Flink restart.
- Round 4 re-check of 77b3afee (owner, 24 Nov, "yes"), cplm-api + ams-frontend: (1) the Edit step shows the values Check compares - GET `configuration/drafts/{id}` also gives `belowSources` / `effectiveSources` (where each engine-way value comes from; a class pack value is PROFILE, "Loop type"), and the setting list, its value and the edit panel's Inherited read them (`shownValue`, `engineInherited`); a type version started from the plant's version read "Effective — · Worked out automatically · Inherited —" while Check showed the type's value. The PATCH answer carries both engine-way sides too, so the Edit step never shows the own resolution between an edit and the re-read (review finding). (2) On a phone (≤ 600 px) each "Changes in progress" row is two lines (change · next step, then started · Continue), so Continue is never off the card. (3) A value set at the regime level reads "This regime", not "Worked out automatically" (owner, 24 Nov; there since 4457e36c). No migration, no Flink restart.

**Task 11 (CHG-224 in the UI):** Gate Configuration lists only editable settings (owner D1-D6, server CHG-224): value in use and where it comes from; the two decisions read 'Not decided — … used'; SUPERADMIN_PROPERTIES empty (a site-wide change still needs a SuperAdmin).

**Services updated:** ams-frontend. It ships together with CHG-223 and CHG-224 (cplm-api + Flink jar), never in a frontend-only build: the UI posts `loop-settings/inherit` (CHG-223) and the Edit step and Values in use read the catalogue's `editable` flag and the effective `entries` (CHG-224); with an older cplm-api the Edit step would be empty. No migration from this CHG, no new setting. prod_decision.md: the Gate Configuration deployments table was reworded ("Effective view" -> "the loop page (Values in use)") and gained the CHG-222 shadow-run-window row.

**Script to run:** the usual frontend release build and deploy; nothing else.

**Tests:** `npm run lint` 0 warnings, `npm run build` passes, `npx vitest run` 386 files, 3238 tests, all pass (final run after the whole-branch review fixes).

Lab retest fixes (23 Nov, combined deploy 91d9b2aa): items 1 to 11 of the lab retest are fixed and item 12 is fixed in part. Screens: the Plant page showed Factory settings while Plant settings were active; the loop page named the wrong running version; Check and Approve listed values the person did not change; Approve said nothing changed when nothing was compared; Try on past data worded an empty run wrongly; the Roll back reason on the running version; technical text in the version note; the deployment row glyph differed from the page status; scaled factory values had no basis; the regions batch panel and the change page named the approver role differently. Item 12 (minor): the fresh-draft step marks, the step-circle contrast and the table widths are fixed; the Check "Now" column for a type change whose loops already run the class pack values remains open. Server: the worker-runs lookup now takes the newest deployment a worker acknowledged (ordered by deployment creation, not ACK arrival, so a restarted worker replaying old ACKs no longer shows an old version), and the region basis reads "set a region in Operating regions". Services updated: ams-frontend + cplm-api; no migration; no Flink restart. Re-check follow-up: values in words in Values in use, plant/type scaled values with their per-PV-range basis and one number format, Try marked only when a try ran, 'No data in the last 24 hours / n days', past mixed-software notes no longer red.

## CHG-226 — After a Flink restart, keep the last results on screen; planned restarts keep the windows (2026-11-23, branch feat/sr-engine-fixes, unreleased)

**Why:** owner, 23 Nov: after a Flink restart the KPIs and gate results went to "not enough data" for hours although the data is in IoTDB; the last calculated results must stay until new ones arrive. Plant check (`docs/next-release/flink-restart-data-gap.md` section 4, run 23 Nov): the v2.9.0 fresh submit on 13 Nov 12:16 UTC left 76 loops without a 12 h verdict for 11.7 h and without a 24 h verdict for 23.7 h, and the daily KPI of 13 Nov stored 0 assessed / 142 incomplete. Cause: every submit starts the Long job's per-loop 24 h buffer empty, and every window is judged against its full length.

**Change:**
- Flink: the Long job keeps per loop, in keyed state (`cplm-buffer-coverage-from-ms`, restore-compatible; uids unchanged), from when its buffer covers (`LongBufferCoverage`), and stamps every 4 h / 12 h / 24 h result with `coverage_from_ms` and `warming_up` (window start before it); Gate Fusion copies both into the gate result. On-Demand Evaluation and Historical Replay leave them out. Payload only, G0 unchanged.
- cplm-api (`Data/RefillSql.cs`, one rule): a loop shows its last real verdict, `lastStored` true with `resultAt` and `updatingSince`, only while its newest 12 h / 24 h row is a fresh warming-up window and a real flink verdict ended within one window length before the refill began; otherwise exactly as before. Endpoints: fleet/kpis/loops (and the classification behind fleet/kpis), rankings and the priority queue, fleet/summary (no Stale while refilling), heat map, loops/{id}/gates/latest, loops/{id}/kpi-summary. Daily KPI job stores such a day from the verdict (`inputs.lastStored`); `FleetKpiClassifier.RuleVersion` 2.
- Screens: "Last stored result · 23 Nov · 10:15" once per row where a loop's result and time are shown (KPI drill-down rows, Overview loops requiring review, Performance findings and gate matrix, Loop Explorer band), only when `lastStored`; no technical words.
- Planned restarts: `migration/flink-stop-with-savepoint.sh` (new) stops Long and Fusion with a savepoint; `migration/04b-submit-flink-jobs.sh` resumes them with `RESUME_LONG_FROM` / `RESUME_FUSION_FROM` (checks age and the restore); `migration/lib.sh` (`MINIO_CONTAINER`), `migration/deploy/stub-04b.sh`, `migration/MARUN-DISK.md` 3A warning; procedure `docs/next-release/flink-savepoint-procedure.md`.

**Services updated:** Flink jar (Long Diagnostics, Gate Fusion), cplm-api, ams-frontend; deploy scripts in `migration/`. No migration. Script to run for the version: for a planned restart `ALLOW_FLINK_STOP=yes bash migration/flink-stop-with-savepoint.sh --out /tmp/resume.env`, then `source /tmp/resume.env` before `04b`.

**Tests (targeted, owner 23 Nov):** Flink 12 classes, 92 run, 0 failures (new `LongWarmupCoverageTest` 6, `FusionWarmupCopyTest` 3, with restore round-trips); cplm-api 18 classes, 140 pass, 2 known lab-state failures (new `FleetRefillFallbackTests` with one probe loop per case, `RefillRuleTests`); frontend 7 files, 61 pass, tsc and eslint clean; scripts `bash -n`. Lab proof of stop + resume with the current jar (23 Nov, an accidental stop of Long + Fusion at 11:38 UTC, resumed from the savepoints at 11:40).

**Follow-up found by the full test run before the bundle (24 Nov):** the fleet heatmap read (Overview / Performance matrix) took 4.4 s instead of 0.26 s on the lab (240 loops, best of 4, same warm data; v2.9.1 0.26 s). The probe for the last real verdict selected `payload` and `method_run_ids`; on the lab the old chunks of `analytics.cplm_gate_results` are compressed, so each of the 240 loops decompressed a segment. `FleetLatestSql.HeatmapFiltered`: the probe reads only `window_end`, `diagnosis`, `confidence`, `source`, `created_at`; a second lookup (`vp`) reads the payload of that same row only for a loop that shows its last stored result (`WHERE ls.last_stored`, a one-time filter otherwise). After: 0.29 s. The other fleet reads measure the same on both versions. Test: `FleetHeatmapSqlShapeTests` (2, no database). Services updated: cplm-api.

## CHG-227 — The Trend page and the Loop Explorer values update by themselves, without a refresh (2026-11-24, branch feat/sr-engine-fixes, unreleased)

**Why:** owner, 24 Nov: on the Trend page and on Loop Explorer, PV / SP / OP and the trend only changed when the page was reloaded ("if I sit with the trend page open, values should update automatically, not on refresh").

**Found (code, lab 24 Nov):**
- Trend page: the chart read the historian once when it opened (live windows re-read only on a new span) and drew newer values only from the browser's live MQTT buffer, but nothing on the page subscribed to the loop's live topic (`useTrendHistory` only connected). So the line stopped at the moment the page was opened while the time axis moved on. The binding resolver gives the right topic (`spBv1.0/ams_site1/DDATA/ams_edge1/<loop>`, metric pv / sp / op).
- Loop Explorer values (Summary strip and Signals table): any live value won over the historian however old it was. When the live feed stops reaching the browser, the numbers stayed at the snapshot loaded when the page opened, although the trend under them is re-read every minute; a reload loaded a newer snapshot.
- Lab facts, not code: the lab's `ams-sparkplug-edge-node` has been stopped since 2026-11-03 (exit 137) and the lab has had no loop samples since 23 Nov 12:36 UTC, so the lab shows no live values at all. The browser's MQTT login through the gateway works (CONNACK 0, subscription granted, read-only probe).

**Change (ams-frontend only):**
- `Designer/trend/useTrendHistory.ts`: while the chart tails, it subscribes to its pens' live topics (one per device, reference-counted in the store, released on a fixed period or unmount) and reads the historian again each minute (`HISTORY_REFRESH_MS`), so the line keeps up while the live feed is quiet (report by exception) or down. `trendSupport.ts` `Pen.liveTopic`; `TrendCore.tsx` takes it from the binding (`live.sparkplugTopic`). Also applies to the Designer's trend dialog and canvas symbol.
- `Cpm/explorer/summary/signalSource.ts` (new) + `useSignalValues.ts`: a live value wins while its feed is current; one older than 10 minutes (two live repeats) gives way to a newer historian bucket, with its note "from historian". PV, SP, OP and Mode. Still one plane per value (CHG-078).
- Loop Explorer's trend is unchanged: it already re-reads every minute (8 h window, 2-minute points), so its newest point is up to about 3 minutes behind.

**Services updated:** ams-frontend. No migration, no Flink, no cplm-api change, no script to run.

**Tests (targeted):** new `useTrendHistory.test.ts` (5: subscribes once per topic while tailing and lets go, keeps it while the window steps, none for a fixed period, re-reads each minute up to the new end, a fixed period once) and `signalSource.test.ts` (5), `TrendCore.test.tsx` + 1 (the binding's topic is subscribed while live, not for a fixed window); with TrendCore, TrendCore.trust, TrendPage and SignalsTab: 63 pass. `tsc` 0 errors, eslint clean on the changed files.

## Release v2.10.0 (proposed, 2026-11-24, branch feat/sr-engine-fixes; on top of plant v2.9.1, src 7e4b8f69)

**What it is.** System Response phases 1-4 (CHG-204..219, CHG-106..109), Gate Configuration journey (CHG-220..225), last results kept after a Flink restart (CHG-226),
Trend and Loop Explorer update without a refresh (CHG-227). Owner, 23-24 Nov: one release; every Gate Configuration gap and re-check issue is in it.

**Services updated:** `ams-flink` image (JobManager + TaskManager; CHG-204..219, 223, 225, 226, 106), `cplm-api`, `ams-frontend`. No SQL migration, no Kafka topic, no other service.
Flink and `cplm-api` ship together (same gate catalogue). The Response job is resubmitted without state; Long Diagnostics and Gate Fusion may resume from a savepoint (CHG-226), else start fresh.

**Scripts to run (version):**
- Build box: `python migration/deploy/build-release.py --release v2.10.0` (manifest `migration/deploy/releases/v2.10.0.txt`; jar rebuilt).
- Plant VM: the bundle's `VM-STEPS.md` plus `docs/next-release/v2.10.0-VM-COMMANDS.md` (the order): read-only checks `docs/next-release/chg224-plant-bundle-check.sql` and
  `docs/next-release/chg225-geometry-impact.sql`; `.env` `PLANT_DAY_START=06:00` before the swap (CHG-106); full Flink swap (`04b` through `deploy.sh`); option
  `ALLOW_FLINK_STOP=yes bash migration/flink-stop-with-savepoint.sh --out ...` before the swap, only after the lab rehearsal.
- No data step, no republish, no bulk edit.

**New release tooling:** directives `!chg106-daystart` (step 4j) and `!chg226-savepoint` (step 4k, just before step 5) in `release_blocks.py`; `test_release_blocks.py` +2 (with `test_build_release.py` 67 pass).

**Verification (before the bundle):** the targeted runs of each CHG above; lab rounds 1-5 of browser checks (Day and Night; 1440 / 1000 / 768 / 390) on the changed pages. Full test run 24 Nov, commit 7c5c350a:
- Frontend: vitest 389 files / 3311 tests, 0 failed; `tsc` 0 errors; lint and theme check clean.
- Flink: 105 of 105 test classes, 537 run, 0 failures, 2 skipped (clean checkout, without the uncommitted probe file).
- cplm-api (lab database, all classes, run alone): 821 tests, 13 failed. **8 also fail on v2.9.1 (7e4b8f69) on the same database** and are the lab's state, not this release: `PipelineStatusOtherJobsTests` x2, `MethodRunLookupIndexTests`,
  `FleetPrioritySqlTests.Queue_is_current_findings_in_matrix_then_impact_then_persistence_order`, `EvaluationRunTests`, `EvidenceApiTests` x3. 5 are 30 s timeouts under the load of the whole suite (`FleetHealthFilterTests`,
  `FleetHeatmapApiTests`, `KpiReadsTests` 15m, `FleetPrioritySqlTests.An_actively_shelved...`, `ConfigLifecycleTests` Nr047, a connect timeout): all pass alone (24 of 24 in 8 s).
- **Found by this run and fixed:** the CHG-226 fleet heatmap read (CHG-226 above, 4.4 s to 0.29 s). Seven fleet reads were timed on both versions; the other six are unchanged.
- Not tested on the lab (no data): the regime-level value "This regime" and the several-window form of "Same result".

**Built (24 Nov 2026, not deployed):** bundle `release-out/v2.10.0-20261124` (809 MB, 45 checksums OK) from commit 76bfe55a, jar `7a51c3d12f591284`. Pushed to GitHub (`feat/sr-engine-fixes`, plain push, no force). Verification of the bundle: images PROD, digests match, the frontend bakes `root.hdpe.cpm` only, the release code is inside the images; the docs commit after the build adds only the filled facts.

**Open with the owner:** whether the 9 recommended operating regions are entered right after the release or only after the SME confirms; the savepoint path needs a lab rehearsal of this
jar; plant side: the 18 non-PID tags, PV ranges for the loops whose P / I / D we use, P / I / D over MQTT.

## Release v2.10.3 (DEPLOYED 2 Dec 2026) — CHG-253: a whole-source data gap covers only loops delivering at its start

**Status: DEPLOYED at Marun 2 Dec 2026 09:08:41Z** (one image, Flink untouched; pending: the AUTO runs after the 3 Dec 01:00Z check). Built: bundle `release-out/v2.10.3-20261202` (155 MB, 48 checksums OK), source `6b2b8873`, image ingestion-service `2b761fc88732` (PROD). Branch `fix/v2.10.3-whole-source` (worktree `AMS-open-backfill`) on top of plant v2.10.2 (`29ad322e`), committed locally, not pushed. Owner-approved 2 Dec. Plant runbook `docs/next-release/v2.10.3-PROD-RUNBOOK.md`; manifest `migration/deploy/releases/v2.10.3.txt`.

**Services updated:** `traverse-ingestion-service` only. No SQL, topic, historian, compose or `.env` change; Flink untouched.

- **CHG-253** (ingestion-service, `931040db`): plant 2 Dec, after automatic backfill went on: a whole-source RECONCILE row (29 Nov 18:00-21:00, the OT-side hole) expanded to every loop the live source ever delivered (`ingestion.loop_state`), so the AUTO run (grouped with the per-loop rows, 84 loops, 29 Nov 18:00 → 30 Nov 20:00, 331,591 samples, 16,050 results, 27 min) filled 19 loops silent on the live feed since 18 Nov 20:09 — one (PIC50206) with an owner-dismissed gap — with a 26 h island of OT data. Now a whole-source gap stands only for loops with `last_emitted_ts_ms >= start - 1 h` and no OPEN / DISMISSED per-loop gap covering the start, in the scheduler, the gap-list Retry and the daily historian check; none qualifying = WAITING ("no loop was delivering"), no run. The empty-`loop_state` fallback (every active loop) is removed. The manual Backfill tab "All loops" is unchanged. The island's data and results (real OT values) are left in place. Tests: `WholeSourceScopeTests` 8 (7 fail with the rule off); targeted set 447/447; DB 26/26.

**Scripts to run (version):** build `python migration/deploy/build-release.py --release v2.10.3 --skip-jar` (owner's yes first); plant: runbook A-D (one image, `deploy.sh --prod --skip-migration`, Flink untouched). Rollback: re-tag the previous ingestion image (runbook F).

## Release v2.10.2 (DEPLOYED 1 Dec 2026) — fix revision for the v2.10.1 backfill defects (CHG-241..250)

**Status: DEPLOYED at Marun 1 Dec 2026 18:30:38Z** (Flink untouched; 548 TIC30206 rows removed first; retests E1-E9 PASS, E9 plant-wide backfill 22 min, 0 restarts; automatic backfill switched ON 2 Dec ~06:26Z on the owner's word, E10). Built: bundle `release-out/v2.10.2-20261201` (400 MB, 51 checksums OK), source `29ad322e`, images ingestion-service `934e51edcc8a`, cplm-api `b4dea1cf97f5`, ams-api `c79ab71054c1`, ams-frontend `046c14017a2f`, all fingerprint PROD; Flink unchanged (jar `8ba5d201c5875458`). Review fixes before the build: `29ad322e` (gap rows keep their run result, server refuses a Retry of a LOADING gap, loopsTotal without skipped loops, Check during a run, singulars). Branch `fix/v2.10.2-backfill` (worktree `AMS-open-backfill`) on top of the plant source `c435f895`, committed locally, not pushed: `f9ea34e3` plan, `cd525970` CHG-242, `8dc2b457` CHG-248, `af5f77f9` CHG-249 + DEF-1 tool, `423e3fca` CHG-250, `8db867de` CHG-245/246/247 (frontend), `b2674959` CHG-241/243/245 (ingestion). The defects come from the plant test report CPA-TST-BF-001 Rev A (1 Dec); root causes and the owner decisions Q1-Q4 (1 Dec, all as recommended): `docs/next-release/v2.10.2-fix-plan.md`. Plant runbook: `docs/next-release/v2.10.2-PROD-RUNBOOK.md`. Settings of record: `prod_decision.md`, "OT data-gap backfill", "v2.10.2 rules".

**Services updated:** `traverse-ingestion-service`, `cplm-api`, `ams-api`, `ams-frontend` (images). Edge node: config only (plant overlay + `infra/docker/sparkplug-logback-plant.xml`; no image; the container is recreated). Migration tooling: `migration/deploy/deploy.sh`, `migration/run-migration.sh`, `migration/03-seed.sh`, `migration/05-validate.sh`, `migration/sql/03-hdpe-hierarchy.sql`; new `migration/ops/remove-backfill-rows.sh`. **No SQL schema change, no topic, no historian change. No Flink change:** the ams-flink image and the jar stay at v2.10.1 (`8ba5d201c5875458`): no savepoint swap, no job restart.

**Settings:** new compose line on cplm-api `Cplm__Backfill__AssumedQualityMayReplace: ${CPLM_BACKFILL_ASSUMED_REPLACE:-true}` (false = the v2.10.1 rule). `Alarms:ShelveExpiry:Enabled` (ams-api) defaults to `AlarmIngestion:Enabled`, already false at Marun. Ingestion code defaults `Backfill:PreviewBudgetSeconds` 40 and `Backfill:PreviewStatementSeconds` 10. No `.env` change; `GAPS_AUTO_ENABLED=false` stays until the owner's T12 (runbook E10).

**Per CHG:**
- **CHG-241** (ingestion-service, DEF-1 / DEF-1b): one slot rule for the Check, the runner, the late-message router and the daily historian check. A slot is the loop's 5 s step `[k*5s, (k+1)*5s)`, occupied when we hold any pv row in it; occupancy is read as `count(pv) GROUP BY ([a,b), 5s)`, at most 12 h per statement. A run publishes only into empty slots, at most one sample per slot per run; an hour is skipped whole only when no slot is empty; the Check's "Already here" = occupied slots and "to load" = empty slots with OT PV. Raw OT times kept. Seeds are read once per loop per run and carried hour to hour; the device seed reads only the measurements the device has. Before: a sample was skipped only when our historian held the same millisecond, so the T2 hour (TIC30206 30 Nov 00:00-01:00Z) got 548 near-duplicates (1,228 rows).
- **CHG-242** (cplm-api, DEF-2, owner Q2): a recalculated result resting on historian rows without quality (every row written before 1 Dec 05:50Z) replaces the stored one when it holds more samples; equal or fewer keeps it. The replace path is unchanged (the old row kept 90 days as a revision). The Done note says how many results stayed unchanged ("12 results unchanged: no new samples in their time range"), added after any earlier note. Before: every backfill of a gap before 1 Dec 05:50Z changed nothing.
- **CHG-243** (ingestion-service, O-1): when a run for an OPEN gap ends having published nothing for the gap's loop, the covered range is recorded as a closed NOT_ON_OT row ("not on the OT side"); the rest stays open. Before: the retried range vanished from the gap list.
- **CHG-244 DROPPED** (ruling 1 Dec): ingestion deliberately announces LOADED with 0 published so that data loaded by an earlier FAILED run is still recalculated; ending such runs early would skip that silently. An empty run keeps taking about 45 s.
- **CHG-245** (ingestion-service + ams-frontend, DEF-3 / T1, owner Q3): "All loops" tick box; the server expands it to the active loops and stores the list; typed text holding "all" is refused, never split into ids; "This source has no active loops" when there are none. The Check runs at most 6 loops at a time (4 statements in flight to the OT IoTDB, 8 to ours) within a 40 s budget and 10 s per statement; a loop not answered in time is listed "Not checked in time" and is still loaded by Start. Our IoTDB client timeout is 30 s (was 100 s). The run list carries `dataSourceId` and `gapIds`.
- **CHG-246** (ams-frontend, DEF-5 / T1): From / To in plant time with the zone named; the gap list headings name the zone; every refusal shows the server's own text; the panel finds the user's running run on that source again; gap list Retry / Dismiss side by side, "Backfill started" after a Retry.
- **CHG-247** (ams-frontend, DEF-4 guards): Start off when no loop can be loaded; a late Check answer for inputs changed since is dropped (review I-2). DEF-4 itself is the environment (runbook section 2, operator advice).
- **CHG-248** (edge node, config only, DEF-6): tahu-core 1.0.7 ships a logback.xml with root TRACE (plant: TRACE 30,650 + DEBUG 20,284 lines per 10 min). The plant overlay mounts `infra/docker/sparkplug-logback-plant.xml` (root INFO; Kafka, tahu, jedis WARN) through `JAVA_TOOL_OPTIONS`; the 10m x 3 log cap stays. Next image: its own logback.xml, tahu's excluded from the shaded jar, the unused slf4j-simple removed (`LoggingConfigTest`, not yet run).
- **CHG-249** (migration tooling, R-21): the HDPE seed runs only when no `hdpe` row exists (deleted rows included; `HDPE_SEED_FORCE=yes` overrides) and never re-creates a soft-deleted path; `05-validate.sh` checks structure (1 live site, at least 1 area and unit, no orphans; exact counts only with `EXPECT_AREAS` / `EXPECT_UNITS`), once, after compose up and 04b; `build-release.py` deploy lines carry `--skip-migration`. The plant keeps `--skip-migration` (interim rule).
- **CHG-251** (ams-frontend, owner request + approved design and sample, 1 Dec): backfill moves to its own tab, Administration › Backfill (`/admin/backfill`, `ingestion.manage`), step by step Range → What's missing → Result (totals line, per-loop table, not-loaded list; progress with loops done; one Done / Failed line; New backfill); the dialog and the Backfill button on Data sources are removed (every CHG-246 rule kept, 46 old test cases pinned again). Pipeline Health gap rows follow their Retry run ("Loading · n samples loaded", then the new state or "Failed: reason" on the row). Add data source loses its explanatory paragraphs (profile description, data routing, "Determined by profile selection", certificate path, next steps, Session Expiry / Clean session). Design `docs/superpowers/specs/2026-12-01-backfill-tab-design.md`, sample `docs/theme/redesign/samples/backfill-tab-proposal.html`. Commits `740eaa8e`, `8462cfa8`, `ae38c40f`. Tests: vitest 117 across the changed files, tsc 0, eslint 0; lab browser round (tab steps with a real Check, Add data source, Data sources detail, 1440 / 768 px).
- **CHG-252** (ingestion-service): the run list / detail carry `loopsTotal` / `loopsDone` (additive) for the tab's progress line. Commit `f02984b7`; tests 16 new, targeted set 427/427.
- **CHG-250** (ams-api): the shelve-expiry worker (`SELECT alarms.expire_shelved_alarms()` every minute; one error line a minute at Marun, at :49) runs only when `Alarms:ShelveExpiry:Enabled` (default `AlarmIngestion:Enabled`, false at Marun); a missing function, schema or right waits an hour and is logged once.
- **DEF-1 clean-up tool** (`migration/ops/remove-backfill-rows.sh`, owner Q4): deletes exactly the timestamps one backfill run published for one loop, read from the captured topic dump `~/backups/def1/backfill-topic-all.txt` (548 TIC30206 records of backfill `0d3fdf3f-2f3b-46e3-8912-4616b0849d6e`). Dry run by default; `--apply` needs `ALLOW_HISTORIAN_DELETE=yes`; refuses if a target row has no quality (live data) or the count differs from `--expect`; checks the counts after. TIC30206 30 Nov 00:00-01:00Z: 1,228 pv / 548 quality before, 680 / 0 after. Runs BEFORE the new cplm-api starts (review I-1).

**Tests (targeted):** ingestion-service 411 targeted + 25 DB (lab test DB); cplm-api 250 + 12 DB; ams-api `ShelveExpiryBackoffTests` 5; frontend vitest 57, `tsc` 0, eslint 0, token check 0; release tooling pytest 85; stub harnesses R-21 41 PASS, clean-up 27 PASS. Lab: HDPE seed check PASS; IoTDB 1.3.2 `count(pv) GROUP BY 5s` over 12 h returns 8,640 rows; browser: gap list Retry / Dismiss side by side at 1440 / 1000 / 768 px, the panel's zone labels and the "All loops" tick box work. Not yet run: the edge-node Maven `LoggingConfigTest` (next image).

**Scripts to run (version), in order:**
- Build box, only after the owner's yes: `python migration/deploy/build-release.py --release v2.10.2 --skip-jar` (manifest `migration/deploy/releases/v2.10.2.txt`; four images, no jar). The tree must be clean (untracked files count).
- Plant VM, `docs/next-release/v2.10.2-PROD-RUNBOOK.md`, any time of day:
  1. B2 (traverse_ingestion): `select backfill_id, loop_id, to_timestamp(hour_ms/1000) AS hour_utc, held_before, published from ingestion.backfill_run_hour where published > 0` returns only the T2 row; otherwise STOP.
  2. C1 rollback point (image list, compose tgz, `.env` backup); C2 source extract + `RELEASE-COMMIT`.
  3. C3 DEF-1 clean-up: dry run, then `ALLOW_HISTORIAN_DELETE=yes bash migration/ops/remove-backfill-rows.sh --backfill-id 0d3fdf3f-2f3b-46e3-8912-4616b0849d6e --loop TIC30206 --expect 548 --apply`.
  4. C4 load the four images; C5 `START_AMS_API=yes bash migration/deploy/deploy.sh --prod --skip-migration` with `ALLOW_FLINK_SUBMIT` unset (recreates the four services and the edge node; Flink untouched).
  5. Section D checks; then the retest (E1-E8), the plant-wide partial gap backfill (E9) and T12 (E10), each on the owner's word.
- **Rollback:** retag the four images from the C1 list, restore the compose tgz, `deploy.sh --prod --skip-migration` (Flink untouched). CHG-242 alone: `CPLM_BACKFILL_ASSUMED_REPLACE=false` in `.env` and the deploy line. The clean-up does not reverse: the deleted rows stay deleted, which is the intent.

## Release v2.10.1 (DEPLOYED 1 Dec 2026) — OT data-gap backfill (CHG-228..240) + F2

**DEPLOYED at Marun, 1 Dec 2026:** t-stop 05:49:26Z, T_FLIP 05:56:05Z. Savepoint swap used for Long + Fusion (both restored = 1, checkpoints completing); 8 jobs RUNNING, 0 restarts; f2-checks 0/0/0; consumer groups 1 member each. Automatic backfill deployed OFF (`GAPS_AUTO_ENABLED=false`, owner). Deployed with `--skip-migration` (R-21, found at this deploy). The plant test report CPA-TST-BF-001 Rev A (1 Dec) found the defects that v2.10.2 fixes (section above).

**Status (30 Nov 2026):** built on branch `feat/data-gap-backfill` (worktree `AMS-open-backfill`, from main `82d2d405`), **committed locally, not pushed** (owner OK for local commits, 29 Nov). Version **v2.10.1 confirmed by the owner (30 Nov)**. **Bundle build approved by the owner (30 Nov)**, to run after the lab proof L1; no bundle yet. Base: plant v2.10.0 (`76bfe55a`, jar `7a51c3d12f591284`, deployed 24 Nov 2026). F2 (gate configuration kept across Flink starts) is in this release: commits `9437a60e`, `731ee771` (cplm-api) and `71346c59` (Flink); the Long checkpoint fix found by L1 is `96058764` (Flink). Flink swap (owner, 30 Nov): Long Diagnostics and Gate Fusion move by a savepoint swap from the plant jar `7a51c3d12f591284`; the other jobs start fresh. Plant runbook: `docs/next-release/v2.10.1-PROD-RUNBOOK.md`.
**Bundle BUILT and verified (30 Nov 2026, 12:31 UTC):** `release-out/v2.10.1-20261130` in the worktree `AMS-open-backfill`, 1.1 GB, 53 checksums OK; source `c435f895` (code = `96058764`, docs only after it); jar sha256 `8ba5d201c5875458` (the same inside the ams-flink image); images ams-flink `6472da4b4cc2`, cplm-api `f1de8f1451ce`, ingestion-service `e35dbdf3cd41`, ams-api `27d6d1c00b85`, frontend `5d17aa73de10`, all fingerprint PROD. The lab-tested candidate jar `4f7294e3` was built from `96058764`, the same code. Not deployed.
Fixes and additions from the lab, by CHG: CHG-228 `c2ae8d31`, `f51a331b`, `a000956c`; CHG-228/236 `87bc0b96`; CHG-233 `2d513edc`, `2541b5da`; CHG-236 `033fe20a`, `3f02af8b`; CHG-238 `399e1906`, `0a53940e`, `80125852`; CHG-239 `33058241`, `d238c8cf`, `267fddb2`, `ea3a227b`, `6e9f4ae8`; CHG-240 `e313a536`; no CHG (pre-existing) `1d33197a`; CHG-237 harness (lab only) `ed95394f`, `25e1efd0`, `7b6b26a7`.
**Lab scenario tests (Phase 6): core drills DONE** (owner's core plan, 29 Nov; rows in `docs/next-release/data-gap-backfill-test-results.md`; results in `prod_decision.md`, "Phase 6 lab results"). Plant-scale recalculation time (D10) is extrapolated, not measured: still a release risk. DB-tagged tests on the lab test database (port 5436) at `36623a35`, 29-30 Nov: ingestion-service 25/25; cplm-api 61/61 assertions (two fixture classes timed out creating or dropping their throwaway database while Maven loaded the PC; one class at a time every test passes). Nothing here has run at the plant.
Flink job-graph tests at parallelism 2 (HEAD `6e9f4ae8` code, 29-30 Nov): **28/28 PASS** (CplmBackfillRecalcJobTest 9, RecalcConditionsTest 3, RecalcEvidenceTest 5, RecalcKindsAndQualityTest 4, RecalcResponseTest 4, RecalcSinksTest 3). RecalcConditionsTest needed a rerun alone: its first run lost the test cluster's heartbeat while other tests loaded the PC.

**What it is.** Missing OT hours are read from the plant's OT IoTDB into our historian and the engine. The live 12 h / 24 h results are complete at the next 15-minute mark, and every window and KPI day in the range is recalculated (owner, 28 Nov: all windows, not only the incomplete ones). Old live MQTT messages (gateway store-and-forward) take the same path automatically. Gaps are recorded and filled automatically (owner decision A14, signed 29 Nov; `GAPS_AUTO_ENABLED=false` in `.env` turns it off). **Deployed OFF** (owner, 30 Nov): runbook C3 adds `GAPS_AUTO_ENABLED=false`, and runbook E8 switches it on only after everything has been tested. Plan: `docs/next-release/data-gap-backfill-plan.md`; spec: `docs/next-release/data-gap-backfill.md`; settings: `prod_decision.md` "OT data-gap backfill".

**Services updated:** `traverse-ingestion-service`, `ams-api`, `cplm-api`, `ams-frontend`, Flink jar (`ams-flink` image, JobManager + TaskManager). No other service. Since `2646945f` only ingestion-service, cplm-api and the Flink jar changed; ams-api and ams-frontend are as in that entry. Compose changes: ingestion-service `Gaps__AutoEnabled`, the cplm-api healthcheck, and five cplm-api settings (CHG-239: `CplmRecompute__BackfillParallelism`, `Cplm__Backfill__MaxMarkHoursPerJob`, `Cplm__Backfill__MaxLoopsPerJob`, `Cplm__Backfill__EvidenceEnabled`, `Cplm__Backfill__SeriesCache`; `migration/.env.example` lists them, commented out).
**Database scripts of the release:** plant `ops/cpm-23-ingestion-backfill.sql`, `ops/cpm-24-backfill-recalc.sql`, `ops/cpm-25-ingestion-data-gaps.sql` (each with a rollback); fresh install `database/scripts/71_ingestion_backfill.sql`, `72_cplm_backfill_recalc.sql`, `73_ingestion_data_gaps.sql` and `migration/schema/03-traverse_cplm.sql`, `04-traverse_ingestion.sql`; historian `migration/iotdb-add-quality.sh`. No SQL changed since `2646945f`.

**New settings:** `Gaps__AutoEnabled` (compose, `${GAPS_AUTO_ENABLED:-true}`), `Gaps:SourceWideStallMinutes` (default 30), `IotDb:MaxLookbackDays` (default 400), `IotDb:PageRows` (default and maximum 50,000), `quality_when_absent` (IoTDB data source field, default GOOD), `Backfill__RecalcMode` (default RECALCULATE_ALL), `Cplm:Backfill:JobTimeoutMinutes` (default 180), `Cplm:EvidenceArchive:BackfillMaxProbesPerPass` (default 5000), `Cplm:Backfill:WindowKinds` (passed on as `--fuse-window-kinds`), `Cplm__Backfill__EvidenceBoundaryKinds` (compose, default `12h,24h`); CHG-239, checked at start: `CPLM_BACKFILL_PARALLELISM` (2, 1 to 8), `CPLM_BACKFILL_MAX_MARK_HOURS` (48, 1 to 168), `CPLM_BACKFILL_MAX_LOOPS_PER_JOB` (20, 0 = no limit, else 1 to 500), `CPLM_BACKFILL_SERIES_CACHE` (4, 0 to 32), `CPLM_BACKFILL_EVIDENCE` (true). The rules and their reasons are in `prod_decision.md`, "OT data-gap backfill" ("Rules added by the final review"). Release note: the per-loop profile cache fix changes live behaviour for out-of-order samples in every job that attaches profiles.

**Per CHG:**
- **CHG-228** (ingestion-service): OT IoTDB data source (credentials entered in the UI, stored encrypted), preview, run register and runner. Samples are built with the live joiner's rules and published, marked `historical`, to `traverse.cpa.loop.samples.backfill.v1`; only timestamps missing from our historian are loaded. A live message more than 300 s older than the same signal's newest value goes to the backfill path, never into the live joiner. Lab fixes: every IoTDB REST query carries `row_limit` and both time bounds are guarded (`c2ae8d31`); the backfill joins each loop on the grid of the live source feeding it, and the live joiner ignores a member or MODE value older than the one it holds (`f51a331b`, metric `ingestion_joiner_older_ignored_total`); the 1-minute rollup rebuild runs through `/rest/v2/query` with `row_limit` (`a000956c`; before, `/rest/v2/nonQuery` answered 301 to every rebuild, 60 of 60 loops failed in the lab; nothing reads the rollup today). With CHG-236 (`87bc0b96`): AUTO and LATE_LIVE runs announce for recalculation only the loops that published at least one sample, plus the loops they share with an overlapping FAILED run that published; MANUAL runs announce all their loops (lab D11: 50 of 174 loops announced).
- **CHG-229** (ams-api): the historian stores a `quality` measurement (GOOD / UNCERTAIN / BAD / UNKNOWN) and reads the backfill topic with its own consumer group. ingestion-service rebuilds the 1-minute rollup of a loaded range (layout v2 only).
- **CHG-230** (lab only, never shipped): `scripts/otsim/`, a test database `root.otsim` in the lab IoTDB standing in for the OT IoTDB (lab and plant-shaped layouts).
- **CHG-231** (Flink): the Long job also reads the backfill topic, into its 24 h memory only, through a source that never holds the job's clock. The Short job counts the late samples it drops.
- **CHG-232** (Flink): one calculation shared by live and bounded runs (`LongMarkCalculator`, `FusionStep`), and the new bounded job `backfill.CplmBackfillRecalcJob`: it recalculates past 12 h / 24 h marks from our historian, with evidence sets at the plant-day boundaries.
- **CHG-233** (cplm-api): starts the recalculation when a backfill has loaded (one job at a time, at most 48 h of marks per job, split at configuration deployments). Recalculated rows replace the stored ones, which are kept 90 days as revisions; a lower sample count never replaces. Touched KPI days are stored again after the 60-minute settle; evidence follows the official row. Lab fix `2d513edc`: after a cplm-api restart, completion no longer waits 30 min on gate-results partitions with nothing new. Lab fix `2541b5da`: at most 20 loops per recalculation job (`Cplm:Backfill:MaxLoopsPerJob`; 161 loops = 9 jobs of 17-18, one at a time, each its own analysis run); the value is recorded on every part and re-used on a re-plan (lab D10: 6 parts of 20 loops).
- **CHG-234** (ams-frontend, plus `recalculatedAt` in cplm-api): backfill panel in Administration › Data sources (preview, start, progress, result); "Recalculated after backfill · {date}" note on result dialogs; gap list with Retry / Dismiss on Pipeline Health (owner OK, 28 Nov).
- **CHG-235** (Flink, cplm-api): episodes of the range rebuilt in time order (an episode with notes or shelving is only extended or split); System Response and condition events of the gap recalculated. They travel on two new topics that only cplm-api reads, never a live Flink job.
- **CHG-236** (ingestion-service): gap register (`ingestion.data_gap`, gaps of 10 min or more), automatic backfill once the OT side holds the data (**on**, owner decision A14; deployed OFF until the tests pass, owner 30 Nov), daily historian check (01:00 UTC, last 3 days), gap list endpoints. Lab fix `033fe20a`: a source-wide gap ends when its recovery stalls for 30 min, so loops that never return cannot switch off gap detection and automatic backfill for a whole source (proven live in the lab, 29 Nov). Lab fix `3f02af8b`: a cold start no longer loses the startup gaps. When cplm-api is not ready, the loop registry is retried every 15 s; the seed of the restored loops, the take-over of open gap rows and the source-wide STARTUP check run once, in that order, after the first successful registry load (lab, 29 Nov: the 06:27-07:55 reboot outage got no gap row before the fix).
- **CHG-237** (lab only, never shipped): the OT twin and the drill harness (`scripts/otsim/`, drills D0-D11, fast profile; harness commits `ed95394f`, `25e1efd0`, `7b6b26a7`); these release records and the release tooling below. Phase 6 core drills (owner's core plan, 29 Nov: D3, D3b, D4 and the lab D8 skipped; the golden-day Flink test stands in for D8):
  D0 PASS. D1 PASS (re-check). D5: load half proven; the 10-min cut cannot reach recalculation by design. D10 at lab scale (60 loops): 1 clean part (20 loops in 25.4 min, parallelism 1), then stopped by the owner. D11: stopped by the owner after its proofs (hand verdicts in the ledger). D2+ (D2, D7, D6): all three runs DONE; the harness FAILs were triaged as harness or lab data, with no product defect. D9 (rerun on a quiet lab, plant timings): every D9 case PASS (the ns case INFO: not applicable in the lab); the harness row says FAIL only because the common live-topic Kafka probe timed out under load (exit 124, 0 messages read), not because a historical sample was found, so the controller verdict is **D9 PASS**; the earlier D9 FAIL (17:47) was a preview timeout while the lab was busy. Harness check fixes after D2+ (Task 6.3).
- **CHG-238** (cplm-api, `399e1906`, `0a53940e`): the 8 Postgres consumers no longer drop rows while Postgres is down: a database error waits and retries the same record; only a PostgresException of class 22 / 23 / 54000, or a record that fails parsing before any database call, is skipped (counted). `/health` shows each consumer's state and is Degraded (HTTP 200) while one waits; the compose healthcheck is healthy only on HTTP 200. Ingestion `/health` shows the backfill, late routing and gaps (`80125852`).
- **CHG-239** (cplm-api + Flink jar; `33058241`, `d238c8cf`, `267fddb2`, `ea3a227b`, `6e9f4ae8`): recalculation speed. Four plant settings and an evidence switch, checked at start (a value out of range stops cplm-api and names the setting): parallelism, hours of marks per job, loops per job, series cache, evidence on / off (values under "New settings").
  Loop batches keep linked loops (`cpm.loop_link`) together, with the series cache (`--series-cache`); the batches are recorded on the parts, so a re-plan never moves a loop. Each historian series is read once per job. Every job gets the run's loaded range (`--gap-from-ms/--gap-to-ms`), and the System Response replay is fitted only around the gap; `--response-warmup-ms` now sets that window too (`prod_decision.md`, "System Response window").
  Real parallelism: the recalculation operator sets its own (`.setParallelism`), and linked loops are dealt out evenly by component number (balanced routing). **Until this fix every recalculation ran on 1 subtask**: Flink 1.18's adaptive batch scheduler sized the operator from its input, whatever `--parallelism` said. So every lab timing before D2+ (D1, D10, the heal run, D11) is at parallelism 1.
  Lab D2+ ran at parallelism 2 (Flink REST): loop times 30 s to 337 s, peak TaskManager heap 1.02 GB. Owner, 29 Nov: ship parallelism 2. The five job-graph test classes (`CplmBackfillRecalcJobTest`, `RecalcEvidenceTest`, `RecalcConditionsTest`, `RecalcSinksTest`, `RecalcResponseTest`) have not run since the parallelism fix (Status line above).
- **CHG-240** (cplm-api, `e313a536`): the evidence reconcile (every minute, per result table) runs without JIT (`SET LOCAL jit = off`, this work only), one transaction per table, and skips its UPDATE when no unlinked manifest of the last 15 min exists. Same rows linked. Lab EXPLAIN ANALYZE: short 1,185 -> 28 ms, long 23,552 -> 11 ms, gate 28,651 -> 8 ms. Before, it held the lab Postgres at about one core (pre-existing).
- **No CHG** (cplm-api, `1d33197a`; pre-existing since v2.9.0, CHG-102): evidence-trace IoTDB reads send `row_limit` (limit + 1, limit capped at 200,000). Before, IoTDB refused every trace over 10,000 rows (each 24 h window at 5 s) with a 708, so those traces were never verified at the plant. Also a clock-proof response-model Db test.
- **F2: gate configuration kept across Flink starts** (no CHG number; cplm-api `9437a60e`, `731ee771`; Flink jar `71346c59`). Fixes finding F2 of 24 Nov (`docs/next-release/v2.10.0-PROD-RUNBOOK.md` section 2). What users see: a deployed gate configuration, for example an operating region, stays applied after every Flink start, fresh or from a savepoint. If the engines cannot apply a version after a restart, Gate Configuration shows "Activation failed - NOT active" with a short plain reason and the step to take ("Deploy a corrected version." or "Start a new change with the same settings and submit it for approval."). When every engine applies it again, it shows as active again (audited). A second version scheduled for a minute its scope already holds takes effect 1 ms later. No database script, no frontend change, no new setting; savepoint-compatible with the v2.10.0 Long and Fusion jobs. Rules and parked limits: `prod_decision.md`, "F2: gate configuration kept across Flink starts (v2.10.1)". Tests: Flink BundleRestartTest 7, GateConfigRestoreTest 4, 14 config and topology classes (60 run), recalculation and backfill classes 24/24; cplm-api unit 30/30, covering 167/167, Db 14/14 (`traverse_cplm_dbtest`). Lab proof L1: PASS with one fix (30 Nov): Long and Fusion restored strictly from savepoints of the plant jar (no "Cannot map", no --allowNonRestoredState); F2: the fresh jobs accept every version, also after compaction; checks 0/0/0. Long's restart loop on a 10 h lab backlog was fixed by `96058764`; Long then ran on with 0 restarts.
- **Long checkpoints survive a backlog** (no CHG number; Flink jar `96058764`). Found by the lab savepoint rehearsal L1 (30 Nov): Long, restored with a 10 h backlog, could not finish a checkpoint within 600 s while it worked through the backlog. It allowed no failed checkpoint, so it restarted from the savepoint again and again. Short had the same loop at Marun three times (CHG-038). Long now uses the same settings as Short and Response (`CplmCheckpointing`): a failed checkpoint is tolerated, the checkpoint passes the queued data after 30 s, and it may take 15 min. The 5 min checkpoint interval and keep-on-cancel stay. No state or topology change. Test `LongCheckpointingTest` (with `LongJobTopologyTest`, 9/9); lab proof: restored from the plant jar's savepoint with a 10 h backlog, 3 slow checkpoints tolerated, 0 restarts, catching up at about 6x real time.

**Scripts to run (version), in order:**
- Build box, only after the owner's yes: `python migration/deploy/build-release.py --release v2.10.1` (manifest `migration/deploy/releases/v2.10.1.txt`; jar rebuilt; `scripts/otsim/` excluded from the source archive).
- Plant VM, generated `VM-STEPS.md` step **4l** (directive `!chg237-backfill`), after the source extract (4a). It runs **before** step 4k. All **online**, all **before** the swap:
  1. `ops/cpm-23-ingestion-backfill.sql` (traverse_ingestion), before the new ingestion-service. Rollback `ops/cpm-23-ingestion-backfill.rollback.sql`: stop or roll back ingestion-service first (it re-creates the DDL at start); refuses while an IOTDB source exists.
  2. `ops/cpm-24-backfill-recalc.sql` (traverse_cplm), **required** before the new cplm-api. Count `analytics.condition_event` rows first: `ix_condition_event_recalculated` is built without CONCURRENTLY, so condition writes wait while it builds. Rollback `ops/cpm-24-backfill-recalc.rollback.sql`: roll back cplm-api first; refuses while BACKFILL runs exist; the revision history is lost.
  3. `ops/cpm-25-ingestion-data-gaps.sql` (traverse_ingestion), before the new ingestion-service. Rollback `ops/cpm-25-ingestion-data-gaps.rollback.sql`: stop ingestion-service first; the gap register is lost.
  4. `ALLOW_CREATE_PREFIXED_TOPICS=yes bash migration/04-create-kafka-topics.sh`, before the new services and the Long job: `traverse.cpa.loop.samples.backfill.v1` (16 partitions, 3 d), `traverse.cpa.backfill.runs.v1` (1, 30 d), `traverse.cpa.clpm.condition.backfill.v1` (8, 3 d), `traverse.cpa.clpm.response.results.backfill.v1` (8, 3 d). They stay on a rollback; the old images ignore them.
  5. `bash migration/iotdb-add-quality.sh --dry-run`, then without `--dry-run`, **before the new ams-api**. The ALTER syntax is not yet confirmed on IoTDB 1.3 (Phase 6 lab item); a FAILED reply stops the release here.
- `.env`: `GAPS_AUTO_ENABLED=false` at deployment (owner, 30 Nov; runbook C3), removed again after the tests (runbook E8: delete the line, `START_AMS_API=yes bash migration/deploy/deploy.sh --prod` with `ALLOW_FLINK_SUBMIT` unset; gaps that ended more than 72 h before need a manual run). CHG-239: nothing to set. The decided plant values are the compose defaults (parallelism 2, 48 h of marks, 20 loops per job, series cache 4, evidence on). A value out of range stops cplm-api at start and names the setting. Fallback if the first plant backfill restarts live jobs: `CPLM_BACKFILL_PARALLELISM=1` (`prod_decision.md`, `BackfillParallelism` row). No new script since `2646945f`.
- Then step **4k** (directive `!chg226-savepoint`, just before step 5, jobs still running): the Flink swap from a savepoint (`docs/next-release/flink-savepoint-procedure.md`), only after the lab rehearsal of this jar; otherwise a fresh submit. The new job `CplmBackfillRecalcJob` is submitted by cplm-api per backfill, never by 04b or the supervisor; 04b still submits eight jobs.
- Steps 5, 6 and 8 as generated (ams-api needs `START_AMS_API=yes`, which the steps export). Block 4l ends with the one-member check of the three new consumer groups and the rollback order.
- **Rollback (reverse of the run order, online):** roll the three services back first (ingestion-service re-creates its DDL at every start), then run the `cpm-25` rollback, the `cpm-24` rollback (refuses while BACKFILL runs exist), the `cpm-23` rollback (refuses while an IOTDB source exists). The four topics and the historian `quality` measurement stay: the old images ignore them. The Flink swap (4k) goes back with the v2.10.0 jar as the block says.

**F2 ships in this release** (bullet "F2" above). It had to ship in this release or before it: the recalculation applies the deployed gate configuration as cplm-api records it, and without the fix a Flink start could leave the live jobs without it.

**New release tooling:** directive `!chg237-backfill` (PRE_SWAP, step 4l) in `release_blocks.py`; `build-release.py` ships cpm-23 / 24 / 25 and their rollbacks in `ops/`, and `SOURCE_EXCLUDES` keeps `scripts/otsim/` out of the source archive and `ops/`. `test_release_blocks.py` +1 and `test_build_release.py` +1: 69 pass (`python -m pytest migration/deploy/test_release_blocks.py migration/deploy/test_build_release.py -q`, 28 Nov).

**Open before the build:**
- **F2: done** (commits `9437a60e`, `731ee771`, `71346c59`). **Long checkpoint fix: done** (`96058764`, found by L1). **Lab proof L1** (savepoint swap of Long + Fusion from the plant jar `7a51c3d12f591284` to the release candidate, plus the F2 proof, design checks (a)-(c)): PASS with one fix (30 Nov): Long and Fusion restored strictly from savepoints of the plant jar (no "Cannot map", no --allowNonRestoredState); F2: the fresh jobs accept every version, also after compaction; checks 0/0/0. Long's restart loop on a 10 h lab backlog was fixed by `96058764`; Long then ran on with 0 restarts. **Version confirmed v2.10.1** (owner, 30 Nov). **Bundle build approved by the owner** (30 Nov), after L1.
- Done 28 Nov in the lab release rehearsal (Task 6.1a, jar of `845f0b59`): the IoTDB 1.3.2 quality ALTER (accepted on the template already set on the lab tree), EXPLAIN uses `ix_condition_event_recalculated`, and a strict restore of Long + Fusion from a savepoint of the v2.10.0 code (lab jar `ba52e367`, not the plant jar file).
- Phase 6: the core drills are done (CHG-237); done 30 Nov: the Flink job-graph tests at parallelism 2 (28/28), the harness check fixes (`55ec8b93`, `36623a35`), the DB-tagged tests at `36623a35`. Still open: the lab checks in the ledger (`.superpowers/sdd/data-gap-backfill-plan/progress.md`): the rollup SQL (done 29 Nov: one lab hour rebuilt with `a000956c`), a missing backfill topic does not stall live consumption, gateway MQTT number text equals the OT REST text, the plant EMQX retain flag, the golden day against a lab export, recalculation memory (done at D2+: peak TaskManager heap 1.02 GB) and response-topic volume, a browser look at the panel and Pipeline Health, and a scan of the changed files for raw control bytes.
- To check in Phase 6 (read from the code, not tested): an archived evidence set stored with trace references whose time range covers backfilled points may read `TRACE_HISTORIAN_DIFFERS` unless the recalculation replaced it (days 13 to 30 back are not recalculated).
- Alerts to add: `ingestion_backfill_rollup_failures_total`, `ingestion_late_samples_total{outcome="buffer_full"}`.
- Plant (after the lab tests, owner 29 Nov): REST is enabled on the OT IoTDB (port 18080, owner 28 Nov); still the network path from ingestion-service (`piarchiver-iotdb` runs in another compose project) and a read-only user; one NTP clock with the gateway (decision 7; gateway measured +132 s); the plant's numeric MODE codes in the live source's `mode_value_map`.
- Owner: answered 30 Nov: F2 in this release, version v2.10.1, the bundle build (after L1), savepoint swap for Long + Fusion. Answered 30 Nov (to the deployment session): automatic backfill OFF at deployment, ON after everything has been tested. Asked 30 Nov, open: late live messages (`past_skew_max_seconds` 300 on the live source) still start LATE_LIVE runs while automatic backfill is off. Answered 29 Nov: local commits OK, automatic backfill ON (A14), `quality_when_absent` GOOD, one loop's read failure fails its chunk. Still open: deploying the 9 operating regions after the release (owner and SME).
- Plant-scale recalculation time (drill D10): **release risk**. The loops-per-job cap is built (CHG-233 `2541b5da`: 20 loops per job; lab: 25.4 min for a job of 20 loops, against `Cplm:Backfill:JobTimeoutMinutes` 180). Not measured: time per loop at parallelism 2 on plant hardware. Lab basis at parallelism 1: 1.27 min per loop (D10, 72 h read) gives about 228 min for 161 loops per 72.5 h chunk; the heal run took 55 min for 50 loops x 1.5 h.
- Fixed by CHG-238 (was pre-existing): `CplmResultConsumerService` and the other Postgres consumers dropped rows during a Postgres outage.

## Release v2.11.0 (DEPLOYED at Marun 23 Dec 2026, swap 07:12:56Z-07:17:58Z)

**Deployment 23 Dec:** cpm-26..33 ran clean; savepoints Long 1.5 GB (41 s), Short 28 MB, Condition 108 KB, Fusion 148 KB; all four restored with a completed checkpoint at once (Long did not need the 45 min seen on the lab); 8 jobs RUNNING; every capability row jar 3aa88553910d5e07 / src c1a3deb6; cplm-api and ingestion Healthy; result groups 1 member each; frontend 200; republished 194/194 loops; bindings 0 / reseed 0 (no device links yet); health mode site WATCH; old checkpoints swept (314 MB). Step 14 (08:25Z) passed: 85 loops on every Long 15-min mark 02:30-08:15, avg samples 2571-2775 (07:45 / 08:00 slightly higher = catch-up, CHG-444); kept windows 12h 85/85 and 24h 85/85, emptied 0 (avg 7865 -> 7801, 16375 -> 16307). Pending: step 15 savepoint delete, browser, next-morning daily check.

### Build — loop types + instrument health (CHG-260..453)

**Bundle:** BUILT 23 Dec 2026: bundle `release-out/v2.11.0-20261223` (930 MB), source `c1a3deb6`, Flink jar sha256 `3aa88553910d5e076f33cea756091b6a98daef07f18a865e63f58a11d9c25051` (`<jar16>` = `3aa88553910d5e07`, the same jar inside `ams-flink:1.0-SNAPSHOT`); `SHA256SUMS.txt` 0 failures; four images fingerprint PROD. Not deployed. Manifest `migration/deploy/releases/v2.11.0.txt` (flink-jobmanager, cplm-api, traverse-ingestion-service, ams-frontend; ams-api untouched); `ops/` carries cpm-26..33 and their rollbacks. The bundle's generic `VM-STEPS.md` restarts Flink fresh: at the plant follow `docs/next-release/loop-types-plant-commands.md` (savepoint swap) instead.

**Status:** built and tested on branch `feat/loop-types` (worktree `AMS-open-looptypes`, head `ec38adda`, 20 Dec 2026), committed
locally, not pushed. No bundle, no manifest (`migration/deploy/releases/v2.11.0.txt` not written), no plant runbook beyond the run
sheet below. Base: plant v2.10.3 (source `6b2b8873`; Flink jar `8ba5d201c5875458`, unchanged since v2.10.1). Lab: the Flink jobs,
cplm-api, ingestion-service and the frontend run the new code; the last lab jar is `3dc23b86` (code of `82d15b38`; the commits after
it change lab scripts and docs only). Full item list, tests and lab results: `docs/next-release/loop-types-release-notes.md`; what
users see: `docs/next-release/loop-types-user-guide.md`; SME review status: `docs/next-release/loop-types-sme-pdf-check.md`; plant
run sheet: `docs/next-release/loop-types-plant-commands.md`; open SME / DCS questions: `docs/next-release/loop-types-sme-questions.md`.
Settings of record: `prod_decision.md`, "Loop types and instrument health".

**What it adds:** cascade, ratio, split range, override and feedforward structures (Loop Registry), normal mode, required duty
("Normal mode required"), loop class; role-aware gates, System Response and KPIs for structure members; instrument catalogue
(Instrumental CSV import), loop-to-device links, the PRM device health feed (read-only MQTT subscription) in WATCH mode; the SME
R02 review fixes (workstreams A-E) and the lab follow-ups CHG-440..446. Standalone loops keep their results (frozen digests;
the gate result digest changes on purpose through CHG-416 / CHG-423: additive `eligibility`, null metrics of gates that did not
run, disjoint persistence). Item #42 (voted / median / compensated PV calculation) is deferred: such loops are marked "Not
supported yet".

**Services updated (images):** `cplm-api`, `traverse-ingestion-service`, `ams-frontend`, and the `ams-flink` image (new jar). No
change to ams-api, gateway, edge node, historian-bff, asset-model or the alarm path. Shared contracts embedded in the jar and in
cplm-api: `contracts/loop-roles/v1.json`, `contracts/mode-vocabulary/v1.json` (copies tested byte-identical). Fresh-install schema:
`database/scripts/74_` .. `81_` and `migration/schema/03-traverse_cplm.sql`. Build-box tooling: `scripts/build-flink-jar.ps1`
(writes `git.properties`; use it, a manual Docker build announces a stale `source_commit`). Lab-only tooling (not shipped as a
step): `scripts/flink-upgrade-job.ps1`, `scripts/sim/looptypes/`.

**SQL (all `traverse_cplm`, as postgres, online, idempotent, in this order, before the new cplm-api):**

| Script | What it does | Prints | Rollback (roll cplm-api back first) | Lost on rollback |
|---|---|---|---|---|
| `scripts/cpm-26-control-structures.sql` | `cpm.control_structure`, `_member`, `_history`; `cpm.loop_registry.normal_mode` | `cpm-26 OK \| structures: ...` | `cpm-26-control-structures.rollback.sql` | structures, members, history, normal modes |
| `scripts/cpm-27-instruments.sql` | `cpm.instrument`, `_history`, `_import`, `_state`, `_link` | `cpm-27 OK`, tables 5 of 5, both link constraints | `cpm-27-instruments.rollback.sql` (deactivate the MQTT_PRM source first) | catalogue, imports, links, device states (PRM ledger rows stay) |
| `scripts/cpm-28-cascade-response.sql` | `analytics.cascade_response_pair` (empty) | `cpm-28 OK \| pair records: 0` | `cpm-28-cascade-response.rollback.sql` | stored pair records |
| `scripts/cpm-29-instrument-health-h2.sql` | health mode tables, `cpm.instrument_health_effect`; 4 columns on `cpm.loop_health_context`; copies old binding rows (plant: none) | `cpm-29 OK \| tables: 3 of 3 \| context columns: 4 of 4 ...` | `cpm-29-instrument-health-h2.rollback.sql` (stop the new cplm-api first) | health mode and its history, health effect rows |
| `scripts/cpm-30-loop-types-phase4.sql` | 4 cascade columns on `analytics.cplm_kpi_daily`, 5 pair columns on `analytics.cplm_event_frames`, index `idx_cplm_event_frames_affected` (CONCURRENTLY) | `cpm-30 OK \| ... 4 of 4 \| ... 5 of 5 \| affected index: ...`; `INVALID (re-run this script)` = run it again | `cpm-30-loop-types-phase4.rollback.sql` | pair columns of episodes, stored Cascade open counts |
| `scripts/cpm-31-member-signal-roles.sql` | `cpm.loop_tag_map` role CHECK + WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON | `cpm-31 OK` and the new CHECK | `cpm-31-member-signal-roles.rollback.sql` | member-signal tag rows |
| `scripts/cpm-32-loop-types-r02.sql` | `cpm.loop_registry.required_duty`, `analytics.cplm_event_frames.linked_loop_id` | `cpm-32 OK \| loop_registry.required_duty: ...` | `cpm-32-loop-types-r02.rollback.sql` | declared required duties (note them first), episode links |
| `scripts/cpm-33-loop-class.sql` | `cpm.loop_registry.loop_class` (empty = Standard) | `cpm-33 OK \| loop_registry.loop_class: ...` | `cpm-33-loop-class.rollback.sql` | declared loop classes (note them first) |

All eight files and their rollbacks exist under `scripts/` (checked 21 Dec). Rollbacks run in reverse order (cpm-33 first). A
`lock_timeout` (10 s) failure changes nothing: run the script again. cplm-api also self-heals most of this DDL at start-up, but not
the KPI daily columns of cpm-30, so run every script.

**Kafka:** nothing to create. `traverse.cpa.instrument.health.v1`, `traverse.ingestion.health-dlq` (3 d) and
`traverse.cpa.context.instrument-health.v1` (compacted) are in `migration/kafka/topics.txt` since v2.5. The Response job now reads
the instrument-health context topic (CHG-308) with group id `<consumer group>-health-in`; at the plant that is
`traverse-cpa-flink-cplm-health-in`, the id the Fusion job already uses (both jobs get `--consumer-group-id traverse-cpa-flink-cplm`
from 04b). Flink sources assign partitions themselves and read this topic from the beginning at every start, so the two jobs do not
split it.

**Flink:** Long and Fusion move by savepoint (POJO evolution of `Membership`; Long gains the keyed state `cplm-memory-horizon-ms`,
CHG-444). Response, Instrument Context (machine state renamed `cplm-device-machine-v2`, CHG-301) and On-Demand start fresh. The
release notes also move Short and Condition by savepoint (lab, 20 Dec, with the lab PowerShell scripts); the plant scripts
`migration/flink-stop-with-savepoint.sh` and `04b` support `long` and `fusion` only, so at the plant Short and Condition start fresh
unless the scripts are extended (owner decision, run sheet step 11b). Backfill / replay / on-demand jobs take the new jar at their
next submission. No job argument to add: `--response-closed-loop-input-tests` defaults to `true` in the code
(`ResponseJobConfig`), which is the owner's decision of 20 Dec.

**Settings:** no `.env` change, no compose change. After the release (not in the window): the PRM data source on the Data Sources
screen (subscribe-only broker user from the EMQX admin, password typed on the screen only); device health stays WATCH until an Admin
switches a unit to ENFORCE after 14 days of watching.

**Changes (one line each; services in brackets):**

| CHG | What |
|---|---|
| CHG-260 | One mode vocabulary contract, five copies tested against it; RCAS automatic; TRK, PRD, O/S, OOS not automatic (Flink, ingestion, frontend) |
| CHG-261 | Engine carries `cplm.loop.structure` and typed links on the sample, not judged; no hash or run id moves (Flink) |
| CHG-262 | Control structures: tables, rules, approval, API, envelope, automatic end when a member loop is retired or deleted (cplm-api, cpm-26) |
| CHG-263 | Repairs B1 (registry edit / re-import / duplicate role), B3 (slave-SP loops not "valve missing"), B8 (shelved loops out of the priority list), B9 (G10 in 12 h / 24 h history) (cplm-api, frontend) |
| CHG-264 | Cascade state per instant from both modes (slave decides), compound CENTUM modes, role exclusions (Flink) |
| CHG-265 | Judged against the loop's declared normal mode: `normal_mode`, `normal_mode_pct`, note NOT_IN_NORMAL_MODE (Flink) |
| CHG-266 | Check applicability by role: NOT_APPLICABLE gates, role disqualifiers (Flink) |
| CHG-267 | Mode masks: while closed (master G3, G5/G6), while SP quiet (slave G4, G7-G9) (Flink) |
| CHG-268 | Pair measures (closed share, link, follows, speed ratio, limited, cycles, who leads, slave VP, slave shape) (Flink) |
| CHG-269 | Cause rules in the SME order; instrument-health hook `PairHealthInput` (Flink) |
| CHG-270 | One problem per pair in the verdict (Flink) |
| CHG-271 | Cascade partners in the peer fan-out (Flink) |
| CHG-272 | Role defaults contract `contracts/loop-roles/v1.json` and `GET /api/v1/cpm/structures/role-defaults` (Flink, cplm-api) |
| CHG-273 | Lab fix: a cascade window with no slave samples reads UNKNOWN, not CLOSED (Flink) |
| CHG-274 | Lab fix: a closed cascade's slave valve shape judged while the slave controls (Flink, cplm-api contract copy) |
| CHG-275 | Lab fix: slave limit time during the master's output swing counts toward master tuning; `master_swing_min_pp` 10 (Flink, cplm-api contract copy) |
| CHG-280 | Instrument catalogue keyed by tag, with change history and imports (cplm-api, cpm-27) |
| CHG-281 | CSV import of the Instrumental export: dry run, then apply in one transaction; never deletes (cplm-api) |
| CHG-282 | Loop-signal-to-device links with kind and validity; database exclusion constraints (cplm-api, cpm-27) |
| CHG-283 | Link suggestions per loop from tag number and device type (cplm-api) |
| CHG-284 | PRM adapter: MQTT_PRM source, `ts_start` -03:30, duplicates by `event_id`, code 30 = No comm, code 50 = F, refused rows to the health DLQ; device state kept in cplm-api (ingestion, cplm-api) |
| CHG-285 | Coverage list: loops without a device, devices never reported, unknown tags (cplm-api) |
| CHG-286 | Lab fixes: structure message wording; `InstrumentStoreDbTests` cleans up its rows (cplm-api) |
| CHG-290 | Response capture by cascade role: partner fan-out, master captured only while closed against the slave SP (SLAVE_SP_TO_PV), slave captured in CAS / RCAS (Flink) |
| CHG-291 | `cascade` object on cascade response events (Flink) |
| CHG-292 | Pair stage: inner then outer model, model-based speed ratio, pair record `CASCADE_PAIR_RESPONSE` (Flink) |
| CHG-293 | Pair records stored, envelope `speedRatio`, `GET /api/v1/cpm/structures/{id}/response`, RESPONSE retention (cplm-api, cpm-28) |
| CHG-294 | Long pair measures read the model speed ratio from the envelope (Flink) |
| CHG-295 | Split range per-side and feedforward building blocks (wired in Phase 5) (Flink) |
| CHG-296 | Response recalculation runs the cascade step without partner (completed by CHG-346) (Flink) |
| CHG-300 | Device side: per-diagnostic flags, unknown outputs, PRM rows ordered by corrected time, no STALE / source-OFFLINE for the change-only PRM producer (Flink) |
| CHG-301 | Instrument Context job: one lane per link clipped to its validity, NOT_CHECKED for silent devices; machine state `cplm-device-machine-v2` (Flink) |
| CHG-302 | Fusion reads each health lane across the window; a late correction changes only the past (Flink) |
| CHG-303 | Health effects per state and signal kind; a failed positioner disqualifies valve findings; pair health hook wired (Flink) |
| CHG-304 | Watch-only switch per site / unit with history, 14-day guard, API; HEALTH_EFFECT records kept 90 days (Flink, cplm-api, cpm-29) |
| CHG-305 | `cplm.loop.binding` v2 from `cpm.instrument_link`; old binding POST = 410; `POST /instruments/republish-bindings` (cplm-api, cpm-29) |
| CHG-306 | The same health in backfill recalculation, historical replay, evidence reconstruction and on-demand evaluation (Flink) |
| CHG-307 | `POST /instruments/reseed-engine` after a fresh Instrument Context start (cplm-api) |
| CHG-308 | Live Response job reads instrument health: ENFORCE censors HEALTH_INELIGIBLE, WATCH adds `health_watch_note` (Flink) |
| CHG-309 | The same in response recalculation (Flink) |
| CHG-310..313 | API clients and hooks for structures, normal mode and instruments (frontend) |
| CHG-314..316 | Words for structures and devices; NE107 code + word, "Not checked", "No comm" (frontend) |
| CHG-317 | Loop Registry: tabs Loops / Structures / Instruments, Structure column, Loop structure filter (frontend) |
| CHG-318 | Structures list with filters, counts, waiting notice, CSV export (frontend) |
| CHG-319 | Structure page: members, period, history; Reject / Confirm / Change / End dialogs (frontend) |
| CHG-320 | Import structures dialog (CSV, row by row through `POST /structures`) (frontend) |
| CHG-321 / 323 | Loop form Structure tab; the Classification "Control structure" field removed, its stored value kept and re-sent (frontend) |
| CHG-322 | Loop form Signals: the device of each signal; linking for Admin / SuperAdmin only (frontend) |
| CHG-324 | Loop form review and after-save lines for normal mode, structure and devices (frontend) |
| CHG-325 / 326 | Instruments tab: to-do tiles, one filter row, filters in the address (frontend) |
| CHG-327 | Device page: state, linked loops, history, facts (frontend) |
| CHG-328 | Import device list dialog: file, review, apply (Admin / SuperAdmin) (frontend) |
| CHG-329 | Sub-pages and routes, End link dialog, narrow-table labels (frontend) |
| CHG-330 | Gate matrix reads carry `cascade` and `normalMode`; fix: `GET /instruments/health-effects` returned 500 on Postgres (cplm-api, frontend) |
| CHG-331 | Shared loop-relations hook and loop-type words / parts (frontend) |
| CHG-332 | Loop header: type, role, partner link, cascade state (frontend) |
| CHG-333 | Loop Explorer: Pair block, device line under PV / VP (frontend) |
| CHG-334 | Historical cascade and device lanes; Trend partner pens (frontend) |
| CHG-335 | Investigation cause line, Workbench "Not applicable for this role", Window Inspector cascade block (frontend) |
| CHG-336 | Evidence Replay partner trend and states band (frontend) |
| CHG-337 | Calculations "Pair measures"; System Response "Model pair" card (frontend) |
| CHG-338 | Gate Configuration "Settings per role", read-only (frontend) |
| CHG-339 | Data Sources PRM status; device health mode and "What health would change" pages (frontend) |
| CHG-340 | KPI "in normal mode" by the declared normal mode; role exclusions as own reasons; KPI rule version 3 (cplm-api) |
| CHG-341 | KPI "Cascade open", once per cascade, closed share of known time < 0.95 (cplm-api, cpm-30) |
| CHG-342 | One problem per pair in every KPI count (cplm-api) |
| CHG-343 | Pair events: cause loop, affected loops, partner, structure on the event frame (cplm-api, cpm-30) |
| CHG-344 | Recalculation stamps each sample with the structure of its time and adds the partner's historian samples (Flink) |
| CHG-345 | Structure periods sent with every recalculation and on-demand request (cplm-api) |
| CHG-346 | Response recalculation with the partner's samples (Flink) |
| CHG-347 | On-demand evaluation and historical replay judge a cascade member with the partner's samples (Flink) |
| CHG-348 | Pair record `state_segments` (Flink) |
| CHG-349 | `GET /api/v1/cpm/loops/{loopId}/windows/cascade` (cplm-api) |
| CHG-350 | Role, partner, cascade state and cause in the gate matrix and exports (cplm-api) |
| CHG-355 | Contract: Phase 5 roles, rules, 13 type thresholds, member signals, settings (Flink, cplm-api) |
| CHG-356 | Member signals through ingestion, mapped by the data source `param_roles` (ingestion) |
| CHG-357 | Readiness, kind shapes, settings validation, six registry roles, tag-map CHECK (cplm-api, cpm-31) |
| CHG-358 | Envelope `settings`; readiness and member-signal endpoints (cplm-api) |
| CHG-359 | Engine: member signals on the sample, settings on the structure, WILD_FLOW / VALVE loops in the fan-out (Flink) |
| CHG-360 | Ratio rules: follow, ratio error, link; no ratio error at very low wild flow (Flink) |
| CHG-361 | Split range rules: sides, crossings, per-valve follow / stuck; split point not a limit (Flink) |
| CHG-362 | Override: judged only while selected; EXCLUDED_NOT_SELECTED (Flink) |
| CHG-363 | Feedforward: effort on the feedback part, valve shape while FF quiet (Flink) |
| CHG-364 | Fusion wiring for the Phase 5 types and the split valve finding (Flink) |
| CHG-365 | System Response for ratio, split range (one model per side), override, feedforward (Flink) |
| CHG-366 | Phase 4 hooks for the Phase 5 types listed, not built (none) |
| CHG-375 | Fixes: fleet KPI reads returned 500 on Postgres; cpm-30 drops an invalid leftover index and says so; health-effects filters and `summary.linkedLoops` (cplm-api, cpm-30) |
| CHG-376 | One rule for a cascade's closed time on screen; Overview "Cascade open" and "Device health" cards (frontend) |
| CHG-377 | Performance: role and normal mode under the loop name, role filter, "Counted on <partner>" (frontend, cplm-api) |
| CHG-378 | Loop Events: pair episode cause / affected lines (frontend) |
| CHG-379 | KPI lists Cascade column; Window Inspector and Replay draw the engine's state runs (frontend) |
| CHG-380 | Clients and hooks for readiness, member signals, structure settings (frontend) |
| CHG-381 | Add / Change structure dialog for all five kinds with settings and live readiness (frontend) |
| CHG-382 | Structure page readiness and settings; readiness on the Structures list (frontend) |
| CHG-383 | Loop form "Structure signals" (WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON); an edit keeps them (frontend) |
| CHG-384 | Loop header badges and state chip for every kind (frontend) |
| CHG-385 | Loop Explorer block for a confirmed Phase 5 member (frontend) |
| CHG-386 | Performance role filter for the Phase 5 roles (frontend) |
| CHG-387 | KPI Structure column; "Not selected: judged while selected" everywhere (frontend) |
| CHG-388 | Workbench / Window Inspector words for Phase 5 roles and masks (frontend) |
| CHG-389 | System Response structure block and censor words (frontend) |
| CHG-390 | R02 H1: an instrument fault inhibits only the checks that use that signal; independent partner findings stay (Flink) |
| CHG-391 | R02 H5: slave RCAS = SUPERVISORY_SP (no closed claim); no substring mode rules, unknown words = UNKNOWN (Flink) |
| CHG-392 | R02 H6: a shape alone never gives the pair cause SLAVE_VALVE (Flink) |
| CHG-393 | R02 E18 healthy-PI regression fixture (Flink tests) |
| CHG-394 | R02 M1: speed ratio carries its method and authority; only validated identified models confirm TOO_CLOSE_IN_SPEED (Flink, cplm-api envelope) |
| CHG-395 | R02 M2: "not following" / "at limit" are observations with candidate explanations (Flink) |
| CHG-396 | R02 M3: hypotheses, observations and an explicit `unresolved` instead of first-rule-wins (Flink) |
| CHG-397 | R02 H9: pair dynamics on eligible, homogeneous time only (Flink) |
| CHG-398 | R02 L2 / L3: link check applies declared transforms; UNEXPLAINED_DEMAND_MISMATCH (Flink) |
| CHG-399 | R02 follow-ups: no response capture on a loop declared not supported (`LOOP_NOT_SUPPORTED:<reason>`); reconstruction and bounded windows apply SupportScope; required duty in recalculation (Flink, cplm-api, frontend) |
| CHG-400 | R02 H2: valve position used only when eligible; bad travel sensor / failed positioner = FEEDBACK_FAULT, never stuck (Flink) |
| CHG-401 | R02 H3: one branch map, each valve compared with its own branch command; unconfirmed branch = no VP evidence (Flink) |
| CHG-402 | R02 L3: VP lag tolerance `vp_lag_tolerance_s` 3 s (Flink) |
| CHG-403 | R02 M4: ratio bias, basis, conversion, limits, reverse-flow policy; no basis = no ratio claim (Flink, cplm-api) |
| CHG-404 | R02 M10: split range branches (2-8), availability, overlap / gap regimes (Flink, cplm-api) |
| CHG-405 | R02 H7: override shared valve judged once; no tuning blame on an unselected controller (Flink) |
| CHG-406 | R02 M11: feedforward leaves out clipped output samples; bad FF transmitter while active is shown (Flink) |
| CHG-407 | Structure settings validation and contract keys for workstream B (cplm-api, Flink) |
| CHG-408 | R02 M8: every structure membership of a loop is judged (Flink) |
| CHG-409 | R02 L4: selector switch count, dwell, chatter (Flink) |
| CHG-410 | R02 H4: NE107 C on the used PV removes that time, also in WATCH; `simulation_coverage: NOT_VERIFIED` (Flink) |
| CHG-411 | R02 H10: the exact PRM diagnostic kept on the device interval (Flink) |
| CHG-412 | R02 H8: health freshness at event time; observation and receipt time apart; instrument API freshness fields (Flink, cplm-api) |
| CHG-413 | R02 H10: all active device conditions kept, worst first (Flink) |
| CHG-414 | R02 12.4: F / C on a required signal removes that interval (no 50 % rule); `HealthMask`, `pv_mask` (Flink) |
| CHG-415 | R02 L5 / #42 marking: loop class (measurement kind, operation class) and `cascadeLevels`; method-dependent gates NOT_SUPPORTED (Flink, cplm-api, cpm-33) |
| CHG-416 | Absent is not zero: count fields of gates that did not run are null (Flink) |
| CHG-417 | Cascade link settings end to end; the recalculation timeline carries settings and loop class (Flink, cplm-api) |
| CHG-418 | Cleanups: unused `PositionerLag` removed; one lag check (Flink) |
| CHG-419 | Windows excluded for instrument health feed no time-share KPI; KPI rule version 5 (cplm-api) |
| CHG-420 | R02 M5: required duty per loop; normal mode / cascade closed judged over required-and-known time; KPI rule version 4 (Flink, cplm-api, cpm-32) |
| CHG-421 | R02 M6 / L6: persistence counts disjoint windows; recalculation warm-up 72 h for P = 3 (Flink, cplm-api) |
| CHG-422 | R02 M7: episodes stay open and linked when counted on the partner; DIAGNOSIS_CORRECTED, DEVICE_REPLACED / DEVICE_DECOMMISSIONED (cplm-api, cpm-32) |
| CHG-423 | R02 M9: per-gate `eligibility`; metrics of gates that did not run are null (Flink) |
| CHG-424 | R02 M12: time-weighted statistics for RBE / SAMPLE_HOLD data; the 5 s grid untouched (Flink) |
| CHG-425 | R02 L6: a refired or replayed window opens no episode (cplm-api) |
| CHG-426 | R02 L7: master `op_travel_meaning: SLAVE_DEMAND_MOVEMENT` (Flink) |
| CHG-427 | Gate reads pass the R02 result fields to the screens (cplm-api) |
| CHG-428 | Loop class row and dialog; cascade levels field (frontend) |
| CHG-429 | Short-feature KPI reads leave out windows with a not-usable PV (cplm-api) |
| CHG-430..434 | R02 results on the loop pages: cascade evidence, type figures, health masks, eligibility, KPIs, episodes (frontend; commit `d3e36ed4`, not described in the release notes) |
| CHG-435..439 | R02 settings screens: required duty, ratio / split / cascade settings, instrument freshness (frontend; commit `e6a92f86`, not described in the release notes) |
| (no CHG) | Lab browser fixes 20 Dec (frontend wording and widths) and lab tooling (`lt_batch.py`, switch scripts tolerate a JVM warning on stderr) |
| CHG-440 | A closed cascade master opens set-point events only (SERVO_STEP, closed-loop fit); a fit with a parameter at its bound publishes no model (PARAMETER_AT_BOUND) (Flink) |
| CHG-441 | Cascade cycle checks read the run with the master set point steady, so set-point steps do not read as cycling (Flink) |
| CHG-442 | Cascade slave on a moving remote set point gets a ROUTINE_IDENTIFICATION window (600 s, `--g12-routine-window-s`) fitted closed loop: the pair's inner model (Flink) |
| CHG-443 | Strict rule "no input tests on closed-loop output moves" behind `--response-closed-loop-input-tests`; owner 20 Dec: default `true` keeps decision 22 Nov item 1 (standalone results unchanged); master and slave on a remote set point use set-point events only in both settings (Flink) |
| CHG-444 | Long recalculates a mark when its samples arrive late after a restore (Kafka partitions read unevenly); new keyed state, metric `lateMarkRecalcs` (Flink) |
| CHG-445 | Closed-loop fits rank every dead time on one sample range; a best delay on the search edge or tau at its maximum = model not identified; a response faster than the samples gives no model (`RESPONSE_FASTER_THAN_SAMPLES`) (Flink) |
| CHG-446 | Cascade speed ratio only from same-kind, identified models; a slave faster than its samples gives NOT_RESOLVABLE `SAMPLES_TOO_SLOW` with a lower bound (3 x the slave's sample grid) (Flink, frontend words) |
| CHG-449 | Owner UI review 21 Dec, phase 0: buttons 32 px / 12 px app-wide, dialog inputs 32 px with width caps, disabled reasons on hover (frontend) |
| CHG-450 | Loop Registry list (Loop, Type, Structure, Ready; tabs top right, How to read removed) and Instruments page (KPI cards, buttons, five columns, cleaned device page) (frontend) |
| CHG-451 | Loop page and Add / Edit loop dialog: instrument link on the loop page, clean Signals tab, structure actions only on the structure page (frontend) |
| CHG-452 | Structures list and dialogs: four columns, formula "?" only, no repeated text (frontend) |
| CHG-453 | Buttons inside tables, cards and side panels 28 px; every filter row 32 px; Instruments buttons top right; Edit loop path shows its end (frontend) |

- CHG-448: the plant savepoint script moves Short and Condition by savepoint too (`flink-stop-with-savepoint.sh short|condition|all`, `04b` restores them from `RESUME_SHORT_FROM` / `RESUME_CONDITION_FROM`); plant restore rehearsal on the lab PASS for all four jobs.
- CHG-447: a cascade master step is no longer cut off as "cascade not closed" when the slave's samples arrive late (the job reading the slave's Kafka partition behind the master's, e.g. while catching up after a start): the last known slave mode is held while the step is open; only a slave mode seen out of CAS / RCAS censors it. Engine only (Response job); new optional state fields, no hash change. Tests: CascadePartnerCatchUpTest + 5 cascade classes, 27 run, 0 failures.

**Lab results (details in the release notes):**

| Run | Date, jar | Result |
|---|---|---|
| Phase 1, H1, 6A | 18 Dec | SQL cpm-26 / cpm-27 apply, re-apply, rollback, apply: pass; API and screens pass |
| Phase 2 savepoint drill | 18 Dec, `9f71b499` | Long + Fusion restored from the v2.10.1-line jar's savepoints (`4f7294e3`, the code of plant jar `8ba5d201`): pass. Long needed ~45 min to run again (1.12 GB full savepoint) |
| 6B rounds 1 / 2a, browser round 20 Dec | 19-20 Dec | browser rounds pass; the 20 Dec round gave small wording / width fixes (release notes "Lab browser round fixes"); cpm-30 lab apply found and fixed the INVALID index case (CHG-375) |
| Run 5 | 20 Dec | override and feedforward with member signals mapped: 4 of 4 PASS |
| Run 6 | 20 Dec, `a33252b2` (CHG-440..444) | PASS: master set-point steps only, steps not read as cycling, slave routine windows, Long marks complete. OPEN: outer model (461 s / 317 s, plant ~90 s), inner model at the dead-time edge, speed ratio 1.17-1.26 "Poor" (wrong models) - led to CHG-445 / 446 |
| Run 7 | 20 Dec, `3dc23b86` (CHG-445, 446) | PASS: slave windows give no edge model; no false "Poor" ratio. NOT VERIFIED LIVE: outer model (steps superseded by an unsettled PV, one censored CASCADE_NOT_CLOSED); proven offline on the run 6 samples (gain -0.47 to -0.99, dead time 7.5-17.5 s, tau 76-157 s vs simulator -0.60 / 17 s / 88 s) |
| Run 8 | 20 Dec, `3dc23b86`, calmer load, 30 min | 4 of 4 PASS: outer model 17.5 s / 111 s (simulator 17 s / 88 s); inner model 0.3 s / 4.7 s; speed ratio NOT_RESOLVABLE `SAMPLES_TOO_SLOW`, at least 8.6 (true ~28); no step cut as "cascade not closed" |

**Plant order (run sheet with commands, checks and rollbacks: `docs/next-release/loop-types-plant-commands.md`):**

1. Read-only pre-checks: bundle checksums, plant at v2.10.3 with 8 jobs RUNNING, `count(*) FROM cpm.loop_registry WHERE command_path = 'OP_TO_SLAVE_SP'` = 0, health topics present, Long caught up.
2. Rollback point: image list, jar, compose files, `traverse_cplm` and `traverse_ingestion` backups.
3. Source tree extract and `RELEASE-COMMIT`.
4. SQL cpm-26 .. cpm-33 in order (as postgres, online).
5. Load the four images (ams-flink, cplm-api, ingestion-service, frontend).
6. Stop Long and Fusion with a savepoint (`flink-stop-with-savepoint.sh`); Short and Condition: owner decision (plant scripts start them fresh).
7. One `deploy.sh --prod --skip-migration` with `START_AMS_API=yes ALLOW_FLINK_SUBMIT=yes`: cplm-api, ingestion-service, frontend and the Flink containers on the new images; 04b restores Long and Fusion and starts the other six jobs fresh (Response, Instrument Context, On-Demand among them).
8. Checks: 8 RUNNING, both restores, every worker on the new jar, cplm-api healthy, one member per cplm-api consumer group.
9. Bulk re-publish evidence for all loops (`scripts/republish-all-loops.py --apply`).
10. `POST /api/v1/cpm/instruments/republish-bindings`, then `POST /api/v1/cpm/instruments/reseed-engine`.
11. Health mode reads SITE = WATCH; `--response-closed-loop-input-tests` stays at its code default `true` (nothing to set).
12. After about 1 hour: the Long 15-minute marks query (CHG-444), the kept-windows query, then delete the savepoints.
13. Later, not in the window: PRM data source, device import, 14 days of WATCH, cascade confirmations with a re-publish of each pair, Phase 5 signals once the DCS engineer names them.

**Open risks:**

- **Response fresh start and partition skew (run 7):** while the fresh Response job reads one Kafka partition ahead of another, a
  cascade master's open event can be censored CASCADE_NOT_CLOSED although the cascade never opened (its partner copies are behind).
  Affects confirmed cascades only, in the catch-up after the start. Fixed by CHG-447.
- **Fresh-start catch-up runs without loop settings (known limitation, owner 21 Dec):** a job started without state (Response,
  Instrument Context, On-Demand) reads its backlog before the loop-settings stream, so for the first minutes every loop is
  standalone with default settings; an open cascade event is censored CONTEXT_CHANGED when the structure arrives (lab run 9).
  Pre-existing since CHG-261. Mitigation: submit the fresh jobs right after cancelling them so the backlog stays a few minutes.
  Fix (hold samples in the shared profile join until the settings stream is read) planned for the next release.
- **Long restore time:** ~45 min on the lab before Long ran again (full savepoint, buffer rewrite for the new POJO fields). Plan a
  quiet slot; use the v2.10.1 "Long only slow" rule (up to 60 min) before treating it as a failed restore.
- **No recorded rehearsal from the plant jar for the final code:** the 18 Dec drill restored the Phase 2 jar from savepoints of the
  plant-code jar; later phases changed Long / Fusion state again (Phase 3 / 5 `Membership`, CHG-444 keyed state). The release notes
  record the 20 Dec lab switch but not from which jar. DONE 21 Dec (CHG-448): savepoints taken on the plant jar `8ba5d201` restored strictly into the final jar for Short, Long, Condition and Fusion (no state skipped, no restore error); Long marks continuous across the swap (05:30, 05:45 plant jar; 06:00 final jar, buffer carried). The lab state was 30 min old, so plan the plant Long restore at 15-45 min.
- **Long marks after the restore (CHG-444):** marks computed during the catch-up are recalculated when late samples arrive, so expect
  repeated records for the catch-up hour; marks of a loop that sent nothing while the clock jumped stay skipped (only in a real feed
  outage). Check with the query in the run sheet.
- **KPI re-store:** rule versions 3, 4 and 5 move together: one longer daily pass after the swap.
- **Persistence re-accumulates (CHG-421):** older history entries carry no window interval and are dropped; repeated verdicts need two
  disjoint 12 h windows again (about 24 h) before they count as persistent.
- **Backfill recalculation cost (CHG-421):** a 72 h warm-up instead of 24 h 45 min reads about 3x more historian data per job; the
  plant-scale recalculation time is still unmeasured (data-gap backfill drill D10 was the open release risk of v2.10.1).
- **Response load:** more response events per cascade (slave also in CAS, master while closed, slave routine windows), each with a
  fit. Watch BUDGET_EXCEEDED censors (20 s budget) in the first days.
- **Stored wrong values stay until replaced:** pinned outer models and the lab's POOR pair record (no such records at the plant:
  no confirmed cascades yet).
- **Short and Condition by savepoint:** in the release notes, not supported by the plant scripts (decision needed, step 6).
- **Pending-lab lists without a recorded result:** the release notes' H2, Phase 3, Phase 4 and Phase 5 "pending the lab" tables (for
  example ENFORCE on one lab unit, a gap backfill over a confirmed cascade, cpm-29 / cpm-31 apply-rollback on the lab) have no
  result recorded in the notes.
- **Source archive:** `src/flink/.attach_pid75` and `.attach_pid76` (JVM attach files, committed in `b87d71cc`) would ship in the
  `git archive` source tarball; remove them before the build.

**Scripts to run (version):**
- Build box, only after the owner's yes: write `migration/deploy/releases/v2.11.0.txt` (four images, jar rebuilt, `ops/` = cpm-26..33
  and their rollbacks), then `python migration/deploy/build-release.py --release v2.11.0`.
- Plant VM: `docs/next-release/loop-types-plant-commands.md` in order; `deploy.sh --prod --skip-migration` (R-21 rule); SQL by hand.
- Rollback: run sheet section R (images re-tagged, previous jar, Long / Fusion from the pre-swap savepoints within 240 min, else
  fresh; SQL rollbacks optional, reverse order).

## Release v2.11.1 (BUILT 31 Dec 2026, never deployed: part of v2.12.0) — CHG-454: ingestion keeps up with the full plant feed (CPA-DEV-ING-001)

**Status: tested and BUILT 31 Dec 2026, not deployed.** Bundle `release-out/v2.11.1-20261231` (156 MB, 64 checksums OK), source `c1737a1f`, image ingestion-service `5ab1672927cd` (PROD); no Flink, SQL or `.env` part. Branch `fix/ingestion-throughput` (worktree
`AMS-open-ingestion`) from `feat/loop-types` (`34f830b5`, plant v2.11.0 = `c1a3deb6` plus documents), pushed to origin.
Owner approval of the Phase 1 design: 30 Dec 2026.

**Services updated:** `traverse-ingestion-service` only (image and seven optional compose settings with defaults). **No SQL, topic,
historian, Flink or frontend change; no `.env` change needed.** Host tooling: `migration/daily-check.sh`.

**Why:** 30 Dec, live values at Marun up to 16 minutes old. Each message of an unregistered loop cost one awaited Kafka write
(about 7 ms), one after the other, while such messages had grown to 83 % of the feed.

**What changed:**
- **Message path:** topic → registry → payload → consistency → parameter. A message of an unregistered loop is counted and ends at the
  registry, before its payload is read. No dead letter of any kind is waited for (`DeadLetterWriter`, own producer).
- **Samples:** `SampleOutbox` sends one batch per 5 s tick, in order per loop, and keeps samples during a Kafka stall. Overflow drops
  the oldest, counts them, logs an error and records one closed data gap of the whole source.
- **MQTT window:** the service asks the broker for 1,000 messages on their way (MQTT 5 `Receive Maximum`; Mosquitto's own value is 20).
  With 1,171 loops the values are 1 to 2 s fresher. Nothing changes on the broker.
- **Unsendable sample:** a sample Kafka can never take (too large, invalid) is dropped and counted; v2.11.0 sent it again for ever and
  stopped every loop. Dead-letter payloads over 8 KB are cut. `/health` has no loop names, because it needs no login.
- **Timers:** grid, loop state, unknown sources and gap register have one each; a slow database no longer stops the grid.
- **Loop state:** the stored "last emitted" time stops at what Kafka confirmed, so the start-up gap check notices unsent samples.
- **Alarm:** `FeedHealth`; `/health` `checks.feed`, `/api/ingestion/loop-health` (`lagMs`, `secondsWithoutMessage`), new metrics,
  one error line at the start and at the end of a degraded phase, a daily-check line. A degraded feed answers HTTP 200.
- **Unknown sources:** flushed every 60 s (was 10 s); a payload that is not JSON is stored wrapped instead of failing the write.

**Behaviour changes to know:**
- `traverse.ingestion.ot-dlq` no longer receives `LOOP_NOT_REGISTERED`. Replaying them after registering a loop is replaced by a
  backfill. `INGESTION_UNREGISTERED_POLICY=deadletter` brings the records back.
- `/health` of ingestion says `Degraded` with HTTP 200 (was 503) when only the feed is late or stopped.

**Settings** (`infra/docker/.env.example`; meaning in `docs/ot-data-integration/10`, section 10): `INGESTION_UNREGISTERED_POLICY` count,
`INGESTION_UNKNOWN_FLUSH_SECONDS` 60, `INGESTION_QUEUE_CAPACITY` 2000, `INGESTION_OUTBOX_CAPACITY` 50000,
`INGESTION_DEAD_LETTER_CAPACITY` 10000, `INGESTION_LAG_WARN_SECONDS` 60, `INGESTION_STALL_SECONDS` 120.

**Tests:** ingestion project 934 of 934 without the 26 database tests (they cover two stores this change does not touch and are run by
hand); after the last changes (MQTT window, unsendable sample, dead-letter size, health names) the 131 tests around them again. Load rig `tests/ingestion-load` with the real
image: 30 minutes at the plant's 600 messages/s, all 1,080,895 processed, no empty slot, values at most 2.8 s old; bursts, broker
restart, Kafka stop and process kill as designed. 1,171 loops: 3 of 3 runs without an empty slot when the rig has CPU priority; without
it, on the overloaded development PC, one of two runs left 784 of 67,918 slots empty. Full table: `docs/next-release/CPA-DEV-ING-001-revB.md` section 6.

**Not in this release:** subscription built from the loop registry (Change 4 of the document); the alarm on the Pipeline Health page;
the backfill defects DEF-1 / DEF-2; CHG-226. Follow-up for the next ingestion change: the log limiter keeps one entry per different
unreadable MODE text (as v2.11.0); a data source that sends endless different texts would let it grow.

**Scripts to run (version):**
- Build box (done 31 Dec on the owner's word; needs a Flink jar in `src/flink/target`, not shipped: the plant's was copied there): manifest `migration/deploy/releases/v2.11.1.txt` (one line: `traverse-ingestion-service`), then
  `python migration/deploy/build-release.py --release v2.11.1 --skip-jar`.
- Plant VM: `docs/next-release/v2.11.1-PROD-RUNBOOK.md`: one image, `deploy.sh --prod --skip-migration`, Flink untouched; then the
  subscription back to the 11 wildcard filters as a separate step with its own rollback.
- Rollback: image tag `ams-cpa-traverse-ingestion-service:pre-v2.11.1` (runbook F).

## CHG-455 (31 Dec 2026, release v2.12.0) — the dashboard keeps the last calculated picture

**Status: code and tests done.** Branch `feat/last-calculated` (worktree `AMS-open-ingestion`) from `c101c28b`, so it contains
v2.11.1 (CHG-454). Owner approval: 31 Dec 2026 ("Approved with recommendations"), changed the same day: the time shows only when the
results are old, left of "How to read".

**Services updated:** `cplm-api` and `ams-frontend`, deployed together. **No SQL, topic, Flink, historian or `.env` change** of its own; it
ships in one release with CHG-456 to CHG-458, which do change Flink.

**Why:** when data stopped, seven Overview cards fell to 0 after 60 minutes, which reads like a plant without problems.

**What changed:**
- **Rule (`FleetKpiPicture`):** a loop is current when its last complete result is at most 60 minutes old. While at least half of the
  delivering loops are current, the page shows the present. With fewer, the performance figures, the review list and today's trend
  point show the whole plant at one earlier time: the last at which half of them had a complete result. It ends when half are current again.
- **Always as of now:** Not assessable, Stale, Never evaluated.
- **Header text:** `Last calculated 31 Dec · 14:15` in amber, only when the figures are more than 60 minutes old; `No result available`
  when there is none; nothing while results are current. On Overview (left of How to read), Performance, the KPI list and Loop Explorer.
- **Older than one window length:** the numbers stay, their green and amber go.
- **Nothing judged:** "—", never 0 or 0 %.
- **Live PV / SP / OP / MODE on the Overview:** "—" when older than 10 minutes.
- **Failed refresh:** numbers, trend and rows stay on screen without an error panel above them; the strip "No connection" says it once.
- **Speed (`FleetKpiSql`):** each stored result is unpacked once instead of about 35 times. 200 loops on the lab: 0.25 to 0.48 s
  instead of 4.6 to 5.9 s, with identical rows for 285 lab loops at two times and 200 test loops.

**API:** `GET fleet/kpis`, `fleet/kpis/loops` and `fleet/rankings?orderBy=priority` have the new fields `pictureAt` and `lastPicture`.
`previous` (the figures of 24 hours earlier, shown nowhere since CHG-155) is gone from `fleet/kpis`.

**Changed decision:** CHG-226 let the figures go empty in a data gap and kept them only during an engine restart. In a gap they now stay
too, with their time. The stored KPI days are unchanged: a day without data is still stored as such (rule version stays 5).

**Tests:** cplm-api 119 of 119 around the change (29 new); frontend 194 of 194 in the 20 changed or related files, types and lint clean.
Browser: results current, stopped for 5 hours, a month old, and service gone; Day and Night at 1440, 1000, 768 and 390 px.
Three `FleetPrioritySqlTests` fail on the lab with the unchanged query too: its history is two years in compressed parts (30 s timeout) and has
no result newer than 30 November. At the plant the table holds 14 days, not compressed.

**Left as is:** `src/help/registry.json` entry M-039 (generated, on no screen) still describes the removed stale line.

**Scripts to run (version):** see "Release v2.12.0" below.

**Found on the way:** why the Oscillating and Excessive effort cards show 0 while loops are "detected":
`docs/next-release/kpi-zero-count-check.md`. Fixed by CHG-456 and CHG-457.

## CHG-456 (31 Dec 2026, release v2.12.0) — the cards say how many more loops are "detected"

**Services updated:** `cplm-api`, `ams-frontend`. Owner approval: 31 Dec 2026 ("approved with recommendations and test it").

- **Cards:** Oscillating, Valve and Excessive effort keep their limit (75 or more). A small "+N detected" beside the number opens the list of
  loops that are weaker or were found in one window so far (`oscillating-detected`, `valve-detected`, `effort-detected`).
- **Review list:** uses the cards' 60 minutes (it was one window length) and keeps a finding that has no open event; a comparison with an empty
  value removed those rows silently.
- **"(N windows)":** the count of an open event rises once per window that does not overlap the one counted last. It stayed at 1, because
  every 15-minute result overlaps the one before. New nullable column `analytics.cplm_event_frames.counted_until`.
- **How to read:** new part "Findings" with the rules of CHG-457 in five short lines.
- **API:** `GET fleet/kpis` has `detected` on the three cards and in each trend point.

## CHG-457 (31 Dec 2026, release v2.12.0) — a finding needs complete windows, a moving valve and a scaled effort

**Services updated:** Flink jar (Fusion job; the backfill recalculation and the on-demand evaluation use the same step), `cplm-api`, `ams-frontend`.

**Why:** at the plant 27 findings with a score of 0.75 to 1.0 were held at 0.54 on 31 Dec, because windows broken by the data gaps of 28 to
30 Dec counted as "nothing found". Seven of the 11 effort findings and some oscillations would not have stood on their own evidence either.

- **2 of 3 windows (`PersistenceHistory`):** the last 3 *complete* windows that do not overlap, within 96 hours. A window with missing data,
  in manual, out of service or with the valve at its limit gives no vote.
- **Effort (`FindingLimits`):** the score is the movement ratio on the valve range and the PV range divided by 8 (0.75 from a ratio of 6). No
  usable PV range: "detected" at most. A range the PV cannot have (its spread is more than half of it) is named: "PV range looks wrong".
- **Oscillation:** 3 full periods for the full score, 2 periods "suspected" at most, fewer "detected" at most. The valve must move at least the
  loop type's minimum (`G9.min_command_range_pp`, 1 to 2 %); the same movement is needed for a sticking valve.
- **Valve at a limit for more than half of the window:** oscillation, sticking and effort are not judged; the loop is on the Saturated card. An
  open event of these families stays open (`CLEAR_AT_LIMIT`).

**Known limits:** the period check looks back 2,000 samples (2.8 h at 5 s): an oscillation slower than about 50 minutes is "suspected" at most,
slower than about 75 minutes "detected" at most. A loop that is always at its limit keeps an event that was open before. A loop whose newest
window is incomplete stays in the review list until its last finding is 60 minutes old, while the cards already count it as not assessable.

**Replay on lab data (old against new engine, 22 loops, 26 to 30 November, a result every 3 hours, 988 results each):**

| Findings of 75 or more on the cards | v2.11.0 | v2.12.0 |
|---|---|---|
| Complete data, last result: oscillating / effort | 4 / 8 | 3 / 5 |
| First three results after a gap of 14 hours | 0, 0, 0 | 3, 3, 2 |
| 22 hours after a second gap of 3 hours | 0 (19 "detected") | 9 (8 "detected") |

No valve finding appears or goes in either run. FQIC10103 changes between oscillation and effort from window to window and is "detected" then,
because two windows must name the same problem (unchanged rule).

**State and settings:** the limits are constants, no configuration properties (a new property changes the catalogue hash, and deployed regions are
lost at the next Flink start). The Fusion state keeps its type; an old "NONE" entry is ignored, old family entries count. Savepoints fit.

## CHG-458 (31 Dec 2026, release v2.12.0) — events are rebuilt after a backfill

**Service updated:** `cplm-api`. Since v2.11.0 the rebuild of a loop's events after a backfill recalculation failed in the database
(`operator is not unique: unknown - unknown`, `BackfillEpisodeSql`). The recalculated results were stored, the events were not. Found by the tests
of CHG-456 on the lab database and fixed in the statement.

## Release v2.12.0 (CHG-454 to CHG-458; contains v2.11.1)

**Status: BUILT 31 Dec 2026, NOT DEPLOYED.** Approved by the owner the same day ("build a single release bundle for all, also the ingestion service").
v2.11.1 was never deployed; this release replaces it.

**Bundle:** `release-out/v2.12.0-20261231`, 930 MB, 68 of 68 checksums good, source `339d5e17`, jar sha256 `acca3997335a5252...` (the same jar is in the
Flink image). Image IDs on the build box: `ams-flink` 0abc59276419, `cplm-api` c0ac827b3ae6, `traverse-ingestion-service` b282e17e200d, `ams-frontend`
5eb2bd3067cb.

**Tested (only what changed):** Flink 11 classes with the finding rules, live results equal to recalculated ones, and the frozen Fusion result; `cplm-api`
117 tests, 16 of them again after the last change; frontend 53 tests, type check and lint; the replay under CHG-457; the changed pages in the browser (Day and Night, 1440 to 390 px).

**Not tested:** `LoopTypesPhase4RecalcParityTest` was stopped before its end, and the other backfill classes did not run. The start from a v2.11.0
savepoint was not rehearsed, because the lab Flink had no working leader. The three
`FleetPrioritySqlTests` named under CHG-455 do not pass on the lab. Instead of the rehearsal both jars were compared class by class: only the Fusion rule classes differ, no
job, operator or state type. Runbook steps B6 and B7 show at the plant whether all four jobs were restored.

**Services updated:** `flink-jobmanager` (jar; the TaskManager uses the same image), `cplm-api`, `traverse-ingestion-service`, `ams-frontend`.

**Scripts to run (version):**
- Build box: `python migration/deploy/build-release.py --release v2.12.0` (manifest `migration/deploy/releases/v2.12.0.txt`; the jar is rebuilt).
- Plant VM: `docs/next-release/v2.12.0-PROD-RUNBOOK.md`: Long, Short, Condition and Fusion move by savepoint, one
  `deploy.sh --prod --skip-migration`, then on a later step the subscription back to the 11 wildcard filters.
- **SQL: nothing to run at the plant.** `cplm-api` adds the column `counted_until` itself at its start. `database/scripts/82_cplm_event_window_count.sql`
  is the same change for a new server; `migration/schema/03-traverse_cplm.sql` has it too.
- Rollback: runbook section F, all four images and the jar together. The column stays (an older `cplm-api` ignores it). An older jar reads the new
  history entries; the findings are then held back in a data gap as before.
- After the deployment: the numbers change within one result (15 minutes). Fewer loops oscillate, fewer have excessive effort, and findings return
  with the first complete window after a gap instead of the second.
