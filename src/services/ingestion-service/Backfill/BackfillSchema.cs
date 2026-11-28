namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 self-heal DDL of the backfill feature (appended to Program.cs SelfHeal's statements).
/// Mirrors database/scripts/71_ingestion_backfill.sql - keep the two in sync.
/// </summary>
public static class BackfillSchema
{
    public static readonly string[] Ddl =
    {
        "ALTER TABLE ingestion.data_source_configs DROP CONSTRAINT IF EXISTS data_source_configs_source_type_check",
        """
        ALTER TABLE ingestion.data_source_configs ADD CONSTRAINT data_source_configs_source_type_check
            CHECK (source_type IN ('MQTT','IOTDB'))
        """,
        """
        CREATE TABLE IF NOT EXISTS ingestion.backfill_run (
            backfill_id     UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
            data_source_id  UUID         NOT NULL,
            loop_ids        TEXT[]       NOT NULL,
            from_ms         BIGINT       NOT NULL,
            to_ms           BIGINT       NOT NULL,
            mode            VARCHAR(20)  NOT NULL DEFAULT 'RECALCULATE_ALL' CHECK (mode IN ('FILL_GAPS','RECALCULATE_ALL')),
            state           VARCHAR(20)  NOT NULL DEFAULT 'QUEUED'
                CHECK (state IN ('QUEUED','LOADING','VERIFYING','LOADED','RECALCULATING','DONE','FAILED','CANCELLED')),
            trigger         TEXT         NOT NULL DEFAULT 'MANUAL' CHECK (trigger IN ('MANUAL','AUTO','LATE_LIVE')),
            gap_ids         UUID[],
            read_count      BIGINT       NOT NULL DEFAULT 0,
            published_count BIGINT       NOT NULL DEFAULT 0,
            skipped_count   BIGINT       NOT NULL DEFAULT 0,
            cursor          JSONB        NOT NULL DEFAULT '{}'::jsonb,
            preview         JSONB,
            error           TEXT,
            created_by      VARCHAR(100) NOT NULL,
            created_at      TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
            finished_at     TIMESTAMPTZ,
            results_updated BIGINT,
            days_updated    BIGINT
        )
        """,
        "CREATE INDEX IF NOT EXISTS idx_backfill_run_state ON ingestion.backfill_run(state, created_at DESC)",
        // Task 1.5: cplm-api's DONE figures (stored by Task 1.5b); for a table made by an earlier 71_.
        "ALTER TABLE ingestion.backfill_run ADD COLUMN IF NOT EXISTS results_updated BIGINT",
        "ALTER TABLE ingestion.backfill_run ADD COLUMN IF NOT EXISTS days_updated BIGINT",
        // CHG-228 Task 1.5c: a table made by an earlier version allowed FILL_GAPS only; allow both, default RECALCULATE_ALL.
        """
        DO $$
        DECLARE c RECORD;
        BEGIN
            FOR c IN SELECT conname FROM pg_constraint
                     WHERE conrelid = 'ingestion.backfill_run'::regclass AND contype = 'c'
                       AND pg_get_constraintdef(oid) ILIKE '%mode%'
            LOOP
                EXECUTE format('ALTER TABLE ingestion.backfill_run DROP CONSTRAINT %I', c.conname);
            END LOOP;
        END $$
        """,
        "ALTER TABLE ingestion.backfill_run ADD CONSTRAINT backfill_run_mode_check CHECK (mode IN ('FILL_GAPS','RECALCULATE_ALL'))",
        "ALTER TABLE ingestion.backfill_run ALTER COLUMN mode SET DEFAULT 'RECALCULATE_ALL'",
        // Task 1.5: one row per loaded loop-hour; VERIFYING waits until our historian holds held_before + published.
        """
        CREATE TABLE IF NOT EXISTS ingestion.backfill_run_hour (
            backfill_id UUID    NOT NULL REFERENCES ingestion.backfill_run(backfill_id) ON DELETE CASCADE,
            loop_id     TEXT    NOT NULL,
            hour_ms     BIGINT  NOT NULL,
            held_before INTEGER NOT NULL,
            published   INTEGER NOT NULL,
            PRIMARY KEY (backfill_id, loop_id, hour_ms)
        )
        """,
    };
}
