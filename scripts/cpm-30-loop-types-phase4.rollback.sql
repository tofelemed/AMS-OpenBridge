-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-30-loop-types-phase4.rollback.sql — undo loop types Phase 4's schema (CHG-341, CHG-343, online).
--   * index idx_cplm_event_frames_affected dropped;
--   * analytics.cplm_event_frames: structure_id, pair_cause, cause_loop_id, affected_loop_ids, partner_loop_id dropped
--     (LOST: which episodes were cascade pair problems; the episodes themselves stay);
--   * analytics.cplm_kpi_daily: cascade_measured, cascade_open, cascade_structure_id, cascade_role dropped (LOST: the stored
--     days' Cascade open counts; the old cplm-api re-stores the kept days under its own rule version on its next pass).
-- Roll the cplm-api image back BEFORE running this: the new one re-creates the event-frame columns at start-up, and its
-- daily job and event reads expect them.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-30-loop-types-phase4.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

DROP INDEX CONCURRENTLY IF EXISTS analytics.idx_cplm_event_frames_affected;

BEGIN;
ALTER TABLE analytics.cplm_event_frames
    DROP COLUMN IF EXISTS structure_id,
    DROP COLUMN IF EXISTS pair_cause,
    DROP COLUMN IF EXISTS cause_loop_id,
    DROP COLUMN IF EXISTS affected_loop_ids,
    DROP COLUMN IF EXISTS partner_loop_id;
ALTER TABLE analytics.cplm_kpi_daily
    DROP COLUMN IF EXISTS cascade_measured,
    DROP COLUMN IF EXISTS cascade_open,
    DROP COLUMN IF EXISTS cascade_structure_id,
    DROP COLUMN IF EXISTS cascade_role;
COMMIT;

SELECT 'cpm-30 rollback OK | phase 4 columns left: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics'
          AND ((table_name = 'cplm_kpi_daily' AND column_name IN ('cascade_measured', 'cascade_open', 'cascade_structure_id', 'cascade_role'))
            OR (table_name = 'cplm_event_frames' AND column_name IN ('structure_id', 'pair_cause', 'cause_loop_id', 'affected_loop_ids', 'partner_loop_id'))))
    || ' | affected index: ' || coalesce((SELECT indexname::text FROM pg_indexes WHERE schemaname = 'analytics'
        AND indexname = 'idx_cplm_event_frames_affected'), 'dropped');
