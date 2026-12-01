# Seed SQL (Phase 4) — applied by `03-seed.sh`

| File | Target DB | Status |
|---|---|---|
| `03-hdpe-hierarchy.sql` | `traverse_assets` | **Present.** Site `hdpe`, 8 areas, 25 units, `instrumental-pro` aliases. No devices/measurements. No houston/dallas. |
| `03-auth-rbac.sql` | `traverse_auth` | **Present.** Four system roles, full permission catalog (alarm + CPM + HMI + ingestion), role matrix. Admin user is inserted by `03-seed.sh` from `BOOTSTRAP_ADMIN_*`. |

Apply after `02-apply-schemas.sh`. Re-runnable (`ON CONFLICT DO NOTHING`). Do not put loop registry rows here unless a site-specific file is named explicitly.

## HDPE seed and soft deletes (R-21 / CHG-249, v2.10.2)

- The unique path index on `assets.assets` covers live rows only (`WHERE NOT is_deleted`), so `ON CONFLICT DO NOTHING`
  never fired for a path the plant had soft-deleted through asset-model: every deploy that ran 03 created a new live copy.
- Now every `assets.assets` INSERT in `03-hdpe-hierarchy.sql` has `WHERE NOT EXISTS (... contextual_path = <path>)`
  with no `is_deleted` filter: a path that exists in any state is never inserted again.
- `03-seed.sh` applies the file only while `traverse_assets` has no `hdpe` row at all, deleted rows included. To apply
  it anyway (for example, a fresh install whose site row was made by hand), run `HDPE_SEED_FORCE=yes bash migration/03-seed.sh`.
- `05-validate.sh` checks the structure: 1 live `hdpe` site, at least 1 live area and 1 live unit, and no orphans.
  It warns about live rows that share their path with a soft-deleted row. Exact counts are checked only when
  `migration/.env` sets `EXPECT_AREAS` and `EXPECT_UNITS`.

**SQL check, lab only** (`check-hdpe-seed.sh`): seed, seed again, soft-delete one unit and one area with its units,
seed again. It expects no live rows on those paths and no new rows. It runs in one transaction that ends in ROLLBACK,
and it refuses `instrumental-postgres`.

```bash
bash migration/sql/check-hdpe-seed.sh --fresh                 # scratch DB traverse_seedcheck (created, checked, dropped)
bash migration/sql/check-hdpe-seed.sh --db traverse_assets    # the lab's asset model, rolled back
#   --container ams-postgres --user ams_user are the defaults (lab compose). PASS = "check-hdpe-seed: PASS", exit 0.
```
