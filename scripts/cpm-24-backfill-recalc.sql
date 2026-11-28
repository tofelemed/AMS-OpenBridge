-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-24-backfill-recalc.sql — PLANT live upgrade for CHG-233 (OT data-gap backfill, Phase 3): the plant version of
-- database/scripts/72_cplm_backfill_recalc.sql, for the traverse_cplm database.
--   * analytics.analysis_run.purpose CHECK accepts BACKFILL (the bounded recalculation run after a backfill; its mode is
--     manifest->>'mode' = FILL_GAPS | RECALCULATE_ALL, missing = FILL_GAPS). Existing purposes are untouched;
--   * new table analytics.cplm_gate_result_revision (+ its bigserial sequence, 2 indexes): the old version of a gate result
--     before cplm-api replaced it in place; kept 90 days, deleted by cplm-api's own retention pass;
--   * new table analytics.cplm_kpi_day_invalidation: plant days whose stored KPI day must be stored again after a recalculation;
--   * index ix_analysis_run_backfill (BACKFILL rows only, tiny);
--   * index ix_condition_event_recalculated (CHG-235: recalculated condition rows only, tiny; the live condition write's
--     superseded check). Building it scans analytics.condition_event once and blocks writes to that table for the scan
--     (CREATE INDEX, not CONCURRENTLY). Count the rows first (SELECT count(*) FROM analytics.condition_event): at a few
--     million rows it is seconds; a much larger table needs a quiet window (final review B, minor 12 - release step);
--   * owner and grants of the new tables and the sequence to ams_user (the role cplm-api connects as; as cpm-20b).
-- Cost basis: the revision table holds one row (~7 KB old payload) per replaced gate result for 90 days, so a backfill of
-- N replaced results costs ~N x 7 KB until the 90-day pass; the invalidation table holds at most one row per plant day.
--
-- RUN ONLINE (no stop), BEFORE the new cplm-api starts (release step PRE_SWAP). It is REQUIRED before the swap: without the
-- revision table every BACKFILL result that needs a replace is dropped by the new cplm-api. The CHECK change is added NOT VALID
-- (brief lock, lock_timeout 10 s: a lock wait fails the script with nothing changed, run it again) and validated afterwards
-- without a long lock. The old cplm-api never writes BACKFILL, so it is unaffected.
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-24-backfill-recalc.sql
-- Idempotent: re-running changes nothing (tables and indexes IF NOT EXISTS; every purpose CHECK without BACKFILL, whatever
-- its name, is dropped and one named CHECK is added once).
-- Rollback (online; stop or roll back the new cplm-api first): ops/cpm-24-backfill-recalc.rollback.sql - purpose CHECK without
-- BACKFILL, both tables, the sequence and both indexes dropped (revision history lost). It REFUSES, changing nothing, while any
-- analysis_run row has purpose BACKFILL.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

-- analysis_run.purpose gains BACKFILL (every CHECK naming purpose without BACKFILL is replaced by ONE named constraint)
BEGIN;
DO $$
DECLARE c record;
BEGIN
    FOR c IN SELECT conname FROM pg_constraint
             WHERE conrelid = 'analytics.analysis_run'::regclass AND contype = 'c'
               AND pg_get_constraintdef(oid) LIKE '%purpose%'
               AND pg_get_constraintdef(oid) NOT LIKE '%BACKFILL%'
    LOOP
        EXECUTE format('ALTER TABLE analytics.analysis_run DROP CONSTRAINT %I', c.conname);
    END LOOP;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'analytics.analysis_run'::regclass AND conname = 'analysis_run_purpose_check') THEN
        ALTER TABLE analytics.analysis_run ADD CONSTRAINT analysis_run_purpose_check
            CHECK (purpose IN ('REPLAY', 'SHADOW', 'EVIDENCE_RECONSTRUCTION', 'EVALUATE', 'BACKFILL')) NOT VALID;
    END IF;
END $$;
COMMIT;
ALTER TABLE analytics.analysis_run VALIDATE CONSTRAINT analysis_run_purpose_check;

CREATE INDEX IF NOT EXISTS ix_analysis_run_backfill
    ON analytics.analysis_run ((manifest->>'backfill_id'), created_at) WHERE purpose = 'BACKFILL';

COMMENT ON COLUMN analytics.analysis_run.purpose IS
    'REPLAY | SHADOW | EVIDENCE_RECONSTRUCTION | EVALUATE (CHG-102 5c: one loop over one window, evaluated from the historian by the always-running on-demand Flink job; states QUEUED -> RUNNING -> FINISHED | FAILED) | BACKFILL (CHG-233: the bounded recalculation after a backfill; manifest->>''mode'' = FILL_GAPS | RECALCULATE_ALL, missing = FILL_GAPS).';

CREATE TABLE IF NOT EXISTS analytics.cplm_gate_result_revision (
    revision_id       bigserial PRIMARY KEY,
    loop_id           varchar(256) NOT NULL,
    window_kind       varchar(16)  NOT NULL,
    window_end        timestamptz  NOT NULL,
    old_diagnosis     varchar(128),
    old_sample_count  int,
    old_bundle_hash   text,
    old_payload       jsonb,
    analysis_run_id   uuid,
    replaced_at       timestamptz  NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_cplm_gate_result_revision_loop_end
    ON analytics.cplm_gate_result_revision (loop_id, window_end);
CREATE INDEX IF NOT EXISTS ix_cplm_gate_result_revision_replaced
    ON analytics.cplm_gate_result_revision (replaced_at);
COMMENT ON TABLE analytics.cplm_gate_result_revision IS
    'CHG-233: the previous version of a gate result that a recalculation after a backfill replaced in place (INSUFFICIENT_DATA rows, or any row in RECALCULATE_ALL mode). Kept 90 days (decision 2); cplm-api deletes older rows.';

CREATE TABLE IF NOT EXISTS analytics.cplm_kpi_day_invalidation (
    plant_day         date PRIMARY KEY,
    analysis_run_id   uuid,
    invalidated_at    timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE analytics.cplm_kpi_day_invalidation IS
    'CHG-233: a plant day (PlantClock day) holding a recalculated window end; its KPI day is stored again once the row is older than the settle time, then the row is deleted.';

-- cplm-api connects as ams_user: without the owner/grants it cannot store revisions (42501) and the KPI daily pass skips the list.
-- (analysis_run, which gains the CHECK and the index above, is already ams_user's.)
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        ALTER TABLE analytics.cplm_gate_result_revision OWNER TO ams_user;
        ALTER TABLE analytics.cplm_kpi_day_invalidation OWNER TO ams_user;
        GRANT ALL ON analytics.cplm_gate_result_revision, analytics.cplm_kpi_day_invalidation TO ams_user;
        EXECUTE format('GRANT ALL ON SEQUENCE %s TO ams_user',
            pg_get_serial_sequence('analytics.cplm_gate_result_revision', 'revision_id'));
    END IF;
END $$;

-- CHG-235 (Task 4.3 Part B, fix round 1): the live condition write (cplm-api ConditionEventStore.LiveUpsertSql) skips a
-- live condition whose span meets a recalculated one (evidence carries an analysis_run_id), because the backfill topic has
-- no order against the live topic. This partial index holds only recalculated rows, so that check is one probe of a nearly
-- empty index per live record. An index belongs to its table's owner: no grant is needed. cplm-api works without it
-- (the check then walks the loop's rows on idx_condition_event_loop_lower_start), so it is not a hard dependency.
CREATE INDEX IF NOT EXISTS ix_condition_event_recalculated
    ON analytics.condition_event (lower(loop_id), gate, kind, start_ms)
    WHERE (evidence->>'analysis_run_id') IS NOT NULL;

SELECT 'cpm-24 OK | purpose CHECK: ' || coalesce((SELECT string_agg(pg_get_constraintdef(oid), ' ; ') FROM pg_constraint
        WHERE conrelid = 'analytics.analysis_run'::regclass AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%purpose%'), 'NONE (check missing)')
    || ' | revision rows: ' || coalesce((SELECT count(*)::text FROM analytics.cplm_gate_result_revision), 'table missing')
    || ' | invalidation rows: ' || coalesce((SELECT count(*)::text FROM analytics.cplm_kpi_day_invalidation), 'table missing')
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class
        WHERE oid = to_regclass('analytics.cplm_gate_result_revision')), 'table missing')
    || ' | index: ' || coalesce((SELECT 'present' FROM pg_class WHERE oid = to_regclass('analytics.ix_analysis_run_backfill')), 'MISSING')
    || ' | condition index: ' || coalesce((SELECT 'present' FROM pg_class WHERE oid = to_regclass('analytics.ix_condition_event_recalculated')), 'MISSING');
