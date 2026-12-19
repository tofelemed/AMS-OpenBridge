-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-31-member-signal-roles.sql — PLANT live upgrade for loop types Phase 5 (CHG-357): the plant version of
-- database/scripts/79_cplm_member_signal_roles.sql, for the traverse_cplm database. Widens the signal-role CHECK of
-- cpm.loop_tag_map with the six member-signal roles WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON (declared per loop at go-live,
-- with the DCS tag mapped in the ingestion data source's param_roles). No row changes.
-- Cost: none (a CHECK swap; the ADD validates the existing rows, a few hundred at the plant).
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP), as postgres (the cplm-api role may not own the
-- table; the new cplm-api tries the same at start-up and only logs a notice when it lacks the privilege). Short exclusive
-- lock on cpm.loop_tag_map (lock_timeout 10 s: not granted = the script aborts with nothing changed; re-run it).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-31-member-signal-roles.sql
-- Idempotent: re-running changes nothing. The old cplm-api never writes the new roles.
-- Rollback (online; stop the new cplm-api first): ops/cpm-31-member-signal-roles.rollback.sql - deletes the member-signal
-- rows (LOST: those declarations; the confirmed Phase 5 structures stay but are no longer "ready") and restores the old CHECK.
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
ALTER TABLE cpm.loop_tag_map DROP CONSTRAINT IF EXISTS loop_tag_map_signal_role_check;
ALTER TABLE cpm.loop_tag_map ADD CONSTRAINT loop_tag_map_signal_role_check CHECK (signal_role IN
    ('PV','SP','OP','VP','MODE','STATUS','QUALITY','UPSTREAM','UTILITY','WILD_FLOW','RATIO_SP','VP_B','SEL','FF','FF_ON'));
COMMIT;

SELECT 'cpm-31 OK' AS result, pg_get_constraintdef(oid) AS signal_roles
FROM pg_constraint WHERE conname = 'loop_tag_map_signal_role_check';
