<#
.SYNOPSIS
  LAB ONLY - switch the CPLM engine jobs to the loop-types jar (one run, owner-started).
.DESCRIPTION
  Order (release notes, plant step table 5 / 5b / H2):
    1. Copy the new jar into the job manager (old jar kept as *.pre-looptypes.jar).
    2. Short, Long, Fusion : stop WITH a savepoint, start from it (scripts/flink-upgrade-job.ps1).
       Long takes 15-45 min to run again on the lab (full savepoint restore) - expected.
    3. Response, Instrument Context : cancel and start FRESH (new state / new operators).
    4. cplm-api: republish-bindings, then reseed-engine (after every fresh Instrument Context start).
    5. Print the job list.
  The job supervisor must stay stopped (owner rule); the script refuses to run if it is up.
  Arguments mirror scripts/ensure_flink_jobs.py with the lab supervisor's settings
  (KAFKA_BROKERS=kafka:9092, PLANT_TIME_ZONE=+04:00, PLANT_DAY_START=00:00, boundary kinds 12h,24h).
.PARAMETER Jar
  Host path of the built jar (scripts/build-flink-jar.ps1 output).
.EXAMPLE
  .\scripts\sim\looptypes\lab-engine-switch.ps1 -Jar D:\HMI_Project_Usama\AMS-open-looptypes\src\flink\target\ams-flink-1.0-SNAPSHOT.jar
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Jar,
    [string] $JobManager = 'ams-flink-jobmanager',
    [string] $Gateway = 'http://127.0.0.1:8081',
    [switch] $SkipApiSteps
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Resolve-Path (Join-Path $here '..\..\..')
$upgrade = Join-Path $root 'scripts\flink-upgrade-job.ps1'
$jarIn = '/opt/flink/usrlib/ams-flink-1.0-SNAPSHOT.jar'
$env:MSYS_NO_PATHCONV = '1'

# The Flink CLI prints JVM warnings on stderr; under 'Stop' Windows PowerShell 5.1 turns those into a terminating
# NativeCommandError, so read stderr as plain text here and judge the outcome by the exit code / output instead.
function Invoke-Flink([string[]] $FlinkArgs) {
    $ErrorActionPreference = 'Continue'
    & docker exec $JobManager /opt/flink/bin/flink @FlinkArgs 2>&1 | ForEach-Object { "$_" }
}

$common = @('--bootstrap.servers', 'kafka:9092',
    '--input-topic', 'traverse.cpa.loop.samples.v1',
    '--short-feature-topic', 'traverse.cpa.clpm.feature.short.v1',
    '--long-feature-topic', 'traverse.cpa.clpm.feature.long.v1',
    '--output-topic', 'traverse.cpa.clpm.gate.results.v1',
    '--consumer-group-id', 'traverse-cpa-flink-cplm')
$clock = @('--plant-time-zone', '+04:00', '--plant-day-start', '00:00', '--evidence-boundary-kinds', '12h,24h')

$savepointJobs = @(
    @{ Name = 'AMS - CPLM Short Feature Engine'; Class = 'com.ams.flink.cplm.CplmShortFeatureStreamJob'
       Args = $common + @('--job-name', 'AMS - CPLM Short Feature Engine') },
    @{ Name = 'AMS - CPLM Long Diagnostics Engine'; Class = 'com.ams.flink.cplm.CplmLongDiagnosticsStreamJob'
       Args = $common + $clock + @('--job-name', 'AMS - CPLM Long Diagnostics Engine', '--window-hours', '24') },
    @{ Name = 'AMS - CPLM Gate Fusion Engine'; Class = 'com.ams.flink.cplm.CplmGateFusionStreamJob'
       Args = $common + $clock + @('--job-name', 'AMS - CPLM Gate Fusion Engine') }
)
$freshJobs = @(
    @{ Name = 'AMS - CPLM Instrument Context Engine'; Class = 'com.ams.flink.cplm.health.CplmInstrumentContextJob'
       Args = $common + @('--health-topic', 'traverse.cpa.instrument.health.v1',
                          '--context-topic', 'traverse.cpa.context.instrument-health.v1') },
    @{ Name = 'AMS - CPLM Response Engine'; Class = 'com.ams.flink.cplm.response.CplmResponseAnalysisJob'
       Args = $common + @('--response-topic', 'traverse.cpa.clpm.response.results.v1',
                          '--evidence-topic', 'traverse.cpa.clpm.gate.evidence.v1') }
)

# ── 0. Pre-checks ────────────────────────────────────────────────────────────
if (-not (Test-Path $Jar)) { throw "Jar not found: $Jar" }
if (& docker ps --filter 'name=ams-flink-job-supervisor' --format '{{.Names}}') {
    throw 'The job supervisor is running. It must stay stopped for this switch (it would resubmit stateless copies).'
}
$listing = Invoke-Flink @('list')
if (($listing -join "`n") -match 'leader election') { throw 'Flink is in a leader election. Wait, or restart the job manager, then run again.' }
foreach ($j in $savepointJobs + $freshJobs) {
    $n = @($listing | Select-String -SimpleMatch $j.Name | Select-String -SimpleMatch '(RUNNING)').Count
    if ($n -gt 1) { throw "$n RUNNING copies of '$($j.Name)' - cancel the duplicates first." }
}

# ── 1. New jar into the job manager ─────────────────────────────────────────
Write-Host '== 1. Jar ==' -ForegroundColor Cyan
& docker exec -u root $JobManager cp -n $jarIn '/opt/flink/usrlib/ams-flink-1.0-SNAPSHOT.pre-looptypes.jar'
& docker cp $Jar "${JobManager}:$jarIn"
if ($LASTEXITCODE -ne 0) { throw 'docker cp failed' }
& docker exec $JobManager sh -c "unzip -p $jarIn git.properties 2>/dev/null || echo 'git.properties: not found'"

# ── 2. Savepoint jobs ───────────────────────────────────────────────────────
foreach ($j in $savepointJobs) {
    Write-Host "== 2. Savepoint switch: $($j.Name) ==" -ForegroundColor Cyan
    & $upgrade -JobName $j.Name -EntryClass $j.Class -JobArgs $j.Args -JobManagerContainer $JobManager -SkipSupervisorPause
}

# ── 3. Fresh jobs ───────────────────────────────────────────────────────────
foreach ($j in $freshJobs) {
    Write-Host "== 3. Fresh start: $($j.Name) ==" -ForegroundColor Cyan
    $line = Invoke-Flink @('list') | Select-String -SimpleMatch $j.Name |
        Where-Object { $_ -match '\((RUNNING|RESTARTING|CREATED)\)' } | Select-Object -First 1
    if ($line) {
        $jobId = ([regex]'([0-9a-f]{32})').Match($line.Line).Value
        Write-Host "  cancelling $jobId"
        Invoke-Flink @('cancel', $jobId) | ForEach-Object { Write-Host "    $_" }
        Start-Sleep -Seconds 5
    }
    $out = Invoke-Flink (@('run', '-d', '-c', $j.Class, $jarIn) + $j.Args)
    $out | ForEach-Object { Write-Host "    $_" }
    if (($out -join "`n") -notmatch 'Job has been submitted') { throw "Fresh submit failed for '$($j.Name)'" }
}

# ── 4. cplm-api follow-ups ──────────────────────────────────────────────────
if (-not $SkipApiSteps) {
    Write-Host '== 4. republish-bindings, reseed-engine ==' -ForegroundColor Cyan
    Start-Sleep -Seconds 20
    $py = @"
import sys; sys.path.insert(0, r'$here')
from lt_common import Api
a = Api(); a.login()
for p in ('/api/v1/cpm/instruments/republish-bindings', '/api/v1/cpm/instruments/reseed-engine'):
    st, b = a.call('POST', p, {})
    print(p, st, str(b)[:300])
"@
    $py | python -I -
}

# ── 5. Result ───────────────────────────────────────────────────────────────
Write-Host '== 5. Jobs ==' -ForegroundColor Cyan
Invoke-Flink @('list') | Select-String 'CPLM'
Write-Host 'Done. Long may need 15-45 min before its first checkpoint; watch http://127.0.0.1:8082.' -ForegroundColor Green
