# Production Kafka topics — HTTP API ingest pipeline only.
# WARNING: deletes all messages on listed topics.
param([switch]$Force)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "lib\AmsDocker.ps1")

$retentionMs = "604800000"
$segmentMs = "3600000"
# Prod item 5 (2026-08-17): replication is env-parametrized so the SAME script
# serves lab and production. Lab (single broker) stays RF=1/minISR=1. Production
# (>=3 brokers) MUST run with KAFKA_TOPIC_RF=3 and KAFKA_TOPIC_MIN_ISR=2 —
# together with producer acks=all that survives one broker loss without data
# loss. See docs/ha-production-guide.md (also covers __consumer_offsets RF).
$rf = if ($env:KAFKA_TOPIC_RF) { $env:KAFKA_TOPIC_RF } else { "1" }
$minIsr = if ($env:KAFKA_TOPIC_MIN_ISR) { $env:KAFKA_TOPIC_MIN_ISR } else { "1" }

$allowedTopics = @(
    @{ Name = "traverse.alarm.raw-alarms"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    @{ Name = "traverse.alarm.raw-alarms-dlq"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.current-alarm-state"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=compact,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.operator-actions"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.ack-writeback"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.ack-results"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.lifecycle-events"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.root-cause-events"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # RETIRED topics removed (audit-jobs.md Phase G, 2026-09-01): loop-raw-data,
    # loop-kpis-5m, kpi-bad-actors, kpi-health-scores, state.active,
    # system.state.drift.alerts — producers/jobs retired; events.raw kept (AlarmReplayEngine source).
    @{ Name = "traverse.alarm.kpi-alarm-rates"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.kpi-standing-snapshots"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=compact,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.events.raw"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.state.delta"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.flink.state.alarm.delta"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # Written by AlarmReplayEngine, consumed by ams-api ReplayResultConsumerService.
    # Was missing here (auto-create used to paper over it; Plan 09 turns auto-create off).
    @{ Name = "traverse.alarm.flink.state.alarm.replay"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # Phase 7 calculation loop: analysis-service -> traverse.analysis.executions -> AnalysisExecutionJob
    # -> traverse.analysis.results -> analysis-service. Also missing here until 2026-08-12 (same trap).
    @{ Name = "traverse.analysis.executions"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.analysis.results"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },

    # ── Phase 0: Edge platform live & telemetry topics ──────────────────────
    # Live state (Report-By-Exception): Flink LiveStateJob → Sparkplug Edge Node
    @{ Name = "traverse.live.metrics"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    @{ Name = "traverse.alarm.live.alarms";  Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # STR-12 split: LiveStateJob's alarm-shaped numeric metrics go here, NOT to
    # traverse.live.metrics (that carries the {device,metric,value} process-value schema).
    # Uncataloged until 2026-08-13: with auto-create now OFF (Plan 09/PIPE-005) a
    # missing topic stalls the producer at checkpoint flush and restart-loops the
    # Live State RBE job.
    @{ Name = "traverse.alarm.live.alarm.metrics"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # Raw telemetry (harmonised samples – StreamPipes path, future use)
    @{ Name = "traverse.raw.telemetry.site1"; Partitions = 16; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" }
)

# ── Phase 2 (CPLM): ensure-only topics — NEVER deleted by this script ─────────
# traverse.cpa.clpm.gate.results.v1 is evidence data with 30 d retention and traverse.cpa.loop.samples.v1
# feeds a job holding 24 h of keyed state; wiping them on every stack start
# (start-ams-production.ps1 calls this script with -Force) would destroy replay
# margin and diagnosis history. These are created if missing and their configs
# are aligned if they already exist, but existing data is left alone.
# NB: every CPLM job also subscribes to traverse.cpa.ams.metadata.updates unconditionally.
$cplmRetention30d = "2592000000"
$ensureTopics = @(
    @{ Name = "traverse.cpa.loop.samples.v1"; Partitions = 16; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # CHG-228 data-gap backfill: samples (3 d) and run events (30 d). Ensure-only, like the live samples topic.
    @{ Name = "traverse.cpa.loop.samples.backfill.v1"; Partitions = 16; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    @{ Name = "traverse.cpa.backfill.runs.v1"; Partitions = 1; Config = "retention.ms=$cplmRetention30d,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # OT ingestion dead letters (ingestion-service subscriber): quarantined MQTT
    # messages with reason codes. The -dlq suffix keys the DlqReceivingMessages
    # Prometheus alert and scripts/replay-kafka-dlq.ps1. Ensure-only: evidence.
    @{ Name = "traverse.ingestion.ot-dlq"; Partitions = 2; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.clpm.feature.short.v1"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.clpm.feature.long.v1"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.clpm.gate.results.v1"; Partitions = 8; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # v2.5 (Task 1D.4): fast G10/G11 condition events (OPEN/UPDATE/CLOSED, keyed by loop_id).
    @{ Name = "traverse.cpa.clpm.condition.v1"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # CHG-235 (ruling 28 Nov): recalculated conditions after a backfill (purpose BACKFILL), read ONLY by cplm-api; 3 d, lz4.
    @{ Name = "traverse.cpa.clpm.condition.backfill.v1"; Partitions = 8; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # v2.5 (Task 1G.3): evidence manifests + chunks (<= 256 KiB gzip, base64 in JSON), keyed by method_run_id; 6 h (plant floor, 2026-09-25).
    @{ Name = "traverse.cpa.clpm.gate.evidence.v1"; Partitions = 8; Config = "retention.ms=21600000,segment.ms=$segmentMs,cleanup.policy=delete,max.message.bytes=1048576,min.insync.replicas=$minIsr" },
    # CHG-102 5c: on-demand evaluation requests (cplm-api -> CplmOnDemandEvaluationJob, keyed by loop_id) and their
    # RUNNING / SUCCEEDED / FAILED status (keyed by analysis_run_id); requests 1 d, status 3 d, delete - as migration/kafka/topics.txt.
    @{ Name = "traverse.cpa.clpm.evaluation.requests.v1"; Partitions = 4; Config = "retention.ms=86400000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.clpm.evaluation.status.v1"; Partitions = 2; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # v2.5 (Task 2B.1): G12 response results (one record per captured event), keyed by loop_id; 3 d.
    @{ Name = "traverse.cpa.clpm.response.results.v1"; Partitions = 8; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # CHG-235 (ruling 28 Nov): recalculated System Response events after a backfill (purpose BACKFILL), read ONLY by cplm-api; 3 d, lz4.
    @{ Name = "traverse.cpa.clpm.response.results.backfill.v1"; Partitions = 8; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    # v2.5 (Task 1H.2): Instrumental NE107 health observations (gateway-wrapped, keyed by device_id; 3 d) and their DLQ.
    @{ Name = "traverse.cpa.instrument.health.v1"; Partitions = 8; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.ingestion.health-dlq"; Partitions = 2; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    # v2.5 (Task 1H.4): per-device health intervals + per-loop/role eligibility contexts from CplmInstrumentContextJob; compacted by context_key.
    @{ Name = "traverse.cpa.context.instrument-health.v1"; Partitions = 8; Config = "cleanup.policy=compact,segment.ms=$segmentMs,min.insync.replicas=$minIsr" },
    # v2.5 (Phase 3): governed gate configuration - immutable bundles keyed by bundle_id (compacted) and the workers' PREPARE / APPLY ACKs + CAPABILITY records (3 d).
    @{ Name = "traverse.cpa.context.gate-config.v1"; Partitions = 3; Config = "cleanup.policy=compact,segment.ms=$segmentMs,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.context.gate-config.acks.v1"; Partitions = 3; Config = "retention.ms=259200000,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.live.loop.metrics"; Partitions = 8; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr,compression.type=lz4" },
    @{ Name = "traverse.cpa.ams.metadata.updates"; Partitions = 3; Config = "cleanup.policy=compact,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.cpa.context.parameter-set.v1"; Partitions = 3; Config = "cleanup.policy=compact,min.insync.replicas=$minIsr" },
    # PIPE-006: previously uncataloged — they existed only via broker auto-create
    # (24 h retention). traverse.cpa.audit-events is the governance transport (display-service /
    # cplm-api → audit-service); traverse.alarm.lifecycle-alerts carries the deadman + ACK-SLA
    # watchdog alerts consumed by notification-service (STR-05). Ensure-only:
    # audit/alert data is never wiped by a stack reset.
    @{ Name = "traverse.cpa.audit-events"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" },
    @{ Name = "traverse.alarm.lifecycle-alerts"; Partitions = 4; Config = "retention.ms=$retentionMs,segment.ms=$segmentMs,cleanup.policy=delete,min.insync.replicas=$minIsr" }
)

$legacyTopics = @(
    "raw-opc-events", "raw-opc-events-dlq", "current-opc-state", "opc-events", "opc-ack",
    "alarm-created", "alarm-updated", "alarm-cleared", "alarm-acknowledged",
    # Unprefixed names retired when topics moved to traverse.alarm.* / traverse.cpa.*
    "raw-alarms", "raw-alarms-dlq", "current-alarm-state", "operator-actions",
    "ack-writeback", "ack-results", "lifecycle-events", "root-cause-events",
    "loop-raw-data", "loop-kpis-5m", "kpi-alarm-rates", "kpi-bad-actors",
    "kpi-standing-snapshots", "kpi-health-scores",
    "alarm.events.raw", "alarm.state.delta", "alarm.state.active",
    "flink.state.alarm.delta", "flink.state.alarm.replay",
    "analysis.executions", "analysis.results", "system.state.drift.alerts",
    "live.metrics", "live.alarms", "live.alarm.metrics", "raw.telemetry.site1",
    "loop.samples.v1", "clpm.feature.short.v1", "clpm.feature.long.v1", "clpm.gate.results.v1",
    "live.loop.metrics", "ams.metadata.updates", "context.parameter-set.v1",
    "audit-events", "lifecycle-alerts",
    # Phase G retirement (2026-09-01): full traverse.* names whose jobs/producers
    # were retired — deleted on the next reset instead of recreated.
    "traverse.cpa.loop-raw-data", "traverse.cpa.loop-kpis-5m",
    "traverse.alarm.kpi-bad-actors", "traverse.alarm.kpi-health-scores",
    "traverse.alarm.state.active", "traverse.system.state.drift.alerts"
)

if (-not $Force) {
    Write-Host "This DELETES and recreates production Kafka topics (all messages lost)." -ForegroundColor Yellow
    $confirm = Read-Host "Type YES to continue"
    if ($confirm -ne "YES") { exit 0 }
}

if (-not (Test-AmsContainerRunning -Name "ams-kafka")) {
    Write-Host "ams-kafka is not running; waiting up to 120s..." -ForegroundColor Yellow
    Wait-AmsContainerHealthy -Name "ams-kafka" -TimeoutSeconds 120 | Out-Null
}

$existingTopics = @{}
$topicList = docker exec ams-kafka kafka-topics --bootstrap-server kafka:9092 --list 2>&1 | Out-String
foreach ($line in ($topicList -split "`n")) {
    $name = $line.Trim()
    if ($name) { $existingTopics[$name] = $true }
}

foreach ($legacy in $legacyTopics) {
    if (-not $existingTopics.ContainsKey($legacy)) { continue }
    Write-Host "[Kafka] Removing legacy topic $legacy..." -ForegroundColor DarkYellow
    Invoke-AmsKafkaExec -AllowFailure -Args @(
        "kafka-topics", "--bootstrap-server", "kafka:9092", "--delete", "--topic", $legacy
    ) | Out-Null
    $existingTopics.Remove($legacy) | Out-Null
}

function Test-KafkaTopicExists {
    param([string]$TopicName)
    $list = docker exec ams-kafka kafka-topics --bootstrap-server kafka:9092 --list 2>&1 | Out-String
    foreach ($line in ($list -split "`n")) {
        if ($line.Trim() -eq $TopicName) { return $true }
    }
    return $false
}

# Expand "k1=v1,k2=v2" into repeated ("--config","k1=v1","--config","k2=v2") args.
# Without this the broker defaults win (24 h retention, delete policy) no matter
# what the topic table above declares.
function Get-KafkaConfigArgs {
    param([string]$Config)
    $args = @()
    foreach ($kv in ($Config -split ",")) {
        $kv = $kv.Trim()
        if ($kv) { $args += @("--config", $kv) }
    }
    return $args
}

function New-KafkaTopic {
    param([hashtable]$Topic)
    Write-Host "[Kafka] Creating $($Topic.Name) partitions=$($Topic.Partitions) config=$($Topic.Config)..." -ForegroundColor Green
    Invoke-AmsKafkaExec -AllowFailure -Args (@(
        "kafka-topics", "--bootstrap-server", "kafka:9092", "--create",
        "--topic", $Topic.Name, "--partitions", "$($Topic.Partitions)", "--replication-factor", $rf
    ) + (Get-KafkaConfigArgs -Config $Topic.Config)) | Out-Null
}

# Verify the declared config was actually applied; the create call is -AllowFailure
# so this is the only place a silent failure becomes visible.
function Test-KafkaTopicConfig {
    param([hashtable]$Topic)
    $desc = docker exec ams-kafka kafka-configs --bootstrap-server kafka:9092 --describe --entity-type topics --entity-name $Topic.Name 2>&1 | Out-String
    $bad = @()
    foreach ($kv in ($Topic.Config -split ",")) {
        $kv = $kv.Trim()
        if (-not $kv) { continue }
        $key = ($kv -split "=")[0]
        # min.insync.replicas=1 / defaults may not be listed as dynamic overrides; only
        # flag keys that ARE listed but with a different value, or retention/cleanup
        # keys missing entirely (those we always set explicitly).
        $mustBePresent = $key -in @("retention.ms", "cleanup.policy")
        if ($desc -match [regex]::Escape($key) + "=([^,\s]+)") {
            if ($Matches[1] -ne ($kv -split "=", 2)[1]) { $bad += "$kv (actual: $key=$($Matches[1]))" }
        }
        elseif ($mustBePresent) { $bad += "$kv (not set - broker default in effect)" }
    }
    if ($bad.Count -gt 0) {
        Write-Host "[Kafka] WARNING: $($Topic.Name) config mismatch: $($bad -join '; ')" -ForegroundColor Red
        return $false
    }
    return $true
}

foreach ($t in $allowedTopics) {
    if (Test-KafkaTopicExists -TopicName $t.Name) {
        Write-Host "[Kafka] Deleting $($t.Name)..." -ForegroundColor Yellow
        Invoke-AmsKafkaExec -AllowFailure -Args @(
            "kafka-topics", "--bootstrap-server", "kafka:9092", "--delete", "--topic", $t.Name
        ) | Out-Null
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $deadline -and (Test-KafkaTopicExists -TopicName $t.Name)) {
            Start-Sleep -Seconds 2
        }
    }
    if (Test-KafkaTopicExists -TopicName $t.Name) {
        Write-Host "[Kafka] $($t.Name) still exists after delete; skipping create." -ForegroundColor DarkYellow
        continue
    }
    New-KafkaTopic -Topic $t
}

# ── Ensure-only tier (CPLM): create if missing, align config if present, never delete ──
foreach ($t in $ensureTopics) {
    if (Test-KafkaTopicExists -TopicName $t.Name) {
        Write-Host "[Kafka] Ensuring config on existing $($t.Name) (data preserved)..." -ForegroundColor Cyan
        Invoke-AmsKafkaExec -AllowFailure -Args @(
            "kafka-configs", "--bootstrap-server", "kafka:9092", "--alter",
            "--entity-type", "topics", "--entity-name", $t.Name,
            "--add-config", $t.Config
        ) | Out-Null
    }
    else {
        New-KafkaTopic -Topic $t
    }
}

# ── Verification pass — the create/alter calls above are -AllowFailure, so check ──
Write-Host ""
Write-Host "[Kafka] Verifying topic configs..." -ForegroundColor Cyan
$configFailures = 0
foreach ($t in ($allowedTopics + $ensureTopics)) {
    if (-not (Test-KafkaTopicExists -TopicName $t.Name)) {
        Write-Host "[Kafka] WARNING: $($t.Name) does not exist after create." -ForegroundColor Red
        $configFailures++
        continue
    }
    if (-not (Test-KafkaTopicConfig -Topic $t)) { $configFailures++ }
}

Write-Host ""
if ($configFailures -gt 0) {
    Write-Host "Topics ready with $configFailures config mismatch(es) - see warnings above." -ForegroundColor Yellow
    exit 1
}
Write-Host "Production topics ready (configs verified)." -ForegroundColor Cyan
