-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-25-ingestion-data-gaps.rollback.sql — undo CHG-236 (online).
--   * table ingestion.data_gap dropped, with its indexes (LOST: the gap register - recorded gaps, their states and their
--     links to backfill runs; ingestion.backfill_run.gap_ids keeps the ids, which then point nowhere).
-- Stop the new ingestion-service (or roll its image back) BEFORE running this: it self-heals the DDL back at every start.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_ingestion -v ON_ERROR_STOP=1 < ops/cpm-25-ingestion-data-gaps.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

DROP TABLE IF EXISTS ingestion.data_gap;

SELECT 'cpm-25 rollback OK | data_gap left: '
    || coalesce((SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'ingestion' AND table_name = 'data_gap'), '0');
