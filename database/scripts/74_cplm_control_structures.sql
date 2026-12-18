-- ═══════════════════════════════════════════════════════════════════════════
-- 74_cplm_control_structures.sql — loop types Phase 1 (docs/next-release/loop-types-phase1-design.md section 1): control
-- structures and the loop's normal mode, in traverse_cplm.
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
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-26-control-structures.sql (live plant, with
-- its rollback), and cplm-api's start-up schema (Services/Structures/ControlStructureSchema.cs).
-- Idempotent: IF NOT EXISTS throughout. Needs 32_ (cpm.loop_registry) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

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
