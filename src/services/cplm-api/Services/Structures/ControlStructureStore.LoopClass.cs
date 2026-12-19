// CHG-415 (SME review R02 13 / 18, item L5): the loop's declared measurement kind and operation class
// (cpm.loop_registry.loop_class) - read, set or clear, then re-publish the loop so the engine marks what it does not support.
using Dapper;

namespace Traverse.CplmApi.Services.Structures;

public sealed partial class ControlStructureStore
{
    public async Task<LoopClassView?> GetLoopClassAsync(string loopId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, string? Class)>(
            "SELECT loop_id, loop_class::text FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
        return row.LoopId is null ? null : LoopClasses.View(row.LoopId, row.Class);
    }

    /// <summary>Sets (blank / default words clear: not declared) the loop's measurement kind and operation class, then re-publishes it.</summary>
    public async Task<LoopClassView?> SetLoopClassAsync(string loopId, LoopClassRequest? req, CancellationToken ct)
    {
        var json = LoopClasses.ToJson(req);
        await EnsureSchemaAsync(ct);
        string stored;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, bool IsActive)>(
                "SELECT loop_id, is_active FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
            if (row.LoopId is null) return null;
            if (!row.IsActive) throw new StructureConflictException($"Loop '{row.LoopId}' is retired. Restore the loop first.");
            stored = row.LoopId;
            await conn.ExecuteAsync("UPDATE cpm.loop_registry SET loop_class = @json::jsonb, updated_at = NOW() WHERE loop_id = @stored",
                new { json, stored });
        }
        await PublishAsync(new[] { stored }, ct);
        return LoopClasses.View(stored, json);
    }
}
