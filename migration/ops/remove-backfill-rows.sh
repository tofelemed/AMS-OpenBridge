#!/usr/bin/env bash
# DEF-1 clean-up (v2.10.2, owner decision Q4 of 1 Dec 2026): delete EXACTLY the historian rows that one backfill run
# published for one loop, by their timestamps, from the loop's raw device <LOOP_ROOT_PREFIX>.<LOOP>
# (Marun: root.hdpe.cpm.TIC30206, 548 rows in 30 Nov 00:00-01:00Z).
#
# Input: the backfill topic captured with kafka-console-consumer (print.timestamp + print.key), one record per line:
#     CreateTime:<ms><TAB><key><TAB><json>    json: loop_id, event_ts_ms, backfill_id, historical (true)
#   Marun: ~/backups/def1/backfill-topic-all.txt (captured 1 Dec).
#
# Why it is safe: the v2.10.1 publisher wrote a sample only where the historian held no row at the same millisecond,
# and every backfilled row carries a quality cell, while the live rows of that hour (written before the v2.10.1
# ams-api, 1 Dec 05:50Z) have none. Every target timestamp is read first: one row WITHOUT quality (= live data)
# refuses the whole run. A timestamp with no row at all (already deleted) is skipped, so a re-run is safe.
# Limit: after 1 Dec 05:50Z live rows carry quality too; there only the topic dump separates them.
#
# Modes: --dry-run (the default) only reads: count(pv) / count(quality) per affected hour, the per-timestamp check,
#        the number of DELETE statements and the first 3. --apply also deletes; it needs ALLOW_HISTORIAN_DELETE=yes
#        and then re-counts every hour: count(pv) and count(quality) must fall by exactly the rows deleted.
#
# IoTDB 1.3.2 DELETE: `DELETE FROM <path>[, <path>]* [WHERE <time filter>]`. The filter may hold only `time`
#   compared with a constant (<, <=, >, >=, =), alone or two joined by AND: no OR, no IN, no value filter. The
#   path may end in * (one level) or ** (any depth); epoch-ms numbers are accepted. Sent here, per timestamp T:
#       delete from <prefix>.<LOOP>.* where time >= T and time < T+1
#   = the single millisecond T, the same rows as `time = T`. This AND form is the one scripts/otsim/seed_otsim.py
#   runs on the lab IoTDB 1.3.2; `time = T` is accepted by the 1.x parser too but was not run here.
#   A batch goes as one -e argument with ';' between statements (the CLI splits -e on ';'). Every statement must
#   answer "executed successfully" or the run stops; --batch 1 sends one statement per CLI call.
#
# Credentials: IOTDB_PASSWORD from migration/.env (an exported one wins) reaches the container as an environment
# variable, never on a command line, and is never printed. LOOP_ROOT_PREFIX comes from migration/.env.
#
# usage: migration/ops/remove-backfill-rows.sh --backfill-id <uuid> --loop <LOOP> [--file PATH] [--expect N]
#          [--dry-run | --apply] [--batch N] [--container NAME] [--user NAME]
set -euo pipefail
# shellcheck source=../lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib.sh"

usage() {
  cat <<EOF
usage: $0 --backfill-id <uuid> --loop <LOOP> [options]
  --file PATH        topic dump (default: ~/backups/def1/backfill-topic-all.txt)
  --expect N         refuse unless the dump yields exactly N timestamps (Marun TIC30206: 548)
  --dry-run          read only (default)
  --apply            delete; needs ALLOW_HISTORIAN_DELETE=yes
  --batch N          DELETE statements per CLI call (default 50; 1 = one per call)
  --container NAME   IoTDB container (default: IOTDB_CONTAINER, else ams-iotdb)
  --user NAME        IoTDB user (default: IOTDB_USER, else root)
EOF
}

FILE="$HOME/backups/def1/backfill-topic-all.txt" BF="" LOOP="" EXPECT="" APPLY=0 BATCH=50 ARG_C="" ARG_U=""
while (( $# )); do
  case "$1" in
    --file) FILE="${2:?--file needs a path}"; shift ;;
    --backfill-id) BF="${2:?--backfill-id needs a uuid}"; shift ;;
    --loop) LOOP="${2:?--loop needs a loop id}"; shift ;;
    --expect) EXPECT="${2:?--expect needs a number}"; shift ;;
    --dry-run) APPLY=0 ;;
    --apply) APPLY=1 ;;
    --batch) BATCH="${2:?--batch needs a number}"; shift ;;
    --container) ARG_C="${2:?--container needs a name}"; shift ;;
    --user) ARG_U="${2:?--user needs a name}"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage; die "unknown arg: $1" ;;
  esac
  shift
done
[[ "$BF" =~ ^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$ ]] || die "--backfill-id must be the run's uuid"
[[ "$LOOP" =~ ^[A-Za-z][A-Za-z0-9_]*$ ]] || die "--loop '$LOOP' is not a plain loop id"
[[ -z "$EXPECT" || "$EXPECT" =~ ^[0-9]+$ ]] || die "--expect must be a whole number"
[[ "$BATCH" =~ ^[0-9]+$ ]] && (( BATCH >= 1 && BATCH <= 200 )) || die "--batch must be 1 to 200"
[[ -f "$FILE" ]] || die "topic dump not found: $FILE"
if (( APPLY )) && [[ "${ALLOW_HISTORIAN_DELETE:-}" != yes ]]; then
  die "--apply deletes historian rows: set ALLOW_HISTORIAN_DELETE=yes (owner decision Q4) and run it again"
fi

PRE_PW="${IOTDB_PASSWORD:-}"
if [[ -f "${MIGRATION_ENV:-$MIGRATION_ROOT/.env}" ]]; then load_env; fi
[[ -n "$PRE_PW" ]] && IOTDB_PASSWORD="$PRE_PW"
PREFIX="${LOOP_ROOT_PREFIX:-}"
[[ -n "$PREFIX" ]] || die "LOOP_ROOT_PREFIX is not set in migration/.env (Marun: root.hdpe.cpm)"
[[ "$PREFIX" == root.* ]] || PREFIX="root.$PREFIX"
[[ "$PREFIX" =~ ^root(\.[A-Za-z0-9_]+)+$ ]] || die "LOOP_ROOT_PREFIX '$PREFIX' is not an IoTDB path"
DEV="$PREFIX.$LOOP"
IOT_C="${ARG_C:-${IOTDB_CONTAINER:-ams-iotdb}}"
IOT_U="${ARG_U:-${IOTDB_USER:-root}}"
[[ "$IOT_U" =~ ^[A-Za-z0-9_]+$ ]] || die "IoTDB user '$IOT_U' is not a plain name"
IOTDB_PW="${IOTDB_PASSWORD:-${IOTDB_PASS:-}}"
require_not_change_me IOTDB_PASSWORD "$IOTDB_PW"
export IOTDB_PW IOT_U
PY="${PYTHON:-python3}"
command -v "$PY" >/dev/null || die "$PY not found (set PYTHON=...)"

WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT

# --- 1. the timestamps, from the dump -------------------------------------------------------------------
"$PY" -I - "$FILE" "$BF" "$LOOP" >"$WORK/ts" 2>"$WORK/summary" <<'PY' || die "could not read the dump: $(cat "$WORK/summary")"
import json, sys
path, bf, loop = sys.argv[1], sys.argv[2].lower(), sys.argv[3]
lines = matched = bad = 0
seen = set()
with open(path, encoding="utf-8", errors="replace") as fh:
    for line in fh:
        lines += 1
        i = line.find("{")
        if i < 0:
            continue
        try:
            d = json.loads(line[i:])
        except ValueError:
            continue
        if not isinstance(d, dict) or str(d.get("backfill_id", "")).lower() != bf or d.get("loop_id") != loop:
            continue
        if d.get("historical") not in (True, "true"):
            continue
        t = d.get("event_ts_ms")
        if isinstance(t, bool) or not isinstance(t, int) or t <= 0:
            bad += 1
            continue
        matched += 1
        seen.add(t)
for t in sorted(seen):
    print(t)
print(lines, matched, len(seen), bad, file=sys.stderr)
PY
# tr -d '\r': a Windows python (the stub run on the build PC) ends its lines with CRLF
read -r n_lines n_matched n_ts n_bad < <(tr -d '\r' <"$WORK/summary")
[[ "$n_bad" =~ ^[0-9]+$ && "$n_ts" =~ ^[0-9]+$ ]] || die "could not read the dump summary: $(head -c 200 "$WORK/summary")"
info "dump $FILE: $n_lines line(s), $n_matched record(s) of backfill $BF for $LOOP (historical), $n_ts timestamp(s)"
(( n_bad == 0 )) || die "$n_bad matching record(s) have no usable event_ts_ms - refusing"
(( n_ts > 0 )) || die "no record of backfill $BF for $LOOP in the dump - check --backfill-id / --loop"
[[ -z "$EXPECT" || "$n_ts" == "$EXPECT" ]] || die "the dump yields $n_ts timestamp(s), --expect says $EXPECT - refusing"
mapfile -t TS < <(tr -d '\r' <"$WORK/ts")
mapfile -t HOURS < <(for t in "${TS[@]}"; do echo $(( t - t % 3600000 )); done | sort -un)
mapfile -t BUCKETS < <(for t in "${TS[@]}"; do echo $(( t - t % 300000 )); done | sort -un)
utc() { date -u -d "@$(( $1 / 1000 ))" +%FT%TZ 2>/dev/null || echo "$1"; }
info "first $(utc "${TS[0]}") last $(utc "${TS[-1]}"), hour(s): $(for h in "${HOURS[@]}"; do printf '%s ' "$(utc "$h")"; done)"

# --- 2. IoTDB helpers -----------------------------------------------------------------------------------
require_container "$IOT_C"
# bash inside the IoTDB container with the password in its environment (never on this command line)
iot() { MSYS_NO_PATHCONV=1 docker exec -e IOTDB_PW -e IOT_U "$IOT_C" bash -c "$1" </dev/null; }
CLI='/iotdb/sbin/start-cli.sh -h 127.0.0.1 -p 6667 -u "$IOT_U" -pw "$IOTDB_PW" -disableISO8601'
q() { iot "$CLI -e '$1' 2>&1" || true; }
# for helpers that run inside $(...): the message must reach the terminal, not the caller's variable
bail() { fail "$1" >&2; exit 1; }
# count(pv) count(quality) in [h, h+1h) -> "<pv> <quality>"
counts() {
  local out row
  out="$(q "select count(pv), count(quality) from $DEV where time >= $1 and time < $(( $1 + 3600000 ))")"
  row="$(awk -F'|' '/^\|/ { for (i = 2; i <= 3; i++) gsub(/ /, "", $i); if ($2 ~ /^[0-9]+$/ && $3 ~ /^[0-9]+$/) { print $2, $3; exit } }' <<<"$out")"
  [[ -n "$row" ]] || bail "unexpected IoTDB reply to the count of $(utc "$1"): $(head -c 300 <<<"$out")"
  echo "$row"
}
# rows in [b, b+5min) -> "<ts> <has_pv> <has_quality>" (5-min reads stay far below the CLI's 1,000-row print limit)
rows() {
  local out
  out="$(q "select * from $DEV where time >= $1 and time < $(( $1 + 300000 ))")"
  grep -qE '\|[[:space:]]*Time[[:space:]]*\||Empty set' <<<"$out" || bail "unexpected IoTDB reply for $(utc "$1"): $(head -c 300 <<<"$out")"
  awk -F'|' '/^\|/ {
      for (i = 2; i < NF; i++) gsub(/^ +| +$/, "", $i)
      if ($2 == "Time") { for (i = 3; i < NF; i++) { if ($i ~ /\.quality$/) qi = i; if ($i ~ /\.pv$/) pi = i }; next }
      if ($2 ~ /^[0-9]+$/) print $2, ((pi && $pi != "" && $pi != "null") ? 1 : 0), ((qi && $qi != "" && $qi != "null") ? 1 : 0)
    }' <<<"$out"
}

# --- 3. before: counts per hour, then every target timestamp ---------------------------------------------
declare -A BEFORE_PV BEFORE_Q DROP_PV DROP_Q ROW
for h in "${HOURS[@]}"; do
  c="$(counts "$h")"
  read -r cpv cq <<<"$c"
  BEFORE_PV[$h]=$cpv BEFORE_Q[$h]=$cq
  info "before $(utc "$h") hour: count(pv)=${BEFORE_PV[$h]} count(quality)=${BEFORE_Q[$h]}"
  DROP_PV[$h]=0 DROP_Q[$h]=0
done
for b in "${BUCKETS[@]}"; do
  r="$(rows "$b")"
  while read -r t p qq; do
    if [[ -n "$t" ]]; then ROW[$t]="$p $qq"; fi
  done <<<"$r"
done
DEL=() LIVE=() GONE=0
for t in "${TS[@]}"; do
  if [[ -z "${ROW[$t]:-}" ]]; then GONE=$(( GONE + 1 )); continue; fi
  read -r p qq <<<"${ROW[$t]}"
  if (( qq == 0 )); then LIVE+=("$t"); continue; fi
  DEL+=("$t")
  h=$(( t - t % 3600000 ))
  DROP_Q[$h]=$(( ${DROP_Q[$h]} + 1 ))
  if (( p == 1 )); then DROP_PV[$h]=$(( ${DROP_PV[$h]} + 1 )); fi
done
info "check: ${#DEL[@]} backfilled row(s) to delete (quality present), $GONE already gone, ${#LIVE[@]} without quality"
if (( ${#LIVE[@]} )); then
  fail "REFUSED: ${#LIVE[@]} target timestamp(s) hold a row WITHOUT quality = live data, e.g. ${LIVE[*]:0:5}"
  fail "nothing was deleted; check the dump, --backfill-id and --loop"
  exit 1
fi
STMTS=()
for t in "${DEL[@]}"; do STMTS+=("delete from $DEV.* where time >= $t and time < $(( t + 1 ))"); done
info "${#STMTS[@]} DELETE statement(s), first 3:"
for s in "${STMTS[@]:0:3}"; do echo "  $s"; done

follow_up() {
  info "follow-up: recalculate the hour(s) above - after v2.10.2 is deployed, run a backfill of exactly that range for $LOOP"
  info "  (with the v2.10.2 slot rule it refills only the empty 5 s slots, then recalculates the hour; check the run's result)"
}
if (( ! APPLY )); then
  ok "dry-run: nothing deleted. Apply: ALLOW_HISTORIAN_DELETE=yes $0 --backfill-id $BF --loop $LOOP --file $FILE --apply${EXPECT:+ --expect $EXPECT}"
  follow_up
  exit 0
fi

# --- 4. apply, batch by batch; every statement must answer "executed successfully" --------------------------
done_n=0
for (( i = 0; i < ${#STMTS[@]}; i += BATCH )); do
  batch=("${STMTS[@]:i:BATCH}")
  joined="$(printf '%s; ' "${batch[@]}")"
  reply="$(q "${joined%; }")"
  good="$(grep -c 'executed successfully' <<<"$reply" || true)"
  other="$(grep -E '^Msg:' <<<"$reply" | grep -v 'executed successfully' | head -1 || true)"
  if [[ -n "$other" || "$good" != "${#batch[@]}" ]]; then
    fail "batch at statement $(( i + 1 )): ${good:-0} of ${#batch[@]} executed; IoTDB said: ${other:-$(head -c 300 <<<"$reply")}"
    fail "$done_n row(s) deleted before this batch. Re-run the same command (deleted rows are skipped), or with --batch 1"
    exit 1
  fi
  done_n=$(( done_n + ${#batch[@]} ))
done
ok "$done_n DELETE statement(s) executed"

# --- 5. after: every hour fell by exactly the rows deleted -------------------------------------------------
bad=0
for h in "${HOURS[@]}"; do
  c="$(counts "$h")"
  read -r apv aq <<<"$c"
  epv=$(( ${BEFORE_PV[$h]} - ${DROP_PV[$h]} )) eq=$(( ${BEFORE_Q[$h]} - ${DROP_Q[$h]} ))
  if [[ "$apv" == "$epv" && "$aq" == "$eq" ]]; then
    ok "after $(utc "$h") hour: count(pv) ${BEFORE_PV[$h]} -> $apv, count(quality) ${BEFORE_Q[$h]} -> $aq (as expected)"
  else
    fail "after $(utc "$h") hour: count(pv) $apv (expected $epv), count(quality) $aq (expected $eq)"
    bad=1
  fi
done
(( bad == 0 )) || die "the counts do not match the deleted rows - stop and look before anything else"
follow_up
