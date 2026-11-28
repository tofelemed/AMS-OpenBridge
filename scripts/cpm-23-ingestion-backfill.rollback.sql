-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-23-ingestion-backfill.rollback.sql — undo CHG-228 (online).
--   * tables ingestion.backfill_run_hour and ingestion.backfill_run dropped, with the index (LOST: the backfill run history);
--   * the backfill_run.mode CHECK / default (CHG-228 Task 1.5c) goes with the table: nothing separate to undo;
--   * data_source_configs.source_type CHECK restored to 'MQTT' only. REFUSES, changing nothing, while any source has
--     source_type = 'IOTDB': remove or re-type that source first.
-- Stop the new ingestion-service (or roll its image back) BEFORE running this: it self-heals the DDL back at every start.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_ingestion -v ON_ERROR_STOP=1 < ops/cpm-23-ingestion-backfill.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM ingestion.data_source_configs WHERE source_type = 'IOTDB') THEN
        RAISE EXCEPTION 'cpm-23 rollback REFUSED: % data source(s) with source_type IOTDB exist; delete them first',
            (SELECT count(*) FROM ingestion.data_source_configs WHERE source_type = 'IOTDB');
    END IF;
END $$;

BEGIN;
DROP TABLE IF EXISTS ingestion.backfill_run_hour;
DROP TABLE IF EXISTS ingestion.backfill_run;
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
    CHECK (source_type IN ('MQTT'));
COMMIT;

SELECT 'cpm-23 rollback OK | backfill tables left: '
    || coalesce((SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'ingestion' AND table_name LIKE 'backfill_run%'), '0')
    || ' | source_type CHECK: ' || coalesce((SELECT string_agg(pg_get_constraintdef(oid), ' ; ') FROM pg_constraint
        WHERE conrelid = 'ingestion.data_source_configs'::regclass AND contype = 'c'
          AND pg_get_constraintdef(oid) ILIKE '%source_type%'), 'NONE (check missing)');
