-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-28-cascade-response.sql — PLANT live upgrade for loop types Phase 3, System Response (CHG-293): the plant version of
-- database/scripts/76_cplm_cascade_response.sql, for the traverse_cplm database.
--   * analytics.cascade_response_pair: one row per CASCADE_PAIR_RESPONSE record of the Response job (same live results topic
--     as the G12 results): the model-based speed ratio of a cascade (state, reason, lower bound), the two model events it
--     came from, and the record verbatim. Keyed by pair_record_id (a re-delivery updates the same row).
-- Cost basis: one row (about 2 KB) per new model of either member of a confirmed cascade; a plant has tens of cascades at
-- most. Rows older than the RESPONSE retention days go with the evidence sweep, except the newest row of each structure.
-- New table only; no existing table is altered or locked.
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP). The new cplm-api self-heals the identical DDL at
-- its first pair record, so the order is not critical; this script makes the change visible and checkable before the swap
-- and hands the table to the role cplm-api runs as. The old cplm-api never reads this table (it skips pair records as
-- unparseable).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-28-cascade-response.sql
-- Idempotent: re-running changes nothing.
-- Rollback (online; stop the new cplm-api first, it re-creates the DDL): ops/cpm-28-cascade-response.rollback.sql - the
-- table dropped (LOST: every stored pair record; the engine keeps the speed ratio it last received until the members are
-- republished).
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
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
COMMIT;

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

SELECT 'cpm-28 OK | pair records: ' || coalesce((SELECT count(*)::text FROM analytics.cascade_response_pair), 'table missing')
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = to_regclass('analytics.cascade_response_pair')), 'table missing')
    || ' | indexes: ' || coalesce((SELECT string_agg(indexname, ', ' ORDER BY indexname) FROM pg_indexes
        WHERE schemaname = 'analytics' AND tablename = 'cascade_response_pair'), 'NONE');
