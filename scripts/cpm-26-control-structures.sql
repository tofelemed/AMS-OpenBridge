-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-26-control-structures.sql — PLANT live upgrade for loop types Phase 1 (CHG range 260-299): the plant version of
-- database/scripts/74_cplm_control_structures.sql, for the traverse_cplm database.
--   * cpm.loop_registry.normal_mode (new, nullable): the mode the loop normally runs in, AUT / CAS / RCAS / MAN; NULL = today's
--     rule. Existing rows stay NULL, so nothing changes until someone sets it;
--   * cpm.control_structure: one row per structure (CASCADE / RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD), status PROPOSED /
--     CONFIRMED / RETIRED, period [valid_from, valid_to) (NULL = open; ending sets valid_to, rows are never deleted);
--   * cpm.control_structure_member: the loops of a structure with their role (MASTER, SLAVE, RATIO_SLAVE, WILD_FLOW, VALVE_A,
--     VALVE_B, CANDIDATE, FF_INPUT), what the output drives (VALVE / VFD / SLAVE_SP) and their settings; one role per loop and
--     structure, at most one MASTER and one SLAVE per structure (unique partial indexes);
--   * cpm.control_structure_history: one row per change (PROPOSE / CONFIRM / EDIT / RETIRE / REJECT), before / after, who, when.
-- cpm.loop_link is not touched. The rules the database cannot hold cheaply (one master per slave across structures, no
-- circle, members registered and not retired, the approval) are enforced by cplm-api in one serialised transaction.
-- Cost basis: a few rows per structure (a plant has tens of cascades at most) and one history row per change: well under
-- 1 MB. normal_mode is one nullable column on a table of a few hundred rows.
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP). The new cplm-api self-heals the identical DDL at
-- start, so the order is not critical; this script makes the change visible and checkable before the swap, and hands the
-- tables to the role cplm-api runs as. ALTER TABLE cpm.loop_registry takes a short exclusive lock (lock_timeout 10 s: a lock
-- wait fails the script with nothing changed, run it again). The old cplm-api never reads these objects.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-26-control-structures.sql
-- Idempotent: re-running changes nothing (column, tables and indexes IF NOT EXISTS).
-- Rollback (online; stop the new cplm-api first, it re-creates the DDL at its next start):
-- ops/cpm-26-control-structures.rollback.sql - the three tables and the column dropped (LOST: every structure, its history
-- and every normal mode set).
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_registry ADD COLUMN IF NOT EXISTS normal_mode VARCHAR(8)
    CONSTRAINT ck_loop_registry_normal_mode CHECK (normal_mode IN ('AUT', 'CAS', 'RCAS', 'MAN'));
CREATE TABLE IF NOT EXISTS cpm.control_structure (
    structure_id UUID PRIMARY KEY,
    kind         VARCHAR(16)  NOT NULL CHECK (kind IN ('CASCADE', 'RATIO', 'SPLIT_RANGE', 'OVERRIDE', 'FEEDFORWARD')),
    name         VARCHAR(128) NOT NULL,
    status       VARCHAR(12)  NOT NULL CHECK (status IN ('PROPOSED', 'CONFIRMED', 'RETIRED')),
    valid_from   TIMESTAMPTZ  NOT NULL,
    valid_to     TIMESTAMPTZ,
    parameters   JSONB        NOT NULL DEFAULT '{}'::jsonb,
    note         TEXT,
    created_by   VARCHAR(128) NOT NULL,
    created_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by   VARCHAR(128),
    updated_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    confirmed_by VARCHAR(128),
    confirmed_at TIMESTAMPTZ,
    retired_by   VARCHAR(128),
    retired_at   TIMESTAMPTZ,
    CONSTRAINT ck_control_structure_dates CHECK (valid_to IS NULL OR valid_to >= valid_from),
    CONSTRAINT ck_control_structure_confirmed CHECK (status <> 'CONFIRMED' OR (confirmed_by IS NOT NULL AND confirmed_at IS NOT NULL)),
    CONSTRAINT ck_control_structure_retired CHECK (status <> 'RETIRED' OR (valid_to IS NOT NULL AND retired_by IS NOT NULL)));
CREATE INDEX IF NOT EXISTS ix_control_structure_status ON cpm.control_structure (status, kind);
CREATE TABLE IF NOT EXISTS cpm.control_structure_member (
    structure_id  UUID        NOT NULL REFERENCES cpm.control_structure(structure_id) ON DELETE CASCADE,
    loop_id       VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    role          VARCHAR(16) NOT NULL
                  CHECK (role IN ('MASTER', 'SLAVE', 'RATIO_SLAVE', 'WILD_FLOW', 'VALVE_A', 'VALVE_B', 'CANDIDATE', 'FF_INPUT')),
    output_drives VARCHAR(12) CHECK (output_drives IN ('VALVE', 'VFD', 'SLAVE_SP')),
    parameters    JSONB       NOT NULL DEFAULT '{}'::jsonb,
    PRIMARY KEY (structure_id, loop_id));
CREATE INDEX IF NOT EXISTS ix_control_structure_member_loop ON cpm.control_structure_member (loop_id);
CREATE UNIQUE INDEX IF NOT EXISTS uq_control_structure_one_master ON cpm.control_structure_member (structure_id) WHERE role = 'MASTER';
CREATE UNIQUE INDEX IF NOT EXISTS uq_control_structure_one_slave ON cpm.control_structure_member (structure_id) WHERE role = 'SLAVE';
CREATE TABLE IF NOT EXISTS cpm.control_structure_history (
    history_id   BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    structure_id UUID         NOT NULL REFERENCES cpm.control_structure(structure_id) ON DELETE CASCADE,
    action       VARCHAR(12)  NOT NULL CHECK (action IN ('PROPOSE', 'CONFIRM', 'EDIT', 'RETIRE', 'REJECT')),
    before_state JSONB,
    after_state  JSONB,
    actor        VARCHAR(128) NOT NULL,
    at           TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    note         TEXT);
CREATE INDEX IF NOT EXISTS ix_control_structure_history_structure ON cpm.control_structure_history (structure_id, at DESC);
COMMIT;

-- cplm-api self-heals this DDL at start (CREATE INDEX IF NOT EXISTS needs the owner): the new tables go to the owner of
-- cpm.loop_registry (the role cplm-api runs as), and ams_user gets the grants (as 54_ / cpm-07).
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'cpm.loop_registry'::regclass;
    EXECUTE format('ALTER TABLE cpm.control_structure OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.control_structure_member OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.control_structure_history OWNER TO %I', o);
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.control_structure, cpm.control_structure_member, cpm.control_structure_history TO ams_user;
    END IF;
END $$;

SELECT 'cpm-26 OK | structures: ' || coalesce((SELECT count(*)::text FROM cpm.control_structure), 'table missing')
    || ' | normal_mode column: ' || coalesce((SELECT data_type FROM information_schema.columns
        WHERE table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'normal_mode'), 'MISSING')
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = to_regclass('cpm.control_structure')), 'table missing')
    || ' | indexes: ' || coalesce((SELECT string_agg(indexname, ', ' ORDER BY indexname) FROM pg_indexes
        WHERE schemaname = 'cpm' AND tablename LIKE 'control_structure%'), 'NONE');
