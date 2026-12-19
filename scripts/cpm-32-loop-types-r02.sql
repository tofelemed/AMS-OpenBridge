-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-32-loop-types-r02.sql — PLANT live upgrade for the loop types SME review R02 fixes, workstream D (CHG-420, CHG-422):
-- the plant version of database/scripts/80_cplm_loop_types_r02.sql, for the traverse_cplm database.
--   * cpm.loop_registry: + required_duty (JSONB, nullable; NULL = not declared) - when a loop must be in its normal mode
--     (ALWAYS, or EXCEPT_MODES with the approved exceptions). Set per loop through
--     PUT /api/v1/cpm/loops/{loopId}/required-duty; until set, no normal-mode / cascade compliance verdict is made.
--   * analytics.cplm_event_frames: + linked_loop_id (TEXT, nullable) - the cascade partner an open episode's finding moved to.
-- Cost basis: nullable columns without a default = a catalogue change only (no table rewrite, no index).
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP). The new cplm-api also self-heals both columns at
-- start-up; the old cplm-api never reads them.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-32-loop-types-r02.sql
-- Idempotent: re-running changes nothing.
-- After the swap: FleetKpiClassifier rule v4 re-stores the kept KPI days once on the daily job's next pass.
-- Rollback (online; roll the cplm-api image back first, it re-creates the columns): ops/cpm-32-loop-types-r02.rollback.sql.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS required_duty  jsonb;           -- CHG-420: NULL = not declared (no compliance verdict)
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS linked_loop_id text;            -- CHG-422: the partner the open episode's finding moved to
COMMIT;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.loop_registry, analytics.cplm_event_frames TO ams_user;
    END IF;
END $$;

SELECT 'cpm-32 OK | loop_registry.required_duty: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'required_duty') || ' of 1'
    || ' | event_frames.linked_loop_id: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics' AND table_name = 'cplm_event_frames' AND column_name = 'linked_loop_id') || ' of 1'
    || ' | duties declared: ' || (SELECT count(*)::text FROM cpm.loop_registry WHERE required_duty IS NOT NULL);
