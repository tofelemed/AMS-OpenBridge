-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-32-loop-types-r02.rollback.sql — undo the loop types R02 workstream D schema (CHG-420, CHG-422, online).
--   * cpm.loop_registry.required_duty dropped (LOST: every declared required duty - note them first:
--     SELECT loop_id, required_duty FROM cpm.loop_registry WHERE required_duty IS NOT NULL;);
--   * analytics.cplm_event_frames.linked_loop_id dropped (LOST: which open episodes were linked to a partner; the episodes stay).
-- Roll the cplm-api image back BEFORE running this: the new one re-creates both columns at start-up and reads them.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-32-loop-types-r02.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_registry DROP COLUMN IF EXISTS required_duty;
ALTER TABLE analytics.cplm_event_frames DROP COLUMN IF EXISTS linked_loop_id;
COMMIT;

SELECT 'cpm-32 rollback OK | R02 columns left: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE (table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'required_duty')
           OR (table_schema = 'analytics' AND table_name = 'cplm_event_frames' AND column_name = 'linked_loop_id'));
