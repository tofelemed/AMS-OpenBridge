using Dapper;
using Npgsql;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Services;

public sealed partial class CpmLoopRegistryService
{
    /// <summary>
    /// Retires or restores one loop (matched without regard to case). Engines are not told: they stop by losing
    /// input, because ingestion drops an inactive loop at its next registry refresh. Loop types Phase 1 (Q4): a retire also
    /// ends, in the same transaction, every open control structure the loop is in, then re-publishes those structures' loops
    /// (the retired one too, so its own envelope stops naming the structure if it is restored later).
    /// </summary>
    public async Task<LoopRetireResult> SetRetiredAsync(string loopId, bool retire, CancellationToken ct, string? actor = null)
    {
        await EnsureSchemaAsync(ct);
        string? changed;
        IReadOnlyList<string> republish = Array.Empty<string>();
        await using (var conn = await _dataSource.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            changed = await conn.QueryFirstOrDefaultAsync<string>(retire ? LoopRetireSql.Retire : LoopRetireSql.Restore, new { loopId }, tx);
            if (changed is not null && retire)
                republish = await ControlStructureStore.EndForDepartingLoopsAsync(conn, tx, new[] { changed }, actor ?? "unknown", deleted: false);
            await tx.CommitAsync(ct);
        }
        if (changed is not null)
        {
            _logger.LogInformation("Loop {LoopId} {Action}", changed, retire ? "retired" : "restored");
            await RepublishAfterStructureEndAsync(republish, ct);
            return new LoopRetireResult(LoopRetireOutcome.Changed, changed);
        }
        await using var read = await _dataSource.OpenConnectionAsync(ct);
        var stored = await read.QueryFirstOrDefaultAsync<string>(LoopRetireSql.StoredId, new { loopId });
        return new LoopRetireResult(stored is null ? LoopRetireOutcome.NotFound : LoopRetireOutcome.Unchanged, stored);
    }

    /// <summary>
    /// Bulk delete's registry step (Q4): the open structures of the deleted loops end BEFORE the rows go (the member rows
    /// cascade with them, and the history and the partners must still be known), in one transaction with the DELETE.
    /// Returns the rows deleted and the surviving loops to re-publish.
    /// </summary>
    private static async Task<(int Affected, IReadOnlyList<string> Republish)> DeleteRegistryRowsAsync(
        NpgsqlConnection conn, string[] target, string actor, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        var republish = await ControlStructureStore.EndForDepartingLoopsAsync(conn, tx, target, actor, deleted: true);
        var affected = await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id = ANY(@ids)", new { ids = target }, tx);
        await tx.CommitAsync(ct);
        return (affected, republish);
    }

    /// <summary>The committed change is never undone by a broadcast hiccup: a failure is logged (a later republish carries it).</summary>
    private async Task RepublishAfterStructureEndAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        if (loopIds.Count == 0) return;
        try { await PublishEvidenceBatchAsync(loopIds, ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Structures ended; re-publishing {Count} loop(s) failed (republish evidence retries it)", loopIds.Count); }
    }
}
