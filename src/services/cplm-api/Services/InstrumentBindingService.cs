using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services;

public sealed record InstrumentBinding(
    Guid BindingId, string LoopId, string SignalRole, string DeviceId, string? InstallationId, string SourceId,
    DateTime ValidFrom, DateTime? ValidTo, string ApprovedBy, DateTime ApprovedAt, string? Note);

public interface IInstrumentBindingService
{
    /// <summary>The loop's v2.5 binding history (read only since loop types H2).</summary>
    Task<IReadOnlyList<InstrumentBinding>> ListAsync(string loopId, CancellationToken ct);
}

/// <summary>Pure as-of resolution over a binding history (spec v6 §4.2; NR-041).</summary>
public static class BindingResolution
{
    /// <summary>The binding in force for a role at <paramref name="at"/>: valid_from ≤ at &lt; valid_to (open = ∞).</summary>
    public static InstrumentBinding? AsOf(IEnumerable<InstrumentBinding> history, string signalRole, DateTime at) =>
        history.Where(b => string.Equals(b.SignalRole, signalRole, StringComparison.OrdinalIgnoreCase)
                           && b.ValidFrom <= at && (b.ValidTo is null || at < b.ValidTo))
               .OrderByDescending(b => b.ValidFrom)
               .FirstOrDefault();
}

/// <summary>
/// v2.5 Task 1H.3 (spec v6 §4.2): the effective-dated PRIMARY device bindings per loop signal, cpm.signal_device_binding_history.
/// CHG-305 (loop types H2, owner decision O-6): the table is history only. Links are written in cpm.instrument_link
/// (POST /api/v1/cpm/instruments/loops/{loopId}/links) and InstrumentBindingPublisher projects them to the engine as
/// cplm.loop.binding; nothing writes or publishes this table any more (cpm-29 copied its rows into the links).
/// </summary>
public sealed class InstrumentBindingService : IInstrumentBindingService
{
    private readonly NpgsqlDataSource _db;

    public InstrumentBindingService([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    public async Task<IReadOnlyList<InstrumentBinding>> ListAsync(string loopId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return (await conn.QueryAsync<InstrumentBinding>("""
            SELECT binding_id AS BindingId, loop_id AS LoopId, signal_role AS SignalRole, device_id AS DeviceId,
                   installation_id AS InstallationId, source_id AS SourceId, valid_from AS ValidFrom, valid_to AS ValidTo,
                   approved_by AS ApprovedBy, approved_at AS ApprovedAt, note AS Note
            FROM cpm.signal_device_binding_history
            WHERE lower(loop_id) = lower(@loopId)
            ORDER BY signal_role, valid_from DESC
            """, new { loopId })).ToList();
    }
}
