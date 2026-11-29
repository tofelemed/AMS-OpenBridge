using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>The statements of one transaction of a reconcile pass.</summary>
public interface IReconcileTx
{
    Task<bool> ExistsAsync(string sql, object args, CancellationToken ct);
    Task<int> ExecuteAsync(string sql, object? args, CancellationToken ct);
}

/// <summary>The statements of one reconcile pass, behind a seam so the pass's logic is testable without a database.</summary>
public interface IReconcileStatements
{
    /// <summary>A read outside any transaction (autocommit: it holds no lock after it returns).</summary>
    Task<bool> ExistsAsync(string sql, object args, CancellationToken ct);
    /// <summary>One transaction: committed when <paramref name="work"/> returns, rolled back when it throws.</summary>
    Task<int> InTransactionAsync(Func<IReconcileTx, Task<int>> work, CancellationToken ct);
}

/// <summary>
/// CHG-240 (Task 6.2h) - the minute evidence reconcile that must not load Postgres. Lab, 29 Nov: with 0 result rows in the last
/// 20 minutes one UPDATE cost 1.46 s, of which JIT 1.2 s (the estimate, about 79,000 rows x 100 per jsonb_each_text, is over
/// jit_above_cost) and planning 0.37 s (a hypertable of about 117 chunks, where <c>now() - interval</c> is only excluded at run
/// time); 24 s and a command timeout under CPU contention. So: (1) JIT off for this transaction only; (2) the two time bounds
/// are parameters computed here, so chunks are excluded while planning; (3) the UPDATE runs only for a table that has a result row
/// since the bound AND while an unlinked manifest since its bound exists (two cheap index probes).
/// The clock is this host's: the bounds are 15 and 20 minutes wide, so a skew of seconds against the database is harmless.
/// </summary>
public static class EvidenceReconcile
{
    public const string JitOff = "SET LOCAL jit = off";
    public static readonly TimeSpan ResultsWindow = TimeSpan.FromMinutes(20), ManifestsWindow = TimeSpan.FromMinutes(15);

    /// <summary>Any unlinked manifest in the window (ix_evidence_manifest_unlinked: created_at WHERE gate_result_id IS NULL).</summary>
    public const string ManifestsProbeSql =
        "SELECT EXISTS (SELECT 1 FROM analytics.evidence_manifest WHERE gate_result_id IS NULL AND created_at > @manifestsSince)";

    public static string ResultsProbeSql(string table) => $"SELECT EXISTS (SELECT 1 FROM {table} WHERE created_at > @resultsSince)";

    /// <summary>One pass; the number of manifests linked. <paramref name="updateSql"/> = the UPDATE for a result table. The unlinked-
    /// manifest probe runs first and outside any transaction (a read, no lock held). Then each result table has its OWN transaction
    /// (SET LOCAL jit = off, the results probe, the UPDATE): one table failing is reported to <paramref name="onTableFailure"/>
    /// (table, exception) and does not undo or block the others, the commit granularity of the pass before CHG-240.</summary>
    public static async Task<int> RunAsync(IReconcileStatements db, DateTimeOffset now, Func<string, string> updateSql, CancellationToken ct,
        Action<string, Exception>? onTableFailure = null)
    {
        var args = new { resultsSince = now - ResultsWindow, manifestsSince = now - ManifestsWindow };
        if (!await db.ExistsAsync(ManifestsProbeSql, args, ct)) return 0;
        var linked = 0;
        foreach (var (tier, table) in MethodRunResolver.ProbeOrder)
        {
            if (tier == "response") continue;                                        // a G12 run is event-keyed, no result row
            try
            {
                linked += await db.InTransactionAsync(async tx =>
                {
                    await tx.ExecuteAsync(JitOff, null, ct);
                    return await tx.ExistsAsync(ResultsProbeSql(table), args, ct) ? await tx.ExecuteAsync(updateSql(table), args, ct) : 0;
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { onTableFailure?.Invoke(table, ex); }
        }
        return linked;
    }
}

/// <summary>The pass's statements on a connection: the probe on its own, each table's work in its own transaction (so
/// <c>SET LOCAL jit = off</c> reaches that table's UPDATE and nothing else).</summary>
internal sealed class NpgsqlReconcileStatements : IReconcileStatements
{
    private readonly NpgsqlConnection _conn;

    public NpgsqlReconcileStatements(NpgsqlConnection conn) => _conn = conn;

    public Task<bool> ExistsAsync(string sql, object args, CancellationToken ct) =>
        _conn.ExecuteScalarAsync<bool>(new CommandDefinition(sql, args, cancellationToken: ct));

    public async Task<int> InTransactionAsync(Func<IReconcileTx, Task<int>> work, CancellationToken ct)
    {
        await using var tx = await _conn.BeginTransactionAsync(ct);
        var result = await work(new Tx(_conn, tx));
        await tx.CommitAsync(ct);
        return result;
    }

    private sealed class Tx : IReconcileTx
    {
        private readonly NpgsqlConnection _conn;
        private readonly NpgsqlTransaction _tx;
        public Tx(NpgsqlConnection conn, NpgsqlTransaction tx) { _conn = conn; _tx = tx; }
        public Task<bool> ExistsAsync(string sql, object args, CancellationToken ct) =>
            _conn.ExecuteScalarAsync<bool>(new CommandDefinition(sql, args, _tx, cancellationToken: ct));
        public Task<int> ExecuteAsync(string sql, object? args, CancellationToken ct) =>
            _conn.ExecuteAsync(new CommandDefinition(sql, args, _tx, cancellationToken: ct));
    }
}
