-- ═══════════════════════════════════════════════════════════════════════════
-- 79_cplm_member_signal_roles.sql — loop types Phase 5 (CHG-357): the extra signals of ratio, split range, override and
-- feedforward loops ("member signals") are declared per loop in cpm.loop_tag_map with six new signal roles:
--   WILD_FLOW (wild flow, on a ratio slave)        RATIO_SP (ratio set point, on a ratio slave)
--   VP_B      (valve B position, on a split-range controller)
--   SEL       (selected flag, on an override candidate)
--   FF        (feedforward part of the output)     FF_ON (feedforward on / off), on a feedforward's controlled loop
-- The CHECK of 32_ allowed only the nine standard roles, so the registry refused these. Only the CHECK is widened; no row
-- changes. The DCS tag names stay configuration (registry rows + the ingestion data source's param_roles).
-- Mirrors: migration/schema/03-traverse_cplm.sql (appended), scripts/cpm-31-member-signal-roles.sql (live plant, with its
-- rollback), cplm-api start-up (Services/Structures/MemberSignals.cs widens it where the old CHECK exists).
-- Idempotent. Needs 32_ first.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_cplm

ALTER TABLE cpm.loop_tag_map DROP CONSTRAINT IF EXISTS loop_tag_map_signal_role_check;
ALTER TABLE cpm.loop_tag_map ADD CONSTRAINT loop_tag_map_signal_role_check CHECK (signal_role IN
    ('PV','SP','OP','VP','MODE','STATUS','QUALITY','UPSTREAM','UTILITY','WILD_FLOW','RATIO_SP','VP_B','SEL','FF','FF_ON'));
