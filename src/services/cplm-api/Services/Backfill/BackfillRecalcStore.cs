using System.Text.Json;
using Dapper;
using Npgsql;
using Traverse.CplmApi.Data;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>CHG-233 (Task 3.4) - what the recalculation flow reads and writes (an interface so the flow tests run without a database).</summary>
public interface IBackfillRecalcStore
{
    /// <summary>The registered loops among <paramref name="loopIds"/> (an unregistered loop has no gate results to recalculate).</summary>
    Task<IReadOnlyList<BackfillLoop>> LoopsAsync(IReadOnlyList<string> loopIds, CancellationToken ct);
    /// <summary>The largest persistenceWindows the loops' newest live results carry (0 when none says).</summary>
    Task<int> PersistenceWindowsAsync(IReadOnlyList<string> loopIds, CancellationToken ct);
    /// <summary>6.2g: the loops' peer links (cpm.loop_link, the registry's definition), so linked loops share a job.</summary>
    Task<BackfillLoopLinks> LinksAsync(IReadOnlyList<string> loopIds, CancellationToken ct);
    Task<BackfillBundleHistory> BundlesAsync(IReadOnlyCollection<string> sites, long untilMs, CancellationToken ct);
    /// <summary>The stored LIVE windows of the fused kinds (<paramref name="windowKinds"/>) in the range.</summary>
    Task<IReadOnlyList<StoredGateWindow>> StoredWindowsAsync(IReadOnlyList<string> loopIds, IReadOnlyList<string> windowKinds,
        long firstMarkMs, long lastMarkMs, CancellationToken ct);
    Task<IReadOnlyList<BackfillRunRow>> RunsAsync(Guid backfillId, CancellationToken ct);
    Task<IReadOnlyList<BackfillRunRow>> OpenRunsAsync(CancellationToken ct);
    Task MarkRunAsync(Guid analysisRunId, string state, string? error, CancellationToken ct);
    Task<IReadOnlyList<UpdatedGateWindow>> UpdatedWindowsAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct);
    Task InvalidateDaysAsync(IReadOnlyList<(DateOnly Day, Guid RunId)> days, CancellationToken ct);
    Task CloseAsync(Guid backfillId, CancellationToken ct);
    /// <summary>Keeps the gate-results end offsets taken when Flink reported the run's job FINISHED (a restart waits for the same ones).</summary>
    Task SetResultEndOffsetsAsync(Guid analysisRunId, IReadOnlyDictionary<int, long> endOffsets, long seenMs, CancellationToken ct);
    /// <summary>Final-review B-I1: writes the backfill's queue marker (its recalculation waits for another backfill's job).</summary>
    Task QueueAsync(BackfillRecalcPlan plan, CancellationToken ct);
}

/// <summary>The traverse_cplm side of the recalculation (statements in Data/BackfillRecalcSql.cs).</summary>
public sealed class BackfillRecalcStore : IBackfillRecalcStore
{
    private readonly NpgsqlDataSource _db;
    private readonly AnalysisRunStore _runs;
    private readonly ILogger<BackfillRecalcStore> _logger;

    public BackfillRecalcStore([FromKeyedServices("cplm")] NpgsqlDataSource db, ILogger<BackfillRecalcStore> logger)
    {
        _db = db;
        _logger = logger;
        _runs = new AnalysisRunStore(db, logger);
    }

    public async Task<IReadOnlyList<BackfillLoop>> LoopsAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(BackfillRecalcSql.Loops, new { ids = loopIds.ToArray() }, cancellationToken: ct));
        return rows.Select(r => new BackfillLoop((string)r.loop_id, (string)r.site, (string)r.loop_type, (Guid?)r.asset_id))
            .OrderBy(l => l.LoopId, StringComparer.Ordinal).ToList();
    }

    /// <summary>The links of <paramref name="loopIds"/> in the registry's own peer definition (CpmLoopRegistryService.PeerLinksSql).</summary>
    public async Task<BackfillLoopLinks> LinksAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<(string Loop, string Peer)>(new CommandDefinition(CpmLoopRegistryService.PeerLinksSql,
            new { ids = loopIds.ToArray() }, cancellationToken: ct));
        return new BackfillLoopLinks(rows.Select(r => (r.Loop, r.Peer)).ToList());
    }

    public async Task<int> PersistenceWindowsAsync(IReadOnlyList<string> loopIds, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        return await conn.ExecuteScalarAsync<int>(new CommandDefinition(BackfillRecalcSql.PersistenceWindows, new { ids = loopIds.ToArray() }, cancellationToken: ct));
    }

    /// <summary>The applied deployments, and each deployed bundle's own layer values as the live engine applies them
    /// (BackfillRecalcPlanner.LiveBundleProperties over the layers the deployment broadcast).</summary>
    public async Task<BackfillBundleHistory> BundlesAsync(IReadOnlyCollection<string> sites, long untilMs, CancellationToken ct)
    {
        List<dynamic> rows;
        await using (var conn = await _db.OpenConnectionAsync(ct))
            rows = (await conn.QueryAsync(new CommandDefinition(BackfillRecalcSql.Deployments,
                new { sites = sites.ToArray(), until = DateTimeOffset.FromUnixTimeMilliseconds(untilMs).UtcDateTime }, cancellationToken: ct))).ToList();
        var deployments = rows.Select(r => new BackfillDeployment((string)r.content_hash, (string)r.site, (string)r.scope_kind, (string)r.scope_ref,
            r.inherits is bool i && i, new DateTimeOffset(DateTime.SpecifyKind((DateTime)r.effective_from, DateTimeKind.Utc)).ToUnixTimeMilliseconds())).ToList();
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            string hash = r.content_hash;
            string? layers = r.layers;
            if (properties.ContainsKey(hash)) continue;
            try { properties[hash] = BackfillRecalcPlanner.LiveBundleProperties(layers ?? "[]"); }
            catch (JsonException ex) { _logger.LogWarning(ex, "Backfill planning: bundle {Hash} has unreadable layers; its segments run without it", hash); }
        }
        return new BackfillBundleHistory(deployments, hash => properties.TryGetValue(hash, out var json) ? json : null);
    }

    public async Task<IReadOnlyList<StoredGateWindow>> StoredWindowsAsync(IReadOnlyList<string> loopIds, IReadOnlyList<string> windowKinds,
        long firstMarkMs, long lastMarkMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(BackfillRecalcSql.StoredWindows,
            new { ids = loopIds.ToArray(), kinds = windowKinds.ToArray(), first = Utc(firstMarkMs), last = Utc(lastMarkMs) },
            cancellationToken: ct, commandTimeout: 120));
        return rows.Select(r => new StoredGateWindow((string)r.loop_id, (string)r.window_kind, Ms((DateTime)r.window_end), (bool)r.incomplete)).ToList();
    }

    public Task<IReadOnlyList<BackfillRunRow>> RunsAsync(Guid backfillId, CancellationToken ct) =>
        ReadRunsAsync(BackfillRecalcSql.Runs, new { id = backfillId.ToString() }, ct);

    public Task<IReadOnlyList<BackfillRunRow>> OpenRunsAsync(CancellationToken ct) => ReadRunsAsync(BackfillRecalcSql.OpenRuns, null, ct);

    public Task MarkRunAsync(Guid analysisRunId, string state, string? error, CancellationToken ct) =>
        _runs.MarkAsync(analysisRunId, state, null, error, ct);

    public async Task<IReadOnlyList<UpdatedGateWindow>> UpdatedWindowsAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(BackfillRecalcSql.UpdatedWindows,
            new { ids = runIds.ToArray(), first = Utc(firstMarkMs), last = Utc(lastMarkMs) }, cancellationToken: ct, commandTimeout: 120));
        return rows.Select(r => new UpdatedGateWindow((Guid)r.analysis_run_id, Ms((DateTime)r.window_end), (long)r.n)).ToList();
    }

    public async Task InvalidateDaysAsync(IReadOnlyList<(DateOnly Day, Guid RunId)> days, CancellationToken ct)
    {
        if (days.Count == 0) return;
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillRecalcSql.InvalidateDays,
            new { days = days.Select(d => d.Day).ToArray(), runs = days.Select(d => d.RunId).ToArray() }, cancellationToken: ct));
    }

    public async Task CloseAsync(Guid backfillId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillRecalcSql.Close, new { id = backfillId.ToString() }, cancellationToken: ct));
    }

    public async Task SetResultEndOffsetsAsync(Guid analysisRunId, IReadOnlyDictionary<int, long> endOffsets, long seenMs, CancellationToken ct)
    {
        var offsets = JsonSerializer.Serialize(endOffsets.ToDictionary(e => e.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), e => e.Value));
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillRecalcSql.SetResultEndOffsets,
            new { id = analysisRunId, offsets, seen = seenMs }, cancellationToken: ct));
    }

    public async Task QueueAsync(BackfillRecalcPlan plan, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(BackfillRecalcSql.Queue, new
        {
            id = Guid.NewGuid(), loop = CplmRecomputeService.BackfillRunLoopId(plan.Info.BackfillId),
            manifest = JsonSerializer.Serialize(BackfillRecalcQueue.Manifest(plan)),
        }, cancellationToken: ct));
    }

    private async Task<IReadOnlyList<BackfillRunRow>> ReadRunsAsync(string sql, object? args, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        var runs = new List<BackfillRunRow>();
        foreach (var r in rows)
        {
            Guid id = r.analysis_run_id;
            string state = r.state, manifest = r.manifest;
            string? job = r.flink_job_id, error = r.error;
            DateTime created = r.created_at;
            if (ParseRun(id, state, job, created, error, manifest) is { } run) runs.Add(run);
            else _logger.LogWarning("BACKFILL analysis run {Run} has no readable backfill manifest; not followed", id);
        }
        return runs;
    }

    /// <summary>A BACKFILL analysis_run row read back (null when its manifest does not name a backfill).</summary>
    private static IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? ParsePeerBatches(JsonElement m)
    {
        if (!m.TryGetProperty(BackfillManifestKeys.PeerBatches, out var p) || p.ValueKind != JsonValueKind.Object) return null;
        return p.EnumerateObject().ToDictionary(e => int.Parse(e.Name, System.Globalization.CultureInfo.InvariantCulture),
            e => (IReadOnlyList<IReadOnlyList<string>>)e.Value.EnumerateArray()
                .Select(b => (IReadOnlyList<string>)b.EnumerateArray().Select(x => x.GetString()!).ToList()).ToList());
    }

    public static BackfillRunRow? ParseRun(Guid id, string state, string? flinkJobId, DateTime createdAt, string? error, string manifest)
    {
        using var doc = JsonDocument.Parse(manifest);
        var m = doc.RootElement;
        if (m.ValueKind != JsonValueKind.Object || !Guid.TryParse(Str(m, BackfillManifestKeys.BackfillId), out var backfillId)) return null;
        var loops = m.TryGetProperty(BackfillManifestKeys.BackfillLoopIds, out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : new List<string>();
        var info = new BackfillRunInfo(backfillId, loops, Num(m, BackfillManifestKeys.FromMs), Num(m, BackfillManifestKeys.ToMs),
            BackfillGateRule.NormalizeMode(Str(m, BackfillManifestKeys.Mode)), Num(m, BackfillManifestKeys.Published), Num(m, BackfillManifestKeys.PlanAtMs));
        var ends = m.TryGetProperty(BackfillManifestKeys.TargetEnds, out var t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 2
                    && r[0].TryGetInt64(out _) && r[1].TryGetInt64(out _))
                .Select(r => new BackfillEndRange(r[0].GetInt64(), r[1].GetInt64())).ToList()
            : new List<BackfillEndRange>();
        var offsets = m.TryGetProperty(BackfillManifestKeys.ResultEndOffsets, out var o) && o.ValueKind == JsonValueKind.Object
            ? o.EnumerateObject().Where(p => int.TryParse(p.Name, out _) && p.Value.ValueKind == JsonValueKind.Number)
                .ToDictionary(p => int.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture), p => p.Value.GetInt64())
            : null;
        return new BackfillRunRow(id, state, string.IsNullOrWhiteSpace(flinkJobId) ? null : flinkJobId,
            new DateTimeOffset(DateTime.SpecifyKind(createdAt, DateTimeKind.Utc)), error, (int)Num(m, BackfillManifestKeys.Segment),
            Num(m, BackfillManifestKeys.FirstMarkMs), Num(m, BackfillManifestKeys.LastMarkMs), info)
        {
            Chunk = (int)Num(m, BackfillManifestKeys.Chunk),   // CHG-233 (3.4b); a run written before chunks reads as chunk 0
            MaxLoopsPerJob = m.TryGetProperty(BackfillManifestKeys.MaxLoopsPerJob, out _) ? (int)Num(m, BackfillManifestKeys.MaxLoopsPerJob) : null,
            TargetEnds = ends,
            ResultEndOffsets = offsets,
            EvidenceEnabled = m.TryGetProperty(BackfillManifestKeys.EvidenceEnabled, out var ev) && ev.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? ev.ValueKind == JsonValueKind.True : null,
            PeerBatches = ParsePeerBatches(m),
            GapFromMs = m.TryGetProperty(BackfillManifestKeys.GapFromMs, out _) && m.TryGetProperty(BackfillManifestKeys.GapToMs, out _) ? Num(m, BackfillManifestKeys.GapFromMs) : null,
            GapToMs = m.TryGetProperty(BackfillManifestKeys.GapFromMs, out _) && m.TryGetProperty(BackfillManifestKeys.GapToMs, out _) ? Num(m, BackfillManifestKeys.GapToMs) : null,
            FinishedSeenMs = m.TryGetProperty(BackfillManifestKeys.FinishedSeenMs, out _) ? Num(m, BackfillManifestKeys.FinishedSeenMs) : null,
            QueueMarker = m.TryGetProperty(BackfillManifestKeys.RecalcQueue, out var q) && q.ValueKind == JsonValueKind.True,
        };
    }

    private static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static long Num(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : 0;
    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    private static long Ms(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
