using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.5) - the boundary sets a recalculation emitted (provenance purpose BACKFILL), archived
/// by <see cref="EvidenceArchiveBackfillRule"/> only; the live path never reads them (EvidenceArchiver.cs):
///   - a set = the BACKFILL manifests of one boundary_set_id and one analysis run (PostgresEvidenceBlobStore files a run's
///     artifacts beside the original id, reconstruction_of set, so they are read here whatever that column says), plus the
///     held originals of the boundary the run matched byte for byte (stored once: analysis_run.manifest identical_evidence);
///   - settled when no artifact of it arrived for SettleMinutes (its window ended long ago: arrival decides, not window end);
///   - a boundary whose live set is still pending waits for that set to be archived first;
///   - kept (its pack moved to evidence_archive_kept) or pinned by an investigation -> never touched; complete -> never touched
///     in FILL_GAPS mode, open to a complete set in RECALCULATE_ALL mode (analysis_run.manifest->>'mode'; evidence follows the
///     official result);
///   - otherwise (ruling I1) the newest LIVE / flink gate row of the window must carry the set's analysis run (BackfillGateWriter
///     inserted or replaced it) before anything is written: not yet -> the set waits (BackfillResultWaits, at most
///     Cplm:EvidenceArchive:BackfillResultWaitPasses passes), then is dropped with a log line; no run id -> dropped;
///   - missing + complete set -> added (the live INSERT; an incomplete set is never added); incomplete (or, RECALCULATE_ALL,
///     complete and not byte for byte the archived set - final-review B-I2) + complete set -> the run row is rewritten and
///     the pack swapped in ONE transaction, guarded by the archived_at
///     the decision read (a row changed meanwhile is decided again next pass). The archive keeps no revisions, so the replaced
///     set's id, method runs and pack reference (window end, sha256, bytes) are logged.
/// A (set, run) decided in this process is not read again; after a restart the sets of the lookback are decided once more
/// (idempotent: a replaced set is complete, an added one exists).
/// </summary>
public sealed partial class EvidenceArchiver
{
    private readonly Dictionary<(Guid Set, Guid? Run), DateTime> _backfillDecided = new();
    private BackfillResultWaits? _resultWaits;
    private BackfillResultWaits ResultWaits => _resultWaits ??= new BackfillResultWaits(_opts.BackfillResultWaitPasses);


    internal static readonly string BackfillPendingSql = $"""
        SELECT {SetIdOf} AS set_id, m.analysis_run_id AS run_id,
               min(m.provenance->>'loop_id') AS loop_id,
               min(COALESCE(m.provenance->>'window_kind', m.provenance->>'boundary_kind')) AS window_kind,
               min({Ms("window_start_ms")}) AS start_ms,
               max({Ms("window_end_ms")}) AS end_ms,
               min(m.provenance->>'plant_tz') AS plant_tz,
               min(m.provenance->>'boundary_kind') AS boundary_kind,
               min(m.provenance->>'boundary_local_end') AS boundary_local_end,
               count(*)::int AS manifests,
               min(m.created_at) AS first_created,
               max(m.created_at) AS last_created
        FROM analytics.evidence_manifest m
        WHERE {IsBoundary} AND {SetIdOf} IS NOT NULL AND {EvidenceArchiveBackfillRule.IsBackfill} AND m.created_at > @since
        GROUP BY 1, 2
        HAVING min(m.provenance->>'loop_id') IS NOT NULL
        ORDER BY max({Ms("window_end_ms")}) NULLS LAST
        """;

    internal static readonly string BackfillSetManifestsSql = $"""
        SELECT {EvidenceManifestReader.ManifestColumns}
        FROM analytics.evidence_manifest m
        WHERE {IsBoundary} AND {SetIdOf} = @set
          AND (({EvidenceArchiveBackfillRule.IsBackfill} AND m.analysis_run_id IS NOT DISTINCT FROM CAST(@run AS uuid))
               OR (m.reconstruction_of IS NULL AND m.evidence_id::text IN (
                     SELECT jsonb_array_elements_text(a.manifest->'identical_evidence') FROM analytics.analysis_run a
                     WHERE a.analysis_run_id = CAST(@run AS uuid))))
        ORDER BY artifact_kind, role_or_path, evidence_id
        """;

    /// <summary>The archived row of a boundary; kept read through to_jsonb (the column comes with 68b / cpm-20b).</summary>
    private const string ArchivedRowSql = """
        SELECT r.artifact_count AS Artifacts, r.missing_count AS Missing, r.archived_at AS ArchivedAt, r.window_end AS WindowEnd,
               r.method_run_ids AS MethodRunIds, COALESCE((to_jsonb(r)->>'kept')::boolean, false) AS Kept,
               r.artifact_sha256 AS Shas
        FROM analytics.evidence_archive_run r WHERE r.boundary_set_id = @set
        """;

    /// <summary>Ruling I1: the run's result is the official row of the window - the newest LIVE / flink row (the one
    /// BackfillGateSql.FindLive takes, and the screens read) carries the run. No row = not stored (yet).</summary>
    internal const string RunStoredSql = """
        SELECT g.analysis_run_id = CAST(@run AS uuid)
        FROM analytics.cplm_gate_results g
        WHERE g.loop_id = @loop AND g.window_kind = @kind AND g.window_end = @end AND g.purpose = 'LIVE' AND g.source = 'flink'
        ORDER BY g.created_at DESC
        LIMIT 1
        """;

    /// <summary>EvidenceArchiveKeep's pin (an investigation pins one of the set's evidence ids or method runs).</summary>
    internal static readonly string PinnedSql =
        $"SELECT {EvidenceArchiveKeep.PinnedExpr} FROM analytics.evidence_archive_run r WHERE r.boundary_set_id = @set";

    private const string ReplaceRunSql = """
        UPDATE analytics.evidence_archive_run r
        SET loop_id = @loopId, window_kind = @kind, window_start = @start, window_end = @end, partition_day = @day::date,
            plant_tz = @tz, boundary_kind = @bkind, boundary_local_end = @localEnd, artifact_count = @count, missing_count = @missing,
            payload_bytes = @bytes, source_bytes = @source, evidence_ids = @evidence, method_run_ids = @runs, artifact_sha256 = @shas,
            archived_at = now()
        WHERE r.boundary_set_id = @setId AND r.archived_at = @seenAt AND NOT COALESCE((to_jsonb(r)->>'kept')::boolean, false)
        """;

    private sealed class ArchivedRow
    {
        public int Artifacts { get; set; }
        public int Missing { get; set; }
        public DateTime ArchivedAt { get; set; }
        public DateTime WindowEnd { get; set; }
        public Guid[] MethodRunIds { get; set; } = Array.Empty<Guid>();
        public bool Kept { get; set; }
        /// <summary>The archived artifacts' sha256 values (final-review B-I2: an identical set is not packed again).</summary>
        public string[]? Shas { get; set; }
    }

    /// <summary>One pass over the recalculated sets of the lookback: at most <paramref name="budget"/> packed (added or
    /// replaced) and at most Cplm:EvidenceArchive:BackfillMaxProbesPerPass probed (re-review NB1).</summary>
    private async Task<BackfillArchiveResult> ArchiveBackfillAsync(DateTime now, TimeSpan settle, IReadOnlySet<Guid> livePending, int budget,
        CancellationToken ct)
    {
        var since = now.AddHours(-Math.Max(1, _opts.LookbackHours));
        List<(BoundarySet Set, Guid? Run, DateTime Last)> groups;
        try
        {
            await using var conn = await _db.OpenConnectionAsync(ct);
            groups = (await conn.QueryAsync(new CommandDefinition(BackfillPendingSql, new { since }, cancellationToken: ct, commandTimeout: 120)))
                .Select(r => ((BoundarySet)ToSet(r), (Guid?)r.run_id, (DateTime)r.last_created)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the live pass is done: only the recalculated sets wait for the next pass
            _stats.LastError = "recalculated sets: " + ex.Message;
            _log?.LogWarning(ex, "Evidence archive: recalculated sets not read; retried next pass");
            return new BackfillArchiveResult(0, 0, 0);
        }
        foreach (var old in _backfillDecided.Where(kv => kv.Value < since).Select(kv => kv.Key).ToList()) _backfillDecided.Remove(old);
        ResultWaits.Retain(groups.Select(g => (g.Set.SetId, g.Run)));
        var eligible = groups.Where(g => !_backfillDecided.ContainsKey((g.Set.SetId, g.Run)) && !livePending.Contains(g.Set.SetId)
                                         && g.Last + settle <= now).ToList();
        var counts = await EvidenceArchiveBackfillRule.WorkPassAsync(eligible, budget, Math.Max(1, _opts.BackfillMaxProbesPerPass), async g =>
        {
            try
            {
                var outcome = await ArchiveBackfillSetAsync(g.Set, g.Run, ct);
                if (outcome is not (BackfillSetOutcome.Waiting or BackfillSetOutcome.Retry)) _backfillDecided[(g.Set.SetId, g.Run)] = now;
                return outcome;   // Waiting and Retry: decided again on the next pass
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _stats.LastError = $"{g.Set.SetId} (recalculated): {ex.Message}";
                _log?.LogWarning(ex, "Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) not archived; retried next pass",
                    g.Set.SetId, g.Set.LoopId, g.Set.WindowKind, g.Set.WindowEnd, g.Run);
                return null;
            }
        });
        _stats.OnBackfill(counts.Added, counts.Replaced);
        _stats.OnBackfillPass(counts.Probed, counts.Waiting);   // Task 6.1f: shown on /health
        return new BackfillArchiveResult(counts.Added, counts.Replaced, counts.Skipped, counts.Waiting);
    }

    /// <summary>Decides and applies the rule for one recalculated set.</summary>
    private async Task<BackfillSetOutcome> ArchiveBackfillSetAsync(BoundarySet set, Guid? run, CancellationToken ct)
    {
        if (run is null)
        {
            ResultWaits.Check(set.SetId, run, runStored: false);
            _log?.LogInformation("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}) dropped: it names no analysis run, so its result cannot be checked",
                set.SetId, set.LoopId, set.WindowKind, set.WindowEnd);
            return BackfillSetOutcome.Skipped;
        }
        await using var conn = await _db.OpenConnectionAsync(ct);
        var archived = await conn.QuerySingleOrDefaultAsync<ArchivedRow>(new CommandDefinition(ArchivedRowSql, new { set = set.SetId }, cancellationToken: ct));
        var state = archived is null ? ArchivedSetState.Missing
            : archived.Kept || await PinnedAsync(conn, set.SetId, ct) ? ArchivedSetState.Kept
            : EvidenceArchiveBackfillRule.StateOf(true, false, archived.Artifacts, archived.Missing,
                archived.Missing > 0 || archived.Artifacts == 0 ? null : await ArchivedCaseStateAsync(conn, set.SetId, archived.WindowEnd, ct));
        // follow-up ruling: in RECALCULATE_ALL mode evidence follows the official result, so a complete archived set is open too
        var recalculateAll = state == ArchivedSetState.Complete && await RecalculateAllAsync(conn, run.Value, ct);
        if (state == ArchivedSetState.Kept || (state == ArchivedSetState.Complete && !recalculateAll))
        {
            _log?.LogDebug("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) left out: the archived set is {State}",
                set.SetId, set.LoopId, set.WindowKind, set.WindowEnd, run, state);
            return BackfillSetOutcome.Skipped;
        }
        var stored = await conn.ExecuteScalarAsync<bool?>(new CommandDefinition(RunStoredSql,
            new { run, loop = set.LoopId, kind = set.WindowKind, end = set.WindowEnd }, cancellationToken: ct)) is true;
        switch (ResultWaits.Check(set.SetId, run, stored))
        {
            case ResultGate.Wait:
                return BackfillSetOutcome.Waiting;
            case ResultGate.Drop:
                _log?.LogInformation("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) dropped: after {Passes} pass(es) the run's result is still not the official row of the window (kept out), so the archive is left as it is",
                    set.SetId, set.LoopId, set.WindowKind, set.WindowEnd, run, _opts.BackfillResultWaitPasses);
                return BackfillSetOutcome.Skipped;
        }
        var p = await ReadAndPackAsync(conn, set, BackfillSetManifestsSql, new { set = set.SetId, run }, ct);
        var caseState = EvidenceArchiveBackfillRule.CaseStateOf(p.Kept.Select(a => a.Manifest));
        var identical = state == ArchivedSetState.Complete
                        && EvidenceArchiveBackfillRule.SameArtifacts(archived!.Shas, p.Kept.Select(a => a.Manifest.Sha256).ToList());
        var action = EvidenceArchiveBackfillRule.Decide(state, EvidenceArchiveBackfillRule.IsComplete(p.Missing, p.Kept.Count, caseState),
            recalculateAll, identical);
        if (action == BackfillArchiveAction.Add && !await InsertSetAsync(conn, set, p, ct)) return BackfillSetOutcome.Retry;
        if (action == BackfillArchiveAction.Replace && !await ReplaceSetAsync(conn, set, p, archived!, ct)) return BackfillSetOutcome.Retry;
        if (action == BackfillArchiveAction.Skip)
        {
            if (identical)
                _log?.LogDebug("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) left out: the same {Artifacts} artifact(s) as the archived set",
                    set.SetId, set.LoopId, set.WindowKind, set.WindowEnd, run, p.Kept.Count);
            else
                _log?.LogDebug("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) left out: not complete ({Missing} artifact(s) not complete, case {Case})",
                    set.SetId, set.LoopId, set.WindowKind, set.WindowEnd, run, p.Missing, caseState);
            return BackfillSetOutcome.Skipped;
        }
        _log?.LogInformation("Evidence archive: recalculated set {Set} ({Loop} {Kind} {End:o}, run {Run}) {Action}: {Artifacts} artifact(s), case {Case}",
            set.SetId, set.LoopId, set.WindowKind, set.WindowEnd, run,
            action == BackfillArchiveAction.Add ? "archived (the boundary had no set)"
            : state == ArchivedSetState.Complete ? "replaced the complete archived set (RECALCULATE_ALL)" : "replaced the incomplete archived set",
            p.Kept.Count, caseState);
        return action == BackfillArchiveAction.Add ? BackfillSetOutcome.Added : BackfillSetOutcome.Replaced;
    }

    /// <summary>The run row rewritten and the pack swapped in ONE transaction; false when the row changed since it was read.</summary>
    private async Task<bool> ReplaceSetAsync(NpgsqlConnection conn, BoundarySet set, PackedSet p, ArchivedRow old, CancellationToken ct)
    {
        if (p.Pack is not null) await EvidenceArchiveRetention.EnsureDayAsync(conn, EvidenceArchiveRetention.DayOf(set.WindowEnd), _opts.LockTimeoutSeconds, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var args = new DynamicParameters(RunArgs(set, p));
        args.Add("seenAt", old.ArchivedAt);
        if (await conn.ExecuteAsync(ReplaceRunSql, args, tx) != 1) { await tx.RollbackAsync(ct); return false; }
        var gone = (await conn.QueryAsync<(string Sha, int Bytes)>(
            "DELETE FROM analytics.evidence_archive WHERE boundary_set_id = @set AND window_end = @end RETURNING payload_sha256, payload_bytes",
            new { set = set.SetId, end = old.WindowEnd }, tx)).ToList();
        await InsertPackAsync(conn, tx, set, p, ct);
        await tx.CommitAsync(ct);
        EvidenceArchiveReader.Forget(set.SetId);
        // the archive keeps no revisions (evidence_archive_kept is for pinned / episode sets): the replaced set is on record here
        _log?.LogInformation("Evidence archive: previous set {Set} replaced and not kept - archived {ArchivedAt:o}, {Artifacts} artifact(s), {Missing} not complete, method runs {Runs}; its pack (boundary_set_id {Set}, window_end {End:o}) had sha256 {Sha}, {Bytes} bytes",
            set.SetId, old.ArchivedAt, old.Artifacts, old.Missing, string.Join(",", old.MethodRunIds), set.SetId, old.WindowEnd,
            gone.Count > 0 ? gone[0].Sha : "(no pack)", gone.Count > 0 ? gone[0].Bytes : 0);
        return true;
    }

    /// <summary>The run's mode (analysis_run.manifest->>'mode'; missing or unknown = FILL_GAPS) is RECALCULATE_ALL.</summary>
    private static async Task<bool> RecalculateAllAsync(NpgsqlConnection conn, Guid run, CancellationToken ct) =>
        Backfill.BackfillGateRule.NormalizeMode(await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            Data.BackfillGateSql.RunMode, new { id = run }, cancellationToken: ct))) == Backfill.BackfillGateRule.RecalculateAll;

    /// <summary>The archived set's case, from its pack's index only (header, then the index bytes; no chunk is read).</summary>
    private static async Task<string?> ArchivedCaseStateAsync(NpgsqlConnection conn, Guid set, DateTime end, CancellationToken ct)
    {
        const string From = "FROM analytics.evidence_archive WHERE boundary_set_id = @set AND window_end = @end";
        var head = await conn.ExecuteScalarAsync<byte[]?>(new CommandDefinition(
            $"SELECT substring(payload FROM 1 FOR {EvidenceArchivePack.HeaderBytes}) {From}", new { set, end }, cancellationToken: ct));
        if (head is null || head.Length < EvidenceArchivePack.HeaderBytes) return null;
        var index = await conn.ExecuteScalarAsync<byte[]>(new CommandDefinition(
            $"SELECT substring(payload FROM {EvidenceArchivePack.HeaderBytes + 1} FOR @len) {From}",
            new { set, end, len = EvidenceArchivePack.IndexLength(head) }, cancellationToken: ct));
        return EvidenceArchiveBackfillRule.CaseStateOf(EvidenceArchivePack.IndexManifests(head, index ?? Array.Empty<byte>()));
    }

    /// <summary>An investigation pinned this set's evidence (EvidenceArchiveKeep's pin): never rewritten. No table = no pin.</summary>
    private static async Task<bool> PinnedAsync(NpgsqlConnection conn, Guid set, CancellationToken ct)
    {
        try { return await conn.ExecuteScalarAsync<bool>(new CommandDefinition(PinnedSql, new { set }, cancellationToken: ct)); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable) { return false; }
    }
}
