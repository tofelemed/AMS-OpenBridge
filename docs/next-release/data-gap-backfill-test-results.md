# Data-gap backfill: lab drill results

Results of the lab drills D0-D9 in `data-gap-backfill-lab-drill.md` (proposed release v2.11.0, CHG-228..CHG-237).
`scripts/otsim/run-backfill-drill.ps1` appends one row per drill run: PASS only when every drill check and the four common
checks passed (nothing historical on the live topic, Short and Response jobs unaffected, no second live row, the backfill
counters on `/health`) and free disk space is above 10 GB.

| Drill | Start (UTC) | End (UTC) | Result | Evidence | Failure detail |
|---|---|---|---|---|---|
