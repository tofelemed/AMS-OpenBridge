#!/usr/bin/env bash
# CHG-229 - add the `quality` measurement (TEXT, GOOD/UNCERTAIN/BAD/UNKNOWN) to the IoTDB device template cpm_raw.
#
# Why: the historian writer (RawLoopIotDbConsumer) now writes quality as a sixth measurement beside pv/sp/op/vp/mode,
# so a backfill can tell a good sample from a bad one. A plant whose cpm_raw template was created before this
# release has only five measurements; this adds the sixth. A fresh install gets it from infra/docker/iotdb-layout-v2.sh.
#
# Idempotent: SHOW NODES IN DEVICE TEMPLATE cpm_raw is read first; nothing is changed when quality is already there.
# IoTDB keeps running. Existing devices pick the new measurement up from the template.
# Run it BEFORE deploying the ams-api that writes quality (a writer sending an unknown measurement would extend
# the template itself, with whatever type auto-create guesses).
#
# NOTE: the ALTER syntax below is written for IoTDB 1.3 but is not yet confirmed on the lab IoTDB - check it with
# --dry-run and one run on the lab first (needs the owner's approval).
#
# Credentials: IOTDB_PASSWORD from migration/.env (or the environment), passed to the container as an environment
# variable, never on the docker exec command line.
#
# usage: migration/iotdb-add-quality.sh [--dry-run] [--template NAME] [--container NAME] [--user NAME]
set -euo pipefail
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

usage() {
  cat <<EOF
usage: $0 [options]
  --dry-run          print what would be done, change nothing
  --template NAME    device template to extend (default: cpm_raw)
  --container NAME   IoTDB container (default: IOTDB_CONTAINER from migration/.env, else ams-iotdb)
  --user NAME        IoTDB user (default: IOTDB_USER, else root)
EOF
}

DRY=0 TEMPLATE="cpm_raw" ARG_CONTAINER="" ARG_USER=""
while (( $# )); do
  case "$1" in
    --dry-run) DRY=1 ;;
    --template) TEMPLATE="${2:?--template needs a name}"; shift ;;
    --container) ARG_CONTAINER="${2:?--container needs a name}"; shift ;;
    --user) ARG_USER="${2:?--user needs a name}"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage; die "unknown arg: $1" ;;
  esac
  shift
done
[[ "$TEMPLATE" =~ ^[A-Za-z0-9_]+$ ]] || die "--template '$TEMPLATE' is not a plain name"

PRE_PW="${IOTDB_PASSWORD:-}"
if [[ -f "${MIGRATION_ENV:-$MIGRATION_ROOT/.env}" ]]; then load_env; fi
[[ -n "$PRE_PW" ]] && IOTDB_PASSWORD="$PRE_PW"
IOT_C="${ARG_CONTAINER:-${IOTDB_CONTAINER:-ams-iotdb}}"
IOT_U="${ARG_USER:-${IOTDB_USER:-root}}"
[[ "$IOT_U" =~ ^[A-Za-z0-9_]+$ ]] || die "IoTDB user '$IOT_U' is not a plain name"
IOTDB_PW="${IOTDB_PASSWORD:-${IOTDB_PASS:-}}"
require_not_change_me IOTDB_PASSWORD "$IOTDB_PW"
export IOTDB_PW IOT_U
require_container "$IOT_C"

ALTER_SQL="ALTER DEVICE TEMPLATE ${TEMPLATE} ADD (quality TEXT encoding=DICTIONARY compressor=ZSTD)"

iot() { MSYS_NO_PATHCONV=1 docker exec -i -e IOTDB_PW -e IOT_U "$IOT_C" bash -c "$1"; }
CLI='/iotdb/sbin/start-cli.sh -h 127.0.0.1 -p 6667 -u "$IOT_U" -pw "$IOTDB_PW" -disableISO8601'

info "container=$IOT_C user=$IOT_U template=$TEMPLATE dry-run=$DRY"
info "will: read the template's measurements, and if quality is missing run: $ALTER_SQL"

shown=$(iot "$CLI -e 'show nodes in device template ${TEMPLATE}' 2>&1") || true
if ! grep -qw "pv" <<<"$shown"; then
  die "template $TEMPLATE not found or unreadable (is the layout v2 in place?): $(head -c 300 <<<"$shown")"
fi
if grep -qw "quality" <<<"$shown"; then
  ok "template $TEMPLATE already has quality - nothing to do"
  exit 0
fi
if (( DRY )); then
  info "dry-run: would run: $ALTER_SQL"
  exit 0
fi

reply=$(iot "$CLI -e '$ALTER_SQL' 2>&1") || true
msg=$(grep -E '^Msg:' <<<"$reply" | head -1 || true)
if grep -q 'executed successfully' <<<"$msg"; then
  ok "quality added to $TEMPLATE"
else
  fail "FAILED: ALTER was rejected: ${msg:-no reply} - the 1.3 syntax may differ; nothing was changed"
  fail "IoTDB reply: $(head -c 400 <<<"$reply")"
  exit 1
fi
shown=$(iot "$CLI -e 'show nodes in device template ${TEMPLATE}' 2>&1") || true
grep -qw "quality" <<<"$shown" || die "quality is still missing from $TEMPLATE after the ALTER"
ok "verified: $TEMPLATE now lists quality"
