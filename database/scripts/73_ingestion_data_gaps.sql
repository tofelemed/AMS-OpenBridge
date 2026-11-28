-- ═══════════════════════════════════════════════════════════════════════════
-- 73_ingestion_data_gaps.sql — the data-gap register (CHG-236, OT data-gap backfill Task 5.1)
--
-- ingestion.data_gap — one row per data gap ingestion-service found: a loop (or, with loop_id NULL, most of a source's
-- loops at once) that sent nothing for Gaps:OpenAfterMinutes (10). start_ms = the last sample before the gap,
-- end_ms = the first sample after it (NULL while open). origin LIVE (the live detector), STARTUP (the gap across an
-- ingestion restart, from ingestion.loop_state) or RECONCILE (the daily historian check, Task 5.3).
-- States: OPEN -> CLOSED -> WAITING -> LOADING -> RECALCULATED; end states NOT_ON_OT, TOO_OLD, DISMISSED.
-- ot_count_last / ot_checks / next_check_at / backfill_id are written by the automatic backfill (Task 5.2).
-- The trigger and gap_ids columns of ingestion.backfill_run already exist (71_ingestion_backfill.sql).
--
-- NOTE (init-path caveat): runs only on an EMPTY postgres volume. ingestion-service self-heals the identical DDL at
-- startup (Backfill/Gaps/GapSchema.cs, from Program.cs SelfHeal) — keep in sync. Plant upgrade: scripts/cpm-25-*.
--
-- Idempotent: safe to re-run.
-- ═══════════════════════════════════════════════════════════════════════════

\c traverse_ingestion

CREATE TABLE IF NOT EXISTS ingestion.data_gap (
    gap_id         UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
    data_source_id UUID         NOT NULL,
    loop_id        TEXT,                                  -- NULL = the whole source
    start_ms       BIGINT       NOT NULL,
    end_ms         BIGINT,
    state          VARCHAR(20)  NOT NULL DEFAULT 'OPEN'
        CHECK (state IN ('OPEN','CLOSED','WAITING','LOADING','RECALCULATED','NOT_ON_OT','TOO_OLD','DISMISSED')),
    origin         VARCHAR(20)  NOT NULL CHECK (origin IN ('LIVE','STARTUP','RECONCILE')),
    ot_count_last  BIGINT,
    ot_checks      INTEGER      NOT NULL DEFAULT 0,
    next_check_at  TIMESTAMPTZ,
    backfill_id    UUID,
    reason         TEXT,
    created_at     TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_at     TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

-- Unique on (data_source_id, loop_id, start_ms). A source-wide row (loop_id NULL) counts as one value: an expression
-- index, because a plain UNIQUE treats NULLs as distinct (UNIQUE NULLS NOT DISTINCT needs PostgreSQL 15).
CREATE UNIQUE INDEX IF NOT EXISTS uq_data_gap_source_loop_start
    ON ingestion.data_gap (data_source_id, COALESCE(loop_id, ''), start_ms);
CREATE INDEX IF NOT EXISTS idx_data_gap_state ON ingestion.data_gap (state, next_check_at);

GRANT ALL ON ingestion.data_gap TO ams_user;
