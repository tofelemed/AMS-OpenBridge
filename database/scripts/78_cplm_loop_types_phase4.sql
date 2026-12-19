-- ═══════════════════════════════════════════════════════════════════════════
-- 78_cplm_loop_types_phase4.sql — loop types Phase 4 (CHG-341, CHG-343; docs/next-release/loop-types-implementation-plan.md
-- section 3 Phase 4): KPIs and Loop Events by cascade pair, in traverse_cplm.
--   * analytics.cplm_kpi_daily gains cascade_measured, cascade_open, cascade_structure_id, cascade_role: a stored KPI day
--     counts the new "Cascade open" KPI once per cascade (the slave's row, else the master's, chosen per scope on read).
--     NULL on every loop outside a cascade (and on days stored before this script).
--   * analytics.cplm_event_frames gains structure_id, pair_cause, cause_loop_id, affected_loop_ids, partner_loop_id: the
--     cascade pair problem an episode is counted for (one episode per pair problem, on the loop the engine counted it on);
--     a partial GIN index on affected_loop_ids lets "episodes of loop X" also list the pair episodes X is affected by.
--     NULL on every standalone episode.
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-30-loop-types-phase4.sql (live plant, with its
-- rollback), and cplm-api's start-up schema for the event frames (BackgroundServices/CplmEventFrameService.Schema.cs; the
-- KPI daily table is ops SQL only: until the columns exist the daily job stores and reads days as before).
-- Idempotent: IF NOT EXISTS throughout. Needs 34_ (analytics.cplm_event_frames) and 66_ (analytics.cplm_kpi_daily) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

ALTER TABLE analytics.cplm_kpi_daily
    ADD COLUMN IF NOT EXISTS cascade_measured     boolean,   -- CHG-341: the loop's own window measured its cascade (NULL = not a member)
    ADD COLUMN IF NOT EXISTS cascade_open         boolean,   -- closed < Cpm:Kpi:CascadeClosedMin of the known time
    ADD COLUMN IF NOT EXISTS cascade_structure_id uuid,      -- the structure it was measured for
    ADD COLUMN IF NOT EXISTS cascade_role         text;      -- MASTER / SLAVE: the slave's row counts the cascade (per scope, on read)
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS structure_id      uuid,         -- CHG-343: the cascade pair problem the episode is counted for
    ADD COLUMN IF NOT EXISTS pair_cause        text,         -- cascade.cause (SLAVE_VALVE, TOO_CLOSE_IN_SPEED, ...)
    ADD COLUMN IF NOT EXISTS cause_loop_id     text,
    ADD COLUMN IF NOT EXISTS affected_loop_ids text[],       -- [cascade.affected_loop_id]: the loop's list also shows the episode
    ADD COLUMN IF NOT EXISTS partner_loop_id   text;
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_affected
    ON analytics.cplm_event_frames USING gin (affected_loop_ids) WHERE affected_loop_ids IS NOT NULL;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON analytics.cplm_kpi_daily, analytics.cplm_event_frames TO ams_user;
    END IF;
END $$;

SELECT '78_ OK | kpi_daily cascade columns: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics' AND table_name = 'cplm_kpi_daily'
          AND column_name IN ('cascade_measured', 'cascade_open', 'cascade_structure_id', 'cascade_role')) || ' of 4'
    || ' | event_frames pair columns: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics' AND table_name = 'cplm_event_frames'
          AND column_name IN ('structure_id', 'pair_cause', 'cause_loop_id', 'affected_loop_ids', 'partner_loop_id')) || ' of 5'
    || ' | affected index: ' || coalesce((SELECT indexname::text FROM pg_indexes WHERE schemaname = 'analytics'
        AND tablename = 'cplm_event_frames' AND indexname = 'idx_cplm_event_frames_affected'), 'MISSING');
