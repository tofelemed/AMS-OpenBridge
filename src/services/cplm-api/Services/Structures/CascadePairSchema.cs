using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>
/// Loop types Phase 3 (CHG-293): the self-healing DDL of the cascade pair records, run once per process by the pair store
/// before its first write or read. The same objects as database/scripts/76_cplm_cascade_response.sql (fresh install),
/// migration/schema/03-traverse_cplm.sql (fresh plant) and scripts/cpm-28-cascade-response.sql (live plant). Additive and
/// idempotent; no existing table is touched.
/// </summary>
public static class CascadePairSchema
{
    public const string Table = "analytics.cascade_response_pair";

    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS analytics.cascade_response_pair (
            pair_record_id     uuid             PRIMARY KEY,
            structure_id       uuid             NOT NULL,
            master_loop_id     text,
            slave_loop_id      text,
            speed_ratio        double precision,
            speed_ratio_state  text             NOT NULL,
            speed_ratio_reason text,
            speed_ratio_basis  text             NOT NULL,
            ratio_lower_bound  double precision,
            inner_event_id     uuid,
            outer_event_id     uuid,
            inner_model_state  text,
            outer_model_state  text,
            computed_at_ms     bigint           NOT NULL,
            purpose            text             NOT NULL DEFAULT 'LIVE',
            record             jsonb            NOT NULL,
            created_at         timestamptz      NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_cascade_response_pair_structure ON analytics.cascade_response_pair (structure_id, computed_at_ms DESC);
        """;

    private static int _ensured;

    /// <summary>Runs the DDL once per process; a failure lets the next call retry.</summary>
    public static async Task EnsureAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        if (Volatile.Read(ref _ensured) == 1) return;
        await using var conn = await db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(Ddl, cancellationToken: ct));
        Volatile.Write(ref _ensured, 1);
    }
}
