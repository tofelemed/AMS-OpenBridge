#!/usr/bin/env bash
# Phase 8 — validate DBs/seed; topics/jobs if those phases ran.
# Exit 1 on FAIL so deploy does not report success.
# Does not require Kafka sample rate (ingestion phase 2 not built yet).
set -euo pipefail
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
load_env

FAILS=0
hit() { fail "$1"; FAILS=$((FAILS + 1)); }
# at_least_one <count> <label>: ok and status 0 when the count is a whole number >= 1
at_least_one() { [[ "$1" =~ ^[0-9]+$ ]] && (( $1 >= 1 )) && ok "$2=$1"; }
# expect_exact <ENV_NAME> <count> <label>: exact count, enforced only when migration/.env sets ENV_NAME
expect_exact() {
  local want="${!1:-}"
  [[ -z "$want" ]] && return 0
  if [[ ! "$want" =~ ^[0-9]+$ ]]; then
    hit "$1='$want' in migration/.env is not a whole number"
  elif [[ "$2" == "$want" ]]; then
    ok "$3=$2 ($1)"
  else
    hit "expected $want $3 ($1 in migration/.env), got ${2:-0}"
  fi
}

require_kafka="${REQUIRE_KAFKA:-0}"
require_flink="${REQUIRE_FLINK:-0}"
for arg in "$@"; do
  case "$arg" in
    --require-kafka) require_kafka=1 ;;
    --require-flink) require_flink=1 ;;
    -h|--help)
      echo "usage: $0 [--require-kafka] [--require-flink]"
      exit 0
      ;;
    *) die "unknown arg: $arg" ;;
  esac
done

info "validate on postgres=$POSTGRES_CONTAINER kafka=$KAFKA_CONTAINER"

if ! container_running "$POSTGRES_CONTAINER"; then
  hit "$POSTGRES_CONTAINER is not running (Instrumental Postgres must stay up)"
else
  docker exec "$POSTGRES_CONTAINER" pg_isready -U "$POSTGRES_USER" >/dev/null \
    && ok "Instrumental Postgres is accepting connections" \
    || hit "$POSTGRES_CONTAINER pg_isready failed"
fi

if (( FAILS == 0 )); then
  for d in "${TRAVERSE_DBS[@]}"; do
    if db_exists "$d"; then
      ok "database $d exists"
    else
      hit "database $d missing"
    fi
  done

  table_exists traverse_auth public roles \
    && ok "traverse_auth.roles" || hit "traverse_auth.roles missing"
  table_exists traverse_assets assets assets \
    && ok "assets.assets" || hit "assets.assets missing"
  table_exists traverse_cplm cpm loop_registry \
    && ok "cpm.loop_registry" || hit "cpm.loop_registry missing"
  table_exists traverse_ingestion ingestion data_source_configs \
    && ok "ingestion.data_source_configs" || hit "ingestion.data_source_configs missing"

  if table_exists traverse_assets assets assets; then
    # R-21 / CHG-249 (v2.10.2): the plant edits its model through asset-model (areas / units added and soft-deleted),
    # so the structure is checked, not the seed's numbers. Exact counts only when migration/.env sets EXPECT_AREAS /
    # EXPECT_UNITS. Live rows only (NOT is_deleted) throughout.
    sites="$(psql_scalar traverse_assets "SELECT COUNT(*) FROM assets.assets WHERE contextual_path = 'hdpe' AND NOT is_deleted")"
    areas="$(psql_scalar traverse_assets "SELECT COUNT(*) FROM assets.assets WHERE asset_type = 2 AND NOT is_deleted")"
    units="$(psql_scalar traverse_assets "SELECT COUNT(*) FROM assets.assets WHERE asset_type = 3 AND NOT is_deleted")"
    # a live area / unit whose parent is missing or soft-deleted
    orphans="$(psql_scalar traverse_assets "SELECT COUNT(*) FROM assets.assets c LEFT JOIN assets.assets p ON p.id = c.parent_id WHERE NOT c.is_deleted AND c.asset_type IN (2, 3) AND (p.id IS NULL OR p.is_deleted)")"
    # a live site / area / unit that shares its path with a soft-deleted row: the R-21 re-seed left such twins
    twins="$(psql_scalar traverse_assets "SELECT DISTINCT a.contextual_path FROM assets.assets a WHERE NOT a.is_deleted AND a.asset_type IN (1, 2, 3) AND EXISTS (SELECT 1 FROM assets.assets d WHERE d.contextual_path = a.contextual_path AND d.is_deleted) ORDER BY 1")"
    [[ "$sites" == 1 ]] && ok "HDPE site row present (live)" || hit "expected 1 live HDPE site, got ${sites:-0}"
    at_least_one "$areas" "live areas" || hit "expected at least 1 live area, got ${areas:-0}"
    at_least_one "$units" "live units" || hit "expected at least 1 live unit, got ${units:-0}"
    [[ "$orphans" == 0 ]] && ok "no orphaned areas / units" \
      || hit "${orphans:-?} live area(s) / unit(s) under a missing or deleted parent"
    expect_exact EXPECT_AREAS "$areas" "live areas"
    expect_exact EXPECT_UNITS "$units" "live units"
    if [[ -n "$twins" ]]; then
      n_twins="$(grep -c . <<<"$twins")"
      warn "$n_twins live site/area/unit path(s) also have a soft-deleted row (re-seed twins?): $(head -5 <<<"$twins" | paste -sd, -)$( (( n_twins > 5 )) && echo ', ...')"
      warn "  if they were not re-created on purpose, delete them through asset-model (units before areas); see prod_decision.md"
    fi
  fi

  if table_exists traverse_auth public roles; then
    roles="$(psql_scalar traverse_auth "SELECT COUNT(*) FROM roles")"
    perms="$(psql_scalar traverse_auth "SELECT COUNT(*) FROM permissions")"
    roles="${roles:-0}"
    perms="${perms:-0}"
    (( roles >= 4 )) && ok "roles=$roles" || hit "expected >=4 roles, got ${roles}"
    (( perms >= 28 )) && ok "permissions=$perms" || hit "expected >=28 permission keys, got ${perms}"
  fi
fi

if container_running "$KAFKA_CONTAINER"; then
  ok "$KAFKA_CONTAINER is running"
  if list="$(kafka_topics --list 2>/dev/null)"; then
    while IFS= read -r raw || [[ -n "$raw" ]]; do
      line="${raw%%$'\r'}"
      [[ -z "$line" || "$line" == \#* ]] && continue
      IFS=$'\t' read -r topic _ <<<"$line"
      [[ -n "$topic" ]] || continue
      if grep -qxF "$topic" <<<"$list"; then
        ok "topic $topic"
      else
        if (( require_kafka == 1 )); then
          hit "topic $topic missing"
        else
          warn "topic $topic not created yet (Phase 6; pass --require-kafka after 04)"
        fi
      fi
    done <"$MIGRATION_ROOT/kafka/topics.txt"
  else
    warn "could not list Kafka topics"
  fi
else
  if (( require_kafka == 1 )); then
    hit "$KAFKA_CONTAINER is not running"
  else
    warn "$KAFKA_CONTAINER is not running"
  fi
fi

if container_running "$FLINK_JOBMANAGER_CONTAINER"; then
  # v2.5 (pre-prod gap G4): the three new engines are required too - a validate that
  # checked only the four pre-v2.5 jobs read green with Condition / Instrument Context /
  # Response missing. Keep this list equal to 04b-submit-flink-jobs.sh and flink/JOBS.md.
  for name in \
    "AMS - CPLM Short Feature Engine" \
    "AMS - CPLM Long Diagnostics Engine" \
    "AMS - Loop Live RBE Engine" \
    "AMS - CPLM Condition Engine" \
    "AMS - CPLM Instrument Context Engine" \
    "AMS - CPLM Response Engine" \
    "AMS - CPLM Gate Fusion Engine"
  do
    if docker exec "$FLINK_JOBMANAGER_CONTAINER" \
         /opt/flink/bin/flink list -m "localhost:${FLINK_JOBMANAGER_PORT}" 2>/dev/null \
         | grep -F "$name" | grep -qE '\((CREATED|INITIALIZING|RUNNING|RESTARTING|RECONCILING)\)'; then
      # v2.5 (lab 2026-09-25, V2.5-DEPLOY trap 10): a job stuck in a restart loop is present but not working
      if docker exec "$FLINK_JOBMANAGER_CONTAINER" \
           /opt/flink/bin/flink list -m "localhost:${FLINK_JOBMANAGER_PORT}" 2>/dev/null \
           | grep -F "$name" | grep -qE '\(RESTARTING\)'; then
        warn "Flink job '$name' is RESTARTING - read its Exceptions tab; if it names FLINK-25920, cancel it and re-run 04b"
      else
        ok "Flink job '$name'"
      fi
    else
      if (( require_flink == 1 )); then
        hit "Flink job '$name' not RUNNING"
      else
        warn "Flink job '$name' not present (Phase 7; pass --require-flink after 04b)"
      fi
    fi
  done
else
  if (( require_flink == 1 )); then
    hit "$FLINK_JOBMANAGER_CONTAINER is not running"
  else
    warn "$FLINK_JOBMANAGER_CONTAINER not up"
  fi
fi

if (( FAILS > 0 )); then
  fail "$FAILS check(s) failed"
  exit 1
fi
ok "05-validate passed"
exit 0
