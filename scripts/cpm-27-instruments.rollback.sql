-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-27-instruments.rollback.sql — undo loop types H1's schema (online).
--   * tables cpm.instrument_link, cpm.instrument_history, cpm.instrument_import, cpm.instrument_state, cpm.instrument dropped,
--     with their indexes and constraints (LOST: the catalogue, its imports and history, every link, every device state).
--   * NOT touched: cpm.instrument_health_observation (the PRM ledger rows stay; the old cplm-api ignores them) and the v2.5
--     binding / health tables.
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it self-heals the DDL back at its first instrument call.
-- Also stop or deactivate the MQTT_PRM data source in ingestion if the ingestion image is rolled back too. The engine never
-- read these tables (H1 publishes no cplm.loop.binding), so no result changes.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-27-instruments.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DROP TABLE IF EXISTS cpm.instrument_link;
DROP TABLE IF EXISTS cpm.instrument_history;
DROP TABLE IF EXISTS cpm.instrument_import;
DROP TABLE IF EXISTS cpm.instrument_state;
DROP TABLE IF EXISTS cpm.instrument;
COMMIT;

SELECT 'cpm-27 rollback OK | instrument tables left: '
    || (SELECT count(*)::text FROM information_schema.tables
        WHERE table_schema = 'cpm' AND table_name IN ('instrument', 'instrument_import', 'instrument_history', 'instrument_link', 'instrument_state'));
