// CHG-420 (SME review R02 D10, item M5): the loop's required duty (cpm.loop_registry.required_duty) - read, set or clear, then
// re-publish the loop so the engine judges its normal mode against it.
using Dapper;

namespace Traverse.CplmApi.Services.Structures;

public sealed partial class ControlStructureStore
{
    public async Task<RequiredDutyView?> GetRequiredDutyAsync(string loopId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        await using var conn = await _db.OpenConnectionAsync(ct);
        var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, string? Duty)>(
            "SELECT loop_id, required_duty::text FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
        return row.LoopId is null ? null : RequiredDuties.View(row.LoopId, row.Duty);
    }

    /// <summary>Sets (or with a blank kind clears: not declared) the loop's required duty, then re-publishes the loop.</summary>
    public async Task<RequiredDutyView?> SetRequiredDutyAsync(string loopId, RequiredDutyRequest? req, CancellationToken ct)
    {
        var json = RequiredDuties.ToJson(req);
        await EnsureSchemaAsync(ct);
        string stored;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            var row = await conn.QueryFirstOrDefaultAsync<(string LoopId, bool IsActive)>(
                "SELECT loop_id, is_active FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId });
            if (row.LoopId is null) return null;
            if (!row.IsActive) throw new StructureConflictException($"Loop '{row.LoopId}' is retired. Restore the loop first.");
            stored = row.LoopId;
            await conn.ExecuteAsync("UPDATE cpm.loop_registry SET required_duty = @json::jsonb, updated_at = NOW() WHERE loop_id = @stored",
                new { json, stored });
        }
        await PublishAsync(new[] { stored }, ct);
        return RequiredDuties.View(stored, json);
    }
}
