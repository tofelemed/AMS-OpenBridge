<#
.SYNOPSIS
  CHG-237 (task 6.1c) - runs the data-gap backfill lab drills D0-D11 (LAB ONLY, never shipped).

.DESCRIPTION
  Thin wrapper over scripts/otsim/drill/run_drill.py; every argument is passed through unchanged.
  The OT twin (scripts/otsim/ot_twin.py run ...) must already be running in another window.
  Each drill appends one row to docs/next-release/data-gap-backfill-test-results.md (not with --dry-run).

.EXAMPLE
  .\scripts\otsim\run-backfill-drill.ps1 --drill D9 --dry-run
  .\scripts\otsim\run-backfill-drill.ps1 --drill D2 --loops-csv C:\lab\loops.csv --fcs-csv C:\lab\fcs.csv
  .\scripts\otsim\run-backfill-drill.ps1 --drill all --loops-csv C:\lab\loops.csv --downtime 2026-11-26T00:00:00Z 2026-11-28T00:00:00Z
#>
$ErrorActionPreference = 'Stop'
$python = if (Get-Command python -ErrorAction SilentlyContinue) { 'python' } else { 'py' }
& $python (Join-Path $PSScriptRoot 'drill\run_drill.py') @args
exit $LASTEXITCODE
