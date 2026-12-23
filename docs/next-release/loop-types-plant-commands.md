# Loop types + instrument health v2.11.0: plant run sheet

BUILT 23 Dec 2026: bundle `release-out/v2.11.0-20261223` (930 MB), source `c1a3deb6`, Flink jar sha256 `3aa88553910d5e076f33cea756091b6a98daef07f18a865e63f58a11d9c25051` (`<jar16>` = `3aa88553910d5e07`, the same jar inside `ams-flink:1.0-SNAPSHOT`); `SHA256SUMS.txt` 0 failures; four images fingerprint PROD. Not deployed. Base at the plant: v2.10.3 (source `6b2b8873`, Flink jar `8ba5d201c5875458`).
Release record: `changes_tracker.md` "Next release (proposed v2.11.0 ...)"; settings: `prod_decision.md` "Loop types and instrument
health"; item list and lab results: `loop-types-release-notes.md`. The command forms follow `v2.10.1-PROD-RUNBOOK.md` (the last
release with a savepoint swap); when a check there is more detailed, it is named.

Rules: every `deploy.sh` with `--skip-migration` (R-21); SQL is run by hand (step 5); never `--drain`; never put `RESUME_*` in
`migration/.env`; no disk clean-up between steps 7 and 8; step 8 within 240 min of step 7.

Fill before the window:

| Placeholder | Value |
|---|---|
| `<bundle folder>` | the VM folder holding `SHA256SUMS.txt`, `ops/`, the jar, `*.tar.gz` and `src-<commit>.tar.gz`, e.g. `/tmp/v2.11.0` |
| `<release>` | `v2.11.0` |
| `<commit>` | `c1a3deb6` (`src-c1a3deb6.tar.gz`) |
| `<jar16>` | `3aa88553910d5e07` |

## A. Before the window (read-only, any time)

| # | Step | Command | Check |
|---|---|---|---|
| A0 | Session start (every shell) | `cd /opt/AMS-open; B=<bundle folder>; R=<release>; unset START_AMS_API ALLOW_FLINK_SUBMIT ALLOW_CREATE_PREFIXED_TOPICS RESUME_LONG_FROM RESUME_FUSION_FROM RESUME_LONG_ALLOW_NON_RESTORED RESUME_SHORT_FROM RESUME_CONDITION_FROM RESUME_SHORT_ALLOW_NON_RESTORED RESUME_CONDITION_ALLOW_NON_RESTORED` | - |
| A1 | Bundle | `cd $B && sha256sum -c SHA256SUMS.txt \| grep -vc ': OK$'; cd /opt/AMS-open` | 0 |
| A2 | Plant state | `cat RELEASE-COMMIT; docker exec ams-flink-jobmanager flink list -m localhost:8081 \| grep -c RUNNING; bash migration/daily-check.sh < /dev/null; df -h /` | `6b2b8873`; 8; no ACT lines; >= 20 GB free |
| A3 | Running jar | `docker exec instrumental-postgres psql -U postgres -d traverse_cplm -c "select job_name, left(jar_sha256,16) jar, left(source_commit,8) src from cpm.config_worker_capability order by 1"` | every row `8ba5d201c5875458` |
| A4 | B3 check | `docker exec instrumental-postgres psql -U postgres -d traverse_cplm -Atc "SELECT count(*) FROM cpm.loop_registry WHERE command_path = 'OP_TO_SLAVE_SP'"` | 0. More: tell the owner (those loops' valve-position results change on purpose) |
| A5 | Health topics | `for t in traverse.cpa.instrument.health.v1 traverse.ingestion.health-dlq traverse.cpa.context.instrument-health.v1; do docker exec instrumental-kafka-1 kafka-topics --bootstrap-server kafka-1:9092 --describe --topic $t \| head -1; done` | 3 lines. Missing: `ALLOW_CREATE_PREFIXED_TOPICS=yes bash migration/04-create-kafka-topics.sh < /dev/null` |
| A6 | Savepoint room | v2.10.1 runbook B5 | `s3://ams-flink/savepoints`; free disk >= 3 x the Long checkpoint |
| A7 | Long caught up | v2.10.1 runbook B7 query | rows > 0, newest window within 30 min of now. Behind: do not start |

## B. Release window

| # | Step | Command | Check | Rollback |
|---|---|---|---|---|
| 1 | Session start | A0 | - | - |
| 2 | Rollback point and backups | block 2 below | the files listed in `~/backups/pre-$R`; jar hash `8ba5d201c5875458` | - |
| 3 | Source tree | block 3 below | `present` for curlimages/curl and minio/mc (any MISSING: STOP) | R1 restores the compose files and `RELEASE-COMMIT` |
| 4 | Short and Condition move by savepoint too (CHG-448) | nothing to run; step 7 names `all`, see note 4 | - | - |
| 5a | cpm-26 | `docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < $B/ops/cpm-26-control-structures.sql` | last line `cpm-26 OK \| structures: ...` | R2 |
| 5b | cpm-27 | same with `cpm-27-instruments.sql` | `cpm-27 OK`, tables 5 of 5, both link constraints | R2 |
| 5c | cpm-28 | same with `cpm-28-cascade-response.sql` | `cpm-28 OK \| pair records: 0` | R2 |
| 5d | cpm-29 | same with `cpm-29-instrument-health-h2.sql` | `cpm-29 OK \| tables: 3 of 3 \| context columns: 4 of 4 \| ... mode rows: 0` | R2 |
| 5e | cpm-30 | same with `cpm-30-loop-types-phase4.sql` | `cpm-30 OK \| ... 4 of 4 \| ... 5 of 5 \| affected index: idx_cplm_event_frames_affected`. `INVALID (re-run this script)`: run it again | R2 |
| 5f | cpm-31 | same with `cpm-31-member-signal-roles.sql` | `cpm-31 OK`; the CHECK lists WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON | R2 |
| 5g | cpm-32 | same with `cpm-32-loop-types-r02.sql` | `cpm-32 OK \| loop_registry.required_duty: ...` | R2 |
| 5h | cpm-33 | same with `cpm-33-loop-class.sql` | `cpm-33 OK \| loop_registry.loop_class: ...` | R2 |
| 6 | Load images | `for f in ams-flink_1.0-SNAPSHOT ams-cpa-cplm-api ams-cpa-traverse-ingestion-service ams-cpa-ams-frontend; do gunzip -c $B/$f.tar.gz \| docker load; done` | 4 "Loaded image" lines | R1 |
| 7 | Stop Long, Short, Condition and Fusion with a savepoint (A7 just before) | `date -u +%Y-%m-%dT%H:%M:%SZ \| tee $B/t-stop; ALLOW_FLINK_STOP=yes bash migration/flink-stop-with-savepoint.sh --out $B/flink-resume.env all; . $B/flink-resume.env` | four `[OK] ... savepoint s3://...` lines (Long, Short, Condition, Fusion, in that order); `env \| grep ^RESUME_` shows LONG, SHORT, CONDITION and FUSION | Long failed: nothing stopped, retry once, else go on fresh (no `RESUME_*`). A later job failed: the jobs before it are stopped and in the file; retry the rest once, e.g. `... --out $B/flink-resume.env short condition fusion`; fails again: leave that job out of the retry (it starts fresh in step 8), e.g. `... --out $B/flink-resume.env condition fusion` (v2.10.1 C6 table) |
| 8 | Swap: Flink and the three services in one deploy | block 8 below | four `restored from s3://... and completed a checkpoint` lines, no FAIL, no `Cannot map`; `flink list` 8 x RUNNING. Long may need up to ~45 min (lab): v2.10.1 "Long only slow" rule, up to 60 min | R1 |
| 9 | Checks | block 9 below | restored 1 and completed >= 1 for Long, Short, Condition and Fusion; every capability row `<jar16>`, announced after t-stop; cplm-api and ingestion Healthy; members=1 per group; frontend 200 | R1 |
| 10 | Re-publish evidence for all loops | `export ADMIN_PW="$(grep -E '^BOOTSTRAP_ADMIN_PASSWORD=' migration/.env \| cut -d= -f2-)"; python3 scripts/republish-all-loops.py; python3 scripts/republish-all-loops.py --apply` | dry run prints the loop count; last line `republished N/N loops - OK` (re-run a failed chunk) | none needed (idempotent) |
| 11 | Instrument bindings, then engine reseed | block 11 below | `{"loops":N}` then `{"devices":N,...}`; 0 is right before any device link exists | none needed |
| 12 | Health mode | `curl -s -H "Authorization: Bearer $TOKEN" http://localhost:8081/api/v1/cpm/instruments/health-mode` | site WATCH, no unit override. Nothing to set for `--response-closed-loop-input-tests` (code default `true`, owner 20 Dec) | - |
| 13 | Old checkpoints (about 2 min after step 8, all four restores proven) | v2.10.1 runbook C8 (needs 8 running ids) | checkpoints folder shrinks | skip it if a restore failed |
| 14 | After about 1 hour | block 14 below, then v2.10.1 runbook D9 with `t_stop=$(cat $B/t-stop)` | every 15-min mark has about the same loop count and average samples (a repeated row for a catch-up mark is expected, CHG-444); D9: `emptied` 0, `kept` = nearly every loop | report a short mark with its time |
| 15 | Delete the four savepoints (only after step 14 passed; after this, R1 is a fresh start) | `for p in $(grep -oE 'savepoint-[0-9a-f]+-[0-9a-f]+' $B/flink-resume.env); do docker exec ams-minio rm -rf /data/ams-flink/savepoints/$p; done` | `docker exec ams-minio du -sh /data/ams-flink/savepoints` smaller | - |
| 16 | Browser (Ctrl+F5) | Loop Registry: tabs Loops, Structures, Instruments open; a loop page shows "Single loop"; Overview and Performance verdicts carry on; System Response opens | no error page | - |
| 17 | Next morning | `bash migration/daily-check.sh < /dev/null` | no ACT lines; one longer KPI daily pass done (rule version 5) | - |

**Note 4 (Short and Condition, CHG-448).** The plant scripts now move Short and Condition by savepoint like Long and Fusion:
`flink-stop-with-savepoint.sh ... all` stops Long, Short, Condition, Fusion (in that order) and writes `RESUME_SHORT_FROM` /
`RESUME_CONDITION_FROM` next to the two known lines; 04b restores each job whose variable is set, without `--allowNonRestoredState`
for Short and Condition (Fusion keeps it, as before). Both jobs exist in the plant jar (v2.10.1 source, `8ba5d201`). Rehearsed on the
lab 21 Dec: plant-jar savepoints restored into the release jar, see `loop-types-release-notes.md` "Plant restore rehearsal (CHG-448)".
Without the word `all` the script still stops only Long and Fusion; Short and Condition then start fresh (refill within about the hour).

Block 2 (rollback point and backups):
```bash
mkdir -p ~/backups/pre-$R && chmod 700 ~/backups/pre-$R
docker images --no-trunc --format '{{.ID}} {{.Repository}}:{{.Tag}}' > ~/backups/pre-$R/pre-$R-images.txt
docker exec ams-flink-jobmanager flink list -m localhost:8081 > $B/flink-before.txt
cp src/flink/target/ams-flink-1.0-SNAPSHOT.jar ~/backups/pre-$R/rollback-jar-v2.10.3.jar && sha256sum ~/backups/pre-$R/rollback-jar-v2.10.3.jar | cut -c1-16
tar -czf ~/backups/pre-$R/compose-v2.10.3.tgz -C /opt/AMS-open infra/docker/docker-compose.yml migration/deploy/docker-compose.marun.yml
cp migration/.env ~/backups/pre-$R/env-backup && chmod 600 ~/backups/pre-$R/env-backup
bash migration/backup-cplm-db.sh --gzip --out ~/backups/pre-$R < /dev/null
docker exec instrumental-postgres pg_dump -U postgres -Fc traverse_ingestion > ~/backups/pre-$R/traverse_ingestion.dump
ls -lh ~/backups/pre-$R
```

Block 3 (source tree):
```bash
tar -xzf $B/src-<commit>.tar.gz -C /opt/AMS-open && echo <commit> > /opt/AMS-open/RELEASE-COMMIT
for i in $(grep -oE 'image: (curlimages/curl|minio/mc):[^ ]+' infra/docker/docker-compose.yml | cut -d' ' -f2); do docker image inspect "$i" >/dev/null 2>&1 && echo "present $i" || echo "MISSING $i"; done
```

Block 8 (swap; the `if` refuses a deploy without the four resume paths):
```bash
env | grep -E '^RESUME_'                                     # RESUME_LONG_FROM, RESUME_SHORT_FROM, RESUME_CONDITION_FROM, RESUME_FUSION_FROM
cp $B/ams-flink-1.0-SNAPSHOT.jar /opt/AMS-open/src/flink/target/ams-flink-1.0-SNAPSHOT.jar
for id in $(docker exec ams-flink-jobmanager flink list -m localhost:8081 2>/dev/null | grep -oE '[0-9a-f]{32}'); do docker exec ams-flink-jobmanager flink cancel -m localhost:8081 $id 2>/dev/null; done
docker exec ams-flink-jobmanager flink list -m localhost:8081 | grep -c RUNNING   # 0
docker rm -f ams-flink-taskmanager ams-flink-jobmanager
export START_AMS_API=yes ALLOW_FLINK_SUBMIT=yes
if [ -n "${RESUME_LONG_FROM:-}" ] && [ -n "${RESUME_FUSION_FROM:-}" ] && [ -n "${RESUME_SHORT_FROM:-}" ] && [ -n "${RESUME_CONDITION_FROM:-}" ]; then
  bash migration/deploy/deploy.sh --prod --skip-migration < /dev/null 2>&1 | tail -25; echo "deploy exit ${PIPESTATUS[0]}"
  grep -E 'restored from|FAIL|Cannot map' "$(ls -t migration/deploy/logs/deploy-*.log | head -1)"
  date -u +%Y-%m-%dT%H:%M:%SZ | tee $B/t-flip
else echo "RESUME_* not set - NOT deploying: run . $B/flink-resume.env"; fi
docker exec ams-flink-jobmanager flink list -m localhost:8081                     # 8 x RUNNING
unset ALLOW_FLINK_SUBMIT START_AMS_API
```
deploy.sh recreates the JobManager, TaskManager, cplm-api, ingestion-service and the frontend (ams-api keeps its image), then 04b
restores Long, Short, Condition and Fusion and starts Live RBE, Instrument Context, Response and On-Demand fresh. A job left out in
step 7 after two failed savepoints: run the deploy line by hand without the `if` (that job starts fresh). A failed restore:
v2.10.1 runbook C7, "A restore failed". `traverse-ingestion-service` name conflict: `docker rm -f traverse-ingestion-service`, then
`START_AMS_API=yes bash migration/deploy/deploy.sh --prod --skip-migration < /dev/null` (no `ALLOW_FLINK_SUBMIT`).

Block 9 (checks):
```bash
for n in 'Long Diagnostics' 'Short Feature' 'Condition Engine' 'Gate Fusion'; do id=$(docker exec ams-flink-jobmanager flink list -m localhost:8081 2>/dev/null | grep "$n" | awk '{print $4}'); echo "$n $id"; docker exec ams-flink-jobmanager curl -s localhost:8081/jobs/$id/checkpoints | grep -oE '"counts":\{[^}]*\}|"restored":\{[^}]*\}'; done
docker exec instrumental-postgres psql -U postgres -d traverse_cplm -c "select job_name, left(jar_sha256,16) jar, left(source_commit,8) src, to_char(to_timestamp(announced_at_ms/1000.0) at time zone 'UTC','MM-DD HH24:MI') announced_utc from cpm.config_worker_capability order by 1"
until [ "$(docker inspect -f '{{.State.Health.Status}}' traverse-cplm-api)" = healthy ]; do sleep 5; done; echo healthy
curl -s http://localhost:8081/gw/upstreams/ingestion-service/health | python3 -m json.tool | head -30
for g in traverse-cpa-cplm-results traverse-cpa-cplm-results-frames; do echo "$g members=$(docker exec instrumental-kafka-1 kafka-consumer-groups --bootstrap-server kafka-1:9092 --describe --members --group $g 2>/dev/null | grep -c "^$g ")"; done
curl -s -o /dev/null -w 'frontend http=%{http_code}\n' http://localhost:8090/
```

Block 11 (instrument bindings, then reseed; Admin or SuperAdmin):
```bash
TOKEN=$(curl -s -X POST http://localhost:8081/api/auth/login -H 'Content-Type: application/json' -d "{\"username\":\"admin\",\"password\":\"$ADMIN_PW\"}" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d.get('token') or d.get('accessToken'))")
curl -s -X POST -H "Authorization: Bearer $TOKEN" http://localhost:8081/api/v1/cpm/instruments/republish-bindings; echo
curl -s -X POST -H "Authorization: Bearer $TOKEN" http://localhost:8081/api/v1/cpm/instruments/reseed-engine; echo
```

Block 14 (Long 15-minute marks after the restore, CHG-444):
```bash
docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm <<'SQL'
SELECT window_end, count(DISTINCT loop_id) AS loops, round(avg(sample_count)) AS avg_samples
FROM analytics.cplm_long_feature_results
WHERE window_kind = '4h' AND window_end >= now() - interval '6 hours'
GROUP BY window_end ORDER BY window_end;
SQL
```

## C. After the release (separate days, not in the window)

| # | Who | Step | Check | Rollback |
|---|---|---|---|---|
| C1 | EMQX admin, then SuperAdmin | Broker user that may only subscribe to `prm/data/+/device_diagnostics`. Data Sources → add → "PRM (MQTT Gateway)": the loop-sample broker URL, that user, the topic, QoS 1 (no `prm` settings block at Marun) | ingestion `/stats`: connected, `received` grows at the next hourly export, `dlq` 0; `GET /api/v1/cpm/instruments/unknown-tags` lists PRM tags not imported yet | deactivate the MQTT_PRM source |
| C2 | Admin / SuperAdmin | Loop Registry › Instruments › Import device list: dry run with the Instrumental export, read the counts, then apply | dry run about 538 rows, 8 decommissioned, 130 with a starting state | devices are never deleted; correct with a new import |
| C3 | Admin + SME | Link devices to loop signals; watch "What health would change" for 14 days (`GET /instruments/health-effects?unit=...`) | effects listed per window | end the link |
| C4 | Admin / SuperAdmin, on the owner's word | ENFORCE per unit: Instruments › Device health in results (or `PUT /api/v1/cpm/instruments/health-mode` `{scope: "UNIT", unit: "...", mode: "ENFORCE", note: "..."}`) | windows ending after the step use the new mode | the same with `mode: "WATCH"` (no restart) |
| C5 | DCS engineer, then Admin | Confirm cascades C1-C4 in Loop Registry › Structures; then re-publish both loops' evidence | the next Long window of both loops carries `cascade` | End structure |
| C6 | DCS engineer, then Admin | Phase 5, per signal once named: data source `param_roles`, declare the tag on the judged loop, create the structure with settings, readiness says ready, confirm, re-publish the members | `GET /api/v1/cpm/structures/{id}/readiness` ready; next Long window `structure.signal_state` OK | End structure; remove the `param_roles` entry |
| C7 | Operator | First days: Response BUDGET_EXCEEDED censors; daily check | few or none | - |

## R. Rollback

**R1. Images, jar, Flink** (only if a check fails and the fix is not immediate). Within 240 min of step 7 and before step 15, Long,
Short, Condition and Fusion go back from the pre-swap savepoints (taken by the v2.10.3 jar); later it is a fresh start (12 h verdicts pause about 11.4 h,
24 h about 22.8 h; the last stored result stays on screen).
```bash
cd /opt/AMS-open && unset START_AMS_API ALLOW_FLINK_SUBMIT RESUME_LONG_FROM RESUME_FUSION_FROM RESUME_SHORT_FROM RESUME_CONDITION_FROM
while read -r id ref; do case "$ref" in ams-flink:1.0-SNAPSHOT|ams-cpa-cplm-api:latest|ams-cpa-traverse-ingestion-service:latest|ams-cpa-ams-frontend:latest) docker tag "$id" "$ref" && echo "back: $ref";; esac; done < ~/backups/pre-$R/pre-$R-images.txt   # 4 "back:" lines
cp ~/backups/pre-$R/rollback-jar-v2.10.3.jar src/flink/target/ams-flink-1.0-SNAPSHOT.jar
tar -xzf ~/backups/pre-$R/compose-v2.10.3.tgz -C /opt/AMS-open && echo 6b2b8873 > RELEASE-COMMIT
for id in $(docker exec ams-flink-jobmanager flink list -m localhost:8081 2>/dev/null | grep -oE '[0-9a-f]{32}'); do docker exec ams-flink-jobmanager flink cancel -m localhost:8081 $id 2>/dev/null; done
docker rm -f ams-flink-taskmanager ams-flink-jobmanager
. $B/flink-resume.env            # only within 240 min of step 7 and before step 15; otherwise skip this line (fresh start)
export START_AMS_API=yes ALLOW_FLINK_SUBMIT=yes; bash migration/deploy/deploy.sh --prod --skip-migration < /dev/null 2>&1 | tail -8; unset START_AMS_API ALLOW_FLINK_SUBMIT RESUME_LONG_FROM RESUME_FUSION_FROM RESUME_SHORT_FROM RESUME_CONDITION_FROM
```
Then A3 (every row `8ba5d201c5875458`) and `flink list` 8 x RUNNING. If the MQTT_PRM source was added (C1), deactivate it first.

**R2. SQL (optional, after R1).** The old images ignore the new tables and columns, so they can stay. To remove them, in reverse
order, each with `docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < $B/ops/<file>`:
`cpm-33-loop-class.rollback.sql`, `cpm-32-loop-types-r02.rollback.sql`, `cpm-31-member-signal-roles.rollback.sql`,
`cpm-30-loop-types-phase4.rollback.sql`, `cpm-29-instrument-health-h2.rollback.sql`, `cpm-28-cascade-response.rollback.sql`,
`cpm-27-instruments.rollback.sql`, `cpm-26-control-structures.rollback.sql`. Before cpm-33 / cpm-32 note the declared values
(`SELECT loop_id, loop_class FROM cpm.loop_registry WHERE loop_class IS NOT NULL;` and the same for `required_duty`). Lost: structures
and their history, normal modes, required duties, loop classes, the device catalogue, links and states, health mode and effect rows,
pair records, the pair columns of episodes. Does not reverse: results and KPI days stored while the release ran.
