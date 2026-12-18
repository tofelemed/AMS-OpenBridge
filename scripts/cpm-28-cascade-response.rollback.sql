-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-28-cascade-response.rollback.sql — undo loop types Phase 3's schema (CHG-293, online).
--   * table analytics.cascade_response_pair dropped, with its index (LOST: every stored cascade pair record).
--   * NOT touched: analytics.response_event / response_metric / system_model (the G12 results and models stay).
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it self-heals the DDL back at its next pair record.
-- The engine keeps the speed ratio it last received in cplm.loop.structure until the members are republished (the old
-- cplm-api sends no speedRatio key).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-28-cascade-response.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DROP TABLE IF EXISTS analytics.cascade_response_pair;
COMMIT;

SELECT 'cpm-28 rollback OK | pair tables left: '
    || (SELECT count(*)::text FROM information_schema.tables WHERE table_schema = 'analytics' AND table_name = 'cascade_response_pair');
