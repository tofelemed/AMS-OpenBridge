#!/usr/bin/env bash
# Submits the CPLM three-stage pipeline (traverse.cpa.loop.samples.v1 → traverse.cpa.clpm.gate.results.v1)
# once the Flink cluster is ready: Short Feature → Long Diagnostics → Gate Fusion.
#
# Fusion is submitted LAST: its two Kafka sources start at OffsetsInitializer.latest(),
# so the feature topics must exist (created by scripts/kafka-reset-lab-topics.ps1 or
# broker auto-create on first produce) before it starts.
#
# NOT submitted here:
#   - CplmGateStreamJob        (legacy monolith; would double-produce gate results)
#   - CplmHistoricalReplayJob  (on-demand batch, per-request job name)
#   - backfill.CplmBackfillRecalcJob (CHG-232: batch, submitted by cplm-api per backfill segment, per-run job name)
#   - LoopLiveRbeJob           (Phase 6; produces to traverse.cpa.live.loop.metrics — its own topic,
#                               kept apart from LiveStateJob's traverse.live.metrics)
set -euo pipefail

JOBMANAGER_HOST="${FLINK_JOBMANAGER_HOST:-ams-flink-jobmanager}"
JOBMANAGER_PORT="${FLINK_JOBMANAGER_PORT:-8081}"
JM_URL="http://${JOBMANAGER_HOST}:${JOBMANAGER_PORT}"
KAFKA_BROKERS="${KAFKA_BROKERS:-kafka:9092}"
JAR_PATH="${FLINK_JAR_PATH:-/opt/flink/usrlib/ams-flink-1.0-SNAPSHOT.jar}"
MAX_WAIT="${FLINK_SUBMIT_MAX_WAIT_SEC:-300}"

# The compiled default input topic (traverse.cpa.clpm.normalized.samples.v1) is dead — every
# submit MUST pass --input-topic explicitly or the jobs silently consume an
# auto-created empty topic.
INPUT_TOPIC="${CPLM_INPUT_TOPIC:-traverse.cpa.loop.samples.v1}"
SHORT_TOPIC="${CPLM_SHORT_FEATURE_TOPIC:-traverse.cpa.clpm.feature.short.v1}"
LONG_TOPIC="${CPLM_LONG_FEATURE_TOPIC:-traverse.cpa.clpm.feature.long.v1}"
OUTPUT_TOPIC="${CPLM_OUTPUT_TOPIC:-traverse.cpa.clpm.gate.results.v1}"
CONSUMER_GROUP="${CPLM_CONSUMER_GROUP:-traverse-cpa-flink-cplm}"
WINDOW_HOURS="${CPLM_WINDOW_HOURS:-24}"

echo "[CPLM Submit] Waiting for JobManager at ${JM_URL}..."
elapsed=0
until curl -sf "${JM_URL}/overview" >/dev/null 2>&1; do
  sleep 5
  elapsed=$((elapsed + 5))
  if [ "$elapsed" -ge "$MAX_WAIT" ]; then
    echo "[CPLM Submit] ERROR: Timed out waiting for JobManager (${MAX_WAIT}s)"
    exit 1
  fi
done
echo "[CPLM Submit] JobManager is ready."

# The jar is bind-mounted from the host. If it was never built, Docker silently
# creates a DIRECTORY at this path and `flink run` fails with an opaque error.
if [ ! -f "$JAR_PATH" ]; then
  echo "[CPLM Submit] ERROR: JAR not found (or is a directory) at ${JAR_PATH}."
  echo "[CPLM Submit]        Run scripts/build-flink-jar.ps1, then recreate this container."
  exit 1
fi

job_running() {
  # Match name AND state — matching the name alone would let a FAILED job block
  # resubmission forever. Recovery states count as present (prod item 3): with JM
  # HA, jobs pass through CREATED/INITIALIZING/RECONCILING at cold start and a
  # RUNNING-only check would submit a duplicate on top of a recovering job.
  /opt/flink/bin/flink list -m "${JOBMANAGER_HOST}:${JOBMANAGER_PORT}" 2>/dev/null \
    | grep -F "$1" | grep -qE '\((CREATED|INITIALIZING|RUNNING|RESTARTING|RECONCILING)\)'
}

submit_if_missing() {
  local name="$1"
  local class="$2"
  shift 2
  if job_running "$name"; then
    echo "[CPLM Submit] '${name}' already RUNNING; skipping."
    return 0
  fi
  echo "[CPLM Submit] Submitting ${class} as '${name}'..."
  /opt/flink/bin/flink run -d \
    -m "${JOBMANAGER_HOST}:${JOBMANAGER_PORT}" \
    -c "$class" \
    "$JAR_PATH" \
    "$@"
  sleep 8
}

COMMON_ARGS=(
  --bootstrap.servers "${KAFKA_BROKERS}"
  --input-topic "${INPUT_TOPIC}"
  --short-feature-topic "${SHORT_TOPIC}"
  --long-feature-topic "${LONG_TOPIC}"
  --output-topic "${OUTPUT_TOPIC}"
  --consumer-group-id "${CONSUMER_GROUP}"
)

# CHG-102 5a: boundary evidence on the plant's local 00:00 / 12:00 (long + fusion jobs only). PLANT_TIME_ZONE
# (default local) is resolved to a concrete zone id; CPLM_EVIDENCE_BOUNDARY_KINDS (default 12h,24h; empty = off).
resolve_plant_tz() {
  local tz="${PLANT_TIME_ZONE:-local}"
  if [ "$tz" = local ]; then
    tz="$(timedatectl show -p Timezone --value 2>/dev/null || true)"
    [ -n "$tz" ] || tz="$(readlink /etc/localtime 2>/dev/null | sed -n 's#.*/zoneinfo/##p' || true)"
    # the host's /etc/localtime bind-mounted into a container is a plain file: name it by its content
    if [ -z "$tz" ] && [ -f /etc/localtime ] && [ -d /usr/share/zoneinfo ]; then
      tz="$(find /usr/share/zoneinfo -type f ! -path '*/posix/*' ! -path '*/right/*' -exec cmp -s {} /etc/localtime \; -print 2>/dev/null \
            | sed 's#/usr/share/zoneinfo/##' | grep / | sort | head -1 || true)"
    fi
    [ -n "$tz" ] || tz=UTC
  fi
  echo "$tz"
}
PLANT_TZ="$(resolve_plant_tz)"
BOUNDARY_KINDS="${CPLM_EVIDENCE_BOUNDARY_KINDS-12h,24h}"
[ -n "$BOUNDARY_KINDS" ] || BOUNDARY_KINDS=none     # an empty program argument is fragile through flink run
EVIDENCE_CLOCK=(
  --plant-time-zone "${PLANT_TZ}"
  --evidence-boundary-kinds "${BOUNDARY_KINDS}"
  --plant-day-start "${PLANT_DAY_START:-00:00}"   # CHG-106: e.g. 06:00 for 06:00 / 18:00 shifts
)
echo "[CPLM Submit] Plant time zone for boundary evidence: ${PLANT_TZ}; day start: ${PLANT_DAY_START:-00:00}; boundary kinds: ${BOUNDARY_KINDS}"

submit_if_missing "AMS - CPLM Short Feature Engine" \
  com.ams.flink.cplm.CplmShortFeatureStreamJob \
  "${COMMON_ARGS[@]}" \
  --job-name "AMS - CPLM Short Feature Engine"

submit_if_missing "AMS - CPLM Long Diagnostics Engine" \
  com.ams.flink.cplm.CplmLongDiagnosticsStreamJob \
  "${COMMON_ARGS[@]}" \
  "${EVIDENCE_CLOCK[@]}" \
  --job-name "AMS - CPLM Long Diagnostics Engine" \
  --window-hours "${WINDOW_HOURS}"

# v2.5 (Task 1D.4): fast G10/G11 condition path, same input, own consumer group.
submit_if_missing "AMS - CPLM Condition Engine" \
  com.ams.flink.cplm.condition.CplmConditionStreamJob \
  "${COMMON_ARGS[@]}" \
  --condition-topic "${CPLM_CONDITION_TOPIC:-traverse.cpa.clpm.condition.v1}"

# v2.5 (Task 1H.4): Instrumental NE107 device intervals -> per-loop/role eligibility contexts.
submit_if_missing "AMS - CPLM Instrument Context Engine" \
  com.ams.flink.cplm.health.CplmInstrumentContextJob \
  "${COMMON_ARGS[@]}" \
  --health-topic "${CPLM_HEALTH_TOPIC:-traverse.cpa.instrument.health.v1}" \
  --context-topic "${CPLM_HEALTH_CONTEXT_TOPIC:-traverse.cpa.context.instrument-health.v1}"

# v2.5 (Task 2B.1): G12 system response - event capture, estimation, validation, evidence.
submit_if_missing "AMS - CPLM Response Engine" \
  com.ams.flink.cplm.response.CplmResponseAnalysisJob \
  "${COMMON_ARGS[@]}" \
  --response-topic "${CPLM_RESPONSE_TOPIC:-traverse.cpa.clpm.response.results.v1}" \
  --evidence-topic "${CPLM_EVIDENCE_TOPIC:-traverse.cpa.clpm.gate.evidence.v1}"

submit_if_missing "AMS - CPLM Gate Fusion Engine" \
  com.ams.flink.cplm.CplmGateFusionStreamJob \
  "${COMMON_ARGS[@]}" \
  "${EVIDENCE_CLOCK[@]}" \
  --job-name "AMS - CPLM Gate Fusion Engine"

# CHG-102 5c: on-demand evaluation (cplm-api purpose=EVALUATE); IoTDB credentials from the TaskManager's env.
submit_if_missing "AMS - CPLM On-Demand Evaluation" \
  com.ams.flink.cplm.CplmOnDemandEvaluationJob \
  --bootstrap.servers "${KAFKA_BROKERS}" \
  --request-topic "${CPLM_EVALUATION_REQUEST_TOPIC:-traverse.cpa.clpm.evaluation.requests.v1}" \
  --status-topic "${CPLM_EVALUATION_STATUS_TOPIC:-traverse.cpa.clpm.evaluation.status.v1}" \
  --output-topic "${OUTPUT_TOPIC}" \
  --evidence-topic "${CPLM_EVIDENCE_TOPIC:-traverse.cpa.clpm.gate.evidence.v1}" \
  --iotdb-host "${IOTDB_HOST:-iotdb}" --iotdb-port "${IOTDB_PORT:-6667}" \
  --iotdb-root-prefix "${LOOP_ROOT_PREFIX:-root.site1.cpm}"

sleep 5
fail=0
for name in "AMS - CPLM Short Feature Engine" "AMS - CPLM Long Diagnostics Engine" "AMS - CPLM Condition Engine" "AMS - CPLM Instrument Context Engine" "AMS - CPLM Response Engine" "AMS - CPLM Gate Fusion Engine" "AMS - CPLM On-Demand Evaluation"; do
  if job_running "$name"; then
    echo "[CPLM Submit] OK: '${name}' RUNNING."
  else
    echo "[CPLM Submit] ERROR: '${name}' not RUNNING after submit."
    fail=1
  fi
done
exit $fail
