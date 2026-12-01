#!/usr/bin/env bash
# R-21 / CHG-249 SQL check, LAB ONLY: the HDPE seed (03-hdpe-hierarchy.sql) never re-creates a soft-deleted path and
# is idempotent. Everything runs in ONE transaction that ends in ROLLBACK, so the database is left as it was.
#
#   bash migration/sql/check-hdpe-seed.sh --fresh       # scratch database traverse_seedcheck: schema, seed, checks, dropped
#   bash migration/sql/check-hdpe-seed.sh --db traverse_assets    # the lab's own asset model, rolled back
#   options: --container NAME (default ams-postgres)  --user NAME (default ams_user, the lab superuser)
#
# Steps: seed; seed again (no new row); soft-delete one unit, and one area with its units; seed again; expect 0 live
# rows on those paths and an unchanged row count. --fresh also expects exactly 1 site / 8 areas / 26 units first.
# PASS = a NOTICE "PASS ..." and exit 0; any failed check RAISEs, psql stops (exit 3) and the transaction is lost.
# Refuses instrumental-postgres: never run it at the plant.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SEED="$here/03-hdpe-hierarchy.sql"
SCHEMA="$here/../schema/02-traverse_assets.sql"
PG="ams-postgres" PGU="ams_user" DB="" FRESH=0
while (( $# )); do
  case "$1" in
    --container) PG="${2:?}"; shift ;;
    --user) PGU="${2:?}"; shift ;;
    --db) DB="${2:?}"; shift ;;
    --fresh) FRESH=1 ;;
    -h|--help) sed -n '2,13p' "$0"; exit 0 ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
  shift
done
[[ "$PG" != instrumental-postgres ]] || { echo "refusing $PG: this check is for the lab only" >&2; exit 2; }
(( FRESH )) || [[ -n "$DB" ]] || { echo "pass --fresh or --db <database with the assets schema>" >&2; exit 2; }
psql_in() { MSYS_NO_PATHCONV=1 docker exec -i "$PG" psql -U "$PGU" -d "$1" -v ON_ERROR_STOP=1 -q; }

UNIT="hdpe/section_100/u1005_catalyst_dosage"
AREA="hdpe/section_800"
if (( FRESH )); then
  DB="traverse_seedcheck"
  # CREATE fails when the name exists, so the trap below only ever drops the database this run created
  echo "CREATE DATABASE $DB;" | psql_in postgres
  trap 'echo "DROP DATABASE IF EXISTS traverse_seedcheck;" | psql_in postgres' EXIT
  psql_in "$DB" < "$SCHEMA"
fi

{
  echo "BEGIN;"
  cat "$SEED"
  if (( FRESH )); then
    cat <<'SQL'
DO $$ BEGIN
  IF (SELECT count(*) FROM assets.assets WHERE asset_type = 1 AND NOT is_deleted) <> 1
     OR (SELECT count(*) FROM assets.assets WHERE asset_type = 2 AND NOT is_deleted) <> 8
     OR (SELECT count(*) FROM assets.assets WHERE asset_type = 3 AND NOT is_deleted) <> 26 THEN
    RAISE EXCEPTION 'FAIL: a fresh seed should give 1 site / 8 areas / 26 units';
  END IF;
END $$;
SQL
  fi
  echo "CREATE TEMP TABLE chk_total AS SELECT count(*) AS n FROM assets.assets;"
  cat "$SEED"
  cat <<SQL
DO \$\$ BEGIN
  IF (SELECT count(*) FROM assets.assets) <> (SELECT n FROM chk_total) THEN
    RAISE EXCEPTION 'FAIL: a second run of the seed added rows (not idempotent)';
  END IF;
  IF NOT EXISTS (SELECT 1 FROM assets.assets WHERE contextual_path = '$UNIT' AND NOT is_deleted)
     OR NOT EXISTS (SELECT 1 FROM assets.assets WHERE contextual_path = '$AREA' AND NOT is_deleted) THEN
    RAISE EXCEPTION 'precondition: $UNIT and $AREA must be live in this database - use --fresh';
  END IF;
END \$\$;
-- the plant's soft delete (asset-model sets is_deleted): one unit; one area with its units (units first)
UPDATE assets.assets SET is_deleted = TRUE, updated_at = now() WHERE contextual_path = '$UNIT' AND NOT is_deleted;
UPDATE assets.assets SET is_deleted = TRUE, updated_at = now() WHERE contextual_path LIKE '$AREA/%' AND asset_type = 3 AND NOT is_deleted;
UPDATE assets.assets SET is_deleted = TRUE, updated_at = now() WHERE contextual_path = '$AREA' AND NOT is_deleted;
UPDATE chk_total SET n = (SELECT count(*) FROM assets.assets);
SQL
  cat "$SEED"
  cat <<SQL
DO \$\$
DECLARE u int; a int; au int; added int;
BEGIN
  SELECT count(*) INTO u FROM assets.assets WHERE contextual_path = '$UNIT' AND NOT is_deleted;
  SELECT count(*) INTO a FROM assets.assets WHERE contextual_path = '$AREA' AND NOT is_deleted;
  SELECT count(*) INTO au FROM assets.assets WHERE contextual_path LIKE '$AREA/%' AND asset_type = 3 AND NOT is_deleted;
  SELECT count(*) - (SELECT n FROM chk_total) INTO added FROM assets.assets;
  IF u <> 0 OR a <> 0 OR au <> 0 OR added <> 0 THEN
    RAISE EXCEPTION 'FAIL: after the re-seed: live unit rows %, live area rows %, live units under the area %, rows added %', u, a, au, added;
  END IF;
  RAISE NOTICE 'PASS: soft-deleted unit / area / units stay deleted after the re-seed; no row added; seed idempotent';
END \$\$;
ROLLBACK;
SQL
} | psql_in "$DB"
echo "check-hdpe-seed: PASS on $PG/$DB (rolled back)"
