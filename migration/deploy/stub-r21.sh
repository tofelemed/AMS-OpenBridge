#!/usr/bin/env bash
# R-21 / CHG-249 (v2.10.2): runs deploy.sh (with stub steps), 05-validate.sh and 03-seed.sh against a FAKE docker.
# No container, no database, nothing applied. Prints PASS / FAIL per check; exit 1 if any fails. Run it after
# every edit of deploy.sh, run-migration.sh, 03-seed.sh or 05-validate.sh:
#   bash migration/deploy/stub-r21.sh
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mig="$(cd "$here/.." && pwd)"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
# Every scenario runs under `env -i` with only the variables in CLEAN: the scripts read many settings from the
# environment (deploy.sh prefers an exported AUTH_BOOTSTRAP_PASSWORD over migration/.env; lib.sh skips itself when
# _AMS_MIGRATION_LIB is set). 1 Dec: a pytest run inherited AUTH_BOOTSTRAP_PASSWORD and 11 checks failed. The caller's
# environment is poisoned on purpose further down, so any leak fails loudly.

# fake docker: `inspect` = running only for names in $FAKE_RUNNING; `compose` is logged; psql -tAc answers from
# $FAKE_ANSWERS ("needle<TAB>answer", first match wins, \n = next row); psql < file is logged as APPLY <db>.
cat > "$tmp/docker" <<'DOCKER'
#!/usr/bin/env bash
case "${1:-}" in
  inspect)
    if [[ "${2:-}" == -f ]]; then
      if [[ " ${FAKE_RUNNING:-} " == *" ${4:-} "* ]]; then echo true; else echo false; fi
      exit 0
    fi
    [[ " ${FAKE_RUNNING:-} " == *" ${2:-} "* ]]; exit ;;
  compose) echo "COMPOSE ${*: -3}" >> "$FAKE_LOG"; exit 0 ;;
  exec) ;;
  *) exit 0 ;;
esac
args=" $* "
[[ "$args" == *" pg_isready "* ]] && exit 0
if [[ "$args" == *" -tAc "* ]]; then
  sql="${*: -1}"
  while IFS=$'\t' read -r needle answer || [[ -n "$needle" ]]; do
    [[ -n "$needle" && "$sql" == *"$needle"* ]] || continue
    printf '%b\n' "$answer"; exit 0
  done < "$FAKE_ANSWERS"
  echo "UNANSWERED $sql" >> "$FAKE_LOG"; exit 0
fi
if [[ "$args" == *" psql "* ]]; then
  db="" prev=""
  for a in "$@"; do [[ "$prev" == -d ]] && db="$a"; prev="$a"; done
  echo "APPLY $db" >> "$FAKE_LOG"; cat >/dev/null; exit 0
fi
exit 0
DOCKER
chmod +x "$tmp/docker"
export PATH="$tmp:$PATH" FAKE_LOG="$tmp/calls.log" FAKE_ANSWERS="$tmp/answers"
# never fall through to the real docker CLI (it once did, with a C:/ path that POSIX PATH split at the colon)
[[ "$(command -v docker)" == "$tmp/docker" ]] || { echo "FAIL: docker resolves to '$(command -v docker)', not the stub - refusing to run"; exit 1; }
CLEAN=(env -i "PATH=$PATH" "HOME=${HOME:-/tmp}" "FAKE_LOG=$FAKE_LOG" "FAKE_ANSWERS=$FAKE_ANSWERS")
[[ "$("${CLEAN[@]}" bash -c 'command -v docker')" == "$tmp/docker" ]] || { echo "FAIL: docker is not the stub inside env -i - refusing to run"; exit 1; }
# poison: none of these may reach a scenario
export AUTH_BOOTSTRAP_PASSWORD=CHANGE_ME _AMS_MIGRATION_LIB=1 ALLOW_FLINK_SUBMIT=yes ALLOW_CREATE_PREFIXED_TOPICS=yes
export HDPE_SEED_FORCE=yes EXPECT_AREAS=1 EXPECT_UNITS=1 MIGRATION_ENV=/nonexistent STUB_05_FAIL=1

FAILS=0
check() {  # check <name> <expected exit> <command...>; the output lands in $out
  local name="$1" want="$2"; shift 2
  set +e; out="$("$@" 2>&1)"; rc=$?; set -e
  if [[ "$rc" == "$want" ]]; then echo "PASS  $name (exit $rc)"; else echo "FAIL  $name: exit $rc, wanted $want"; sed 's/^/      /' <<<"$out"; FAILS=$((FAILS + 1)); fi
}
has() { if grep -qF -- "$2" <<<"$out"; then echo "PASS  $1"; else echo "FAIL  $1: missing '$2'"; sed 's/^/      /' <<<"$out"; FAILS=$((FAILS + 1)); fi; }
lacks() { if grep -qF -- "$2" <<<"$out"; then echo "FAIL  $1: found '$2'"; FAILS=$((FAILS + 1)); else echo "PASS  $1"; fi; }
logged() { if grep -qxF -- "$2" "$FAKE_LOG"; then echo "PASS  $1"; else echo "FAIL  $1: '$2' not in the call log"; sed 's/^/      /' "$FAKE_LOG"; FAILS=$((FAILS + 1)); fi; }
not_logged() { if grep -qxF -- "$2" "$FAKE_LOG"; then echo "FAIL  $1: '$2' in the call log"; FAILS=$((FAILS + 1)); else echo "PASS  $1"; fi; }
answers() {  # answers "needle => answer" ...
  : > "$FAKE_ANSWERS"
  local kv
  for kv in "$@"; do printf '%s\t%s\n' "${kv%% => *}" "${kv#* => }" >> "$FAKE_ANSWERS"; done
}

# ---- 1. deploy.sh order: real deploy.sh + run-migration.sh + lib.sh, every numbered step a logging stub ------------
tree="$tmp/repo/migration"
mkdir -p "$tree/deploy"
cp "$mig/lib.sh" "$mig/run-migration.sh" "$tree/"
cp "$here/deploy.sh" "$tree/deploy/"
for s in 00-prerequisites-check 01-create-databases 02-apply-schemas 03-seed 04-create-kafka-topics \
         04b-submit-flink-jobs 05-validate; do
  cat > "$tree/$s.sh" <<'STEP'
#!/usr/bin/env bash
n="$(basename "$0" .sh)"; n="${n%%-*}"
echo "STEP $n${*:+ $*}" >> "$FAKE_LOG"
[[ "$n" == 05 && "${STUB_05_FAIL:-}" == 1 ]] && exit 1
exit 0
STEP
done
{
  echo "POSTGRES_CONTAINER=pg-stub"
  for n in AMS_DB_PASSWORD TRAVERSE_SERVICE_KEY REDIS_PASSWORD EMQX_EDGE_PASSWORD EMQX_DASHBOARD_PASSWORD \
           INGESTION_ENCRYPTION_KEY IOTDB_PASSWORD MINIO_ROOT_PASSWORD GRAFANA_PASSWORD PGADMIN_DEFAULT_PASSWORD \
           BOOTSTRAP_ADMIN_PASSWORD; do echo "$n=stub-value"; done
} > "$tree/.env"
sequence() { grep -E '^(STEP|COMPOSE) ' "$FAKE_LOG" | sed -E 's/^(STEP|COMPOSE) //' | paste -sd'|' - | sed 's/|/ | /g'; }
deploy_case() {  # deploy_case <name> <expected exit> <expected sequence> <env...> -- <deploy args...>
  local name="$1" want="$2" seq="$3"; shift 3
  local envs=()
  while [[ "$1" != -- ]]; do envs+=("$1"); shift; done; shift
  : > "$FAKE_LOG"
  check "deploy: $name" "$want" "${CLEAN[@]}" ${envs[@]+"${envs[@]}"} bash "$tree/deploy/deploy.sh" "$@"
  local got; got="$(sequence)"
  if [[ "$got" == "$seq" ]]; then echo "PASS  deploy: $name order = $seq"; else echo "FAIL  deploy: $name order"; echo "      got:    $got"; echo "      wanted: $seq"; FAILS=$((FAILS + 1)); fi
}
deploy_case "--prod + Flink: one 05, after compose and 04b" 0 "00 | 01 | 02 | 03 | up -d --no-build | 04b | 05 --require-flink" ALLOW_FLINK_SUBMIT=yes -- --prod
deploy_case "--prod --skip-migration + Flink" 0 "00 | up -d --no-build | 04b | 05 --require-flink" ALLOW_FLINK_SUBMIT=yes -- --prod --skip-migration
deploy_case "--prod without Flink: the migration's 05 runs after compose" 0 "00 | 01 | 02 | 03 | up -d --no-build | 05" -- --prod
deploy_case "--prod --skip-migration without Flink: no 05 (as before)" 0 "00 | up -d --no-build" -- --prod --skip-migration
deploy_case "migration only: run-migration validates itself" 0 "00 | 01 | 02 | 03 | 05" --
deploy_case "topics + Flink" 0 "00 | 01 | 02 | 03 | 04 | up -d --no-build | 04b | 05 --require-flink --require-kafka" ALLOW_FLINK_SUBMIT=yes ALLOW_CREATE_PREFIXED_TOPICS=yes -- --prod
deploy_case "a failed 05 comes after 04b (jobs already resubmitted)" 1 "00 | 01 | 02 | 03 | up -d --no-build | 04b | 05 --require-flink" ALLOW_FLINK_SUBMIT=yes STUB_05_FAIL=1 -- --prod
lacks "deploy: a failed 05 is not reported as finished" "deploy finished"

# ---- 2. 05-validate.sh: structure, not the seed's numbers --------------------------------------------------------
env1="$tmp/validate.env"
printf '%s\n' POSTGRES_CONTAINER=pg-stub KAFKA_CONTAINER=kafka-stub FLINK_JOBMANAGER_CONTAINER=jm-stub > "$env1"
assets() {  # assets <areas> <units> <orphans> <twins>
  answers "pg_database => 1" "information_schema.tables => 1" "LEFT JOIN => $3" "SELECT DISTINCT a.contextual_path => $4" \
          "contextual_path = 'hdpe' AND NOT is_deleted => 1" "asset_type = 2 AND NOT is_deleted => $1" \
          "asset_type = 3 AND NOT is_deleted => $2" "FROM roles => 4" "FROM permissions => 30"
}
validate() { check "05: $1" "$2" "${CLEAN[@]}" FAKE_RUNNING=pg-stub MIGRATION_ENV="${3:-$env1}" bash "$mig/05-validate.sh"; }
assets 9 9 0 ""; : > "$FAKE_LOG"
validate "plant model edited to 9 areas / 9 units passes" 0
has "05: reports live areas" "live areas=9"
has "05: reports no orphans" "no orphaned areas / units"
has "05: passes" "05-validate passed"
if grep -q '^UNANSWERED' "$FAKE_LOG"; then echo "FAIL  05: unanswered query"; sed 's/^/      /' "$FAKE_LOG"; FAILS=$((FAILS + 1)); else echo "PASS  05: every query answered"; fi
assets 8 26 0 ""; validate "the seed's own 8 / 26 still pass" 0
assets 9 9 1 ""; validate "one orphan fails" 1
has "05: names the orphan" "1 live area(s) / unit(s) under a missing or deleted parent"
assets 0 9 0 ""; validate "no live area fails" 1
has "05: names the missing areas" "expected at least 1 live area, got 0"
assets 9 9 0 'hdpe/section_100/u1001_a\nhdpe/section_100/u1002_b'; validate "re-seed twins only warn" 0
has "05: twin warning" "2 live site/area/unit path(s) also have a soft-deleted row"
env2="$tmp/validate-expect.env"; cp "$env1" "$env2"; printf '%s\n' EXPECT_AREAS=8 EXPECT_UNITS=9 >> "$env2"
assets 9 9 0 ""; validate "EXPECT_AREAS=8 with 9 live areas fails" 1 "$env2"
has "05: exact count message" "expected 8 live areas (EXPECT_AREAS in migration/.env), got 9"
has "05: EXPECT_UNITS matched" "live units=9 (EXPECT_UNITS)"
env3="$tmp/validate-bad.env"; cp "$env1" "$env3"; echo "EXPECT_UNITS=twenty" >> "$env3"
validate "a non-numeric EXPECT_UNITS fails" 1 "$env3"

# ---- 3. 03-seed.sh: the HDPE file only on an asset model without any 'hdpe' row ----------------------------------
seed_answers() {
  answers "pg_database => 1" "information_schema.tables => 1" "contextual_path = 'hdpe' AND NOT is_deleted => 1" \
          "contextual_path = 'hdpe' => $1" "asset_type = 3 AND NOT is_deleted => 26"
}
seed() { : > "$FAKE_LOG"; check "03: $1" "$2" "${CLEAN[@]}" FAKE_RUNNING=pg-stub MIGRATION_ENV="$env1" ${3:+"$3"} bash "$mig/03-seed.sh"; }
seed_answers 0; seed "empty asset model gets the seed" 0
logged "03: HDPE file applied" "APPLY traverse_assets"
logged "03: RBAC still applied" "APPLY traverse_auth"
seed_answers 34; seed "an existing model (deleted rows count) is left alone" 0
not_logged "03: HDPE file NOT applied" "APPLY traverse_assets"
has "03: says why" "already seeded (34 'hdpe' site row(s), deleted included)"
seed "HDPE_SEED_FORCE=yes re-applies" 0 HDPE_SEED_FORCE=yes
logged "03: forced apply" "APPLY traverse_assets"
seed_answers "ERROR: boom"; seed "an unreadable count stops" 1
not_logged "03: nothing applied on a bad count" "APPLY traverse_assets"

(( FAILS == 0 )) && { echo "ALL PASS"; exit 0; }
echo "$FAILS check(s) FAILED"; exit 1
