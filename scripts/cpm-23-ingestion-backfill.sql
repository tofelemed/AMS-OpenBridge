-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-23-ingestion-backfill.sql — PLANT live upgrade for CHG-228 (OT data-gap backfill): the plant version of
-- database/scripts/71_ingestion_backfill.sql, for the traverse_ingestion database.
--   * data_source_configs.source_type CHECK accepts 'IOTDB' (the OT historian as a data source, profile IOTDB_LOOP_HISTORY);
--     the existing MQTT sources are untouched;
--   * new table ingestion.backfill_run: one row per backfill run (states QUEUED, LOADING, VERIFYING, LOADED, RECALCULATING,
--     DONE, FAILED, CANCELLED; trigger MANUAL, AUTO, LATE_LIVE; gap_ids; cplm-api's results_updated / days_updated);
--   * new table ingestion.backfill_run_hour: one row per loaded loop-hour (what our historian held before, what was published;
--     VERIFYING waits until the historian holds held_before + published in that hour), removed with its run;
--   * index idx_backfill_run_state.
-- Cost basis: two small tables, one row per run (a run covers a few loops and days) and one row per loop-hour; well under 10 MB a year.
--
-- RUN ONLINE (no stop), BEFORE the ingestion-service swap (release step PRE_SWAP). The new ingestion-service self-heals the identical
-- DDL at startup, so the order is not critical; this script makes the change visible and checkable before the swap. The CHECK change
-- takes a brief lock on data_source_configs (lock_timeout 10 s; a lock wait fails the script with nothing changed, run it again).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_ingestion -v ON_ERROR_STOP=1 < ops/cpm-23-ingestion-backfill.sql
-- Idempotent: re-running changes nothing (tables and index IF NOT EXISTS; every source_type CHECK, whatever its name, is dropped and re-added in one transaction).
-- Rollback (online; stop the new ingestion-service first, it re-creates the DDL at its next start):
-- ops/cpm-23-ingestion-backfill.rollback.sql - both tables and the index dropped (backfill run history lost); the CHECK is
-- restored to 'MQTT' only, and the rollback refuses, changing nothing, while an IOTDB source exists.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DO $$
DECLARE c RECORD;
BEGIN
    FOR c IN SELECT conname FROM pg_constraint
             WHERE conrelid = 'ingestion.data_source_configs'::regclass AND contype = 'c'
               AND pg_get_constraintdef(oid) ILIKE '%source_type%'
    LOOP
        EXECUTE format('ALTER TABLE ingestion.data_source_configs DROP CONSTRAINT %I', c.conname);
    END LOOP;
END $$;
ALTER TABLE ingestion.data_source_configs ADD CONSTRAINT data_source_configs_source_type_check
    CHECK (source_type IN ('MQTT','IOTDB'));
COMMIT;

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

ALTER TABLE ingestion.backfill_run ADD COLUMN IF NOT EXISTS results_updated BIGINT;
ALTER TABLE ingestion.backfill_run ADD COLUMN IF NOT EXISTS days_updated BIGINT;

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

CREATE INDEX IF NOT EXISTS idx_backfill_run_state ON ingestion.backfill_run(state, created_at DESC);

CREATE TABLE IF NOT EXISTS ingestion.backfill_run_hour (
    backfill_id UUID    NOT NULL REFERENCES ingestion.backfill_run(backfill_id) ON DELETE CASCADE,
    loop_id     TEXT    NOT NULL,
    hour_ms     BIGINT  NOT NULL,
    held_before INTEGER NOT NULL,
    published   INTEGER NOT NULL,
    PRIMARY KEY (backfill_id, loop_id, hour_ms)
);

-- The tables are made by the role running this script; the service's self-heal (ALTER ... ADD COLUMN IF NOT EXISTS,
-- CREATE INDEX IF NOT EXISTS) needs to own them: hand them to the owner of data_source_configs.
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'ingestion.data_source_configs'::regclass;
    EXECUTE format('ALTER TABLE ingestion.backfill_run OWNER TO %I', o);
    EXECUTE format('ALTER TABLE ingestion.backfill_run_hour OWNER TO %I', o);
END $$;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON ingestion.backfill_run TO ams_user;
        GRANT ALL ON ingestion.backfill_run_hour TO ams_user;
    END IF;
END $$;

SELECT 'cpm-23 OK | backfill_run rows: ' || coalesce((SELECT count(*)::text FROM ingestion.backfill_run), 'table missing')
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = to_regclass('ingestion.backfill_run')), 'table missing')
    || ' | source_type CHECK: ' || coalesce((SELECT string_agg(pg_get_constraintdef(oid), ' ; ') FROM pg_constraint
        WHERE conrelid = 'ingestion.data_source_configs'::regclass AND contype = 'c'
          AND pg_get_constraintdef(oid) ILIKE '%source_type%'), 'NONE (check missing)');
