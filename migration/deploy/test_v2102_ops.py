"""v2.10.2 ops lane: CHG-249 (R-21: HDPE seed, structural validation, validate once at the end) and the DEF-1 clean-up.

    python -m pytest migration/deploy/test_v2102_ops.py -q

Static checks on the scripts, plus the two stub harnesses (fake docker, no container): stub-r21.sh and
ops/stub-remove-backfill-rows.sh. The harnesses need bash (Git Bash on Windows) and skip without it.
"""
from __future__ import annotations

import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
MIG = HERE.parent


def read(rel: str) -> str:
    return (MIG / rel).read_text(encoding="utf-8")


def _bash() -> str | None:
    if os.name == "nt":       # never C:\Windows\System32\bash.exe (WSL): it cannot see these paths
        for c in (r"C:\Program Files\Git\bin\bash.exe", r"C:\Program Files\Git\usr\bin\bash.exe"):
            if Path(c).is_file():
                return c
        return None
    return shutil.which("bash")


def run_harness(rel: str) -> subprocess.CompletedProcess:
    env = {**os.environ, "PYTHON": Path(sys.executable).as_posix()}
    return subprocess.run([_bash(), (MIG / rel).as_posix()], capture_output=True, encoding="utf-8",
                          errors="replace", timeout=900, env=env)


needs_bash = pytest.mark.skipif(_bash() is None, reason="needs bash (Git Bash on Windows)")


# ── CHG-249: the seed honours soft deletes and runs once ─────────────────────────────────────────────────
def test_every_seed_insert_into_assets_skips_a_path_that_exists_in_any_state():
    sql = re.sub(r"--[^\n]*", "", read("sql/03-hdpe-hierarchy.sql"))
    inserts = [s for s in sql.split(";") if "INSERT INTO assets.assets " in s]
    assert len(inserts) == 3                                     # site, areas, units
    for stmt in inserts:
        m = re.search(r"WHERE NOT EXISTS \(SELECT 1 FROM assets\.assets x WHERE x\.contextual_path = ('hdpe'|v\.path)\)", stmt)
        assert m, stmt[:160]
        assert "is_deleted" not in m.group(0)                    # deleted rows block a re-insert too


def test_seed_sh_applies_the_hdpe_file_only_without_any_hdpe_row():
    s = read("03-seed.sh")
    gate = "SELECT COUNT(*) FROM assets.assets WHERE contextual_path = 'hdpe'\")"
    assert gate in s                                             # no NOT is_deleted: deleted rows count
    assert s.index(gate) < s.index('psql_db_file traverse_assets "$MIGRATION_ROOT/sql/03-hdpe-hierarchy.sql"')
    assert '"${HDPE_SEED_FORCE:-}" == yes' in s


# ── CHG-249: validation checks structure, and runs once at the end ───────────────────────────────────────
def test_validate_checks_structure_not_the_seed_numbers():
    s = read("05-validate.sh")
    assert not re.search(r"==\s*8\s*\]\]", s) and not re.search(r"==\s*26\s*\]\]", s)
    for needle in ('expect_exact EXPECT_AREAS "$areas"', 'expect_exact EXPECT_UNITS "$units"',
                   "LEFT JOIN assets.assets p ON p.id = c.parent_id", "(p.id IS NULL OR p.is_deleted)",
                   'at_least_one "$areas"', 'at_least_one "$units"', "d.is_deleted"):
        assert needle in s, needle
    twin = s[s.index('if [[ -n "$twins" ]]'):]
    assert twin.index("warn ") < twin.index("fi")               # twins are a warning, not a failed check
    assert "hit " not in twin[:twin.index("fi")]


def test_run_migration_can_skip_05_and_deploy_validates_once_after_compose_and_04b():
    rm = read("run-migration.sh")
    assert "--no-validate) NO_VALIDATE=1" in rm
    v = rm.index("if should_run 05; then")
    assert rm.index("NO_VALIDATE == 1", v) < rm.index('bash "$MIGRATION_ROOT/05-validate.sh"', v)
    d = read("deploy/deploy.sh")
    assert "mig_args+=(--no-validate)" in d
    assert d.count('bash "$MIGRATION_ROOT/05-validate.sh"') == 1
    val = d.index('bash "$MIGRATION_ROOT/05-validate.sh"')
    assert d.index('"${COMPOSE[@]}" up -d --no-build') < val
    assert d.index('bash "$MIGRATION_ROOT/04b-submit-flink-jobs.sh"') < val
    assert d.index('bash "$MIGRATION_ROOT/run-migration.sh"') < d.index('"${COMPOSE[@]}" up -d --no-build')


def test_the_sql_check_is_lab_only_and_rolls_back():
    s = read("sql/check-hdpe-seed.sh")
    assert 'instrumental-postgres ]] || { echo "refusing' in s
    assert s.count('echo "BEGIN;"') == 1 and s.rstrip().count("ROLLBACK;") == 1 and "COMMIT" not in s
    assert s.count('cat "$SEED"') == 3                          # seed, seed again, seed after the soft deletes


@needs_bash
def test_r21_stub_harness_passes():
    r = run_harness("deploy/stub-r21.sh")
    assert r.returncode == 0 and "ALL PASS" in r.stdout, r.stdout[-4000:] + r.stderr[-2000:]
    assert "order = 00 | 01 | 02 | 03 | up -d --no-build | 04b | 05 --require-flink" in r.stdout


# ── DEF-1 clean-up: dry run by default, apply behind a switch, password never on a command line ─────────────
def test_cleanup_tool_is_dry_run_by_default_and_apply_needs_the_switch():
    s = read("ops/remove-backfill-rows.sh")
    assert "APPLY=0" in s and "--apply) APPLY=1" in s
    assert 'if (( APPLY )) && [[ "${ALLOW_HISTORIAN_DELETE:-}" != yes ]]; then' in s
    assert s.index("ALLOW_HISTORIAN_DELETE:-}\" != yes") < s.index("load_env")   # never from migration/.env
    assert "set -x" not in s


def test_cleanup_tool_passes_the_password_through_the_container_environment_only():
    s = read("ops/remove-backfill-rows.sh")
    assert "docker exec -e IOTDB_PW -e IOT_U" in s
    assert "-pw \"$IOTDB_PW\"" in s and "CLI='" in s             # single-quoted: expanded inside the container
    assert 'LOOP_ROOT_PREFIX' in s and "root.site1.cpm" not in s  # no silent fallback to the legacy tree


def test_cleanup_tool_deletes_one_millisecond_per_statement_and_refuses_live_rows():
    s = read("ops/remove-backfill-rows.sh")
    assert 'delete from $DEV.* where time >= $t and time < $(( t + 1 ))' in s
    assert "REFUSED:" in s and "WITHOUT quality" in s
    assert "count(pv), count(quality)" in s


@needs_bash
def test_cleanup_stub_harness_passes():
    r = run_harness("ops/stub-remove-backfill-rows.sh")
    assert r.returncode == 0 and "ALL PASS" in r.stdout, r.stdout[-4000:] + r.stderr[-2000:]
    assert "PASS  the password is never printed" in r.stdout
