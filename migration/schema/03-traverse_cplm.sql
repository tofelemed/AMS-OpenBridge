-- target: traverse_cplm
-- DDL only (cpm + analytics). No Timescale (39_ omitted unless T1-lite).
-- Source: 30_, 32_, 34_, 42_, 44_. CREATE DATABASE is Phase 2.
-- Applied with: psql -d traverse_cplm -v ON_ERROR_STOP=1 -f this file

CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE SCHEMA IF NOT EXISTS cpm;
CREATE SCHEMA IF NOT EXISTS analytics;

-- ── cpm.loop_registry ───────────────────────────────────────────────────────
CREATE TABLE IF NOT EXISTS cpm.loop_registry (
    loop_id              VARCHAR(64) PRIMARY KEY,
    asset_id             UUID,
    display_name         VARCHAR(255) NOT NULL,
    site                 VARCHAR(64)  NOT NULL,
    area                 VARCHAR(64),
    unit                 VARCHAR(64),
    loop_type            VARCHAR(32)  NOT NULL
                         CHECK (loop_type IN ('FIC','PIC','PIC_GAS','PIC_VAPOUR','LIC','TIC','UNKNOWN')),
    criticality          VARCHAR(16)  NOT NULL DEFAULT 'medium'
                         CHECK (criticality IN ('low','medium','high','critical')),
    is_active            BOOLEAN      NOT NULL DEFAULT TRUE,
    monitoring           JSONB        NOT NULL DEFAULT '{"enabled": false}'::jsonb,
    tags                 JSONB        NOT NULL DEFAULT '{}'::jsonb,
    engineering          JSONB        NOT NULL DEFAULT '{}'::jsonb,
    threshold_profile_id VARCHAR(64),
    timezone             VARCHAR(64)  DEFAULT 'UTC',
    created_at           TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_at           TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_cpm_loop_registry_asset ON cpm.loop_registry (asset_id);
CREATE INDEX IF NOT EXISTS idx_cpm_loop_registry_site  ON cpm.loop_registry (site);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cpm_loop_registry_loop_ci ON cpm.loop_registry (lower(loop_id));
CREATE INDEX IF NOT EXISTS idx_cpm_loop_registry_enabled
    ON cpm.loop_registry ((COALESCE((monitoring->>'enabled')::boolean, FALSE)));

CREATE TABLE IF NOT EXISTS cpm.loop_tag_map (
    loop_id         VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    signal_role     VARCHAR(16) NOT NULL
                    CHECK (signal_role IN ('PV','SP','OP','VP','MODE','STATUS','QUALITY','UPSTREAM','UTILITY')),
    uns_path        VARCHAR(512) NOT NULL,
    source_system   VARCHAR(32),
    source_tag      VARCHAR(128),
    unit_conversion JSONB,
    is_active       BOOLEAN NOT NULL DEFAULT TRUE,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (loop_id, signal_role, uns_path)
);
CREATE INDEX IF NOT EXISTS idx_cpm_loop_tag_map_loop ON cpm.loop_tag_map (loop_id);

CREATE TABLE IF NOT EXISTS cpm.loop_tag_catalog (
    site             VARCHAR(64)  NOT NULL,
    area             VARCHAR(64)  NOT NULL DEFAULT '',
    unit             VARCHAR(64)  NOT NULL DEFAULT '',
    source_system    VARCHAR(32)  NOT NULL DEFAULT 'uns',
    raw_tag_name     VARCHAR(256) NOT NULL,
    uns_path         VARCHAR(512),
    data_type        VARCHAR(16)  DEFAULT 'float',
    engineering_unit VARCHAR(32),
    discovered_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (site, area, unit, source_system, raw_tag_name)
);

CREATE TABLE IF NOT EXISTS cpm.threshold_profile (
    profile_id      VARCHAR(64) NOT NULL,
    loop_type       VARCHAR(32) NOT NULL,
    gate_name       VARCHAR(64) NOT NULL,
    pass_threshold  JSONB,
    warn_threshold  JSONB,
    fail_threshold  JSONB,
    is_default      BOOLEAN NOT NULL DEFAULT FALSE,
    effective_from  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    effective_to    TIMESTAMPTZ,
    PRIMARY KEY (profile_id, loop_type, gate_name)
);

CREATE TABLE IF NOT EXISTS cpm.loop_group (
    group_id    VARCHAR(64) PRIMARY KEY,
    group_name  VARCHAR(255) NOT NULL,
    site        VARCHAR(64),
    area        VARCHAR(64),
    unit        VARCHAR(64),
    description TEXT,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS cpm.loop_group_member (
    group_id VARCHAR(64) NOT NULL REFERENCES cpm.loop_group(group_id) ON DELETE CASCADE,
    loop_id  VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    PRIMARY KEY (group_id, loop_id)
);

CREATE TABLE IF NOT EXISTS cpm.loop_link (
    from_loop_id VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    to_loop_id   VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    rel_type     VARCHAR(24) NOT NULL
                 CHECK (rel_type IN ('PEER','UPSTREAM_OF','DOWNSTREAM_OF','CASCADE_PRIMARY','CASCADE_SECONDARY')),
    origin       VARCHAR(16) NOT NULL DEFAULT 'asset-graph',
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (from_loop_id, to_loop_id, rel_type),
    CONSTRAINT chk_loop_link_not_self CHECK (from_loop_id <> to_loop_id)
);
CREATE INDEX IF NOT EXISTS idx_cpm_loop_link_from ON cpm.loop_link (from_loop_id);
CREATE INDEX IF NOT EXISTS idx_cpm_loop_link_to   ON cpm.loop_link (to_loop_id);

CREATE TABLE IF NOT EXISTS cpm.loop_signal_asset (
    loop_id               VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    signal_role           VARCHAR(16) NOT NULL,
    contextual_path       VARCHAR(512) NOT NULL,
    asset_id              UUID NOT NULL,
    created_by_projection BOOLEAN NOT NULL DEFAULT FALSE,
    projected_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (loop_id, signal_role)
);
COMMENT ON TABLE cpm.loop_signal_asset IS
    'Which UNS asset each loop-signal role was projected onto, and whether the projection created it (deletable on unmap) or only overrode it (clear-only).';

-- ── analytics.cplm_gate_results ─────────────────────────────────────────────
CREATE TABLE IF NOT EXISTS analytics.cplm_gate_results (
    id                          BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    loop_id                     VARCHAR(256) NOT NULL,
    window_kind                 VARCHAR(16)  NOT NULL DEFAULT '24h',
    window_start                TIMESTAMPTZ,
    window_end                  TIMESTAMPTZ,
    sample_count                INT,
    mae                         DOUBLE PRECISION,
    rmse                        DOUBLE PRECISION,
    iae                         DOUBLE PRECISION,
    good_error_pct              DOUBLE PRECISION,
    acf_period_s                DOUBLE PRECISION,
    acf_regularity              DOUBLE PRECISION,
    effort_ratio                DOUBLE PRECISION,
    triangularity               DOUBLE PRECISION,
    horch_oddness               DOUBLE PRECISION,
    phase_area_norm_per_cycle   DOUBLE PRECISION,
    corner_score                DOUBLE PRECISION,
    travel_per_day              DOUBLE PRECISION,
    reversals_per_hour          DOUBLE PRECISION,
    harmonic_amplitude_ratio    DOUBLE PRECISION,
    harmonic_energy_ratio       DOUBLE PRECISION,
    diagnosis                   VARCHAR(128),
    severity                    VARCHAR(32),
    confidence                  DOUBLE PRECISION,
    payload                     JSONB NOT NULL DEFAULT '{}'::jsonb,
    source                      VARCHAR(32) NOT NULL DEFAULT 'flink',
    created_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_gate_results_window
    ON analytics.cplm_gate_results (loop_id, window_kind, window_end, source);
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_loop_time
    ON analytics.cplm_gate_results (loop_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_loop_kind_end
    ON analytics.cplm_gate_results (loop_id, window_kind, window_end DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_loop_lower
    ON analytics.cplm_gate_results (lower(loop_id));
-- CHG-023: fleet "latest verdict per loop" probes (newest real verdict / newest any row).
-- Mirrors src/services/cplm-api/Data/FleetLatestSql.cs; live plants get them from
-- scripts/cpm-04-fleet-latest-indexes.sql (CONCURRENTLY) before the image swap.
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_latest_real
    ON analytics.cplm_gate_results (lower(loop_id), window_kind, window_end DESC NULLS LAST, created_at DESC)
    WHERE diagnosis IS NOT NULL AND diagnosis <> 'INSUFFICIENT_DATA';
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_latest_any
    ON analytics.cplm_gate_results (lower(loop_id), window_kind, window_end DESC NULLS LAST, created_at DESC);
-- CHG-023: /calculations reads the engine versions from the newest row; without this it
-- detoasted every payload in the table (30 s -> HTTP 500 at plant size).
CREATE INDEX IF NOT EXISTS idx_cplm_gate_results_created_at
    ON analytics.cplm_gate_results (created_at DESC);

CREATE OR REPLACE VIEW analytics.cplm_gate_latest AS
SELECT DISTINCT ON (loop_id, window_kind) *
FROM analytics.cplm_gate_results
ORDER BY loop_id, window_kind,
         (diagnosis IS NOT NULL AND diagnosis <> 'INSUFFICIENT_DATA') DESC,
         window_end DESC NULLS LAST,
         created_at DESC;

CREATE TABLE IF NOT EXISTS analytics.cplm_short_feature_results (
    id                  BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    loop_id             VARCHAR(256) NOT NULL,
    window_kind         VARCHAR(16)  NOT NULL,
    window_start        TIMESTAMPTZ,
    window_end          TIMESTAMPTZ,
    sample_count        INT,
    iae                 DOUBLE PRECISION,
    ise                 DOUBLE PRECISION,
    mae                 DOUBLE PRECISION,
    rmse                DOUBLE PRECISION,
    good_error_pct      DOUBLE PRECISION,
    effort_ratio        DOUBLE PRECISION,
    travel_per_day      DOUBLE PRECISION,
    reversals_per_hour  DOUBLE PRECISION,
    auto_pct            DOUBLE PRECISION,
    completeness        DOUBLE PRECISION,
    payload             JSONB NOT NULL DEFAULT '{}'::jsonb,
    source              VARCHAR(32) NOT NULL DEFAULT 'flink',
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_short_window
    ON analytics.cplm_short_feature_results (loop_id, window_kind, window_end, source);
CREATE INDEX IF NOT EXISTS idx_cplm_short_loop_kind_time
    ON analytics.cplm_short_feature_results (loop_id, window_kind, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_short_loop_kind_end
    ON analytics.cplm_short_feature_results (loop_id, window_kind, window_end DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_short_loop_lower
    ON analytics.cplm_short_feature_results (lower(loop_id));
CREATE INDEX IF NOT EXISTS idx_cplm_short_created_at
    ON analytics.cplm_short_feature_results (created_at);

CREATE OR REPLACE VIEW analytics.cplm_short_feature_latest AS
SELECT DISTINCT ON (loop_id, window_kind) *
FROM analytics.cplm_short_feature_results
ORDER BY loop_id, window_kind,
         (COALESCE(completeness, 0) >= 0.95 AND COALESCE(sample_count, 0) >= 10) DESC,
         created_at DESC;

CREATE TABLE IF NOT EXISTS analytics.cplm_long_feature_results (
    id                          BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    loop_id                     VARCHAR(256) NOT NULL,
    window_kind                 VARCHAR(16)  NOT NULL,
    window_start                TIMESTAMPTZ,
    window_end                  TIMESTAMPTZ,
    sample_count                INT,
    acf_period_s                DOUBLE PRECISION,
    acf_regularity              DOUBLE PRECISION,
    effort_ratio                DOUBLE PRECISION,
    triangularity               DOUBLE PRECISION,
    horch_oddness               DOUBLE PRECISION,
    corner_score                DOUBLE PRECISION,
    travel_per_day              DOUBLE PRECISION,
    reversals_per_hour          DOUBLE PRECISION,
    harmonic_amplitude_ratio    DOUBLE PRECISION,
    harmonic_energy_ratio       DOUBLE PRECISION,
    payload                     JSONB NOT NULL DEFAULT '{}'::jsonb,
    source                      VARCHAR(32) NOT NULL DEFAULT 'flink',
    created_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_long_window
    ON analytics.cplm_long_feature_results (loop_id, window_kind, window_end, source);
CREATE INDEX IF NOT EXISTS idx_cplm_long_loop_kind_time
    ON analytics.cplm_long_feature_results (loop_id, window_kind, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_long_loop_kind_end
    ON analytics.cplm_long_feature_results (loop_id, window_kind, window_end DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_long_loop_lower
    ON analytics.cplm_long_feature_results (lower(loop_id));
CREATE INDEX IF NOT EXISTS idx_cplm_long_created_at
    ON analytics.cplm_long_feature_results (created_at);

CREATE OR REPLACE VIEW analytics.cplm_long_feature_latest AS
SELECT DISTINCT ON (loop_id, window_kind) *
FROM analytics.cplm_long_feature_results
ORDER BY loop_id, window_kind, created_at DESC;

CREATE TABLE IF NOT EXISTS analytics.cplm_event_frames (
    id                       BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    loop_id                  VARCHAR(256) NOT NULL,
    window_kind              VARCHAR(16)  NOT NULL,
    family                   VARCHAR(64)  NOT NULL,
    opened_at                TIMESTAMPTZ  NOT NULL,
    closed_at                TIMESTAMPTZ,
    peak_diagnosis           VARCHAR(128) NOT NULL,
    peak_confidence          DOUBLE PRECISION NOT NULL DEFAULT 0,
    last_diagnosis           VARCHAR(128),
    last_confidence          DOUBLE PRECISION,
    severity                 VARCHAR(32),
    window_count             INT NOT NULL DEFAULT 1,
    ack_state                VARCHAR(24) NOT NULL DEFAULT 'UNACKNOWLEDGED'
                             CHECK (ack_state IN ('UNACKNOWLEDGED','ACKNOWLEDGED','SHELVED')),
    acked_by                 VARCHAR(128),
    acked_at                 TIMESTAMPTZ,
    shelve_until             TIMESTAMPTZ,
    note                     TEXT,
    calculation_version      VARCHAR(32),
    dynamics_profile_version VARCHAR(32),
    mirrored_alarm_id        VARCHAR(128),
    created_at               TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at               TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_event_frames_open
    ON analytics.cplm_event_frames (loop_id, window_kind, family)
    WHERE closed_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_time
    ON analytics.cplm_event_frames (loop_id, opened_at DESC);
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_open
    ON analytics.cplm_event_frames (closed_at, ack_state) WHERE closed_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_lower
    ON analytics.cplm_event_frames (lower(loop_id));
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_loop_lower_opened
    ON analytics.cplm_event_frames (lower(loop_id), opened_at DESC);
-- Part 1b (Task 1F.1, R10 / NR-029 / NR-030): availability vs condition on event frames.
-- A window the engine could not judge marks the episode UNOBSERVABLE and leaves the condition
-- OPEN; only an evaluable fault-free result with >= recovery_support_s of qualified support
-- closes it; overlapping windows add only their non-overlapping support (support union).
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS availability_state   VARCHAR(16) NOT NULL DEFAULT 'OBSERVED',
    ADD COLUMN IF NOT EXISTS condition_state      VARCHAR(16) NOT NULL DEFAULT 'OPEN',
    ADD COLUMN IF NOT EXISTS result_revision      INT         NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS qualified_support_ms BIGINT      NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS support_until        TIMESTAMPTZ,
    ADD COLUMN IF NOT EXISTS close_reason         VARCHAR(32);
UPDATE analytics.cplm_event_frames SET condition_state = 'CLOSED'
    WHERE closed_at IS NOT NULL AND condition_state = 'OPEN';
COMMENT ON COLUMN analytics.cplm_event_frames.availability_state IS
    'v2.5 R10: OBSERVED | UNOBSERVABLE - whether the newest result could judge the loop; independent of the condition.';
COMMENT ON COLUMN analytics.cplm_event_frames.qualified_support_ms IS
    'v2.5 NR-029: union of the qualified support the episode rests on; overlapping windows counted once.';

COMMENT ON TABLE analytics.cplm_event_frames IS
    'Durable CPLM diagnosis episodes. Derived from cplm_gate_results and rebuildable; ack/shelve state is operator input and is not.';

-- CHG-032 (60_cplm_event_shelving.sql): the shelf is its own lifecycle (NONE | SHELVED | EXPIRED),
-- independent of ack_state, with the per-episode action history.
-- ── 1. The shelf's own columns ───────────────────────────────────────────────
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS shelf_state   VARCHAR(16) NOT NULL DEFAULT 'NONE',
    ADD COLUMN IF NOT EXISTS shelved_by    VARCHAR(128),
    ADD COLUMN IF NOT EXISTS shelved_at    TIMESTAMPTZ,
    ADD COLUMN IF NOT EXISTS shelve_reason TEXT;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_cplm_event_frames_shelf_state') THEN
        ALTER TABLE analytics.cplm_event_frames
            ADD CONSTRAINT ck_cplm_event_frames_shelf_state
            CHECK (shelf_state IN ('NONE', 'SHELVED', 'EXPIRED'));
    END IF;
END $$;

-- The sweep scans only live shelves; keep the index partial so it stays tiny.
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_shelved
    ON analytics.cplm_event_frames (shelve_until)
    WHERE shelf_state = 'SHELVED';

COMMENT ON COLUMN analytics.cplm_event_frames.shelf_state IS
    'CHG-032: NONE | SHELVED | EXPIRED. Independent of ack_state: an acknowledged episode can be shelved; an unshelved one keeps its ack.';
COMMENT ON COLUMN analytics.cplm_event_frames.shelve_reason IS
    'CHG-032: why the episode was shelved (required by the API); note stays the acknowledgement note.';

-- ── 2. Operator action history ───────────────────────────────────────────────
CREATE TABLE IF NOT EXISTS analytics.cplm_event_actions (
    id        BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    event_id  BIGINT      NOT NULL REFERENCES analytics.cplm_event_frames (id) ON DELETE CASCADE,
    action    VARCHAR(24) NOT NULL
              CHECK (action IN ('ACKNOWLEDGED', 'SHELVED', 'SHELVE_UPDATED', 'UNSHELVED', 'SHELVE_EXPIRED')),
    actor     VARCHAR(128) NOT NULL,
    at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    until     TIMESTAMPTZ,
    reason    TEXT
);
CREATE INDEX IF NOT EXISTS idx_cplm_event_actions_event
    ON analytics.cplm_event_actions (event_id, at DESC);
COMMENT ON TABLE analytics.cplm_event_actions IS
    'CHG-032: every operator (or sweeper) action on an episode, oldest first by at. Operator input: not rebuildable.';

-- ── 3. Convert legacy shelves (ack_state = 'SHELVED') ────────────────────────
-- The old shelve wrote the shelver into acked_by / acked_at and the reason into
-- note. Move those to the shelf's columns, record the SHELVED action, and leave
-- the episode UNACKNOWLEDGED: a shelf never meant "reviewed".
INSERT INTO analytics.cplm_event_actions (event_id, action, actor, at, until, reason)
SELECT id, 'SHELVED', COALESCE(acked_by, 'unknown'), COALESCE(acked_at, updated_at), shelve_until, note
FROM analytics.cplm_event_frames
WHERE ack_state = 'SHELVED';

UPDATE analytics.cplm_event_frames
SET shelf_state   = CASE WHEN shelve_until IS NOT NULL AND shelve_until > NOW() THEN 'SHELVED' ELSE 'EXPIRED' END,
    shelved_by    = acked_by,
    shelved_at    = acked_at,
    shelve_reason = note,
    note          = NULL,
    ack_state     = 'UNACKNOWLEDGED',
    acked_by      = NULL,
    acked_at      = NULL,
    updated_at    = NOW()
WHERE ack_state = 'SHELVED';

-- Past acknowledgements get their history row once (re-runs find it present).
INSERT INTO analytics.cplm_event_actions (event_id, action, actor, at, reason)
SELECT f.id, 'ACKNOWLEDGED', COALESCE(f.acked_by, 'unknown'), COALESCE(f.acked_at, f.updated_at), f.note
FROM analytics.cplm_event_frames f
WHERE f.ack_state = 'ACKNOWLEDGED'
  AND NOT EXISTS (SELECT 1 FROM analytics.cplm_event_actions a WHERE a.event_id = f.id AND a.action = 'ACKNOWLEDGED');

-- ── v2.5 (Task 1D.5) — fast-path condition events (mirror of database/scripts/53, part 1) ──
CREATE TABLE IF NOT EXISTS analytics.condition_event (
    loop_id        VARCHAR(256) NOT NULL,
    gate           VARCHAR(8)   NOT NULL,
    kind           VARCHAR(32)  NOT NULL,
    start_ms       BIGINT       NOT NULL,
    last_ms        BIGINT       NOT NULL,
    end_ms         BIGINT,
    state          VARCHAR(16)  NOT NULL,
    close_reason   VARCHAR(32)  NOT NULL DEFAULT '',
    duration_s     DOUBLE PRECISION NOT NULL DEFAULT 0,
    evidence       JSONB        NOT NULL DEFAULT '{}'::jsonb,
    emitted_at_ms  BIGINT,
    source_commit  VARCHAR(64),
    jar_sha256     VARCHAR(64),
    created_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (loop_id, gate, kind, start_ms)
);
CREATE INDEX IF NOT EXISTS idx_condition_event_loop_lower_start
    ON analytics.condition_event (lower(loop_id), start_ms DESC);
CREATE INDEX IF NOT EXISTS idx_condition_event_open
    ON analytics.condition_event (state) WHERE state <> 'CLOSED';

-- Part 2 (Task 1G.1, R19 / R26 / spec §1.6): run identity on the EXISTING v1 result rows.
-- The v1 row IS the method run: it gains an immutable identity instead of a parallel table.
-- method_run_ids = {gate: uuid} (deterministic v5 per gate), bundle_hash = the configuration
-- the result was computed under ('legacy' when written by a pre-v2.5 jar), purpose =
-- LIVE | REPLAY | SHADOW | EVIDENCE_RECONSTRUCTION, analysis_run_id links non-LIVE rows to
-- their run. DEFAULTs are metadata-only in PG >= 11: no table rewrite.
DO $$ DECLARE t text; BEGIN
  FOREACH t IN ARRAY ARRAY['cplm_gate_results','cplm_short_feature_results','cplm_long_feature_results'] LOOP
    EXECUTE format('ALTER TABLE analytics.%I
      ADD COLUMN IF NOT EXISTS method_run_ids   jsonb NOT NULL DEFAULT ''{}''::jsonb,
      ADD COLUMN IF NOT EXISTS bundle_hash      text  NOT NULL DEFAULT ''legacy'',
      ADD COLUMN IF NOT EXISTS context_revision int   NOT NULL DEFAULT 0,
      ADD COLUMN IF NOT EXISTS result_revision  int   NOT NULL DEFAULT 1,
      ADD COLUMN IF NOT EXISTS purpose          text  NOT NULL DEFAULT ''LIVE'',
      ADD COLUMN IF NOT EXISTS analysis_run_id  uuid,
      ADD COLUMN IF NOT EXISTS source_commit    text,
      ADD COLUMN IF NOT EXISTS jar_sha256       text,
      ADD COLUMN IF NOT EXISTS dataset_hash     text', t);
  END LOOP; END $$;
CREATE INDEX IF NOT EXISTS ix_cplm_gate_results_method_run_ids
    ON analytics.cplm_gate_results USING gin (method_run_ids);
CREATE INDEX IF NOT EXISTS ix_cplm_gate_results_analysis_run
    ON analytics.cplm_gate_results (analysis_run_id) WHERE analysis_run_id IS NOT NULL;

-- Part 2b: a different configuration is a NEW row, never an overwrite. The unique key gains
-- bundle_hash. The cplm-api consumer's ON CONFLICT target changes with it (same release):
-- in the plant this block runs with cplm-api STOPPED, right before the new image starts
-- (scripts/cpm-07b-v25-result-key.sql); the lab applies it here.
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_gate_results_window_bundle
    ON analytics.cplm_gate_results (loop_id, window_kind, window_end, source, bundle_hash);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_short_window_bundle
    ON analytics.cplm_short_feature_results (loop_id, window_kind, window_end, source, bundle_hash);
CREATE UNIQUE INDEX IF NOT EXISTS uq_cplm_long_window_bundle
    ON analytics.cplm_long_feature_results (loop_id, window_kind, window_end, source, bundle_hash);
DROP INDEX IF EXISTS analytics.uq_cplm_gate_results_window;
DROP INDEX IF EXISTS analytics.uq_cplm_short_window;
DROP INDEX IF EXISTS analytics.uq_cplm_long_window;
-- The planner's statistics reference the dropped indexes until the next ANALYZE; without this the
-- latest-row probes may pick a wrong index for minutes after the swap.
ANALYZE analytics.cplm_gate_results;
ANALYZE analytics.cplm_short_feature_results;
ANALYZE analytics.cplm_long_feature_results;


-- Part 3 (Task 1G.1): the run registry - the control plane for REPLAY / SHADOW /
-- EVIDENCE_RECONSTRUCTION (LIVE rows have analysis_run_id NULL). Replaces the
-- payload->>'replay_id' convention.
CREATE TABLE IF NOT EXISTS analytics.analysis_run (
    analysis_run_id   uuid PRIMARY KEY,
    tenant_id         text NOT NULL DEFAULT 'default',
    site              text NOT NULL DEFAULT '',
    loop_id           text NOT NULL,
    purpose           text NOT NULL CHECK (purpose IN ('REPLAY','SHADOW','EVIDENCE_RECONSTRUCTION')),
    requested_from_ms bigint,
    requested_to_ms   bigint,
    actual_from_ms    bigint,
    actual_to_ms      bigint,
    dataset_hash      text,
    bundle_hash       text,
    context_revision  int,
    source_commit     text,
    jar_sha256        text,
    state             text NOT NULL DEFAULT 'CREATED',
    flink_job_id      text,
    created_by        text,
    created_at        timestamptz NOT NULL DEFAULT now(),
    finished_at       timestamptz,
    error             text,
    manifest          jsonb NOT NULL DEFAULT '{}'::jsonb
);
CREATE INDEX IF NOT EXISTS ix_analysis_run_loop_created
    ON analytics.analysis_run (lower(loop_id), created_at DESC);
CREATE INDEX IF NOT EXISTS ix_analysis_run_idempotency
    ON analytics.analysis_run ((manifest->>'idempotency_key')) WHERE manifest ? 'idempotency_key';

-- Part 4 (Task 1G.1): evidence (arrays) - keyed by the per-gate method_run_id;
-- gate_result_id is the cheap join to the v1 row once it exists.
CREATE TABLE IF NOT EXISTS analytics.evidence_manifest (
    evidence_id          uuid PRIMARY KEY,
    method_run_id        uuid NOT NULL,
    gate_result_id       bigint,   -- resolved by the reconciler; no FK (the v1 tables carry no unique id constraint everywhere)
    gate_id              text NOT NULL,
    artifact_kind        text NOT NULL,
    role_or_path         text,
    x_quantity           text, x_unit text, y_quantity text, y_unit text,
    data_type            text NOT NULL DEFAULT 'f64',
    columns              jsonb NOT NULL DEFAULT '["x","y"]'::jsonb,
    encoding             text NOT NULL DEFAULT 'f64le+gzip',
    calculation_samples  int,
    display_points       int,
    chunk_count          int NOT NULL,
    total_bytes          bigint NOT NULL,
    sha256               text NOT NULL,
    chunk_sha256         jsonb NOT NULL DEFAULT '[]'::jsonb,
    readiness            text NOT NULL DEFAULT 'PENDING' CHECK (readiness IN ('PENDING','COMPLETE','FAILED','EXPIRED')),
    readiness_reason     text,
    provenance           jsonb NOT NULL DEFAULT '{}'::jsonb,
    retention_class      text NOT NULL DEFAULT 'STANDARD',
    pinned               boolean NOT NULL DEFAULT false,
    source_commit        text,
    jar_sha256           text,
    created_at           timestamptz NOT NULL DEFAULT now(),
    completed_at         timestamptz
);
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_method_run ON analytics.evidence_manifest (method_run_id);
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_readiness ON analytics.evidence_manifest (readiness, created_at);
-- the evidence reconciler's manifest side (mirror of database/scripts/53): the still-unlinked recent manifests
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_unlinked
    ON analytics.evidence_manifest (created_at) WHERE gate_result_id IS NULL;
-- the retention sweeper's side (2026-09-25): the not-yet-expired, unpinned manifests by class and age
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_retention_due
    ON analytics.evidence_manifest (retention_class, created_at) WHERE pinned = FALSE AND readiness <> 'EXPIRED';
-- the analysis-run read's side (2026-09-25): a run's manifests by provenance->>'analysis_run_id'
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_analysis_run
    ON analytics.evidence_manifest ((provenance->>'analysis_run_id')) WHERE (provenance->>'analysis_run_id') IS NOT NULL;
CREATE TABLE IF NOT EXISTS analytics.evidence_chunk (
    evidence_id  uuid NOT NULL REFERENCES analytics.evidence_manifest(evidence_id) ON DELETE CASCADE,
    chunk_no     int NOT NULL,
    byte_length  int NOT NULL,
    sha256       text NOT NULL,
    payload      bytea NOT NULL,
    PRIMARY KEY (evidence_id, chunk_no)
);
CREATE TABLE IF NOT EXISTS analytics.retention_policy (
    record_class text PRIMARY KEY,
    days         int
);
INSERT INTO analytics.retention_policy (record_class, days) VALUES ('STANDARD', 90), ('PINNED', NULL)
    ON CONFLICT (record_class) DO NOTHING;

-- ── 54_cpm_instrument_bindings (v2.5 1H.3-1H.5): device bindings + Instrumental health mirror ──
CREATE EXTENSION IF NOT EXISTS btree_gist;
CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE TABLE IF NOT EXISTS cpm.signal_device_binding_history (
    binding_id       uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id        text NOT NULL DEFAULT 'default',
    site             text NOT NULL DEFAULT '',
    loop_id          VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    signal_role      text NOT NULL CHECK (signal_role IN ('PV','SP','OP','VP','MODE')),
    device_id        text NOT NULL,
    installation_id  text,
    source_id        text NOT NULL,
    valid_from       timestamptz NOT NULL,
    valid_to         timestamptz,                       -- half-open [valid_from, valid_to); NULL = open
    approved_by      text NOT NULL,
    approved_at      timestamptz NOT NULL DEFAULT now(),
    note             text,
    CONSTRAINT ck_binding_range CHECK (valid_to IS NULL OR valid_to > valid_from)
);
-- One primary binding per signal and time (spec §4.2): accidental overlapping primaries are refused
-- by the database itself; legitimate redundancy is modelled explicitly, never by overlap.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_binding_no_overlap') THEN
        ALTER TABLE cpm.signal_device_binding_history ADD CONSTRAINT ex_binding_no_overlap
            EXCLUDE USING gist (loop_id WITH =, signal_role WITH =, tstzrange(valid_from, valid_to, '[)') WITH &&);
    END IF;
END $$;
CREATE INDEX IF NOT EXISTS ix_binding_loop_role_from ON cpm.signal_device_binding_history (loop_id, signal_role, valid_from DESC);
CREATE INDEX IF NOT EXISTS ix_binding_device ON cpm.signal_device_binding_history (device_id, valid_from DESC);

CREATE TABLE IF NOT EXISTS cpm.instrument_health_observation (
    observation_id         text NOT NULL,
    tenant_id              text NOT NULL,
    site                   text NOT NULL,
    source_id              text NOT NULL,
    device_id              text NOT NULL DEFAULT '',
    message_kind           text NOT NULL,
    producer_id            text NOT NULL DEFAULT '',
    producer_epoch         bigint NOT NULL DEFAULT 0,
    sequence               bigint NOT NULL DEFAULT 0,
    state_revision         bigint NOT NULL DEFAULT 0,
    state_complete         boolean NOT NULL DEFAULT false,
    observed_at            timestamptz,
    verified_at            timestamptz,
    published_at           timestamptz,
    received_at            timestamptz NOT NULL,
    mqtt_retained          boolean NOT NULL DEFAULT false,
    authenticated_producer text,
    gateway_flags          text[] NOT NULL DEFAULT '{}',
    active_flags           text[] NOT NULL DEFAULT '{}',
    collection_state       text NOT NULL DEFAULT 'UNKNOWN',
    measurement_impact     text NOT NULL DEFAULT 'UNKNOWN',
    payload                jsonb NOT NULL,
    interpretation_version int NOT NULL DEFAULT 1,
    PRIMARY KEY (tenant_id, site, source_id, observation_id)
);
CREATE INDEX IF NOT EXISTS ix_iho_device_observed ON cpm.instrument_health_observation (tenant_id, site, device_id, observed_at DESC);

CREATE TABLE IF NOT EXISTS cpm.device_health_interval (
    interval_id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id              text NOT NULL,
    site                   text NOT NULL,
    device_id              text NOT NULL,
    from_at                timestamptz NOT NULL,
    to_at                  timestamptz,
    boundary_kind          text NOT NULL,              -- NEWER_STATE | FRESHNESS_EXPIRED | SOURCE_OFFLINE | OPEN
    active_flags           text[] NOT NULL DEFAULT '{}',
    collection_state       text NOT NULL,
    measurement_impact     text NOT NULL,
    health_state_id        text NOT NULL,
    affected_variable_ids  text[] NOT NULL DEFAULT '{}',
    from_observation_id    text NOT NULL,
    revision               int NOT NULL DEFAULT 1,
    recorded_at            timestamptz NOT NULL DEFAULT now(),
    UNIQUE (tenant_id, site, device_id, from_at, revision)
);
CREATE INDEX IF NOT EXISTS ix_dhi_device_time ON cpm.device_health_interval (tenant_id, site, device_id, from_at DESC);

CREATE TABLE IF NOT EXISTS cpm.loop_health_context (
    loop_id                 VARCHAR(64) NOT NULL,
    signal_role             text NOT NULL,
    device_id               text NOT NULL DEFAULT '',
    binding_id              text NOT NULL DEFAULT '',
    from_at                 timestamptz NOT NULL,
    to_at                   timestamptz,
    eligibility             text NOT NULL,               -- ELIGIBLE | LIMITED | INELIGIBLE | UNKNOWN | NOT_CONFIGURED
    descriptive_eligibility text NOT NULL,
    reason                  text NOT NULL DEFAULT '',
    health_state_id         text NOT NULL DEFAULT '',
    active_flags            text[] NOT NULL DEFAULT '{}',
    collection_state        text NOT NULL DEFAULT 'UNKNOWN',
    measurement_impact      text NOT NULL DEFAULT 'UNKNOWN',
    interval_revision       int NOT NULL DEFAULT 0,
    emitted_at              timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (loop_id, signal_role, from_at, interval_revision)
);
CREATE INDEX IF NOT EXISTS ix_lhc_loop_from ON cpm.loop_health_context (lower(loop_id), from_at DESC);

CREATE TABLE IF NOT EXISTS cpm.source_availability (
    tenant_id    text NOT NULL,
    site         text NOT NULL,
    source_id    text NOT NULL,
    state        text NOT NULL,
    since_at     timestamptz NOT NULL,
    received_at  timestamptz NOT NULL,
    last_will    boolean NOT NULL DEFAULT false,
    PRIMARY KEY (tenant_id, site, source_id, since_at)
);


COMMENT ON TABLE analytics.condition_event IS
    'v2.5 fast-path G10 limit-dwell / G11 freeze conditions from CplmConditionStreamJob. Evidence, not verdicts; rebuildable from Kafka within retention.';


-- ---- v2.5 Task 2B.2: G12 system-response tables (mirror of database/scripts/55_cplm_response.sql) ----


CREATE TABLE IF NOT EXISTS analytics.response_event (
    event_id          uuid PRIMARY KEY,
    loop_id           VARCHAR(256) NOT NULL,
    method_run_id     uuid NOT NULL,
    event_type        VARCHAR(48)  NOT NULL,
    path_id           VARCHAR(32)  NOT NULL,
    t0_ms             BIGINT       NOT NULL,
    t_end_ms          BIGINT,
    capture_state     VARCHAR(24)  NOT NULL,                 -- COMPLETE | CENSORED | REJECTED
    censor_reason     VARCHAR(64)  NOT NULL DEFAULT '',
    evaluation_state  VARCHAR(24)  NOT NULL,                 -- WAITING | EVALUATED | CENSORED | REJECTED
    eligibility       VARCHAR(24)  NOT NULL,
    finding           VARCHAR(64)  NOT NULL DEFAULT 'NONE',
    model_state       VARCHAR(24)  NOT NULL DEFAULT 'NONE',
    purpose           VARCHAR(32)  NOT NULL DEFAULT 'LIVE',
    analysis_run_id   uuid,
    bundle_hash       VARCHAR(80)  NOT NULL DEFAULT 'legacy',
    context_revision  INT          NOT NULL DEFAULT 0,
    result_revision   INT          NOT NULL DEFAULT 1,
    dataset_hash      VARCHAR(80),
    source_commit     VARCHAR(64),
    jar_sha256        VARCHAR(64),
    result            JSONB        NOT NULL,                 -- the full G12Result record
    emitted_at_ms     BIGINT,
    created_at        timestamptz  NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_response_event_loop_t0 ON analytics.response_event (lower(loop_id), t0_ms DESC);
CREATE INDEX IF NOT EXISTS ix_response_event_method_run ON analytics.response_event (method_run_id);
CREATE INDEX IF NOT EXISTS ix_response_event_purpose ON analytics.response_event (purpose, loop_id);
CREATE INDEX IF NOT EXISTS ix_response_event_created ON analytics.response_event (created_at);   -- CHG-049: retention purge
-- CHG-049 (final review I3): the RESPONSE retention row (response_event / response_metric, read by the evidence sweeper)
INSERT INTO analytics.retention_policy (record_class, days) VALUES ('RESPONSE', 14) ON CONFLICT (record_class) DO NOTHING;
-- CHG-091: CENSORED response events (rejected captures) keep 3 days, not the 14 of RESPONSE
INSERT INTO analytics.retention_policy (record_class, days) VALUES ('RESPONSE_CENSORED', 3) ON CONFLICT (record_class) DO NOTHING;

-- One row per (method run, quantity): the 52 catalogue quantities, null WITH reason.
CREATE TABLE IF NOT EXISTS analytics.response_metric (
    method_run_id     uuid         NOT NULL,
    quantity_id       VARCHAR(48)  NOT NULL,
    value             DOUBLE PRECISION,
    unit              VARCHAR(32)  NOT NULL,
    path_id           VARCHAR(32)  NOT NULL DEFAULT '',
    uncertainty       DOUBLE PRECISION,
    method            VARCHAR(64)  NOT NULL DEFAULT '',
    support_from_ms   BIGINT,
    support_to_ms     BIGINT,
    config_hash       VARCHAR(80)  NOT NULL DEFAULT 'legacy',
    reason            VARCHAR(80)  NOT NULL DEFAULT '',
    PRIMARY KEY (method_run_id, quantity_id)
);

-- A candidate / validated path model with its governance state. Never "latest": read as-of.
CREATE TABLE IF NOT EXISTS analytics.system_model (
    model_id               uuid PRIMARY KEY,
    loop_id                VARCHAR(256) NOT NULL,
    path_id                VARCHAR(32)  NOT NULL,
    family                 VARCHAR(32)  NOT NULL,
    parameters             JSONB        NOT NULL,            -- catalogue quantities of the model
    estimator              VARCHAR(64)  NOT NULL DEFAULT '',
    uncertainty_method     VARCHAR(32)  NOT NULL DEFAULT 'COVARIANCE',
    training_support       JSONB        NOT NULL DEFAULT '{}'::jsonb,
    validation_support     JSONB        NOT NULL DEFAULT '{}'::jsonb,
    model_state            VARCHAR(24)  NOT NULL CHECK (model_state IN ('CANDIDATE','VALIDATED','ACTIVE_BASELINE','REJECTED','EXPIRED','SUPERSEDED')),
    approved_domain        JSONB        NOT NULL DEFAULT '{}'::jsonb,
    controller_snapshot_id uuid,
    context_revision       INT          NOT NULL DEFAULT 0,
    created_from_event     uuid,
    method_run_id          uuid,
    bundle_hash            VARCHAR(80)  NOT NULL DEFAULT 'legacy',
    revision               INT          NOT NULL DEFAULT 1,  -- bumps on every review (If-Match)
    reviewed_by            VARCHAR(128),
    reviewed_at            timestamptz,
    review_note            TEXT,
    created_at             timestamptz  NOT NULL DEFAULT now(),
    superseded_by          uuid
);
CREATE INDEX IF NOT EXISTS ix_system_model_loop ON analytics.system_model (lower(loop_id), created_at DESC);

CREATE TABLE IF NOT EXISTS analytics.model_validation (
    validation_id     uuid PRIMARY KEY,
    model_id          uuid NOT NULL REFERENCES analytics.system_model(model_id) ON DELETE CASCADE,
    holdout_support   JSONB        NOT NULL DEFAULT '{}'::jsonb,
    free_run_rmse     DOUBLE PRECISION,
    prediction_rmse   DOUBLE PRECISION,
    fit_improvement   DOUBLE PRECISION,
    residual_bias     DOUBLE PRECISION,
    whiteness         JSONB        NOT NULL DEFAULT '{}'::jsonb,
    verdict           VARCHAR(24)  NOT NULL,
    details           JSONB        NOT NULL DEFAULT '{}'::jsonb,
    created_at        timestamptz  NOT NULL DEFAULT now()
);

-- Configured controller settings as READ metadata (spec §2.9): imported, never estimated.
CREATE TABLE IF NOT EXISTS cpm.controller_snapshot (
    snapshot_id       uuid PRIMARY KEY,
    loop_id           VARCHAR(256) NOT NULL,
    valid_from        timestamptz  NOT NULL,
    valid_to          timestamptz,
    vendor            VARCHAR(64)  NOT NULL DEFAULT '',
    algorithm_family  VARCHAR(32)  NOT NULL DEFAULT 'PID',
    form              VARCHAR(16)  NOT NULL CHECK (form IN ('PARALLEL','IDEAL','SERIES','UNKNOWN')),
    native            JSONB        NOT NULL,
    normalized        JSONB        NOT NULL DEFAULT '{}'::jsonb,
    adapter_version   VARCHAR(32)  NOT NULL DEFAULT 'NONE',
    source            VARCHAR(64)  NOT NULL DEFAULT 'MANUAL_IMPORT',
    imported_by       VARCHAR(128) NOT NULL,
    imported_at       timestamptz  NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_controller_snapshot_loop ON cpm.controller_snapshot (lower(loop_id), valid_from DESC);

-- Approved control objective per loop, effective-dated.
CREATE TABLE IF NOT EXISTS cpm.loop_objective_version (
    objective_id      uuid PRIMARY KEY,
    loop_id           VARCHAR(256) NOT NULL,
    objective_type    VARCHAR(24)  NOT NULL,
    band              JSONB        NOT NULL DEFAULT '{}'::jsonb,
    approved_by       VARCHAR(128) NOT NULL,
    approved_at       timestamptz  NOT NULL DEFAULT now(),
    valid_from        timestamptz  NOT NULL,
    valid_to          timestamptz
);
CREATE INDEX IF NOT EXISTS ix_loop_objective_loop ON cpm.loop_objective_version (lower(loop_id), valid_from DESC);

-- ---- v2.5 Task 2D.2: investigation references (mirror of database/scripts/56_cplm_investigation_refs.sql) ----
CREATE TABLE IF NOT EXISTS analytics.investigation_reference (
    ref_id         uuid PRIMARY KEY,
    loop_id        VARCHAR(256) NOT NULL,
    method_run_id  uuid,
    evidence_ids   uuid[] NOT NULL DEFAULT '{}',
    note           text NOT NULL DEFAULT '',
    outcome        text NOT NULL DEFAULT 'INCONCLUSIVE'
                   CHECK (outcome IN ('WORK_COMPLETED', 'PERFORMANCE_RESTORED', 'INCONCLUSIVE')),
    created_by     text,
    created_at     timestamptz NOT NULL DEFAULT now(),
    updated_by     text,
    updated_at     timestamptz NOT NULL DEFAULT now(),
    pinned         boolean NOT NULL DEFAULT true
);
CREATE INDEX IF NOT EXISTS ix_investigation_reference_loop ON analytics.investigation_reference (lower(loop_id), created_at DESC);
CREATE INDEX IF NOT EXISTS ix_investigation_reference_run ON analytics.investigation_reference (method_run_id);


DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON SCHEMA cpm TO ams_user;
        GRANT ALL ON SCHEMA analytics TO ams_user;
        GRANT ALL ON ALL TABLES IN SCHEMA cpm TO ams_user;
        GRANT ALL ON ALL TABLES IN SCHEMA analytics TO ams_user;
        GRANT ALL ON ALL SEQUENCES IN SCHEMA cpm TO ams_user;
        GRANT ALL ON ALL SEQUENCES IN SCHEMA analytics TO ams_user;
    END IF;
END $$;

-- ---- v2.5 Task 2G.1: loop model dimensions + acquisition contract (mirror of database/scripts/57_cpm_loop_model_dimensions.sql; additive) ----
ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS service_family VARCHAR(40)
        CHECK (service_family IS NULL OR service_family IN ('FLOW','PRESSURE_LIQUID','PRESSURE_GAS','PRESSURE_VAPOUR','LEVEL','TEMPERATURE','COMPOSITION_ANALYZER','PH_CONDUCTIVITY','SPEED_POSITION_POWER','CASCADE','SPLIT_RANGE_OVERRIDE_RATIO','UNKNOWN_UNSTABLE_INVERSE_MIMO')),
    ADD COLUMN IF NOT EXISTS dynamic_class VARCHAR(24)
        CHECK (dynamic_class IS NULL OR dynamic_class IN ('FAST_SELF_REG','SLOW_SELF_REG','INTEGRATING','INTEGRATING_LAG','UNDERDAMPED','UNKNOWN')),
    ADD COLUMN IF NOT EXISTS objective_type VARCHAR(16) NOT NULL DEFAULT 'UNSET'
        CHECK (objective_type IN ('TIGHT','AVERAGING','RATIO','CONSTRAINT','RAMP','BATCH','QUALITY','SUPERVISORY','UNSET')),
    ADD COLUMN IF NOT EXISTS topology VARCHAR(24) NOT NULL DEFAULT 'UNKNOWN'
        CHECK (topology IN ('SINGLE','CASCADE_MASTER','CASCADE_SLAVE','SPLIT_RANGE','OVERRIDE','RATIO','FEEDFORWARD','UNKNOWN')),
    ADD COLUMN IF NOT EXISTS command_path VARCHAR(16) NOT NULL DEFAULT 'UNKNOWN'
        CHECK (command_path IN ('OP_TO_VALVE','OP_TO_VFD','OP_TO_SLAVE_SP','UNKNOWN')),
    -- {mode: PERIODIC|RBE|SAMPLE_HOLD, grid_seconds, source_filter_s, timestamp_quantization_ms, declared_scan_s}
    ADD COLUMN IF NOT EXISTS acquisition JSONB NOT NULL DEFAULT '{}'::jsonb,
    ADD COLUMN IF NOT EXISTS classification_source VARCHAR(24) NOT NULL DEFAULT 'PRESET_FROM_LOOP_TYPE'
        CHECK (classification_source IN ('PRESET_FROM_LOOP_TYPE','EXPLICIT'));

COMMENT ON COLUMN cpm.loop_registry.classification_source IS
    'PRESET_FROM_LOOP_TYPE = service_family/dynamic_class/objective_type/topology/command_path derived from loop_type; EXPLICIT = set by a person and never overwritten by a preset.';

-- ---- v2.5 Task 3B.1: governed gate configuration (mirror of database/scripts/58_cpm_config_governance.sql; additive) ----
CREATE TABLE IF NOT EXISTS cpm.gate_config_bundle (
    bundle_id            uuid PRIMARY KEY,
    version              int NOT NULL,
    content_hash         text NOT NULL,                       -- SHA-256 of the RFC 8785 canonical JSON of {scope, layers, resolved}
    tenant_id            text NOT NULL DEFAULT 'default',
    site                 text NOT NULL,
    scope_kind           text NOT NULL CHECK (scope_kind IN ('SITE','PROFILE','LOOP','REGIME')),
    scope_ref            text,
    parent_bundle_id     uuid,
    parent_hash          text,
    catalogue_hash       text NOT NULL,
    execution_plan_hash  text NOT NULL,
    change_class         text NOT NULL CHECK (change_class IN ('POLICY','STATE_BOUNDARY','DEPLOYMENT')),
    state                text NOT NULL CHECK (state IN ('DRAFT','VALIDATED','SHADOW_EVALUATED','APPROVED','SCHEDULED','PREPARED','ACTIVE_VERIFIED','REJECTED','EXPIRED','PARTIALLY_ACKNOWLEDGED','ACTIVATION_FAILED','ROLLED_BACK','SUPERSEDED')),
    layers               jsonb NOT NULL,                      -- [{kind, ref, ordinal, content, content_hash}]
    resolved             jsonb NOT NULL,                      -- {properties, sources, execution_plan}
    validation           jsonb,                               -- the validator's report (errors, warnings, not_read_by_build)
    shadow               jsonb,                               -- the shadow run's before/after diff
    effective_from       timestamptz,
    created_by           text NOT NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    updated_at           timestamptz NOT NULL DEFAULT now(),
    etag                 text NOT NULL,
    note                 text,
    UNIQUE (site, scope_kind, scope_ref, version)
);
CREATE INDEX IF NOT EXISTS ix_gate_config_bundle_scope ON cpm.gate_config_bundle (site, scope_kind, scope_ref, state);
CREATE INDEX IF NOT EXISTS ix_gate_config_bundle_hash ON cpm.gate_config_bundle (content_hash);

CREATE TABLE IF NOT EXISTS cpm.gate_config_layer (
    layer_id      uuid PRIMARY KEY,
    bundle_id     uuid NOT NULL REFERENCES cpm.gate_config_bundle(bundle_id) ON DELETE CASCADE,
    layer_kind    text NOT NULL CHECK (layer_kind IN ('FACTORY','SITE','PROFILE','LOOP','REGIME')),
    layer_ref     text,
    content       jsonb NOT NULL,
    content_hash  text NOT NULL,
    ordinal       int NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_gate_config_layer_bundle ON cpm.gate_config_layer (bundle_id, ordinal);

CREATE TABLE IF NOT EXISTS cpm.config_approval (
    approval_id   uuid PRIMARY KEY,
    bundle_id     uuid NOT NULL REFERENCES cpm.gate_config_bundle(bundle_id) ON DELETE CASCADE,
    content_hash  text NOT NULL,                              -- the approval binds to THIS content; an edit invalidates it
    approver      text NOT NULL,
    role          text NOT NULL,
    decision      text NOT NULL CHECK (decision IN ('APPROVED','REJECTED')),
    note          text,
    expires_at    timestamptz,
    created_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_config_approval_bundle ON cpm.config_approval (bundle_id, created_at DESC);

CREATE TABLE IF NOT EXISTS cpm.config_deployment (
    deployment_id        uuid PRIMARY KEY,
    bundle_id            uuid NOT NULL REFERENCES cpm.gate_config_bundle(bundle_id),
    content_hash         text NOT NULL,
    kind                 text NOT NULL CHECK (kind IN ('ACTIVATE','ROLLBACK')),
    rollback_of          uuid,
    scheduled_for        timestamptz,
    topology_generation  text,
    required_members     jsonb NOT NULL,                      -- [{job_name, parallelism}] the ACK matrix must cover
    state                text NOT NULL CHECK (state IN ('SCHEDULED','PREPARING','PREPARED','APPLYING','APPLIED','PROBING','ACTIVE_VERIFIED','PARTIALLY_ACKNOWLEDGED','ACTIVATION_FAILED','ROLLED_BACK','SUPERSEDED')),
    probe_results        jsonb,
    epoch                int,
    error                text,
    created_by           text NOT NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    updated_at           timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_config_deployment_bundle ON cpm.config_deployment (bundle_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_config_deployment_state ON cpm.config_deployment (state, created_at DESC);

CREATE TABLE IF NOT EXISTS cpm.config_worker_ack (
    deployment_id        uuid NOT NULL REFERENCES cpm.config_deployment(deployment_id) ON DELETE CASCADE,
    job_name             text NOT NULL,
    subtask_index        int NOT NULL,
    phase                text NOT NULL CHECK (phase IN ('PREPARE','APPLY')),
    status               text NOT NULL CHECK (status IN ('ACK','NACK')),
    bundle_hash          text NOT NULL,
    jar_sha256           text NOT NULL,
    source_commit        text,
    topology_generation  text,
    reason               text,
    received_at          timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (deployment_id, job_name, subtask_index, phase)
);

CREATE TABLE IF NOT EXISTS cpm.config_active (
    site          text NOT NULL,
    scope_kind    text NOT NULL,
    scope_ref     text NOT NULL DEFAULT '',
    bundle_id     uuid NOT NULL REFERENCES cpm.gate_config_bundle(bundle_id),
    content_hash  text NOT NULL,
    since         timestamptz NOT NULL,
    deployment_id uuid,
    PRIMARY KEY (site, scope_kind, scope_ref)
);

-- v2.5 Task 3A.2: what each RUNNING job announced it can be configured with (newest per job).
CREATE TABLE IF NOT EXISTS cpm.config_worker_capability (
    job_name              text PRIMARY KEY,
    jar_sha256            text NOT NULL,
    source_commit         text,
    catalogue_hash        text NOT NULL,
    readable_property_ids jsonb NOT NULL DEFAULT '[]'::jsonb,
    unsupported           jsonb NOT NULL DEFAULT '{}'::jsonb,
    execution_plan_capacity jsonb NOT NULL DEFAULT '{}'::jsonb,
    payload               jsonb NOT NULL,
    announced_at_ms       bigint NOT NULL,
    received_at           timestamptz NOT NULL DEFAULT now()
);

-- ---- CHG-033: evidence bounded by class (mirror of database/scripts/61_cplm_episode_capture.sql) ----
-- ── 1. How many automatic captures the episode has taken ─────────────────────
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS capture_count INT NOT NULL DEFAULT 0;
COMMENT ON COLUMN analytics.cplm_event_frames.capture_count IS
    'CHG-033: automatic evidence captures taken for this episode. OPEN and ESCALATE count against Cplm:EpisodeCaptureMax (3); CLOSE always captures.';

-- ── 2. The capture ledger: which method runs a transition selected ───────────
CREATE TABLE IF NOT EXISTS analytics.cplm_episode_capture (
    episode_id    BIGINT      NOT NULL REFERENCES analytics.cplm_event_frames (id) ON DELETE CASCADE,
    method_run_id UUID        NOT NULL,
    kind          VARCHAR(16) NOT NULL CHECK (kind IN ('OPEN', 'ESCALATE', 'CLOSE')),
    captured_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (episode_id, method_run_id)
);
COMMENT ON TABLE analytics.cplm_episode_capture IS
    'CHG-033: the method runs an episode transition (OPEN / ESCALATE / CLOSE) selected for retention. Written in the frame transaction; the evidence sweeper promotes matching TRANSIENT manifests to EPISODE (late arrivals included) and expires EPISODE manifests only after the frame closed.';
CREATE INDEX IF NOT EXISTS ix_cplm_episode_capture_run ON analytics.cplm_episode_capture (method_run_id);
CREATE INDEX IF NOT EXISTS ix_cplm_episode_capture_at  ON analytics.cplm_episode_capture (captured_at);

-- ── 3. The EPISODE record class (days after the linked episode CLOSED) ────────
INSERT INTO analytics.retention_policy (record_class, days) VALUES ('EPISODE', 90)
ON CONFLICT (record_class) DO NOTHING;
COMMENT ON TABLE analytics.retention_policy IS
    'Evidence retention by record class (days; NULL = never). STANDARD: reconstructions. EPISODE: captured at an episode transition, counted from the episode close. PINNED: never. TRANSIENT (every live artifact) is bounded by cplm-api Cplm:EvidenceTransientHours / Cplm:EvidenceTransientBudgetBytes, not by a row here. SHORT_FEATURES / LONG_FEATURES / GATE_RESULTS: result-table partition retention (cpm-10b).';

-- ---- CHG-034: family-change debounce (mirror of database/scripts/62_cplm_episode_debounce.sql) ----
-- ── CHG-034: a different fault family is a candidate until it has held ───────
-- Marun 2026-10-02: fused verdicts flipped fault family between consecutive 15-min windows on many
-- loops (580 episodes opened / 481 closed a day, 348 closes FAMILY_CHANGED, 413 episodes under an
-- hour), and every flip captured ~95 evidence artifacts. The lifecycle now keeps the episode open
-- under its family and counts the other family; after Cplm:FamilyChangeWindows (3) consecutive
-- windows the episode closes FAMILY_CHANGED and the new one opens, as before.
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS candidate_family  VARCHAR(64),
    ADD COLUMN IF NOT EXISTS candidate_windows INT NOT NULL DEFAULT 0;
COMMENT ON COLUMN analytics.cplm_event_frames.candidate_family IS
    'CHG-034: a fault family seen instead of this episode''s, not yet settled; takes over after Cplm:FamilyChangeWindows consecutive fault windows (unjudged windows neither count nor reset).';

-- ---- CHG-058: loop notes linkable to an episode (mirror of database/scripts/63_cplm_investigation_event_link.sql) ----

ALTER TABLE analytics.investigation_reference
    ADD COLUMN IF NOT EXISTS event_id BIGINT NULL REFERENCES analytics.cplm_event_frames (id) ON DELETE SET NULL;
COMMENT ON COLUMN analytics.investigation_reference.event_id IS
    'CHG-058: the diagnosis episode this loop note is about, linked at creation or later; NULL = a note on the loop only.';
CREATE INDEX IF NOT EXISTS ix_investigation_reference_event ON analytics.investigation_reference (event_id) WHERE event_id IS NOT NULL;

-- CHG-099 (SME review 2 #18): reconstructions stored beside the original evidence (database/scripts/64).

ALTER TABLE analytics.evidence_manifest
    ADD COLUMN IF NOT EXISTS reconstruction_of UUID NULL,
    ADD COLUMN IF NOT EXISTS analysis_run_id UUID NULL;
COMMENT ON COLUMN analytics.evidence_manifest.reconstruction_of IS
    'CHG-099: the original evidence id this row reconstructs (stored beside it); NULL = an original (or a revived lost original).';
COMMENT ON COLUMN analytics.evidence_manifest.analysis_run_id IS
    'CHG-099: the EVIDENCE_RECONSTRUCTION analysis run that produced these bytes; NULL = produced by the live engine.';
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_reconstruction_of
    ON analytics.evidence_manifest (reconstruction_of) WHERE reconstruction_of IS NOT NULL;
-- every evidence read lists the reconstruction runs of its method run
CREATE INDEX IF NOT EXISTS ix_analysis_run_reconstructs
    ON analytics.analysis_run ((manifest->>'reconstructs')) WHERE purpose = 'EVIDENCE_RECONSTRUCTION';

-- CHG-102: retention in hours for the hourly short-feature partitions (database/scripts/65; plant: scripts/cpm-17,
-- which also re-partitions the short table hourly and writes the SHORT_FEATURES / LONG_FEATURES rows).
ALTER TABLE analytics.retention_policy ADD COLUMN IF NOT EXISTS hours int;
COMMENT ON COLUMN analytics.retention_policy.hours IS
    'CHG-102: retention in hours; when set it wins over days (cplm-api partition maintenance). SHORT_FEATURES = 6 (hourly partitions dropped).';

-- CHG-102 Phase 6: daily Overview-KPI history, 3 years (database/scripts/66; plant: scripts/cpm-18).
CREATE TABLE IF NOT EXISTS analytics.cplm_kpi_daily (
    day                  date         NOT NULL,
    window_kind          varchar(16)  NOT NULL,
    loop_id              varchar(256) NOT NULL,
    as_of                timestamptz  NOT NULL,
    site                 text,
    area                 text,
    unit                 text,
    state                varchar(24)  NOT NULL,
    reason               varchar(64),
    outcome              varchar(24)  NOT NULL,
    band                 varchar(32),
    family               varchar(64),
    diagnosis            varchar(128),
    window_end           timestamptz,
    age_seconds          double precision,
    fresh                boolean      NOT NULL,
    normal_mode_measured boolean      NOT NULL,
    in_normal_mode       boolean      NOT NULL,
    saturation_measured  boolean      NOT NULL,
    saturated            boolean      NOT NULL,
    manual_mode_measured boolean      NOT NULL,
    in_manual_mode       boolean      NOT NULL,
    limited_by           text[]       NOT NULL DEFAULT '{}',
    inputs               jsonb        NOT NULL DEFAULT '{}'::jsonb,
    rule_version         int          NOT NULL,
    computed_at          timestamptz  NOT NULL DEFAULT now(),
    PRIMARY KEY (day, window_kind, loop_id)
);
COMMENT ON TABLE analytics.cplm_kpi_daily IS
    'CHG-102: per plant day (UTC), fused window and monitored loop, the Overview-KPI classification as of the day end (00:00 UTC next day) - what GET fleet/kpis/loops?asOf returned - with its inputs and FleetKpiClassifier rule_version. Kept retention_policy KPI_DAILY days (1095). Written by cplm-api FleetKpiDailyJob.';
CREATE TABLE IF NOT EXISTS analytics.cplm_kpi_daily_run (
    day          date         NOT NULL,
    window_kind  varchar(16)  NOT NULL,
    as_of        timestamptz  NOT NULL,
    rule_version int          NOT NULL,
    loops        int          NOT NULL,
    thresholds   jsonb        NOT NULL DEFAULT '{}'::jsonb,
    computed_at  timestamptz  NOT NULL DEFAULT now(),
    PRIMARY KEY (day, window_kind)
);
COMMENT ON TABLE analytics.cplm_kpi_daily_run IS
    'CHG-102: one row per stored day and window of analytics.cplm_kpi_daily (present = stored, even with 0 loops), with the rule version and the Cpm:Kpi thresholds used.';

INSERT INTO analytics.retention_policy (record_class, days) VALUES ('KPI_DAILY', 1095)
    ON CONFLICT (record_class) DO NOTHING;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        ALTER TABLE analytics.cplm_kpi_daily OWNER TO ams_user;
        ALTER TABLE analytics.cplm_kpi_daily_run OWNER TO ams_user;
        GRANT ALL ON analytics.cplm_kpi_daily, analytics.cplm_kpi_daily_run TO ams_user;
    END IF;
END $$;

-- CHG-102 Phase 5b-1: evidence boundary archive (database/scripts/67; plant: scripts/cpm-19).
ALTER TABLE analytics.retention_policy ADD COLUMN IF NOT EXISTS max_bytes bigint;
COMMENT ON COLUMN analytics.retention_policy.max_bytes IS
    'CHG-102: byte cap of a class kept by partition DROP; when the class is larger, its oldest partitions go first. EVIDENCE_ARCHIVE = 12 GiB. NULL = no cap.';

CREATE TABLE IF NOT EXISTS analytics.evidence_archive (
    boundary_set_id uuid         NOT NULL,
    window_end      timestamptz  NOT NULL,
    loop_id         varchar(256) NOT NULL,
    window_kind     varchar(16)  NOT NULL,
    codec           varchar(16)  NOT NULL DEFAULT 'cpax1',
    artifact_count  int          NOT NULL,
    payload_bytes   int          NOT NULL,
    payload_sha256  text         NOT NULL,
    payload         bytea        NOT NULL,
    created_at      timestamptz  NOT NULL DEFAULT now(),
    PRIMARY KEY (boundary_set_id, window_end)
) PARTITION BY RANGE (window_end);
-- the pack is already compressed: no TOAST compression attempt (cplm-api repeats this on every partition it creates)
ALTER TABLE analytics.evidence_archive ALTER COLUMN payload SET STORAGE EXTERNAL;
COMMENT ON TABLE analytics.evidence_archive IS
    'CHG-102 Phase 5b-1: one packed, lossless row per loop per 12 h / 24 h boundary evidence set (codec cpax1: Brotli JSON index of the manifests + the original chunk bytes). Daily partitions evidence_archive_pYYYYMMDD on window_end (UTC), created and dropped by cplm-api EvidenceArchiver (retention_policy EVIDENCE_ARCHIVE days + max_bytes; pinned partitions kept).';

CREATE TABLE IF NOT EXISTS analytics.evidence_archive_run (
    boundary_set_id    uuid         PRIMARY KEY,
    loop_id            varchar(256) NOT NULL,
    window_kind        varchar(16)  NOT NULL,
    window_start       timestamptz,
    window_end         timestamptz  NOT NULL,
    partition_day      date         NOT NULL,
    plant_tz           text,
    boundary_kind      varchar(16),
    boundary_local_end text,
    artifact_count     int          NOT NULL,
    missing_count      int          NOT NULL DEFAULT 0,
    payload_bytes      bigint       NOT NULL DEFAULT 0,
    source_bytes       bigint       NOT NULL DEFAULT 0,
    evidence_ids       uuid[]       NOT NULL DEFAULT '{}',
    method_run_ids     uuid[]       NOT NULL DEFAULT '{}',
    artifact_sha256    text[]       NOT NULL DEFAULT '{}',
    archived_at        timestamptz  NOT NULL DEFAULT now()
);
COMMENT ON TABLE analytics.evidence_archive_run IS
    'CHG-102 Phase 5b-1: one row per archived boundary set (lookup for analytics.evidence_archive). evidence_ids / method_run_ids / artifact_sha256 are in pack order; missing_count = manifests of the set that were not COMPLETE (or failed their checksum) at archive time; source_bytes = the live chunk bytes packed. Rows go with their partition_day partition.';
CREATE INDEX IF NOT EXISTS ix_evidence_archive_run_loop ON analytics.evidence_archive_run (loop_id, window_end DESC);
CREATE INDEX IF NOT EXISTS ix_evidence_archive_run_day ON analytics.evidence_archive_run (partition_day);
CREATE INDEX IF NOT EXISTS ix_evidence_archive_run_method_runs ON analytics.evidence_archive_run USING gin (method_run_ids);
CREATE INDEX IF NOT EXISTS ix_evidence_archive_run_evidence ON analytics.evidence_archive_run USING gin (evidence_ids);

-- the archiver's side: the boundary manifests only (a partial index; empty until the new Flink jar emits boundaries)
CREATE INDEX IF NOT EXISTS ix_evidence_manifest_boundary_set
    ON analytics.evidence_manifest ((provenance->>'boundary_set_id'))
    WHERE provenance->>'emission_reason' = 'BOUNDARY';

INSERT INTO analytics.retention_policy (record_class, days, max_bytes) VALUES ('EVIDENCE_ARCHIVE', 30, 12884901888)
    ON CONFLICT (record_class) DO NOTHING;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        ALTER TABLE analytics.evidence_archive OWNER TO ams_user;
        ALTER TABLE analytics.evidence_archive_run OWNER TO ams_user;
        GRANT ALL ON analytics.evidence_archive, analytics.evidence_archive_run TO ams_user;
    END IF;
END $$;

-- CHG-102 Phase 5c: on-demand EVALUATE analysis runs (database/scripts/68; plant: scripts/cpm-20).
-- analysis_run.purpose gains EVALUATE. The inline CHECK of cpm-07 / 53_ has a generated name; every CHECK on the table
-- that names purpose is replaced by ONE named constraint (NOT VALID, then VALIDATE: no long lock on a busy table).
DO $$
DECLARE c record;
BEGIN
    FOR c IN SELECT conname FROM pg_constraint
             WHERE conrelid = 'analytics.analysis_run'::regclass AND contype = 'c'
               AND pg_get_constraintdef(oid) LIKE '%purpose%'
               AND pg_get_constraintdef(oid) NOT LIKE '%EVALUATE%'
    LOOP
        EXECUTE format('ALTER TABLE analytics.analysis_run DROP CONSTRAINT %I', c.conname);
    END LOOP;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'analytics.analysis_run'::regclass AND conname = 'analysis_run_purpose_check') THEN
        ALTER TABLE analytics.analysis_run ADD CONSTRAINT analysis_run_purpose_check
            CHECK (purpose IN ('REPLAY', 'SHADOW', 'EVIDENCE_RECONSTRUCTION', 'EVALUATE')) NOT VALID;
    END IF;
END $$;
ALTER TABLE analytics.analysis_run VALIDATE CONSTRAINT analysis_run_purpose_check;

-- the reuse probe of POST EVALUATE (same loop and window: finished with evidence held, or in flight)
CREATE INDEX IF NOT EXISTS ix_analysis_run_evaluate_window
    ON analytics.analysis_run (lower(loop_id), requested_from_ms, requested_to_ms) WHERE purpose = 'EVALUATE';
-- the per-user in-flight count and the timeout sweep (a handful of rows)
CREATE INDEX IF NOT EXISTS ix_analysis_run_evaluate_open
    ON analytics.analysis_run (created_by) WHERE purpose = 'EVALUATE' AND state IN ('QUEUED', 'RUNNING');

COMMENT ON COLUMN analytics.analysis_run.purpose IS
    'REPLAY | SHADOW | EVIDENCE_RECONSTRUCTION | EVALUATE (CHG-102 5c: one loop over one window, evaluated from the historian by the always-running on-demand Flink job; states QUEUED -> RUNNING -> FINISHED | FAILED).';

-- CHG-102 Phase 5c: episodes and pins keep archived SETS past their day (database/scripts/68b; plant: scripts/cpm-20b).
ALTER TABLE analytics.evidence_archive_run ADD COLUMN IF NOT EXISTS kept boolean NOT NULL DEFAULT false;
COMMENT ON COLUMN analytics.evidence_archive_run.kept IS
    'CHG-102 Phase 5c: the set outlived its day partition - its pack was moved to analytics.evidence_archive_kept (pinned, or overlapping an episode). The row stays until the keep is released.';

CREATE TABLE IF NOT EXISTS analytics.evidence_archive_kept (
    boundary_set_id uuid         PRIMARY KEY,
    window_end      timestamptz  NOT NULL,
    loop_id         varchar(256) NOT NULL,
    window_kind     varchar(16)  NOT NULL,
    codec           varchar(16)  NOT NULL,
    artifact_count  int          NOT NULL,
    payload_bytes   int          NOT NULL,
    payload_sha256  text         NOT NULL,
    payload         bytea        NOT NULL,
    created_at      timestamptz  NOT NULL,
    kept_reason     varchar(16)  NOT NULL CHECK (kept_reason IN ('PINNED', 'EPISODE')),
    kept_at         timestamptz  NOT NULL DEFAULT now()
);
ALTER TABLE analytics.evidence_archive_kept ALTER COLUMN payload SET STORAGE EXTERNAL;
CREATE INDEX IF NOT EXISTS ix_evidence_archive_kept_end ON analytics.evidence_archive_kept (window_end);
COMMENT ON TABLE analytics.evidence_archive_kept IS
    'CHG-102 Phase 5c: archived boundary sets kept past their day partition - pinned by an investigation (until unpinned) or overlapping an episode (open, or closed less than retention_policy EVIDENCE_ARCHIVE_EPISODE days ago; those rows are capped by its max_bytes, oldest first). Same columns as analytics.evidence_archive; moved there by cplm-api just before the partition is dropped.';

-- days after the episode closes (NULL = while the episode row exists, 0 = episodes keep nothing); max_bytes caps the episode-kept packs
INSERT INTO analytics.retention_policy (record_class, days, max_bytes) VALUES ('EVIDENCE_ARCHIVE_EPISODE', 30, 4294967296)
    ON CONFLICT (record_class) DO NOTHING;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        ALTER TABLE analytics.evidence_archive_kept OWNER TO ams_user;
        GRANT ALL ON analytics.evidence_archive_kept TO ams_user;
    END IF;
END $$;

-- CHG-105: the System Response (G12) charts of an accepted event live as long as the event (database/scripts/69_; plant:
-- scripts/cpm-21). cplm-api's evidence sweeper moves them from TRANSIENT to class RESPONSE (row RESPONSE: days, max_bytes cap).
UPDATE analytics.retention_policy SET days = 30, max_bytes = 2147483648
WHERE record_class = 'RESPONSE' AND days = 14 AND max_bytes IS NULL;

-- CHG-199 (owner Q11): accepted response events keep their record and quantities 90 days (row RESPONSE) so the System Response
-- page can redraw their trends from the historian (loop samples 90 d), and their stored charts 30 days (row RESPONSE_CHARTS,
-- read by cplm-api's evidence sweeper; no row = with the event) (database/scripts/70_; plant: scripts/cpm-22).
UPDATE analytics.retention_policy SET days = 90 WHERE record_class = 'RESPONSE' AND days = 30;
INSERT INTO analytics.retention_policy (record_class, days) VALUES ('RESPONSE_CHARTS', 30)
    ON CONFLICT (record_class) DO NOTHING;

-- CHG-233 (data-gap backfill, Phase 3): recalculated gate results stored as official results (database/scripts/72; plant: scripts/cpm-24).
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

-- Loop types Phase 1 (74_cplm_control_structures.sql): control structures and the loop's normal mode. Same objects as
-- cplm-api's start-up schema (Services/Structures/ControlStructureSchema.cs); live plant: scripts/cpm-26-control-structures.sql.
ALTER TABLE cpm.loop_registry ADD COLUMN IF NOT EXISTS normal_mode VARCHAR(8)
    CONSTRAINT ck_loop_registry_normal_mode CHECK (normal_mode IN ('AUT', 'CAS', 'RCAS', 'MAN'));
CREATE TABLE IF NOT EXISTS cpm.control_structure (
    structure_id UUID PRIMARY KEY,
    kind         VARCHAR(16)  NOT NULL CHECK (kind IN ('CASCADE', 'RATIO', 'SPLIT_RANGE', 'OVERRIDE', 'FEEDFORWARD')),
    name         VARCHAR(128) NOT NULL,
    status       VARCHAR(12)  NOT NULL CHECK (status IN ('PROPOSED', 'CONFIRMED', 'RETIRED')),
    valid_from   TIMESTAMPTZ  NOT NULL,
    valid_to     TIMESTAMPTZ,
    parameters   JSONB        NOT NULL DEFAULT '{}'::jsonb,
    note         TEXT,
    created_by   VARCHAR(128) NOT NULL,
    created_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by   VARCHAR(128),
    updated_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    confirmed_by VARCHAR(128),
    confirmed_at TIMESTAMPTZ,
    retired_by   VARCHAR(128),
    retired_at   TIMESTAMPTZ,
    CONSTRAINT ck_control_structure_dates CHECK (valid_to IS NULL OR valid_to >= valid_from),
    CONSTRAINT ck_control_structure_confirmed CHECK (status <> 'CONFIRMED' OR (confirmed_by IS NOT NULL AND confirmed_at IS NOT NULL)),
    CONSTRAINT ck_control_structure_retired CHECK (status <> 'RETIRED' OR (valid_to IS NOT NULL AND retired_by IS NOT NULL)));
CREATE INDEX IF NOT EXISTS ix_control_structure_status ON cpm.control_structure (status, kind);
CREATE TABLE IF NOT EXISTS cpm.control_structure_member (
    structure_id  UUID        NOT NULL REFERENCES cpm.control_structure(structure_id) ON DELETE CASCADE,
    loop_id       VARCHAR(64) NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    role          VARCHAR(16) NOT NULL
                  CHECK (role IN ('MASTER', 'SLAVE', 'RATIO_SLAVE', 'WILD_FLOW', 'VALVE_A', 'VALVE_B', 'CANDIDATE', 'FF_INPUT')),
    output_drives VARCHAR(12) CHECK (output_drives IN ('VALVE', 'VFD', 'SLAVE_SP')),
    parameters    JSONB       NOT NULL DEFAULT '{}'::jsonb,
    PRIMARY KEY (structure_id, loop_id));
CREATE INDEX IF NOT EXISTS ix_control_structure_member_loop ON cpm.control_structure_member (loop_id);
CREATE UNIQUE INDEX IF NOT EXISTS uq_control_structure_one_master ON cpm.control_structure_member (structure_id) WHERE role = 'MASTER';
CREATE UNIQUE INDEX IF NOT EXISTS uq_control_structure_one_slave ON cpm.control_structure_member (structure_id) WHERE role = 'SLAVE';
CREATE TABLE IF NOT EXISTS cpm.control_structure_history (
    history_id   BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    structure_id UUID         NOT NULL REFERENCES cpm.control_structure(structure_id) ON DELETE CASCADE,
    action       VARCHAR(12)  NOT NULL CHECK (action IN ('PROPOSE', 'CONFIRM', 'EDIT', 'RETIRE', 'REJECT')),
    before_state JSONB,
    after_state  JSONB,
    actor        VARCHAR(128) NOT NULL,
    at           TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    note         TEXT);
CREATE INDEX IF NOT EXISTS ix_control_structure_history_structure ON cpm.control_structure_history (structure_id, at DESC);

-- cplm-api self-heals this DDL at start (CREATE INDEX IF NOT EXISTS needs the owner): the new tables go to the owner of
-- cpm.loop_registry (the role cplm-api runs as), and ams_user gets the grants (as 54_ / cpm-07).
DO $$
DECLARE o name;
BEGIN
    SELECT pg_get_userbyid(relowner) INTO o FROM pg_class WHERE oid = 'cpm.loop_registry'::regclass;
    EXECUTE format('ALTER TABLE cpm.control_structure OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.control_structure_member OWNER TO %I', o);
    EXECUTE format('ALTER TABLE cpm.control_structure_history OWNER TO %I', o);
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON cpm.control_structure, cpm.control_structure_member, cpm.control_structure_history TO ams_user;
    END IF;
END $$;

-- Loop types H1 (75_cplm_instruments.sql, CHG-280..285): instrument catalogue, imports, history, links, device states. Same
-- objects as cplm-api's start-up schema (Services/Instruments/InstrumentSchema.cs); live plant: scripts/cpm-27-instruments.sql.
CREATE TABLE IF NOT EXISTS cpm.instrument (
    tag_key            VARCHAR(64)  PRIMARY KEY,
    tag_name           VARCHAR(128) NOT NULL,
    device_id          VARCHAR(128),
    device_type_code   VARCHAR(128),
    manufacturer_name  VARCHAR(128),
    model_number       VARCHAR(128),
    protocol           VARCHAR(64),
    area_id            VARCHAR(128),
    unit_id            VARCHAR(128),
    lifecycle_status   VARCHAR(64),
    imported_health    VARCHAR(2) CHECK (imported_health IN ('OK', 'F', 'C', 'S', 'M')),
    imported_health_at TIMESTAMPTZ,
    in_last_import     BOOLEAN      NOT NULL DEFAULT TRUE,
    last_import_id     UUID,
    created_by         VARCHAR(128) NOT NULL,
    created_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_by         VARCHAR(128) NOT NULL,
    updated_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE INDEX IF NOT EXISTS ix_instrument_area_unit ON cpm.instrument (area_id, unit_id);
CREATE TABLE IF NOT EXISTS cpm.instrument_import (
    import_id  UUID PRIMARY KEY,
    file_name  VARCHAR(255),
    file_sha256 CHAR(64)    NOT NULL,
    counts     JSONB        NOT NULL DEFAULT '{}'::jsonb,
    actor      VARCHAR(128) NOT NULL,
    at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE TABLE IF NOT EXISTS cpm.instrument_history (
    history_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tag_key    VARCHAR(64)  NOT NULL REFERENCES cpm.instrument(tag_key),
    action     VARCHAR(16)  NOT NULL CHECK (action IN ('ADD', 'CHANGE', 'DECOMMISSION', 'NOT_IN_FILE')),
    changes    JSONB        NOT NULL DEFAULT '{}'::jsonb,
    import_id  UUID,
    actor      VARCHAR(128) NOT NULL,
    at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());
CREATE INDEX IF NOT EXISTS ix_instrument_history_tag ON cpm.instrument_history (tag_key, at DESC);
CREATE TABLE IF NOT EXISTS cpm.instrument_link (
    link_id     UUID PRIMARY KEY,
    loop_id     VARCHAR(64)  NOT NULL REFERENCES cpm.loop_registry(loop_id) ON DELETE CASCADE,
    signal_role VARCHAR(24)  NOT NULL,
    tag_key     VARCHAR(64)  NOT NULL REFERENCES cpm.instrument(tag_key),
    link_kind   VARCHAR(20)  NOT NULL
                CHECK (link_kind IN ('PRIMARY', 'VALVE_POSITIONER', 'REDUNDANT', 'COMPENSATION', 'DEPENDENCY')),
    valid_from  TIMESTAMPTZ  NOT NULL,
    valid_to    TIMESTAMPTZ,
    origin      VARCHAR(12)  NOT NULL DEFAULT 'USER' CHECK (origin IN ('USER', 'SUGGESTION')),
    note        TEXT,
    created_by  VARCHAR(128) NOT NULL,
    created_at  TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    ended_by    VARCHAR(128),
    ended_at    TIMESTAMPTZ,
    CONSTRAINT ck_instrument_link_dates CHECK (valid_to IS NULL OR valid_to > valid_from));
CREATE INDEX IF NOT EXISTS ix_instrument_link_loop ON cpm.instrument_link (loop_id, signal_role, valid_from DESC);
CREATE INDEX IF NOT EXISTS ix_instrument_link_tag ON cpm.instrument_link (tag_key, valid_from DESC);
DO $$
BEGIN
    -- one PRIMARY / one VALVE_POSITIONER per loop signal at a time, and never the same device twice on one signal;
    -- needs btree_gist (created by 54_ / cpm-07, run as postgres): without it the service relies on its own checks
    IF EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'btree_gist') THEN
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_instrument_link_single') THEN
            ALTER TABLE cpm.instrument_link ADD CONSTRAINT ex_instrument_link_single EXCLUDE USING gist
                (loop_id WITH =, signal_role WITH =, link_kind WITH =, tstzrange(valid_from, valid_to, '[)') WITH &&)
                WHERE (link_kind IN ('PRIMARY', 'VALVE_POSITIONER'));
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_instrument_link_same_device') THEN
            ALTER TABLE cpm.instrument_link ADD CONSTRAINT ex_instrument_link_same_device EXCLUDE USING gist
                (loop_id WITH =, signal_role WITH =, tag_key WITH =, tstzrange(valid_from, valid_to, '[)') WITH &&);
        END IF;
    END IF;
END $$;
CREATE TABLE IF NOT EXISTS cpm.instrument_state (
    tag_key            VARCHAR(64)  PRIMARY KEY,
    state              VARCHAR(2) CHECK (state IN ('OK', 'F', 'C', 'S', 'M')),
    state_since        TIMESTAMPTZ,
    state_source       VARCHAR(8) CHECK (state_source IN ('PRM', 'IMPORT')),
    last_real_at       TIMESTAMPTZ,
    no_comm            BOOLEAN      NOT NULL DEFAULT FALSE,
    no_comm_since      TIMESTAMPTZ,
    fault_code         VARCHAR(64),
    fault_description  TEXT,
    fault_cause        TEXT,
    fault_remedy       TEXT,
    last_event_id      VARCHAR(128),
    relay              VARCHAR(128),
    prm_tag_name       VARCHAR(128),
    prm_device_type    VARCHAR(128),
    first_seen_at      TIMESTAMPTZ,
    last_received_at   TIMESTAMPTZ,
    message_count      INTEGER      NOT NULL DEFAULT 0,
    updated_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW());

-- Loop types Phase 3 (76_cplm_cascade_response.sql, CHG-293): the cascade pair records of the Response job. Same objects as
-- cplm-api's start-up schema (Services/Structures/CascadePairSchema.cs); live plant: scripts/cpm-28-cascade-response.sql.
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

-- Loop types H2 (77_cplm_instrument_health_h2.sql, CHG-304/305): the watch-only switch, the engine context columns, the
-- health effect rows. Same objects as cplm-api's start-up schema (Services/Instruments/InstrumentHealthSchema.cs); live plant:
-- scripts/cpm-29-instrument-health-h2.sql (which also copies the old binding rows into cpm.instrument_link).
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

-- Loop types Phase 4 (78_cplm_loop_types_phase4.sql, CHG-341/343): the KPI daily cascade columns and the event-frame pair
-- columns + index. The event-frame part is also cplm-api's start-up schema (BackgroundServices/CplmEventFrameService.Schema.cs);
-- live plant: scripts/cpm-30-loop-types-phase4.sql.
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
CREATE INDEX IF NOT EXISTS idx_cplm_event_frames_affected
    ON analytics.cplm_event_frames USING gin (affected_loop_ids) WHERE affected_loop_ids IS NOT NULL;
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ams_user') THEN
        GRANT ALL ON analytics.cplm_kpi_daily, analytics.cplm_event_frames TO ams_user;
    END IF;
END $$;

-- loop types Phase 5 (CHG-357, 79_cplm_member_signal_roles.sql / cpm-31): member-signal roles in cpm.loop_tag_map
ALTER TABLE cpm.loop_tag_map DROP CONSTRAINT IF EXISTS loop_tag_map_signal_role_check;
ALTER TABLE cpm.loop_tag_map ADD CONSTRAINT loop_tag_map_signal_role_check CHECK (signal_role IN
    ('PV','SP','OP','VP','MODE','STATUS','QUALITY','UPSTREAM','UTILITY','WILD_FLOW','RATIO_SP','VP_B','SEL','FF','FF_ON'));

-- Loop types SME review R02 workstream D (80_cplm_loop_types_r02.sql / cpm-32, CHG-420/422): the loop's required duty for its
-- normal mode (NULL = not declared, no compliance verdict) and the partner an open episode's finding moved to. Both are also
-- cplm-api's start-up schema (ControlStructureSchema.cs, CplmEventFrameService.Schema.cs).
ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS required_duty  jsonb;           -- CHG-420: {"kind":"ALWAYS"} / {"kind":"EXCEPT_MODES","exceptModes":[..]}
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS linked_loop_id text;            -- CHG-422: the partner the open episode's finding moved to

-- Loop types SME review R02 workstream E (81_cplm_loop_class.sql / cpm-33, CHG-415): the loop's declared measurement kind /
-- operation class (NULL = not declared: a direct PV on a continuous loop). Also cplm-api's start-up schema (ControlStructureSchema.cs).
ALTER TABLE cpm.loop_registry
    ADD COLUMN IF NOT EXISTS loop_class  jsonb;              -- CHG-415: {"measurementKind":"VOTED_2OO3"} / {"operationClass":"BATCH_RECIPE"}

-- The window count of an episode (82_cplm_event_window_count.sql, CHG-456): end of the window counted last in window_count (NULL =
-- stored before the column: counted on from support_until). Also cplm-api's start-up schema (CplmEventFrameService.Schema.cs).
ALTER TABLE analytics.cplm_event_frames
    ADD COLUMN IF NOT EXISTS counted_until  timestamptz;     -- CHG-456: the next window counted starts at or after it
