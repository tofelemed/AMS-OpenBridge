namespace Traverse.CplmApi.Services.Structures;

/// <summary>
/// Loop types Phase 1 (design section 1): the self-healing DDL, run by the registry's start-up schema
/// (CpmLoopRegistryService.EnsureSchemaAsync). The same objects as database/scripts/74_cplm_control_structures.sql (fresh
/// install), migration/schema/03-traverse_cplm.sql (fresh plant) and scripts/cpm-26-control-structures.sql (live plant).
/// Additive and idempotent; cpm.loop_link is not touched.
/// </summary>
public static class ControlStructureSchema
{
    public const string Ddl = """
        ALTER TABLE cpm.loop_registry ADD COLUMN IF NOT EXISTS normal_mode VARCHAR(8)
            CONSTRAINT ck_loop_registry_normal_mode CHECK (normal_mode IN ('AUT', 'CAS', 'RCAS', 'MAN'));
        -- CHG-420 (SME review R02 D10): the normal mode's required duty (RequiredDuties); NULL = not declared
        ALTER TABLE cpm.loop_registry ADD COLUMN IF NOT EXISTS required_duty JSONB;
        -- CHG-415 (SME review R02 13 / 18): the declared measurement kind / operation class (LoopClasses); NULL = not declared
        ALTER TABLE cpm.loop_registry ADD COLUMN IF NOT EXISTS loop_class JSONB;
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
        """;
}
