-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-24-backfill-recalc.rollback.sql — undo CHG-233 (online).
--   * analysis_run.purpose CHECK restored without BACKFILL. REFUSES, changing nothing, while any analysis_run row has
--     purpose BACKFILL: delete those rows first (or keep the schema);
--   * index ix_condition_event_recalculated (CHG-235; the condition rows themselves stay);
--   * index ix_analysis_run_backfill, tables analytics.cplm_kpi_day_invalidation and analytics.cplm_gate_result_revision
--     (with its sequence) dropped (LOST: the replaced-gate-result history; the recalculated results themselves stay).
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it writes BACKFILL rows and revisions.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-24-backfill-recalc.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM analytics.analysis_run WHERE purpose = 'BACKFILL') THEN
        RAISE EXCEPTION 'cpm-24 rollback REFUSED: % analysis_run row(s) with purpose BACKFILL exist; delete them first',
            (SELECT count(*) FROM analytics.analysis_run WHERE purpose = 'BACKFILL');
    END IF;
END $$;

BEGIN;
DROP INDEX IF EXISTS analytics.ix_analysis_run_backfill;
DROP INDEX IF EXISTS analytics.ix_condition_event_recalculated;
DROP TABLE IF EXISTS analytics.cplm_gate_result_revision;
DROP SEQUENCE IF EXISTS analytics.cplm_gate_result_revision_revision_id_seq;
DROP TABLE IF EXISTS analytics.cplm_kpi_day_invalidation;
DO $$
DECLARE c record;
BEGIN
    FOR c IN SELECT conname FROM pg_constraint
             WHERE conrelid = 'analytics.analysis_run'::regclass AND contype = 'c'
               AND pg_get_constraintdef(oid) LIKE '%purpose%'
    LOOP
        EXECUTE format('ALTER TABLE analytics.analysis_run DROP CONSTRAINT %I', c.conname);
    END LOOP;
    ALTER TABLE analytics.analysis_run ADD CONSTRAINT analysis_run_purpose_check
        CHECK (purpose IN ('REPLAY', 'SHADOW', 'EVIDENCE_RECONSTRUCTION', 'EVALUATE'));
END $$;
COMMIT;

COMMENT ON COLUMN analytics.analysis_run.purpose IS
    'REPLAY | SHADOW | EVIDENCE_RECONSTRUCTION | EVALUATE (CHG-102 5c: one loop over one window, evaluated from the historian by the always-running on-demand Flink job; states QUEUED -> RUNNING -> FINISHED | FAILED).';

SELECT 'cpm-24 rollback OK | tables left: '
    || coalesce((SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'analytics'
        AND table_name IN ('cplm_gate_result_revision', 'cplm_kpi_day_invalidation')), '0')
    || ' | purpose CHECK: ' || coalesce((SELECT string_agg(pg_get_constraintdef(oid), ' ; ') FROM pg_constraint
        WHERE conrelid = 'analytics.analysis_run'::regclass AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%purpose%'), 'NONE (check missing)');
