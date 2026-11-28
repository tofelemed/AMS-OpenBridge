-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-25-ingestion-data-gaps.sql — PLANT live upgrade for CHG-236 (OT data-gap backfill, Phase 5: automatic gaps): the
-- plant version of database/scripts/73_ingestion_data_gaps.sql, for the traverse_ingestion database.
--   * new table ingestion.data_gap: one row per data gap ingestion-service found (a loop, or with loop_id NULL most of a
--     source's loops at once, silent for Gaps:OpenAfterMinutes = 10). start_ms / end_ms = the last sample before and the
--     first sample after the gap; origin LIVE, STARTUP or RECONCILE; state OPEN, CLOSED, WAITING, LOADING, RECALCULATED,
--     NOT_ON_OT, TOO_OLD, DISMISSED;
--   * unique index uq_data_gap_source_loop_start (a source-wide row counts once) and index idx_data_gap_state.
-- ingestion.backfill_run.trigger and gap_ids already exist (cpm-23); this script does not touch backfill_run.
-- Cost basis: one row per gap of 10 minutes or more (shorter ones are deleted when they close); a few rows a day per
-- source in normal running, well under 1 MB a year.
--
-- RUN ONLINE (no stop), BEFORE the ingestion-service swap (release step PRE_SWAP). The new ingestion-service self-heals
-- the identical DDL at startup, so the order is not critical; this script makes the change visible and checkable before
-- the swap.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_ingestion -v ON_ERROR_STOP=1 < ops/cpm-25-ingestion-data-gaps.sql
-- Idempotent: re-running changes nothing (table and indexes IF NOT EXISTS).
-- Rollback (online; stop the new ingestion-service first, it re-creates the DDL at its next start):
-- ops/cpm-25-ingestion-data-gaps.rollback.sql - the table and its indexes dropped (the gap register is lost).
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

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
CREATE INDEX IF NOT EXISTS idx_data_gap_state ON ingestion.data_gap (state, next_check_at);

-- The table is made by the role running this script; the service's self-heal (CREATE INDEX IF NOT EXISTS) needs to own
-- it: hand it to the owner of data_source_configs (as cpm-23 does).
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'ingestion.data_source_configs'::regclass;
    EXECUTE format('ALTER TABLE ingestion.data_gap OWNER TO %I', o);
END $$;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON ingestion.data_gap TO ams_user;
    END IF;
END $$;

SELECT 'cpm-25 OK | data_gap rows: ' || coalesce((SELECT count(*)::text FROM ingestion.data_gap), 'table missing')
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = to_regclass('ingestion.data_gap')), 'table missing')
    || ' | indexes: ' || coalesce((SELECT string_agg(indexname, ', ' ORDER BY indexname) FROM pg_indexes
        WHERE schemaname = 'ingestion' AND tablename = 'data_gap'), 'NONE');
