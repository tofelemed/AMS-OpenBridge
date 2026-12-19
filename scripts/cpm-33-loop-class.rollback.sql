-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-33-loop-class.rollback.sql — undo the loop types R02 workstream E schema (CHG-415, online).
--   * cpm.loop_registry.loop_class dropped (LOST: every declared measurement kind / operation class - note them first:
--     SELECT loop_id, loop_class FROM cpm.loop_registry WHERE loop_class IS NOT NULL;).
-- Roll the cplm-api image back BEFORE running this: the new one re-creates the column at start-up and reads it.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-33-loop-class.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_registry DROP COLUMN IF EXISTS loop_class;
COMMIT;

SELECT 'cpm-33 rollback OK | loop_class columns left: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'loop_class');
