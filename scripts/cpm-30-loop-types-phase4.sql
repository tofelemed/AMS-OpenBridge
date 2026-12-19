-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-30-loop-types-phase4.sql — PLANT live upgrade for loop types Phase 4 (CHG-341, CHG-343): the plant version of
-- database/scripts/78_cplm_loop_types_phase4.sql, for the traverse_cplm database.
--   * analytics.cplm_kpi_daily: + cascade_measured, cascade_open, cascade_structure_id, cascade_role (nullable; NULL on every
--     loop outside a cascade) - the stored KPI days count "Cascade open" once per cascade;
--   * analytics.cplm_event_frames: + structure_id, pair_cause, cause_loop_id, affected_loop_ids, partner_loop_id (nullable;
--     NULL on every standalone episode) and the partial GIN index idx_cplm_event_frames_affected (built CONCURRENTLY: no
--     write lock on the episodes while it builds; nearly empty, as no episode has an affected loop yet).
-- Cost basis: nullable columns without a default = a catalogue change only (no table rewrite); the index holds one entry
-- per pair episode.
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP). The new cplm-api self-heals the event-frame
-- columns and index at start-up, but NOT the KPI daily columns (that table is ops SQL): without them the daily job keeps
-- storing days as before and counts no cascade in a stored day. The old cplm-api never reads the new columns.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-30-loop-types-phase4.sql
-- Idempotent: re-running changes nothing.
-- After the swap: FleetKpiClassifier rule v3 re-stores the kept KPI days once (up to the gate-result retention, 14 days x 2
-- windows) on the daily job's next pass.
-- Rollback (online; roll the cplm-api image back first, it re-creates the event-frame DDL):
-- ops/cpm-30-loop-types-phase4.rollback.sql.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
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
COMMIT;

-- CHG-375 (lab finding, 19 Dec 2026): a CONCURRENTLY build that failed (lock_timeout, e.g. while the evidence prune runs)
-- leaves an INVALID index, which IF NOT EXISTS below would skip on a re-run. Drop such a leftover first (nothing when valid).
SELECT 'DROP INDEX CONCURRENTLY IF EXISTS analytics.idx_cplm_event_frames_affected'
WHERE EXISTS (SELECT 1 FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = 'analytics' AND c.relname = 'idx_cplm_event_frames_affected' AND NOT i.indisvalid) \gexec

-- outside the transaction: CREATE INDEX CONCURRENTLY cannot run inside one
CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_cplm_event_frames_affected
    ON analytics.cplm_event_frames USING gin (affected_loop_ids) WHERE affected_loop_ids IS NOT NULL;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON analytics.cplm_kpi_daily, analytics.cplm_event_frames TO ams_user;
    END IF;
END $$;

SELECT 'cpm-30 OK | kpi_daily cascade columns: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics' AND table_name = 'cplm_kpi_daily'
          AND column_name IN ('cascade_measured', 'cascade_open', 'cascade_structure_id', 'cascade_role')) || ' of 4'
    || ' | event_frames pair columns: ' || (SELECT count(*)::text FROM information_schema.columns
        WHERE table_schema = 'analytics' AND table_name = 'cplm_event_frames'
          AND column_name IN ('structure_id', 'pair_cause', 'cause_loop_id', 'affected_loop_ids', 'partner_loop_id')) || ' of 5'
    -- CHG-375: an index left INVALID by a failed concurrent build is reported as such, never as OK
    || ' | affected index: ' || coalesce((SELECT c.relname::text || CASE WHEN i.indisvalid THEN '' ELSE ' INVALID (re-run this script)' END
        FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'analytics' AND c.relname = 'idx_cplm_event_frames_affected'), 'MISSING');
