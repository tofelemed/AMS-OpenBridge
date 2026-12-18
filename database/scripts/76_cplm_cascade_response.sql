-- ═══════════════════════════════════════════════════════════════════════════
-- 76_cplm_cascade_response.sql — loop types Phase 3, System Response (CHG-293; docs/next-release/loop-types-implementation-plan.md
-- section 3 Phase 3): the cascade pair records of the Response job, in traverse_cplm.
--   * analytics.cascade_response_pair: one row per CASCADE_PAIR_RESPONSE record (traverse.cpa.clpm.response.results.v1,
--     record_kind CASCADE_PAIR_RESPONSE): the model-based speed ratio of a cascade (outer / inner effective time, its state,
--     reason and lower bound), the two model events it was built from, and the record verbatim. Keyed by pair_record_id
--     (a re-delivery updates the same row); read newest first per structure (cplm.loop.structure envelope, the structure's
--     response endpoint).
-- Retention: rows older than the RESPONSE row's days (analytics.retention_policy) are deleted by the evidence sweeper,
-- except the newest row of each structure (the one the envelope carries). No RESPONSE row = kept for ever.
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-28-cascade-response.sql (live plant, with its
-- rollback), and cplm-api's start-up schema (Services/Structures/CascadePairSchema.cs).
-- Idempotent: IF NOT EXISTS throughout. Needs 32_ (cpm.loop_registry) and the analytics schema first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

CREATE TABLE IF NOT EXISTS analytics.cascade_response_pair (
    pair_record_id     uuid             PRIMARY KEY,                -- uuid v5 from the engine: a re-delivery updates the same row
    structure_id       uuid             NOT NULL,                   -- cpm.control_structure (no FK: a record is never refused)
    master_loop_id     text,
    slave_loop_id      text,
    speed_ratio        double precision,                            -- outer / inner effective time; null = not resolvable
    speed_ratio_state  text             NOT NULL,                   -- GOOD | ACCEPTABLE | POOR | NOT_RESOLVABLE
    speed_ratio_reason text,                                        -- e.g. INNER_MODEL_MISSING, SAMPLES_TOO_SLOW
    speed_ratio_basis  text             NOT NULL,                   -- MODEL
    ratio_lower_bound  double precision,                            -- set when the inner loop is faster than the samples show
    inner_event_id     uuid,
    outer_event_id     uuid,
    inner_model_state  text,
    outer_model_state  text,
    computed_at_ms     bigint           NOT NULL,
    purpose            text             NOT NULL DEFAULT 'LIVE',
    record             jsonb            NOT NULL,                   -- the CASCADE_PAIR_RESPONSE record as received
    created_at         timestamptz      NOT NULL DEFAULT now());
CREATE INDEX IF NOT EXISTS ix_cascade_response_pair_structure ON analytics.cascade_response_pair (structure_id, computed_at_ms DESC);

-- cplm-api self-heals this DDL at its first pair record (CREATE INDEX IF NOT EXISTS needs the owner): the table goes to the
-- owner of cpm.loop_registry (the role cplm-api runs as), and ams_user gets the grants (as 74_ / cpm-26).
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'cpm.loop_registry'::regclass;
    EXECUTE format('ALTER TABLE analytics.cascade_response_pair OWNER TO %I', o);
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON analytics.cascade_response_pair TO ams_user;
    END IF;
END $$;
