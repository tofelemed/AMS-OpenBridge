-- ═══════════════════════════════════════════════════════════════════════════
-- cpm-29-instrument-health-h2.sql — PLANT live upgrade for loop types H2 (CHG-304, CHG-305): the plant version of
-- database/scripts/77_cplm_instrument_health_h2.sql, for the traverse_cplm database.
--   * cpm.instrument_health_mode (+ _history): the watch-only switch. One SITE row (scope_key '*') and optional UNIT overrides
--     (scope_key = cpm.loop_registry.unit); mode WATCH or ENFORCE. No row = WATCH: the engine computes what instrument health
--     would change and reports it, nothing is applied. Every change is a history row (mode_to NULL = unit override cleared,
--     acknowledged_short_watch = switched on before 14 days of watching);
--   * cpm.loop_health_context gains health_mode, link_kind, partner_loop_id, no_comm (sent by the engine; old rows NULL/false);
--   * cpm.instrument_health_effect: per loop window, what health changed (or would change) in the diagnosis, from the Fusion
--     job's HEALTH_EFFECT records; cplm-api deletes rows whose window ended more than 90 days ago;
--   * owner decision O-6: cpm.instrument_link replaces cpm.signal_device_binding_history as the source of cplm.loop.binding.
--     The old rows (open and ended) whose device is in the instrument list are copied into cpm.instrument_link (kind
--     VALVE_POSITIONER for VP, else PRIMARY; note 'migrated from signal_device_binding_history <id>'). The old table stays,
--     readable as history; nothing writes it any more.
-- Cost basis: a few mode rows; one effect row per loop and window (~160 loops x 2 windows a day x 90 days: ~30 000 rows,
-- well under 50 MB). New tables + four nullable / defaulted columns (no table rewrite on PostgreSQL 11+).
--
-- RUN ONLINE (no stop), BEFORE the cplm-api swap (release step PRE_SWAP), as postgres: it alters cpm.loop_health_context,
-- which the cplm-api role may not own (the new cplm-api self-heals the tables but cannot add those columns without it). The
-- ALTER takes a short exclusive lock on cpm.loop_health_context (lock_timeout 10 s: a lock not granted aborts the script with
-- nothing changed; re-run it). Needs cpm-27 (the instrument tables) first. The old cplm-api ignores the new objects.
-- AFTER the swap: POST /api/v1/cpm/instruments/republish-bindings (overwrites the old cplm.loop.binding values).
--   docker exec -i instrumental-postgres psql -U postgres -d traverse_cplm -v ON_ERROR_STOP=1 < ops/cpm-29-instrument-health-h2.sql
-- Idempotent: re-running changes nothing. The plant's old binding table is empty (nothing to copy); the lab has 1 row.
-- Rollback (online; stop the new cplm-api first, it re-creates the DDL): ops/cpm-29-instrument-health-h2.rollback.sql - the
-- three tables and four columns dropped, the copied links deleted (LOST: the switch and its history, the effect rows).
-- ═══════════════════════════════════════════════════════════════════════════
SET lock_timeout = '10s';

BEGIN;
CREATE TABLE IF NOT EXISTS cpm.instrument_health_mode (
    scope_kind VARCHAR(8)   NOT NULL CHECK (scope_kind IN ('SITE', 'UNIT')),
    scope_key  VARCHAR(128) NOT NULL,
    mode       VARCHAR(8)   NOT NULL CHECK (mode IN ('WATCH', 'ENFORCE')),
    changed_by VARCHAR(128) NOT NULL,
    changed_at TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    note       TEXT,
    PRIMARY KEY (scope_kind, scope_key));
CREATE TABLE IF NOT EXISTS cpm.instrument_health_mode_history (
    id                       BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    scope_kind               VARCHAR(8)   NOT NULL CHECK (scope_kind IN ('SITE', 'UNIT')),
    scope_key                VARCHAR(128) NOT NULL,
    mode_from                VARCHAR(8) CHECK (mode_from IN ('WATCH', 'ENFORCE')),
    mode_to                  VARCHAR(8) CHECK (mode_to IN ('WATCH', 'ENFORCE')),
    changed_by               VARCHAR(128) NOT NULL,
    changed_at               TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    note                     TEXT,
    acknowledged_short_watch BOOLEAN      NOT NULL DEFAULT FALSE);
CREATE INDEX IF NOT EXISTS ix_instrument_health_mode_history_at ON cpm.instrument_health_mode_history (changed_at, id);
CREATE TABLE IF NOT EXISTS cpm.instrument_health_effect (
    loop_id           VARCHAR(64) NOT NULL,
    window_kind       VARCHAR(8)  NOT NULL,
    window_start      TIMESTAMPTZ NOT NULL,
    window_end        TIMESTAMPTZ NOT NULL,
    health_mode       TEXT,
    applied           BOOLEAN     NOT NULL DEFAULT FALSE,
    changed           TEXT[]      NOT NULL DEFAULT '{}',
    effects           TEXT[]      NOT NULL DEFAULT '{}',
    with_diagnosis    TEXT,
    without_diagnosis TEXT,
    payload           JSONB       NOT NULL,
    emitted_at        TIMESTAMPTZ NOT NULL,
    received_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (loop_id, window_kind, window_end));
CREATE INDEX IF NOT EXISTS ix_instrument_health_effect_end ON cpm.instrument_health_effect (window_end);
ALTER TABLE cpm.loop_health_context
    ADD COLUMN IF NOT EXISTS health_mode text,
    ADD COLUMN IF NOT EXISTS link_kind text,
    ADD COLUMN IF NOT EXISTS partner_loop_id text,
    ADD COLUMN IF NOT EXISTS no_comm boolean NOT NULL DEFAULT false;

-- (d) owner decision O-6: the old binding rows (open and ended) become instrument links, where the device is in the catalogue.
-- link_id = the old binding_id, so a re-run adds nothing; an overlap with a link already there is skipped (ON CONFLICT DO
-- NOTHING covers the exclusion constraints). The old table and its rows stay, readable as history.
INSERT INTO cpm.instrument_link (link_id, loop_id, signal_role, tag_key, link_kind, valid_from, valid_to, origin, note,
                                 created_by, created_at, ended_by, ended_at)
SELECT b.binding_id, b.loop_id, b.signal_role, i.tag_key,
       CASE WHEN b.signal_role = 'VP' THEN 'VALVE_POSITIONER' ELSE 'PRIMARY' END,
       b.valid_from, b.valid_to, 'USER', 'migrated from signal_device_binding_history ' || b.binding_id::text,
       'cpm-29', NOW(), CASE WHEN b.valid_to IS NULL THEN NULL ELSE 'cpm-29' END, CASE WHEN b.valid_to IS NULL THEN NULL ELSE NOW() END
FROM cpm.signal_device_binding_history b
JOIN cpm.instrument i ON i.tag_key = upper(regexp_replace(b.device_id, '[[:space:]]', '', 'g'))
ORDER BY b.loop_id, b.signal_role, b.valid_from
ON CONFLICT DO NOTHING;
COMMIT;

-- cplm-api self-heals this DDL (CREATE INDEX IF NOT EXISTS needs the owner): the new tables go to the owner of
-- cpm.loop_registry (the role cplm-api runs as), and ams_user gets the grants (as 54_ / cpm-07).
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'cpm.loop_registry'::regclass;
    EXECUTE format('ALTER TABLE cpm.instrument_health_mode OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_health_mode_history OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.instrument_health_effect OWNER TO %I', o);
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.instrument_health_mode, cpm.instrument_health_mode_history, cpm.instrument_health_effect TO ams_user;
        GRANT ALL ON SEQUENCE cpm.instrument_health_mode_history_id_seq TO ams_user;
        GRANT ALL ON cpm.loop_health_context TO ams_user;
    END IF;
END $$;

SELECT 'cpm-29 OK | tables: ' || (SELECT count(*)::text FROM information_schema.tables
        WHERE table_schema = 'cpm' AND table_name IN ('instrument_health_mode', 'instrument_health_mode_history', 'instrument_health_effect'))
    || ' of 3 | context columns: ' || (SELECT count(*)::text FROM information_schema.columns WHERE table_schema = 'cpm'
        AND table_name = 'loop_health_context' AND column_name IN ('health_mode', 'link_kind', 'partner_loop_id', 'no_comm'))
    || ' of 4 | old binding rows: ' || (SELECT count(*)::text FROM cpm.signal_device_binding_history)
    || ' | migrated: ' || (SELECT count(*)::text FROM cpm.instrument_link WHERE note LIKE 'migrated from signal_device_binding_history%')
    || ' | not migrated (device not in the instrument list): ' || (SELECT count(*)::text FROM cpm.signal_device_binding_history b
        WHERE NOT EXISTS (SELECT 1 FROM cpm.instrument i WHERE i.tag_key = upper(regexp_replace(b.device_id, '[[:space:]]', '', 'g'))))
    || ' | not migrated (overlaps a link already there): ' || (SELECT count(*)::text FROM cpm.signal_device_binding_history b
        WHERE EXISTS (SELECT 1 FROM cpm.instrument i WHERE i.tag_key = upper(regexp_replace(b.device_id, '[[:space:]]', '', 'g')))
          AND NOT EXISTS (SELECT 1 FROM cpm.instrument_link l WHERE l.link_id = b.binding_id))
    || ' | mode rows: ' || (SELECT count(*)::text FROM cpm.instrument_health_mode) || ' (none = WATCH everywhere)'
    || ' | owner: ' || coalesce((SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = to_regclass('cpm.instrument_health_mode')), 'table missing');
