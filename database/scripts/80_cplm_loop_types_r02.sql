-- ═══════════════════════════════════════════════════════════════════════════
-- 80_cplm_loop_types_r02.sql — loop types, SME review R02 workstream D (CHG-420, CHG-422), in traverse_cplm.
--   * cpm.loop_registry gains required_duty (JSONB, nullable): when the loop must be in its normal mode -
--     {"kind":"ALWAYS"} or {"kind":"EXCEPT_MODES","exceptModes":["AUT",...]} (approved exceptions such as a direct start-up).
--     NULL = not declared (plant item D10 pending): the engine and the KPIs show the known mode time only, no compliance verdict.
--   * analytics.cplm_event_frames gains linked_loop_id (TEXT, nullable): the cascade partner an open episode's finding moved to
--     (the episode stays open, linked, instead of closing as COUNTED_ON_PARTNER). NULL on every other episode.
--   New close reasons (close_reason is VARCHAR(32), no CHECK): DIAGNOSIS_CORRECTED, DEVICE_REPLACED, DEVICE_DECOMMISSIONED.
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-32-loop-types-r02.sql (live plant, with its
-- rollback), and cplm-api's start-up schema (Services/Structures/ControlStructureSchema.cs for required_duty,
-- BackgroundServices/CplmEventFrameService.Schema.cs for linked_loop_id).
-- Idempotent: IF NOT EXISTS throughout. Needs 34_ (analytics.cplm_event_frames) and 74_ (cpm.loop_registry.normal_mode) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS required_duty  jsonb;           -- CHG-420: NULL = not declared (no compliance verdict)
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS linked_loop_id text;            -- CHG-422: the partner the open episode's finding moved to
