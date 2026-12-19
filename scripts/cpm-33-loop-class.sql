-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-33-loop-class.sql — PLANT live upgrade for the loop types SME review R02 fixes, workstream E (CHG-415, R02 13 / 18,
-- item L5): the plant version of database/scripts/81_cplm_loop_class.sql, for the traverse_cplm database.
--   * cpm.loop_registry: + loop_class (JSONB, nullable; NULL = nothing declared = a direct PV on a continuous loop) - a
--     loop's declared measurement kind (VOTED_2OO3 / MEDIAN_SELECTED / COMPENSATED) and operation class (BATCH_RECIPE),
--     set per loop through PUT /api/v1/cpm/loops/{loopId}/loop-class. A declared loop gets "not supported" results and no
--     verdict (the voted / compensated PV calculation is deferred to a later release).
-- Why a column: the setting belongs to a loop, also to a loop in no control structure (most voted / compensated PVs are
-- standalone loops), so it cannot live in a structure's settings; the engineering block feeds the profile hash.
-- Cost basis: a nullable column without a default = a catalogue change only (no table rewrite, no index).
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP). The new cplm-api also self-heals the column at
-- start-up; the old cplm-api never reads it.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-33-loop-class.sql
-- Idempotent: re-running changes nothing.
-- Rollback (online; roll the cplm-api image back first, it re-creates the column): ops/cpm-33-loop-class.rollback.sql.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS loop_class  jsonb;              -- CHG-415: NULL = not declared (DIRECT, CONTINUOUS)
COMMIT;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.loop_registry TO ams_user;
    END IF;
END $$;

SELECT 'cpm-33 OK | loop_registry.loop_class: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'cpm' AND table_name = 'loop_registry' AND column_name = 'loop_class') || ' of 1'
    || ' | loops declared: ' || (SELECT count(*)::text FROM cpm.loop_registry WHERE loop_class IS NOT NULL);
