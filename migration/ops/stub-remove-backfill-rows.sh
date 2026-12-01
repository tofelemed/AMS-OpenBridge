#!/usr/bin/env bash
# Runs migration/ops/remove-backfill-rows.sh against a FAKE docker / IoTDB with a 3-line topic dump. No container,
# no IoTDB, nothing deleted anywhere. Prints PASS / FAIL per scenario; exit 1 if any fails. Run it after every edit.
#   bash migration/ops/stub-remove-backfill-rows.sh            (PYTHON=... if python3 is not the interpreter)
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
tool="$here/remove-backfill-rows.sh"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
# Every scenario runs under `env -i` with only the variables in CLEAN (the tool honours an exported IOTDB_PASSWORD and
# ALLOW_HISTORIAN_DELETE by design). The caller's environment is poisoned on purpose below, so any leak fails loudly.

PY=""
for p in "${PYTHON:-}" python3 python; do
  if [[ -n "$p" ]] && "$p" -c 'import json' >/dev/null 2>&1; then PY="$p"; break; fi
done
[[ -n "$PY" ]] || { echo "FAIL: no working python (set PYTHON=...)"; exit 1; }
export PYTHON="$PY"

# fake docker: `inspect` says running; `exec ... bash -c "<cli> -e '<stmts>'"` answers from $FAKE_STATE
# (lines "<ts> <pv|null> <quality|null>") like the IoTDB 1.3 CLI: tables for select, Msg lines for delete.
cat > "$tmp/docker" <<'DOCKER'
#!/usr/bin/env bash
case "${1:-}" in
  inspect) [[ "${2:-}" == -f ]] && echo true; exit 0 ;;
  exec) ;;
  *) exit 0 ;;
esac
cmd="${*: -1}"
if [[ -n "${IOTDB_PW:-}" && "$*" == *"$IOTDB_PW"* ]]; then echo "PASSWORD ON THE COMMAND LINE" >> "$FAKE_LOG"; fi
[[ "$cmd" == *'"$IOTDB_PW"'* ]] || echo "CLI WITHOUT THE ENV PASSWORD" >> "$FAKE_LOG"
[[ "${IOTDB_PW:-}" == stub-secret-0042 ]] || echo "PASSWORD NOT FROM MIGRATION_ENV" >> "$FAKE_LOG"
[[ "${*: -4:1}" == ams-iotdb ]] || echo "WRONG CONTAINER ${*: -4:1}" >> "$FAKE_LOG"
stmts="${cmd#*" -e '"}"; stmts="${stmts%"'"*}"
re='time >= ([0-9]+) and time < ([0-9]+)'
IFS=';' read -ra list <<<"$stmts"
for st in "${list[@]}"; do
  st="${st# }"; [[ -z "${st// }" ]] && continue
  echo "SQL $st" >> "$FAKE_LOG"
  [[ "$st" =~ $re ]] || { echo "Msg: 700: Error occurred while parsing SQL to physical plan"; continue; }
  a="${BASH_REMATCH[1]}" b="${BASH_REMATCH[2]}"
  dev="$(awk '{ for (i = 1; i <= NF; i++) if ($i == "from") { print $(i + 1); exit } }' <<<"$st")"
  case "$st" in
    "select count(pv), count(quality) from "*)
      awk -v a="$a" -v b="$b" -v d="$dev" '$1 >= a && $1 < b { if ($2 != "null") p++; if ($3 != "null") q++ }
        END { print "+----+----+"; printf "|count(%s.pv)|count(%s.quality)|\n", d, d; print "+----+----+"
              printf "|%10d|%10d|\n", p, q; print "+----+----+"; print "Total line number = 1" }' "$FAKE_STATE" ;;
    "select * from "*)
      awk -v a="$a" -v b="$b" -v d="$dev" 'BEGIN { print "+----+"; printf "|         Time|%s.pv|%s.sp|%s.quality|\n", d, d, d; print "+----+" }
        $1 >= a && $1 < b { n++; printf "|%13s|%10s|%6s|%8s|\n", $1, $2, "null", $3 }
        END { print "+----+"; if (n) print "Total line number = " n; else print "Empty set." }' "$FAKE_STATE" ;;
    "delete from "*)
      awk -v a="$a" -v b="$b" '!($1 >= a && $1 < b)' "$FAKE_STATE" > "$FAKE_STATE.new" && mv "$FAKE_STATE.new" "$FAKE_STATE"
      echo "Msg: The statement is executed successfully." ;;
    *) echo "Msg: 700: unsupported in the stub: $st" ;;
  esac
done
exit 0
DOCKER
chmod +x "$tmp/docker"
export PATH="$tmp:$PATH" FAKE_LOG="$tmp/calls.log" FAKE_STATE="$tmp/state" MIGRATION_ENV="$tmp/env"
printf '%s\n' "IOTDB_PASSWORD=stub-secret-0042" "LOOP_ROOT_PREFIX=root.hdpe.cpm" > "$MIGRATION_ENV"
# never fall through to the real docker CLI
[[ "$(command -v docker)" == "$tmp/docker" ]] || { echo "FAIL: docker resolves to '$(command -v docker)', not the stub - refusing to run"; exit 1; }
CLEAN=(env -i "PATH=$PATH" "HOME=${HOME:-/tmp}" "PYTHON=$PYTHON" "FAKE_LOG=$FAKE_LOG" "FAKE_STATE=$FAKE_STATE" "MIGRATION_ENV=$MIGRATION_ENV")
[[ "$("${CLEAN[@]}" bash -c 'command -v docker')" == "$tmp/docker" ]] || { echo "FAIL: docker is not the stub inside env -i - refusing to run"; exit 1; }
# poison: none of these may reach a scenario
export IOTDB_PASSWORD=poison-pw IOTDB_CONTAINER=poison-iotdb ALLOW_HISTORIAN_DELETE=yes LOOP_ROOT_PREFIX=root.poison _AMS_MIGRATION_LIB=1

BF="0b7d4f7e-2a51-4c1e-9d43-5f1e2a3b4c5d"
H0="$(( $(date -u -d 2026-11-30T00:00:00Z +%s) * 1000 ))"
T1=$(( H0 + 5123 )) T2=$(( H0 + 305500 ))
dump="$tmp/backfill-topic-all.txt"
{
  printf 'CreateTime:%s\t%s\t%s\n' "$(( H0 + 86400000 ))" TIC30206 "{\"loop_id\":\"TIC30206\",\"event_ts_ms\":$T1,\"backfill_id\":\"$BF\",\"historical\":true,\"pv\":2.0}"
  printf 'CreateTime:%s\t%s\t%s\n' "$(( H0 + 86400000 ))" TIC30206 "{\"loop_id\":\"TIC30206\",\"event_ts_ms\":$T2,\"backfill_id\":\"$BF\",\"historical\":true,\"pv\":3.0}"
  printf 'CreateTime:%s\t%s\t%s\n' "$(( H0 + 86400000 ))" FIC10101 "{\"loop_id\":\"FIC10101\",\"event_ts_ms\":$(( H0 + 10000 )),\"backfill_id\":\"$BF\",\"historical\":true}"
} > "$dump"
reset_state() {  # 3 live rows (no quality) + the 2 backfilled rows (quality GOOD): count(pv) 5, count(quality) 2
  printf '%s\n' "$(( H0 + 5000 )) 1.0 null" "$T1 2.0 GOOD" "$(( H0 + 10000 )) 1.1 null" "$T2 3.0 GOOD" "$(( H0 + 310000 )) 1.2 null" > "$FAKE_STATE"
}

FAILS=0 ALL_OUT=""
check() {  # check <name> <expected exit> <command...>; then the output is in $out
  local name="$1" want="$2"; shift 2
  set +e; out="$("$@" 2>&1)"; rc=$?; set -e
  ALL_OUT+="$out"$'\n'
  if [[ -n "${STUB_VERBOSE:-}" ]]; then sed 's/^/    | /' <<<"$out"; fi
  if [[ "$rc" == "$want" ]]; then echo "PASS  $name (exit $rc)"; else echo "FAIL  $name: exit $rc, wanted $want"; echo "$out" | sed 's/^/      /'; FAILS=$((FAILS + 1)); fi
}
has() {  # has <name> <text>: the last output contains text
  if grep -qF -- "$2" <<<"$out"; then echo "PASS  $1"; else echo "FAIL  $1: missing '$2'"; echo "$out" | sed 's/^/      /'; FAILS=$((FAILS + 1)); fi
}
rows_left() { if [[ "$(wc -l < "$FAKE_STATE" | tr -d ' ')" == "$2" ]]; then echo "PASS  $1"; else echo "FAIL  $1: $(wc -l < "$FAKE_STATE") rows"; FAILS=$((FAILS + 1)); fi; }

reset_state
check "dry run (default) reads only" 0 "${CLEAN[@]}" bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206
has "dry run: 2 timestamps from the 3-line dump" "2 record(s) of backfill $BF for TIC30206 (historical), 2 timestamp(s)"
has "dry run: before counts" "count(pv)=5 count(quality)=2"
has "dry run: statement count" "2 DELETE statement(s), first 3:"
has "dry run: exact statement" "delete from root.hdpe.cpm.TIC30206.* where time >= $T1 and time < $(( T1 + 1 ))"
has "dry run: says nothing deleted" "dry-run: nothing deleted"
has "dry run: prints the follow-up" "follow-up: recalculate"
rows_left "dry run: historian untouched" 5

check "--apply without ALLOW_HISTORIAN_DELETE refuses" 1 "${CLEAN[@]}" bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --apply
has "--apply refusal names the switch" "ALLOW_HISTORIAN_DELETE=yes"
rows_left "--apply refusal: historian untouched" 5

check "--expect mismatch refuses" 1 "${CLEAN[@]}" bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --expect 548
has "--expect refusal message" "the dump yields 2 timestamp(s), --expect says 548"

printf '%s\n' "$(( H0 + 5000 )) 1.0 null" "$T1 2.0 null" "$T2 3.0 GOOD" > "$FAKE_STATE"
check "a target row without quality (live) refuses, even with --apply" 1 "${CLEAN[@]}" ALLOW_HISTORIAN_DELETE=yes bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --apply
has "live refusal message" "REFUSED: 1 target timestamp(s) hold a row WITHOUT quality"
rows_left "live refusal: nothing deleted" 3

reset_state
check "--apply deletes exactly the two rows and verifies" 0 "${CLEAN[@]}" ALLOW_HISTORIAN_DELETE=yes bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --apply --expect 2
has "apply: after counts" "count(pv) 5 -> 3, count(quality) 2 -> 0 (as expected)"
has "apply: follow-up" "follow-up: recalculate"
rows_left "apply: the 3 live rows remain" 3
check "re-run after apply skips the deleted rows" 0 "${CLEAN[@]}" ALLOW_HISTORIAN_DELETE=yes bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --apply
has "re-run: both already gone" "0 backfilled row(s) to delete (quality present), 2 already gone"

reset_state
check "--batch 1 apply" 0 "${CLEAN[@]}" ALLOW_HISTORIAN_DELETE=yes bash "$tool" --file "$dump" --backfill-id "$BF" --loop TIC30206 --apply --batch 1
rows_left "--batch 1: the 3 live rows remain" 3

if ! grep -qs '^SQL delete from' "$FAKE_LOG"; then echo "FAIL  no DELETE reached the fake IoTDB"; FAILS=$((FAILS + 1)); fi
if grep -qsE 'PASSWORD NOT FROM MIGRATION_ENV|WRONG CONTAINER' "$FAKE_LOG"; then echo "FAIL  the caller's environment leaked into a scenario"; FAILS=$((FAILS + 1)); else echo "PASS  no leak from the caller's environment"; fi
if grep -qsE 'PASSWORD ON THE COMMAND LINE|CLI WITHOUT THE ENV PASSWORD' "$FAKE_LOG"; then echo "FAIL  the IoTDB password reached a command line"; FAILS=$((FAILS + 1)); else echo "PASS  the IoTDB password stays in the container environment"; fi
if grep -qF stub-secret-0042 <<<"$ALL_OUT"; then echo "FAIL  the password was printed"; FAILS=$((FAILS + 1)); else echo "PASS  the password is never printed"; fi

(( FAILS == 0 )) && { echo "ALL PASS"; exit 0; }
echo "$FAILS check(s) FAILED"; exit 1
