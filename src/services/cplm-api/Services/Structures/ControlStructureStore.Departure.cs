// Loop types Phase 1 (owner decision Q4, 18 Dec 2026): a structure cannot outlive one of its loops. When a member loop is
// retired (loop retire) or deleted (bulk delete), every structure containing it that is still open (PROPOSED or CONFIRMED,
// valid_to null) ends in the same transaction: valid_to = now, status RETIRED, a RETIRE history row naming the loop. The
// remaining members are then re-published, so the partner loses the membership in the engine envelope. Ending a structure
// only returns its loops to today's standalone judging, which is the safe direction.
using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>The pure part: which open structures end, why, and which loops must be re-published.</summary>
public static class StructureDeparture
{
    public sealed record OpenStructure(Guid StructureId, IReadOnlyList<string> Members);

    /// <summary>One structure to end, with the departing member that ends it (the first, in ordinal order, when several leave).</summary>
    public sealed record Ending(Guid StructureId, string DepartingLoop);

    public sealed record Plan(IReadOnlyList<Ending> Endings, IReadOnlyList<string> Republish);

    /// <summary>
    /// Every open structure with a departing member ends. Republish = the members of those structures that stay registered
    /// (not departing); when <paramref name="republishDeparting"/> (a retire keeps the registry row), the departing loops
    /// too, so their own envelope stops naming the structure. Loop ids compare without regard to case.
    /// </summary>
    public static Plan For(IEnumerable<OpenStructure> open, IEnumerable<string> departing, bool republishDeparting)
    {
        var leaving = new HashSet<string>(departing, StringComparer.OrdinalIgnoreCase);
        var endings = new List<Ending>();
        var republish = new List<string>();
        foreach (var s in open.OrderBy(s => s.StructureId))
        {
            var gone = s.Members.Where(leaving.Contains).OrderBy(m => m, StringComparer.Ordinal).ToList();
            if (gone.Count == 0) continue;
            endings.Add(new Ending(s.StructureId, gone[0]));
            republish.AddRange(s.Members.Where(m => republishDeparting || !leaving.Contains(m)));
        }
        return new Plan(endings, republish.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToList());
    }

    public static string Note(string loopId, bool deleted) => $"member loop {loopId} {(deleted ? "deleted" : "retired")}";
}

public sealed partial class ControlStructureStore
{
    /// <summary>
    /// Ends every open structure of the departing loops inside the caller's transaction (before a delete removes the member
    /// rows, so the history and the partners are still known). Returns the loops to re-publish after the commit.
    /// </summary>
    public static async Task<IReadOnlyList<string>> EndForDepartingLoopsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        IReadOnlyList<string> loopIds, string actor, bool deleted)
    {
        if (loopIds.Count == 0) return Array.Empty<string>();
        await LockAsync(conn, tx);
        var rows = await conn.QueryAsync<(Guid StructureId, string LoopId)>("""
            SELECT m.structure_id, m.loop_id
            FROM cpm.control_structure_member m
            JOIN cpm.control_structure s ON s.structure_id = m.structure_id
            WHERE s.status IN ('PROPOSED', 'CONFIRMED') AND s.valid_to IS NULL
              AND s.structure_id IN (SELECT structure_id FROM cpm.control_structure_member WHERE lower(loop_id) = ANY(@lower))
            """, new { lower = loopIds.Select(l => l.ToLowerInvariant()).Distinct().ToArray() }, tx);
        var open = rows.GroupBy(r => r.StructureId)
            .Select(g => new StructureDeparture.OpenStructure(g.Key, g.Select(r => r.LoopId).ToList())).ToList();
        var plan = StructureDeparture.For(open, loopIds, republishDeparting: !deleted);
        foreach (var e in plan.Endings)
        {
            var before = await LoadAsync(conn, tx, e.StructureId, forUpdate: true);
            if (before is null) continue;
            // valid_to never before valid_from (a backdated start is always in the past; GREATEST guards the clock)
            await conn.ExecuteAsync("""
                UPDATE cpm.control_structure
                SET status = 'RETIRED', valid_to = GREATEST(NOW(), valid_from), retired_by = @actor, retired_at = NOW()
                WHERE structure_id = @id
                """, new { id = e.StructureId, actor }, tx);
            var after = await LoadAsync(conn, tx, e.StructureId, forUpdate: false);
            await RecordAsync(conn, tx, e.StructureId, StructureActions.Retire, before, after, actor, StructureDeparture.Note(e.DepartingLoop, deleted));
        }
        return plan.Republish;
    }
}
