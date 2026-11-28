-- target: traverse_ingestion
-- Source: 46_ingestion_data_sources.sql. CREATE DATABASE is Phase 2.
-- Applied with: psql -d traverse_ingestion -v ON_ERROR_STOP=1 -f this file

CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE SCHEMA IF NOT EXISTS ingestion;

CREATE TABLE IF NOT EXISTS ingestion.data_source_configs (
    config_id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    source_type            VARCHAR(50)  NOT NULL DEFAULT 'MQTT' CHECK (source_type IN ('MQTT','IOTDB')),
    profile_type           VARCHAR(50),
    name                   VARCHAR(255) NOT NULL,
    description            TEXT,
    connection_url         TEXT         NOT NULL,
    username               VARCHAR(255) NOT NULL,
    password_encrypted     TEXT         NOT NULL,
    timeout_seconds        INTEGER      DEFAULT 30 CHECK (timeout_seconds > 0),
    insecure_skip_verify   BOOLEAN      DEFAULT FALSE,
    profile_config         JSONB        DEFAULT '{}',
    is_active              BOOLEAN      DEFAULT TRUE,
    last_connection_test   TIMESTAMPTZ,
    last_connection_status VARCHAR(20)  CHECK (last_connection_status IN ('SUCCESS','FAILED','PENDING')),
    last_connection_error  TEXT,
    last_data_received     TIMESTAMPTZ,
    created_at             TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    created_by             VARCHAR(100) NOT NULL,
    updated_at             TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by             VARCHAR(100),
    version                INTEGER      NOT NULL DEFAULT 1
);

CREATE INDEX IF NOT EXISTS idx_dsc_is_active    ON ingestion.data_source_configs(is_active);
CREATE INDEX IF NOT EXISTS idx_dsc_profile_type ON ingestion.data_source_configs(profile_type);

CREATE OR REPLACE FUNCTION ingestion.touch_data_source_configs()
RETURNS TRIGGER AS $$
BEGIN
    NEW.updated_at = NOW();
    NEW.version = OLD.version + 1;
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_touch_data_source_configs ON ingestion.data_source_configs;
CREATE TRIGGER trg_touch_data_source_configs
    BEFORE UPDATE ON ingestion.data_source_configs
    FOR EACH ROW EXECUTE FUNCTION ingestion.touch_data_source_configs();

-- OT ingestion parking inventory (mirrors database/scripts/49_ingestion_unknown_sources.sql)
CREATE TABLE IF NOT EXISTS ingestion.unknown_sources (
    config_id     UUID         NOT NULL,
    reason        VARCHAR(40)  NOT NULL,
    source_key    VARCHAR(256) NOT NULL,
    first_seen    TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    last_seen     TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    message_count BIGINT       NOT NULL DEFAULT 1,
    last_topic    TEXT,
    last_payload  JSONB,
    PRIMARY KEY (config_id, reason, source_key)
);

CREATE INDEX IF NOT EXISTS idx_unknown_sources_last_seen
    ON ingestion.unknown_sources(last_seen DESC);

-- Last-known loop signals, surviving a restart (CHG-016; mirrors
-- database/scripts/51_ingestion_loop_state.sql and the service's self-heal DDL).
-- The OT gateway publishes only on change and MQTT keeps one retained message per
-- topic, so a value not republished and not retained is unobtainable until it next
-- moves - weeks, for a stable setpoint. Holding last-known values in memory alone
-- meant every restart re-opened that hole.
CREATE TABLE IF NOT EXISTS ingestion.loop_state (
    config_id          UUID         NOT NULL,
    loop_id            VARCHAR(256) NOT NULL,
    members            JSONB        NOT NULL DEFAULT '{}'::jsonb,
    extras             JSONB        NOT NULL DEFAULT '{}'::jsonb,
    mode_token         VARCHAR(64),
    mode_ts_ms         BIGINT,
    last_emitted_ts_ms BIGINT       NOT NULL DEFAULT 0,
    source_fcs         VARCHAR(64),
    updated_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    PRIMARY KEY (config_id, loop_id)
);

CREATE INDEX IF NOT EXISTS idx_loop_state_updated
    ON ingestion.loop_state(updated_at DESC);

-- OT data-gap backfill (CHG-228; mirrors database/scripts/71_ingestion_backfill.sql, cpm-23 and the service's self-heal DDL)
CREATE TABLE IF NOT EXISTS ingestion.backfill_run (
    backfill_id     UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
    data_source_id  UUID         NOT NULL,
    loop_ids        TEXT[]       NOT NULL,
    from_ms         BIGINT       NOT NULL,
    to_ms           BIGINT       NOT NULL,
    mode            VARCHAR(20)  NOT NULL DEFAULT 'RECALCULATE_ALL' CHECK (mode IN ('FILL_GAPS','RECALCULATE_ALL')),
    state           VARCHAR(20)  NOT NULL DEFAULT 'QUEUED'
        CHECK (state IN ('QUEUED','LOADING','VERIFYING','LOADED','RECALCULATING','DONE','FAILED','CANCELLED')),
    trigger         TEXT         NOT NULL DEFAULT 'MANUAL' CHECK (trigger IN ('MANUAL','AUTO','LATE_LIVE')),
    gap_ids         UUID[],
    read_count      BIGINT       NOT NULL DEFAULT 0,
    published_count BIGINT       NOT NULL DEFAULT 0,
    skipped_count   BIGINT       NOT NULL DEFAULT 0,
    cursor          JSONB        NOT NULL DEFAULT '{}'::jsonb,
    preview         JSONB,
    error           TEXT,
    created_by      VARCHAR(100) NOT NULL,
    created_at      TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    finished_at     TIMESTAMPTZ,
    results_updated BIGINT,
    days_updated    BIGINT
);

-- CHG-228 Task 1.5c: a table made by an earlier version allowed FILL_GAPS only; allow both, default RECALCULATE_ALL.
DO $$
DECLARE c RECORD;
BEGIN
    FOR c IN SELECT conname FROM pg_constraint
             WHERE conrelid = 'ingestion.backfill_run'::regclass AND contype = 'c'
               AND pg_get_constraintdef(oid) ILIKE '%mode%'
    LOOP
        EXECUTE format('ALTER TABLE ingestion.backfill_run DROP CONSTRAINT %I', c.conname);
    END LOOP;
END $$;
ALTER TABLE ingestion.backfill_run ADD CONSTRAINT backfill_run_mode_check CHECK (mode IN ('FILL_GAPS','RECALCULATE_ALL'));
ALTER TABLE ingestion.backfill_run ALTER COLUMN mode SET DEFAULT 'RECALCULATE_ALL';

CREATE INDEX IF NOT EXISTS idx_backfill_run_state
    ON ingestion.backfill_run(state, created_at DESC);

CREATE TABLE IF NOT EXISTS ingestion.backfill_run_hour (
    backfill_id UUID    NOT NULL REFERENCES ingestion.backfill_run(backfill_id) ON DELETE CASCADE,
    loop_id     TEXT    NOT NULL,
    hour_ms     BIGINT  NOT NULL,
    held_before INTEGER NOT NULL,
    published   INTEGER NOT NULL,
    PRIMARY KEY (backfill_id, loop_id, hour_ms)
);

-- Data-gap register (CHG-236; mirrors database/scripts/73_ingestion_data_gaps.sql, cpm-25 and the service's self-heal DDL)
CREATE TABLE IF NOT EXISTS ingestion.data_gap (
    gap_id         UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
    data_source_id UUID         NOT NULL,
    loop_id        TEXT,
    start_ms       BIGINT       NOT NULL,
    end_ms         BIGINT,
    state          VARCHAR(20)  NOT NULL DEFAULT 'OPEN'
        CHECK (state IN ('OPEN','CLOSED','WAITING','LOADING','RECALCULATED','NOT_ON_OT','TOO_OLD','DISMISSED')),
    origin         VARCHAR(20)  NOT NULL CHECK (origin IN ('LIVE','STARTUP','RECONCILE')),
    ot_count_last  BIGINT,
    ot_checks      INTEGER      NOT NULL DEFAULT 0,
    next_check_at  TIMESTAMPTZ,
    backfill_id    UUID,
    reason         TEXT,
    created_at     TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_at     TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_data_gap_source_loop_start
    ON ingestion.data_gap (data_source_id, COALESCE(loop_id, ''), start_ms);
CREATE INDEX IF NOT EXISTS idx_data_gap_state
    ON ingestion.data_gap (state, next_check_at);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON SCHEMA ingestion TO ams_user;
        GRANT ALL ON ALL TABLES IN SCHEMA ingestion TO ams_user;
        GRANT ALL ON ALL SEQUENCES IN SCHEMA ingestion TO ams_user;
    END IF;
END $$;
