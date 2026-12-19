-- ═══════════════════════════════════════════════════════════════════════════
-- 81_cplm_loop_class.sql — loop types, SME review R02 workstream E (CHG-415, R02 13 / 18, item L5), in traverse_cplm.
--   * cpm.loop_registry gains loop_class (JSONB, nullable): the loop's declared measurement kind and operation class -
--     {"measurementKind":"VOTED_2OO3"|"MEDIAN_SELECTED"|"COMPENSATED","operationClass":"BATCH_RECIPE"} (each key only when
--     not the default DIRECT / CONTINUOUS). NULL = nothing declared. A declared loop is "not supported" (no verdict) until the
--     calculation for it is built (deferred #42). A multi-stage cascade is declared on its CASCADE structures
--     (settings.cascadeLevels), not here.
-- Mirrors: migration/schema/03-traverse_cplm.sql (fresh plant), scripts/cpm-33-loop-class.sql (live plant, with its rollback)
-- and cplm-api's start-up schema (Services/Structures/ControlStructureSchema.cs).
-- Idempotent: IF NOT EXISTS. Needs 74_ (cpm.loop_registry structure columns) first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS loop_class  jsonb;              -- CHG-415: NULL = not declared (DIRECT, CONTINUOUS)
