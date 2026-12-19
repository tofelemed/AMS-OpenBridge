-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-31-member-signal-roles.rollback.sql — undo loop types Phase 5's registry change (online).
--   * the member-signal rows of cpm.loop_tag_map (WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON) deleted (LOST: those
--     declarations; nothing else reads them);
--   * the signal-role CHECK back to the nine standard roles of 32_.
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it widens the CHECK again at start-up.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-31-member-signal-roles.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DELETE FROM cpm.loop_tag_map WHERE signal_role IN ('WILD_FLOW','RATIO_SP','VP_B','SEL','FF','FF_ON');
ALTER TABLE cpm.loop_tag_map DROP CONSTRAINT IF EXISTS loop_tag_map_signal_role_check;
ALTER TABLE cpm.loop_tag_map ADD CONSTRAINT loop_tag_map_signal_role_check CHECK (signal_role IN
    ('PV','SP','OP','VP','MODE','STATUS','QUALITY','UPSTREAM','UTILITY'));
COMMIT;

SELECT 'cpm-31 rollback OK' AS result;
