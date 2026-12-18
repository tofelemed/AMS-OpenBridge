-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-29-instrument-health-h2.rollback.sql — undo loop types H2's schema (online).
--   * tables cpm.instrument_health_effect, cpm.instrument_health_mode_history, cpm.instrument_health_mode dropped (LOST: the
--     watch-only switch and its history, the health effect rows);
--   * columns health_mode, link_kind, partner_loop_id, no_comm dropped from cpm.loop_health_context (LOST: those fields of the
--     engine's context rows; the rows stay);
--   * the links copied from cpm.signal_device_binding_history deleted (note 'migrated from signal_device_binding_history ...');
--     the old table was never changed.
--   * NOT touched: the H1 tables and every link a person made.
-- Stop the new cplm-api (or roll its image back) BEFORE running this: it self-heals the DDL back at its first H2 call. The
-- cplm.loop.binding values the new cplm-api sent stay on the compacted metadata topic (the old image has no bulk resend):
-- roll the Flink jar back with the image (see the H2 design doc).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-29-instrument-health-h2.rollback.sql
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
DROP TABLE IF EXISTS cpm.instrument_health_effect;
DROP TABLE IF EXISTS cpm.instrument_health_mode_history;
DROP TABLE IF EXISTS cpm.instrument_health_mode;
ALTER TABLE cpm.loop_health_context
    DROP COLUMN IF EXISTS health_mode,
    DROP COLUMN IF EXISTS link_kind,
    DROP COLUMN IF EXISTS partner_loop_id,
    DROP COLUMN IF EXISTS no_comm;
DELETE FROM cpm.instrument_link WHERE note LIKE 'migrated from signal_device_binding_history%';
COMMIT;

SELECT 'cpm-29 rollback OK | H2 tables left: '
    || (SELECT count(*)::text FROM information_schema.tables
        WHERE table_schema = 'cpm' AND table_name IN ('instrument_health_mode', 'instrument_health_mode_history', 'instrument_health_effect'))
    || ' | context columns left: ' || (SELECT count(*)::text FROM information_schema.columns WHERE table_schema = 'cpm'
        AND table_name = 'loop_health_context' AND column_name IN ('health_mode', 'link_kind', 'partner_loop_id', 'no_comm'))
    || ' | copied links left: ' || (SELECT count(*)::text FROM cpm.instrument_link WHERE note LIKE 'migrated from signal_device_binding_history%');
