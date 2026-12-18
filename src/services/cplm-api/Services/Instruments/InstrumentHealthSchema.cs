using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>
/// Loop types H2 (CHG-304): the watch-only switch (cpm.instrument_health_mode + its history), the new loop-context columns the
/// engine sends (health mode, link kind, partner loop, no-comm) and the per-window health effect records. Self-healing DDL, run
/// once per process before the first H2 read or write. The same objects as database/scripts/77_cplm_instrument_health_h2.sql
/// (fresh install), migration/schema/03-traverse_cplm.sql (fresh plant) and scripts/cpm-29-instrument-health-h2.sql (live
/// plant, which also moves the old binding rows into cpm.instrument_link). Additive and idempotent. No row in
/// cpm.instrument_health_mode = WATCH (watch-only is the default at go-live).
/// </summary>
public static class InstrumentHealthSchema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS cpm.instrument_health_mode (
            scope_kind VARCHAR(8)   NOT NULL CHECK (scope_kind IN ('SITE', 'UNIT')),
            scope_key  VARCHAR(128) NOT NULL,
            mode       VARCHAR(8)   NOT NULL CHECK (mode IN ('WATCH', 'ENFORCE')),
            changed_by VARCHAR(128) NOT NULL,
            changed_at TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
            note       TEXT,
            PRIMARY KEY (scope_kind, scope_key));
        CREATE TABLE IF NOT EXISTS cpm.instrument_health_mode_history (
            id                      BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            scope_kind              VARCHAR(8)   NOT NULL CHECK (scope_kind IN ('SITE', 'UNIT')),
            scope_key               VARCHAR(128) NOT NULL,
            mode_from               VARCHAR(8) CHECK (mode_from IN ('WATCH', 'ENFORCE')),
            mode_to                 VARCHAR(8) CHECK (mode_to IN ('WATCH', 'ENFORCE')),
            changed_by              VARCHAR(128) NOT NULL,
            changed_at              TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
            note                    TEXT,
            acknowledged_short_watch BOOLEAN     NOT NULL DEFAULT FALSE);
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
        DO $$
        BEGIN
            -- the engine's loop context gains four fields; skipped when present (no lock), and never fatal when this role
            -- does not own the table (the plant script cpm-29 adds them as postgres before the swap)
            IF to_regclass('cpm.loop_health_context') IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'cpm'
                           AND table_name = 'loop_health_context' AND column_name = 'no_comm') THEN
                BEGIN
                    ALTER TABLE cpm.loop_health_context
                        ADD COLUMN IF NOT EXISTS health_mode text,
                        ADD COLUMN IF NOT EXISTS link_kind text,
                        ADD COLUMN IF NOT EXISTS partner_loop_id text,
                        ADD COLUMN IF NOT EXISTS no_comm boolean NOT NULL DEFAULT false;
                EXCEPTION WHEN insufficient_privilege THEN
                    RAISE WARNING 'cpm.loop_health_context: run scripts/cpm-29-instrument-health-h2.sql as postgres';
                END;
            END IF;
        END $$;
        """;

    private static int _ensured;

    /// <summary>Runs the DDL once per process (after the H1 schema it builds on); a failure lets the next call retry.</summary>
    public static async Task EnsureAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        if (Volatile.Read(ref _ensured) == 1) return;
        await InstrumentSchema.EnsureAsync(db, ct);
        await using var conn = await db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(Ddl, cancellationToken: ct));
        Volatile.Write(ref _ensured, 1);
    }
}
