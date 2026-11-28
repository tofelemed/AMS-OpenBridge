-- CHG-233 (data-gap backfill, Task 3.3): recalculated gate results stored as official results. Additive, re-runnable, online.
--   * analytics.analysis_run.purpose gains BACKFILL (the bounded recalculation run after a backfill; its mode is
--     manifest->>'mode' = FILL_GAPS | RECALCULATE_ALL, missing = FILL_GAPS);
--   * analytics.cplm_gate_result_revision: the old version of a gate result before cplm-api replaced it in place
--     (kept 90 days, deleted by cplm-api's gate-result retention pass, FeaturePartitionMaintenance);
--   * analytics.cplm_kpi_day_invalidation: plant days whose stored KPI day must be stored again after a recalculation;
--   * ix_analysis_run_backfill (Task 3.4): the BACKFILL runs of one backfill (manifest->>'backfill_id');
--   * ix_condition_event_recalculated (CHG-235, Task 4.3 fix round 1): recalculated condition rows only, for the live
--     condition write's superseded check;
--   * owner and grants of the new tables (and the revision sequence) to ams_user, as 66_ / 67_ (Task 3.5).
-- Run before the cplm-api that writes BACKFILL rows starts. Mirrors (Task 3.7): scripts/cpm-24-backfill-recalc.sql (live
-- plant, with its rollback) and migration/schema/03-traverse_cplm.sql (fresh plant).
\c traverse_cplm

-- analysis_run.purpose gains BACKFILL. Every CHECK on the table that names purpose without BACKFILL (68_'s named
-- analysis_run_purpose_check, or an older generated one) is replaced by ONE named constraint (NOT VALID, then VALIDATE:
-- no long lock on a busy table).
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
ALTER TABLE analytics.analysis_run VALIDATE CONSTRAINT analysis_run_purpose_check;

-- Task 3.4: the runs of one backfill (the run-event consumer's "already started" check, the monitor's open runs). Tiny:
-- BACKFILL rows only.
CREATE INDEX IF NOT EXISTS ix_analysis_run_backfill
    ON analytics.analysis_run ((manifest->>'backfill_id'), created_at) WHERE purpose = 'BACKFILL';

COMMENT ON COLUMN analytics.analysis_run.purpose IS
    'REPLAY | SHADOW | EVIDENCE_RECONSTRUCTION | EVALUATE (CHG-102 5c: one loop over one window, evaluated from the historian by the always-running on-demand Flink job; states QUEUED -> RUNNING -> FINISHED | FAILED) | BACKFILL (CHG-233: the bounded recalculation after a backfill; manifest->>''mode'' = FILL_GAPS | RECALCULATE_ALL, missing = FILL_GAPS).';

-- The old version of a gate result, copied in the same transaction that replaces the row in place
-- (one row per replacement; analysis_run_id = the run that replaced it).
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
-- the 90-day retention delete (rows carry the whole old payload, about 7 KB each)
CREATE INDEX IF NOT EXISTS ix_cplm_gate_result_revision_replaced
    ON analytics.cplm_gate_result_revision (replaced_at);
COMMENT ON TABLE analytics.cplm_gate_result_revision IS
    'CHG-233: the previous version of a gate result that a recalculation after a backfill replaced in place (INSUFFICIENT_DATA rows, or any row in RECALCULATE_ALL mode). Kept 90 days (decision 2); cplm-api deletes older rows.';

-- Plant days whose stored KPI day is out of date after a recalculation (written when the run finishes, removed when
-- the day is stored again).
CREATE TABLE IF NOT EXISTS analytics.cplm_kpi_day_invalidation (
    plant_day         date PRIMARY KEY,
    analysis_run_id   uuid,
    invalidated_at    timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE analytics.cplm_kpi_day_invalidation IS
    'CHG-233: a plant day (PlantClock day) holding a recalculated window end; its KPI day is stored again once the row is older than the settle time, then the row is deleted.';

-- Task 3.5 (review M2): cplm-api connects as ams_user (as 66_ / 67_ / 68b_ grant). The new tables and the revision table's
-- bigserial sequence go to it; without the grants cplm-api cannot store revisions (42501) and the KPI daily pass skips the list.
-- (analysis_run, which gains the CHECK and the index above, was granted to ams_user by 53_.)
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
