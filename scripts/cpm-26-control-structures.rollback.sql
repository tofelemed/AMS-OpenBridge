-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-26-control-structures.rollback.sql — undo loop types Phase 1's schema (online).
--   * tables cpm.control_structure_history, cpm.control_structure_member, cpm.control_structure dropped, with their indexes
--     (LOST: every structure, its members and its change history);
--   * column cpm.loop_registry.normal_mode dropped, with its CHECK (LOST: every normal mode set).
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it self-heals the DDL back at every start. The engine
-- keeps the last cplm.loop.structure value it received until the loop is republished by the old cplm-api (which does not
-- send the attribute); Phase 1 judges nothing on it, so no result changes.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-26-control-structures.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DROP TABLE IF EXISTS cpm.control_structure_history;
DROP TABLE IF EXISTS cpm.control_structure_member;
DROP TABLE IF EXISTS cpm.control_structure;
ALTER TABLE cpm.loop_registry DROP COLUMN IF EXISTS normal_mode;
COMMIT;

SELECT 'cpm-26 rollback OK | structure tables left: '
    || coalesce((SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'cpm' AND table_name LIKE 'control_structure%'), '0')
    || ' | normal_mode column left: '
    || coalesce((SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'normal_mode'), '0');
