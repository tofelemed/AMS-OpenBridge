using Dapper;
using Npgsql;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236: the gap register (ingestion.data_gap), faked in tests.</summary>
public interface IDataGapStore
{
    /// <summary>Applies the changes in order, in one transaction. An open that meets an existing (source, loop, start)
    /// is skipped. A close sets the end of a row still without one (OPEN becomes CLOSED, any other state is kept). A
    /// delete removes an OPEN row no backfill has taken; otherwise it only sets the end it carries.</summary>
    Task ApplyAsync(IReadOnlyList<GapChange> changes, CancellationToken ct);

    /// <summary>One <see cref="GapChange.Open"/> on its own.</summary>
    Task OpenAsync(DataGap gap, CancellationToken ct);

    /// <summary>One <see cref="GapChange.Close"/> on its own.</summary>
    Task CloseAsync(DataGap gap, long endMs, CancellationToken ct);

    /// <summary>The source's rows without an end, in any state: a new detector takes them over at start.</summary>
    Task<IReadOnlyList<DataGap>> ListOpenAsync(Guid dataSourceId, CancellationToken ct);

    /// <summary>For the scheduler (Task 5.2): OPEN, CLOSED and WAITING rows whose next_check_at is unset or not after
    /// <paramref name="now"/>, oldest start first.</summary>
    Task<IReadOnlyList<DataGap>> ListDueAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>CHG-236 Task 5.3: the rows of one source, in any state, that overlap [fromMs, toMs): the daily historian
    /// check skips the hours they cover.</summary>
    Task<IReadOnlyList<DataGap>> ListOverlappingAsync(Guid dataSourceId, long fromMs, long toMs, CancellationToken ct);

    /// <summary>Sets the state; a null reason or backfill id keeps the stored one. False when the gap does not exist.</summary>
    Task<bool> SetStateAsync(Guid gapId, string state, string? reason, Guid? backfillId, CancellationToken ct);

    /// <summary>CHG-236: one gap; null when it does not exist (Task 5.4's Retry reads the gap it starts a run for).</summary>
    Task<DataGap?> GetAsync(Guid gapId, CancellationToken ct);

    /// <summary>CHG-236 Task 5.4: the gap list, newest start first, at most <paramref name="limit"/> rows. A null or empty
    /// <paramref name="states"/> means every state; <paramref name="fromMs"/> keeps the gaps still open or ended at or after it.</summary>
    Task<IReadOnlyList<DataGap>> ListAsync(IReadOnlyList<string>? states, long? fromMs, int limit, CancellationToken ct);

    /// <summary>CHG-236 Task 5.2: the rows in one state, oldest start first (the scheduler follows LOADING ones).</summary>
    Task<IReadOnlyList<DataGap>> ListByStateAsync(string state, CancellationToken ct);

    /// <summary>CHG-236 Task 5.2: per-loop rows without an end that a source-wide merge replaced while they were taken
    /// (reason <see cref="GapReasons.MergedAway"/>).</summary>
    Task<IReadOnlyList<DataGap>> ListMergedAwayAsync(CancellationToken ct);

    /// <summary>CHG-236 Task 5.2: writes the scheduler's fields of <paramref name="gap"/> (state, reason, OT count,
    /// checks, next check, backfill id, start) when the row is still in <paramref name="expectedState"/>. The end belongs
    /// to the detector and is never written. False when the state moved on, or the start would reach the end or another
    /// row's (source, loop, start). A merge marker (<see cref="GapReasons.MergedAway"/>) on a row without an end is kept,
    /// so the row is still merged (review Important 2).</summary>
    Task<bool> UpdateAsync(DataGap gap, string expectedState, CancellationToken ct);

    /// <summary>CHG-236 Task 5.2: merges a row from <see cref="ListMergedAwayAsync"/> into the newest source-wide row of
    /// its source that is open after its start (<see cref="GapMerge.Plan"/>), in one transaction. False when there is no
    /// such row yet.</summary>
    Task<bool> MergeIntoSourceWideAsync(DataGap row, CancellationToken ct);
}

/// <summary>CHG-236: Postgres gap register (database/scripts/73_ingestion_data_gaps.sql).</summary>
public sealed class DataGapStore : IDataGapStore
{
    private const string Columns = """
        gap_id AS GapId, data_source_id AS DataSourceId, loop_id AS LoopId, start_ms AS StartMs, end_ms AS EndMs,
        state AS State, origin AS Origin, ot_count_last AS OtCountLast, ot_checks AS OtChecks,
        next_check_at AS NextCheckAt, backfill_id AS BackfillId, reason AS Reason, created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    /// <summary>The row of a change: by id, or by (source, loop, start) - the unique key, a NULL loop counted as one.</summary>
    private const string Match = """
        (gap_id = @GapId OR (data_source_id = @DataSourceId AND COALESCE(loop_id, '') = COALESCE(CAST(@LoopId AS text), '')
                             AND start_ms = @StartMs))
        """;

    private readonly NpgsqlDataSource _db;

    public DataGapStore(NpgsqlDataSource db) => _db = db;

    public Task OpenAsync(DataGap gap, CancellationToken ct) => ApplyAsync(new[] { GapChange.Open(gap) }, ct);

    public Task CloseAsync(DataGap gap, long endMs, CancellationToken ct) => ApplyAsync(new[] { GapChange.Close(gap, endMs) }, ct);

    public async Task ApplyAsync(IReadOnlyList<GapChange> changes, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var change in changes)
        {
            var g = change.Gap;
            var args = new
            {
                g.GapId, g.DataSourceId, g.LoopId, g.StartMs, g.EndMs, g.State, g.Origin, g.Reason, g.BackfillId,
                end = change.EndMs, marker = GapReasons.MergedAway,
            };
            if (change.Kind == GapChangeKind.Open)
            {
                // CHG-243: backfill_id is set only by the scheduler's NOT_ON_OT record; the detector's rows carry none.
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.data_gap (gap_id, data_source_id, loop_id, start_ms, end_ms, state, origin, reason, backfill_id)
                    VALUES (@GapId, @DataSourceId, @LoopId, @StartMs, @EndMs, @State, @Origin, @Reason, @BackfillId)
                    ON CONFLICT DO NOTHING
                    """, args, tx, cancellationToken: ct));
                continue;
            }
            if (change.Kind == GapChangeKind.Delete && await conn.ExecuteAsync(new CommandDefinition($"""
                    DELETE FROM ingestion.data_gap
                    WHERE state = 'OPEN' AND backfill_id IS NULL AND end_ms IS NULL AND {Match}
                    """, args, tx, cancellationToken: ct)) > 0)
                continue;
            if (change.EndMs is null)
            {
                // Only a source-wide merge deletes without an end. A per-loop row it could not delete was taken (by the
                // scheduler or a person): mark it, and the scheduler merges it into the source-wide row (Task 5.2).
                if (change.Kind == GapChangeKind.Delete)
                    await conn.ExecuteAsync(new CommandDefinition($"""
                        UPDATE ingestion.data_gap SET reason = @marker, updated_at = NOW()
                        WHERE end_ms IS NULL AND loop_id IS NOT NULL AND state IN ('OPEN','WAITING','LOADING') AND {Match}
                        """, args, tx, cancellationToken: ct));
                continue;
            }
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE ingestion.data_gap
                SET end_ms = @end, state = CASE WHEN state = 'OPEN' THEN 'CLOSED' ELSE state END, updated_at = NOW()
                WHERE end_ms IS NULL AND {Match}
                """, args, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<DataGap>> ListOpenAsync(Guid dataSourceId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE data_source_id = @dataSourceId AND end_ms IS NULL ORDER BY start_ms
            """, new { dataSourceId }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<DataGap>> ListDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE state IN ('OPEN','CLOSED','WAITING') AND (next_check_at IS NULL OR next_check_at <= @now)
            ORDER BY start_ms
            """, new { now = now.UtcDateTime }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<DataGap>> ListOverlappingAsync(Guid dataSourceId, long fromMs, long toMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE data_source_id = @dataSourceId AND start_ms < @toMs AND (end_ms IS NULL OR end_ms > @fromMs)
            ORDER BY start_ms
            """, new { dataSourceId, fromMs, toMs }, cancellationToken: ct))).ToList();
    }

    public async Task<bool> SetStateAsync(Guid gapId, string state, string? reason, Guid? backfillId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.data_gap
            SET state = @state, reason = COALESCE(CAST(@reason AS text), reason),
                backfill_id = COALESCE(CAST(@backfillId AS uuid), backfill_id), updated_at = NOW()
            WHERE gap_id = @gapId
            """, new { gapId, state, reason, backfillId }, cancellationToken: ct)) > 0;
    }

    public async Task<DataGap?> GetAsync(Guid gapId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<DataGap>(new CommandDefinition(
            $"SELECT {Columns} FROM ingestion.data_gap WHERE gap_id = @gapId", new { gapId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<DataGap>> ListAsync(IReadOnlyList<string>? states, long? fromMs, int limit, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE (CAST(@states AS text[]) IS NULL OR state = ANY(CAST(@states AS text[])))
              AND (CAST(@fromMs AS bigint) IS NULL OR end_ms IS NULL OR end_ms >= CAST(@fromMs AS bigint))
            ORDER BY start_ms DESC LIMIT @limit
            """, new { states = states is { Count: > 0 } ? states.ToArray() : null, fromMs, limit }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<DataGap>> ListByStateAsync(string state, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition(
            $"SELECT {Columns} FROM ingestion.data_gap WHERE state = @state ORDER BY start_ms",
            new { state }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<DataGap>> ListMergedAwayAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE reason = @marker AND end_ms IS NULL AND loop_id IS NOT NULL ORDER BY start_ms
            """, new { marker = GapReasons.MergedAway }, cancellationToken: ct))).ToList();
    }

    /// <summary>No other row of the same source and loop may already start at @newStart (the unique key).</summary>
    private const string FreeStart = """
        NOT EXISTS (SELECT 1 FROM ingestion.data_gap o
                    WHERE o.gap_id <> g.gap_id AND o.data_source_id = g.data_source_id
                      AND COALESCE(o.loop_id, '') = COALESCE(g.loop_id, '') AND o.start_ms = @newStart)
        """;

    public async Task<bool> UpdateAsync(DataGap gap, string expectedState, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition($"""
            UPDATE ingestion.data_gap g
            SET state = @State, ot_count_last = @OtCountLast, ot_checks = @OtChecks,
                reason = CASE WHEN g.reason = @marker AND g.end_ms IS NULL THEN g.reason ELSE @Reason END,
                next_check_at = @NextCheckAt, backfill_id = @BackfillId, start_ms = @newStart, updated_at = NOW()
            WHERE g.gap_id = @GapId AND g.state = @expectedState AND (g.end_ms IS NULL OR @newStart < g.end_ms)
              AND {FreeStart}
            """, new
        {
            gap.GapId, gap.State, gap.Reason, gap.OtCountLast, gap.OtChecks, gap.BackfillId, expectedState,
            NextCheckAt = gap.NextCheckAt is { } next ? DateTime.SpecifyKind(next, DateTimeKind.Utc) : (DateTime?)null,
            newStart = gap.StartMs, marker = GapReasons.MergedAway,
        }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> MergeIntoSourceWideAsync(DataGap row, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var args = new { row.GapId, marker = GapReasons.MergedAway };
        var stored = await conn.QuerySingleOrDefaultAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE gap_id = @GapId AND end_ms IS NULL AND reason = @marker FOR UPDATE
            """, args, tx, cancellationToken: ct));
        var sourceWide = stored is null ? null : await conn.QuerySingleOrDefaultAsync<DataGap>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.data_gap
            WHERE data_source_id = @DataSourceId AND loop_id IS NULL AND (end_ms IS NULL OR end_ms > @StartMs)
            ORDER BY start_ms DESC LIMIT 1 FOR UPDATE
            """, new { stored.DataSourceId, stored.StartMs }, tx, cancellationToken: ct));
        if (stored is null || GapMerge.Plan(stored, sourceWide) is not { } plan)
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        if (plan.SourceWideStartMs is { } newStart)
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE ingestion.data_gap g SET start_ms = @newStart, ot_count_last = NULL, ot_checks = 0, updated_at = NOW()
                WHERE g.gap_id = @id AND {FreeStart}
                """, new { id = sourceWide!.GapId, newStart }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(plan.CloseRowAtMs is null
            ? "DELETE FROM ingestion.data_gap WHERE gap_id = @GapId"
            : """
              UPDATE ingestion.data_gap
              SET end_ms = @end, state = 'CLOSED', reason = NULL, backfill_id = NULL, next_check_at = NULL, updated_at = NOW()
              WHERE gap_id = @GapId
              """, new { row.GapId, end = plan.CloseRowAtMs }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }
}
