-- ═══════════════════════════════════════════════════════════════════════════
-- 75_cplm_instruments.sql — loop types H1 (CHG-280..285, docs/next-release/loop-types-h1-design.md): the instrument
-- catalogue, its imports and history, the loop signal -> device links and each device's PRM state, in traverse_cplm.
--   * cpm.instrument: the catalogue, one row per device keyed by tag (tag_key = tag without spaces, upper case), with the 11
--     columns kept from the Instrumental device export; never deleted (a device the newest file lacks has in_last_import false);
--   * cpm.instrument_import: one row per applied CSV import (file name, SHA-256, counts, who, when);
--   * cpm.instrument_history: one row per catalogue change (ADD / CHANGE / DECOMMISSION / NOT_IN_FILE) with the fields changed;
--   * cpm.instrument_link: loop signal -> device with kind (PRIMARY / VALVE_POSITIONER / REDUNDANT / COMPENSATION / DEPENDENCY)
--     and period [valid_from, valid_to); one PRIMARY and one VALVE_POSITIONER per signal at a time and never the same device
--     twice on a signal (exclusion constraints, need btree_gist from 54_ / cpm-07); ending sets valid_to, rows are never deleted;
--   * cpm.instrument_state: the last PRM state of every device CPA heard of (OK / F / C / S / M, the "No comm" mark, the last
--     fault text) or the starting state from the import, so nothing needs re-sending after a restart.
-- The v2.5 tables (cpm.signal_device_binding_history, cpm.instrument_health_observation, ...) are not touched. Nothing here is
-- read by the engine before H2 (no cplm.loop.binding is published from the links).
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-27-instruments.sql (live plant, with its
-- rollback), and cplm-api's start-up schema (Services/Instruments/InstrumentSchema.cs).
-- Idempotent: IF NOT EXISTS throughout. Needs 32_ (cpm.loop_registry) and 54_ (btree_gist) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

CREATE EXTENSION IF NOT EXISTS btree_gist;
CREATE TABLE IF NOT EXISTS cpm.instrument (
    tag_key            VARCHAR(64)  PRIMARY KEY,
    tag_name           VARCHAR(128) NOT NULL,
    device_id          VARCHAR(128),
    device_type_code   VARCHAR(128),
    manufacturer_name  VARCHAR(128),
    model_number       VARCHAR(128),
    protocol           VARCHAR(64),
    area_id            VARCHAR(128),
    unit_id            VARCHAR(128),
    lifecycle_status   VARCHAR(64),
    imported_health    VARCHAR(2) CHECK (imported_health IN ('OK', 'F', 'C', 'S', 'M')),
    imported_health_at TIMESTAMPTZ,
    in_last_import     BOOLEAN      NOT NULL DEFAULT TRUE,
    last_import_id     UUID,
    created_by         VARCHAR(128) NOT NULL,
    created_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by         VARCHAR(128) NOT NULL,
    updated_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE INDEX IF NOT EXISTS ix_instrument_area_unit ON cpm.instrument (area_id, unit_id);
CREATE TABLE IF NOT EXISTS cpm.instrument_import (
    import_id  UUID PRIMARY KEY,
    file_name  VARCHAR(255),
    file_sha256 CHAR(64)    NOT NULL,
    counts     JSONB        NOT NULL DEFAULT '{}'::jsonb,
    actor      VARCHAR(128) NOT NULL,
    at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE TABLE IF NOT EXISTS cpm.instrument_history (
    history_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tag_key    VARCHAR(64)  NOT NULL REFERENCES cpm.instrument(tag_key),
    action     VARCHAR(16)  NOT NULL CHECK (action IN ('ADD', 'CHANGE', 'DECOMMISSION', 'NOT_IN_FILE')),
    changes    JSONB        NOT NULL DEFAULT '{}'::jsonb,
    import_id  UUID,
    actor      VARCHAR(128) NOT NULL,
    at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE INDEX IF NOT EXISTS ix_instrument_history_tag ON cpm.instrument_history (tag_key, at DESC);
CREATE TABLE IF NOT EXISTS cpm.instrument_link (
    link_id     UUID PRIMARY KEY,
    loop_id     VARCHAR(64)  NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    signal_role VARCHAR(24)  NOT NULL,
    tag_key     VARCHAR(64)  NOT NULL REFERENCES cpm.instrument(tag_key),
    link_kind   VARCHAR(20)  NOT NULL
                CHECK (link_kind IN ('PRIMARY', 'VALVE_POSITIONER', 'REDUNDANT', 'COMPENSATION', 'DEPENDENCY')),
    valid_from  TIMESTAMPTZ  NOT NULL,
    valid_to    TIMESTAMPTZ,
    origin      VARCHAR(12)  NOT NULL DEFAULT 'USER' CHECK (origin IN ('USER', 'SUGGESTION')),
    note        TEXT,
    created_by  VARCHAR(128) NOT NULL,
    created_at  TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    ended_by    VARCHAR(128),
    ended_at    TIMESTAMPTZ,
    CONSTRAINT ck_instrument_link_dates CHECK (valid_to IS NULL OR valid_to > valid_from));
CREATE INDEX IF NOT EXISTS ix_instrument_link_loop ON cpm.instrument_link (loop_id, signal_role, valid_from DESC);
CREATE INDEX IF NOT EXISTS ix_instrument_link_tag ON cpm.instrument_link (tag_key, valid_from DESC);
DO $$
BEGIN
    -- one PRIMARY / one VALVE_POSITIONER per loop signal at a time, and never the same device twice on one signal;
    -- needs btree_gist (created by 54_ / cpm-07, run as postgres): without it the service relies on its own checks
    IF EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'btree_gist') THEN
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_instrument_link_single') THEN
            ALTER TABLE cpm.instrument_link ADD CONSTRAINT ex_instrument_link_single EXCLUDE USING gist
                (loop_id WITH =, signal_role WITH =, link_kind WITH =, tstzrange(valid_from, valid_to, '[)') WITH &&)
                WHERE (link_kind IN ('PRIMARY', 'VALVE_POSITIONER'));
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_instrument_link_same_device') THEN
            ALTER TABLE cpm.instrument_link ADD CONSTRAINT ex_instrument_link_same_device EXCLUDE USING gist
                (loop_id WITH =, signal_role WITH =, tag_key WITH =, tstzrange(valid_from, valid_to, '[)') WITH &&);
        END IF;
    END IF;
END $$;
CREATE TABLE IF NOT EXISTS cpm.instrument_state (
    tag_key            VARCHAR(64)  PRIMARY KEY,
    state              VARCHAR(2) CHECK (state IN ('OK', 'F', 'C', 'S', 'M')),
    state_since        TIMESTAMPTZ,
    state_source       VARCHAR(8) CHECK (state_source IN ('PRM', 'IMPORT')),
    last_real_at       TIMESTAMPTZ,
    no_comm            BOOLEAN      NOT NULL DEFAULT FALSE,
    no_comm_since      TIMESTAMPTZ,
    fault_code         VARCHAR(64),
    fault_description  TEXT,
    fault_cause        TEXT,
    fault_remedy       TEXT,
    last_event_id      VARCHAR(128),
    relay              VARCHAR(128),
    prm_tag_name       VARCHAR(128),
    prm_device_type    VARCHAR(128),
    first_seen_at      TIMESTAMPTZ,
    last_received_at   TIMESTAMPTZ,
    message_count      INTEGER      NOT NULL DEFAULT 0,
    updated_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());

DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'cpm.loop_registry'::regclass;
    EXECUTE format('ALTER TABLE cpm.instrument OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_import OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_history OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_link OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_state OWNER TO %I', o);
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.instrument, cpm.instrument_import, cpm.instrument_history, cpm.instrument_link, cpm.instrument_state TO ams_user;
    END IF;
END $$;
