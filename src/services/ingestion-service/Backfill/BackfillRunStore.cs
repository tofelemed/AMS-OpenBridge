using Dapper;
using Npgsql;

namespace Traverse.IngestionService.Backfill;

/// <summary>The run register (ingestion.backfill_run + ingestion.backfill_run_hour), faked in tests.</summary>
public interface IBackfillRunStore
{
    /// <summary>Applies <see cref="BackfillStartRule.Decide"/> atomically and inserts the run QUEUED unless it
    /// conflicts. When the newest run of the same request stopped early (FAILED or CANCELLED) its cursor, counts and
    /// hours are handed over, so the new run resumes where that one stopped.</summary>
    Task<StartResult> TryStartAsync(NewBackfillRun run, CancellationToken ct);
    /// <summary>The run without its preview JSON (HasPreview tells whether one is stored), with the preview's skipped list
    /// (review I-2). <see cref="ListAsync"/> reads the same.</summary>
    Task<BackfillRunRow?> GetAsync(Guid id, CancellationToken ct);
    /// <summary>Just the state: the runner asks at every loop-hour boundary.</summary>
    Task<string?> GetStateAsync(Guid id, CancellationToken ct);
    /// <summary>CHG-236 Task 5.2: the newest run whose gap_ids hold the gap; null when none does.</summary>
    Task<BackfillRunRow?> LatestForGapAsync(Guid gapId, CancellationToken ct);
    /// <summary>CHG-236 Task 5.2: how many FAILED runs hold the gap in their gap_ids, whatever their trigger (the
    /// automatic attempt limit, Gaps:MaxAutoAttempts).</summary>
    Task<int> CountFailedForGapAsync(Guid gapId, CancellationToken ct);
    /// <summary>CHG-228 final re-review N1: the loops, among these, that a FAILED run other than <paramref name="exceptId"/>
    /// published samples for inside [fromMs, toMs); empty when none. Its data may be in our historian without a
    /// recalculation. CHG-228 Task 1.2g: an empty run announces exactly these loops.</summary>
    Task<IReadOnlyList<string>> FailedLoadSharedLoopsAsync(Guid exceptId, IReadOnlyList<string> loopIds, long fromMs, long toMs, CancellationToken ct);
    Task<IReadOnlyList<BackfillRunRow>> ListAsync(int limit, CancellationToken ct);
    /// <summary>CHG-228 Task 1.7: the QUEUED, LOADING and VERIFYING runs of one trigger, oldest first (the late-sample
    /// router's recovery scan).</summary>
    Task<IReadOnlyList<BackfillRunRow>> ActiveRunsAsync(string trigger, CancellationToken ct);
    /// <summary>The run the runner drives next: MANUAL or AUTO, VERIFYING and LOADING first (resume after a restart),
    /// then the oldest QUEUED. LATE_LIVE runs belong to the late-sample router (Task 1.7).</summary>
    Task<BackfillRunRow?> NextRunnableAsync(CancellationToken ct);
    /// <summary>Compare-and-set on the state; an end state stamps finished_at. False when the run is no longer in
    /// <paramref name="from"/> (for example cancelled meanwhile).</summary>
    Task<bool> TryTransitionAsync(Guid id, string from, string to, string? error, CancellationToken ct);
    /// <summary>cplm-api's DONE (CHG-228 Task 1.5b): VERIFYING, LOADED or RECALCULATING -> DONE (VERIFYING because the
    /// runner announces LOADED before it sets it), storing its counts and its note (e.g. "results too old to
    /// recalculate") in the error column. False when the run is in any other state (for example already ended).</summary>
    Task<bool> TryCompleteRecalculationAsync(Guid id, long? resultsUpdated, long? daysUpdated, string? note, CancellationToken ct);
    /// <summary>QUEUED, LOADING or VERIFYING -> CANCELLED. The runner sees it at its next loop-hour boundary.</summary>
    Task<bool> TryCancelAsync(Guid id, CancellationToken ct);
    /// <summary>Moves the cursor and counts, and records the loaded hour, in one transaction.</summary>
    Task SaveProgressAsync(Guid id, BackfillProgress progress, BackfillRunHour? hour, CancellationToken ct);
    /// <summary>CHG-228 Task 1.7: a LATE_LIVE run covers the loops and the min / max sample times its burst has seen
    /// (the range only widens; other triggers are left alone).</summary>
    Task SaveRangeAsync(Guid id, IReadOnlyList<string> loopIds, long fromMs, long toMs, CancellationToken ct);
    Task<IReadOnlyList<BackfillRunHour>> ListHoursAsync(Guid id, CancellationToken ct);
    Task SavePreviewAsync(Guid id, string previewJson, CancellationToken ct);
}

/// <summary>CHG-228: Postgres run register (database/scripts/71_ingestion_backfill.sql).</summary>
public sealed class BackfillRunStore : IBackfillRunStore
{
    /// <summary>pg_advisory_xact_lock key: one start decision at a time across every replica.</summary>
    private const long StartLockKey = 228_0015;

    private const string Columns = """
        backfill_id, data_source_id, loop_ids, from_ms, to_ms, mode, state, trigger, read_count, published_count,
        skipped_count, cursor::text AS cursor, preview IS NOT NULL AS has_preview, error, created_by, created_at,
        finished_at, results_updated, days_updated, gap_ids
        """;

    /// <summary>Review I-2: the REST reads (GET /backfills, GET /backfills/{id}) also take the preview's skipped list (a few
    /// KB), so loopsTotal leaves those loops out. Only there, and only for the rows returned: reading it unpacks the whole
    /// preview (megabytes for a week of every loop) on the database side.</summary>
    private const string WireColumns = Columns + ", (preview -> 'skipped')::text AS preview_skipped";

    private const string ActiveStates = "('QUEUED','LOADING','VERIFYING')";

    private readonly NpgsqlDataSource _db;

    public BackfillRunStore(NpgsqlDataSource db) => _db = db;

    public async Task<StartResult> TryStartAsync(NewBackfillRun run, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(@StartLockKey)",
            new { StartLockKey }, tx, cancellationToken: ct));
        var active = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT count(*)::int FROM ingestion.backfill_run WHERE state IN {ActiveStates}", transaction: tx,
            cancellationToken: ct));
        var decision = BackfillStartRule.Decide(run.Trigger, active);
        if (decision == StartDecision.Conflict)
        {
            await tx.RollbackAsync(ct);
            return new StartResult(decision, null);
        }

        var loopIds = run.LoopIds.ToArray();
        var newest = await conn.QuerySingleOrDefaultAsync<BackfillRunRow>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.backfill_run
            WHERE data_source_id = @DataSourceId AND from_ms = @FromMs AND to_ms = @ToMs AND loop_ids = @loopIds
            ORDER BY created_at DESC LIMIT 1
            """, new { run.DataSourceId, run.FromMs, run.ToMs, loopIds }, tx, cancellationToken: ct));
        var carry = BackfillStartRule.ResumeFor(run, newest);

        var id = Guid.NewGuid();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.backfill_run (backfill_id, data_source_id, loop_ids, from_ms, to_ms, mode, state, trigger,
                read_count, published_count, skipped_count, cursor, created_by, gap_ids)
            VALUES (@id, @DataSourceId, @loopIds, @FromMs, @ToMs, @Mode, 'QUEUED', @Trigger,
                @read, @published, @skipped, CAST(@cursor AS jsonb), @CreatedBy, CAST(@gapIds AS uuid[]))
            """, new
        {
            id, run.DataSourceId, loopIds, run.FromMs, run.ToMs, run.Mode, run.Trigger, run.CreatedBy,
            read = carry?.ReadCount ?? 0, published = carry?.PublishedCount ?? 0, skipped = carry?.SkippedCount ?? 0,
            cursor = carry?.Cursor ?? "{}", gapIds = run.GapIds?.ToArray(),   // CHG-236 Task 5.2: AUTO runs only
        }, tx, cancellationToken: ct));
        if (carry is not null)
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.backfill_run_hour (backfill_id, loop_id, hour_ms, held_before, published)
                SELECT @id, loop_id, hour_ms, held_before, published FROM ingestion.backfill_run_hour
                WHERE backfill_id = @from
                """, new { id, from = carry.BackfillId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return new StartResult(decision, id);
    }

    public async Task<BackfillRunRow?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<BackfillRunRow>(new CommandDefinition(
            $"SELECT {WireColumns} FROM ingestion.backfill_run WHERE backfill_id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<BackfillRunRow?> LatestForGapAsync(Guid gapId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<BackfillRunRow>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.backfill_run WHERE @gapId = ANY(gap_ids) ORDER BY created_at DESC LIMIT 1
            """, new { gapId }, cancellationToken: ct));
    }

    public async Task<int> CountFailedForGapAsync(Guid gapId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM ingestion.backfill_run WHERE state = 'FAILED' AND @gapId = ANY(gap_ids)",
            new { gapId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<string>> FailedLoadSharedLoopsAsync(Guid exceptId, IReadOnlyList<string> loopIds,
        long fromMs, long toMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT l.loop_id FROM ingestion.backfill_run r, unnest(r.loop_ids) AS l(loop_id)
            WHERE r.state = 'FAILED' AND r.published_count > 0 AND r.backfill_id <> @exceptId
              AND r.from_ms < @toMs AND r.to_ms > @fromMs AND l.loop_id = ANY(CAST(@loopIds AS text[]))
            ORDER BY l.loop_id
            """, new { exceptId, loopIds = loopIds.ToArray(), fromMs, toMs }, cancellationToken: ct))).ToList();
    }

    public async Task<string?> GetStateAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT state FROM ingestion.backfill_run WHERE backfill_id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BackfillRunRow>> ListAsync(int limit, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        // The newest rows first, then the skipped lists of those rows only (a top-N sort would compute it for every row).
        return (await conn.QueryAsync<BackfillRunRow>(new CommandDefinition($"""
            SELECT {WireColumns}
            FROM (SELECT * FROM ingestion.backfill_run ORDER BY created_at DESC LIMIT @limit) newest
            ORDER BY created_at DESC
            """, new { limit }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<BackfillRunRow>> ActiveRunsAsync(string trigger, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BackfillRunRow>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.backfill_run
            WHERE trigger = @trigger AND state IN {ActiveStates} ORDER BY created_at
            """, new { trigger }, cancellationToken: ct))).ToList();
    }

    public async Task<BackfillRunRow?> NextRunnableAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<BackfillRunRow>(new CommandDefinition($"""
            SELECT {Columns} FROM ingestion.backfill_run
            WHERE state IN {ActiveStates} AND trigger IN ('MANUAL','AUTO')
            ORDER BY CASE state WHEN 'QUEUED' THEN 1 ELSE 0 END, created_at LIMIT 1
            """, cancellationToken: ct));
    }

    public async Task<bool> TryTransitionAsync(Guid id, string from, string to, string? error, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.backfill_run
            SET state = @to,
                error = COALESCE(CAST(@error AS text), error),
                finished_at = CASE WHEN @end THEN NOW() ELSE finished_at END
            WHERE backfill_id = @id AND state = @from
            """, new { id, from, to, error, end = BackfillStates.IsEnd(to) }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> TryCompleteRecalculationAsync(
        Guid id, long? resultsUpdated, long? daysUpdated, string? note, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.backfill_run
            SET state = 'DONE', results_updated = @resultsUpdated, days_updated = @daysUpdated,
                error = CASE WHEN COALESCE(CAST(@note AS text), '') = '' THEN error
                             WHEN COALESCE(error, '') = '' THEN CAST(@note AS text)
                             ELSE error || '; ' || CAST(@note AS text) END,   -- review M-4: BackfillRunNotes.Join
                finished_at = NOW()
            WHERE backfill_id = @id AND state IN ('VERIFYING','LOADED','RECALCULATING')
            """, new { id, resultsUpdated, daysUpdated, note }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> TryCancelAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition($"""
            UPDATE ingestion.backfill_run SET state = 'CANCELLED', finished_at = NOW()
            WHERE backfill_id = @id AND state IN {ActiveStates}
            """, new { id }, cancellationToken: ct)) > 0;
    }

    public async Task SaveProgressAsync(Guid id, BackfillProgress progress, BackfillRunHour? hour, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (hour is not null)
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.backfill_run_hour (backfill_id, loop_id, hour_ms, held_before, published)
                VALUES (@BackfillId, @LoopId, @HourMs, @HeldBefore, @Published)
                ON CONFLICT (backfill_id, loop_id, hour_ms)
                DO UPDATE SET held_before = EXCLUDED.held_before, published = EXCLUDED.published
                """, hour, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.backfill_run
            SET cursor = CAST(@cursor AS jsonb), read_count = @Read, published_count = @Published, skipped_count = @Skipped
            WHERE backfill_id = @id
            """, new { id, cursor = progress.Cursor.ToJson(), progress.Read, progress.Published, progress.Skipped },
            tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task SaveRangeAsync(Guid id, IReadOnlyList<string> loopIds, long fromMs, long toMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.backfill_run
            SET loop_ids = @loopIds, from_ms = LEAST(from_ms, @fromMs), to_ms = GREATEST(to_ms, @toMs)
            WHERE backfill_id = @id AND trigger = 'LATE_LIVE'
            """, new { id, loopIds = loopIds.ToArray(), fromMs, toMs }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BackfillRunHour>> ListHoursAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<BackfillRunHour>(new CommandDefinition("""
            SELECT backfill_id AS BackfillId, loop_id AS LoopId, hour_ms AS HourMs, held_before AS HeldBefore,
                   published AS Published
            FROM ingestion.backfill_run_hour WHERE backfill_id = @id ORDER BY loop_id, hour_ms
            """, new { id }, cancellationToken: ct))).ToList();
    }

    public async Task SavePreviewAsync(Guid id, string previewJson, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE ingestion.backfill_run SET preview = CAST(@previewJson AS jsonb) WHERE backfill_id = @id",
            new { id, previewJson }, cancellationToken: ct));
    }
}
