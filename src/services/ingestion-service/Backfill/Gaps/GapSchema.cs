namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236 self-heal DDL of the gap register (appended to Program.cs SelfHeal's statements, after BackfillSchema).
/// Mirrors database/scripts/73_ingestion_data_gaps.sql - keep the two in sync. Idempotent.
/// </summary>
public static class GapSchema
{
    public static readonly string[] Ddl =
    {
        """
        CREATE TABLE IF NOT EXISTS ingestion.data_gap (
            gap_id         UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
            data_source_id UUID         NOT NULL,
            loop_id        TEXT,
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
        )
        """,
        // Unique on (source, loop, start); a source-wide row (loop_id NULL) counts as one value.
        "CREATE UNIQUE INDEX IF NOT EXISTS uq_data_gap_source_loop_start ON ingestion.data_gap (data_source_id, COALESCE(loop_id, ''), start_ms)",
        "CREATE INDEX IF NOT EXISTS idx_data_gap_state ON ingestion.data_gap (state, next_check_at)",
    };
}
