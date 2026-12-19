using Dapper;
using Npgsql;
using Traverse.CplmApi.Services.Registry;
using Traverse.CplmApi.Services;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>
/// CHG-282 / CHG-283 / CHG-285 (H1.3, H1.4, H1.6): loop signal → device links, suggestions and the dropdown, and the
/// coverage list. A link write is serialised per loop signal (advisory lock) and the database refuses overlaps itself
/// (exclusion constraints). H2 (CHG-305): after each write the controller re-publishes cplm.loop.binding from these links
/// (InstrumentBindingPublisher); the watch-only switch decides whether the engine applies health.
/// </summary>
public sealed class InstrumentLinkStore
{
    private readonly NpgsqlDataSource _db;

    public InstrumentLinkStore([FromKeyedServices("cplm")] NpgsqlDataSource db) => _db = db;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        await InstrumentSchema.EnsureAsync(_db, ct);
        return await _db.OpenConnectionAsync(ct);
    }

    private static Task<string?> LoopAsync(NpgsqlConnection conn, string loopId, NpgsqlTransaction? tx = null) =>
        conn.ExecuteScalarAsync<string?>("SELECT loop_id FROM cpm.loop_registry WHERE lower(loop_id) = lower(@loopId)", new { loopId }, tx);

    /// <summary>A loop's links (open only, or with the ended ones); null when the loop is not registered.</summary>
    public async Task<IReadOnlyList<InstrumentLinkView>?> ForLoopAsync(string loopId, bool includeEnded, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var stored = await LoopAsync(conn, loopId);
        if (stored is null) return null;
        if (!includeEnded) return await InstrumentReadSql.OpenLinksAsync(conn, stored);
        return (await conn.QueryAsync<InstrumentLinkView>($"""
            SELECT {InstrumentReadSql.LinkColumns} FROM cpm.instrument_link WHERE loop_id = @stored
            ORDER BY signal_role, valid_from DESC
            """, new { stored })).ToList();
    }

    /// <summary>Links a device to a loop signal; a PRIMARY / VALVE_POSITIONER device already there is ended at the new start.</summary>
    public async Task<LinkWriteResult> CreateAsync(string loopId, CreateLinkRequest? req, string actor, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var stored = await LoopAsync(conn, loopId, tx) ?? throw new InstrumentNotFoundException($"Loop '{loopId}' is not registered.");
        var device = await InstrumentReadSql.DeviceAsync(conn, TagKey.Normalize(req?.TagName), tx);
        var plan = InstrumentLinkRules.Check(req, device, DateTime.UtcNow);
        await conn.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext('cpm.instrument_link|' || @stored || '|' || @role))",
            new { stored, role = plan.SignalRole }, tx);
        var signalLinks = await conn.QueryAsync<InstrumentLinkView>($"""
            SELECT {InstrumentReadSql.LinkColumns} FROM cpm.instrument_link WHERE loop_id = @stored AND signal_role = @role
            """, new { stored, role = plan.SignalRole }, tx);
        var replaced = InstrumentLinkRules.Replaces(plan, signalLinks);
        InstrumentLinkView? ended = null;
        try
        {
            if (replaced is not null)
                ended = await conn.QuerySingleAsync<InstrumentLinkView>($"""
                    UPDATE cpm.instrument_link SET valid_to = @from, ended_by = @actor, ended_at = NOW(),
                        note = COALESCE(note || ' | ', '') || 'replaced by ' || @tag
                    WHERE link_id = @id RETURNING {InstrumentReadSql.LinkColumns}
                    """, new { from = plan.ValidFrom, actor, tag = plan.TagKey, id = replaced.LinkId }, tx);
            // CHG-422 (R02 16): the replaced valve device's open episodes end with that reason, not as recovered
            if (ended is not null && EpisodeApplicability.EndsValveEpisodes(ended.SignalRole, ended.LinkKind))
                await EpisodeApplicability.EndValveEpisodesAsync(conn, tx, stored, plan.ValidFrom, EventFrameLifecycle.DeviceReplacedReason);
            var created = await conn.QuerySingleAsync<InstrumentLinkView>($"""
                INSERT INTO cpm.instrument_link (link_id, loop_id, signal_role, tag_key, link_kind, valid_from, origin, note, created_by)
                VALUES (@id, @stored, @role, @tag, @kind, @from, @origin, @note, @actor)
                RETURNING {InstrumentReadSql.LinkColumns}
                """, new
            {
                id = Guid.NewGuid(), stored, role = plan.SignalRole, tag = plan.TagKey, kind = plan.Kind, from = plan.ValidFrom,
                origin = req!.FromSuggestion == true ? "SUGGESTION" : "USER", note = Cut(req.Note, 500), actor,
            }, tx);
            await tx.CommitAsync(ct);
            return new LinkWriteResult(created, ended);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ExclusionViolation)
        {
            throw new InstrumentConflictException(
                $"{plan.SignalRole} of {stored} already has a device for that time. End it first or choose a later start.");
        }
    }

    /// <summary>Ends a link (valid_to = now or a given past time); the row stays.</summary>
    public async Task<InstrumentLinkView> EndAsync(Guid linkId, EndLinkRequest? req, string actor, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var link = await conn.QuerySingleOrDefaultAsync<InstrumentLinkView>(
            $"SELECT {InstrumentReadSql.LinkColumns} FROM cpm.instrument_link WHERE link_id = @linkId FOR UPDATE", new { linkId }, tx)
            ?? throw new InstrumentNotFoundException($"No link {linkId}.");
        var to = InstrumentLinkRules.CheckEnd(link, req?.ValidTo, DateTime.UtcNow);
        var ended = await conn.QuerySingleAsync<InstrumentLinkView>($"""
            UPDATE cpm.instrument_link SET valid_to = @to, ended_by = @actor, ended_at = NOW(),
                note = CASE WHEN @note::text IS NULL THEN note ELSE COALESCE(note || ' | ', '') || @note END
            WHERE link_id = @linkId RETURNING {InstrumentReadSql.LinkColumns}
            """, new { to, actor, note = Cut(req?.Note, 500), linkId }, tx);
        // CHG-422 (R02 16): a valve device taken out of service ends the loop's open valve episodes as decommissioned
        if (EpisodeApplicability.EndsValveEpisodes(ended.SignalRole, ended.LinkKind) && ended.ValidTo is { } endAt)
            await EpisodeApplicability.EndValveEpisodesAsync(conn, tx, ended.LoopId, endAt, EventFrameLifecycle.DeviceDecommissionedReason);
        await tx.CommitAsync(ct);
        return ended;
    }

    /// <summary>Suggested devices for a loop (null when the loop is not registered).</summary>
    public async Task<IReadOnlyList<InstrumentSuggestion>?> SuggestionsAsync(string loopId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var stored = await LoopAsync(conn, loopId);
        if (stored is null) return null;
        var catalogue = await InstrumentReadSql.CatalogueAsync(conn);
        return InstrumentSuggestions.ForLoop(stored, catalogue.Values, await InstrumentReadSql.OpenLinksAsync(conn, stored));
    }

    /// <summary>The device dropdown for one loop signal: fitting, not decommissioned, the loop's suggestions first.</summary>
    public async Task<IReadOnlyList<InstrumentRecord>> OptionsAsync(string? loopId, string role, string kind, string? search, int limit,
        CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var catalogue = await InstrumentReadSql.CatalogueAsync(conn);
        var suggested = new HashSet<string>(StringComparer.Ordinal);
        var stored = string.IsNullOrWhiteSpace(loopId) ? null : await LoopAsync(conn, loopId);
        if (stored is not null)
            foreach (var s in InstrumentSuggestions.ForLoop(stored, catalogue.Values, await InstrumentReadSql.OpenLinksAsync(conn, stored)))
                if (s.SignalRole == role || (s.Kind == kind && kind == LinkKinds.ValvePositioner)) suggested.Add(s.TagKey);
        return InstrumentSuggestions.Options(catalogue.Values, role, kind, search, suggested, limit);
    }

    /// <summary>The coverage list: active loops without a device, devices never reported, tags PRM sends that are not listed.</summary>
    public async Task<CoverageReport> CoverageAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var loops = (await conn.QueryAsync<CoverageLoop>($"""
            SELECT loop_id AS LoopId, display_name AS DisplayName, unit AS Unit,
                   ({OptionalInputs.VpApplicabilitySql}) = 'EXPECTED' AS ValveExpected
            FROM cpm.loop_registry WHERE is_active ORDER BY loop_id
            """)).ToList();
        var catalogue = (await InstrumentReadSql.CatalogueAsync(conn)).Values.ToList();
        return InstrumentCoverage.Build(loops, catalogue, await InstrumentReadSql.OpenLinksAsync(conn), await InstrumentReadSql.StatesAsync(conn));
    }

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
