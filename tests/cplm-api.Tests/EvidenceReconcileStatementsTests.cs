// CHG-240 (Task 6.2h): the minute reconcile must not load Postgres - no JIT, parameter bounds (planner-time chunk exclusion),
// and no UPDATE when there is nothing to link.
using FluentAssertions;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class EvidenceReconcileStatementsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-29T12:00:00Z");

    private sealed class Recorder : IReconcileStatements
    {
        /// <summary>(transaction id or 0 = outside any transaction, sql), in the order sent.</summary>
        public List<(int Tx, string Sql)> Sent { get; } = new();
        public List<object?> UpdateArgs { get; } = new();
        public bool Manifests { get; set; }
        public HashSet<string> TablesWithResults { get; } = new();
        public string? FailUpdateOf { get; set; }
        public int Transactions { get; private set; }
        public int Committed { get; private set; }

        public Task<bool> ExistsAsync(string sql, object args, CancellationToken ct) { Sent.Add((0, sql)); return Task.FromResult(Manifests); }

        public async Task<int> InTransactionAsync(Func<IReconcileTx, Task<int>> work, CancellationToken ct)
        {
            var id = ++Transactions;
            var linked = await work(new Tx(this, id));
            Committed++;
            return linked;
        }

        private sealed class Tx : IReconcileTx
        {
            private readonly Recorder _r; private readonly int _id;
            public Tx(Recorder r, int id) { _r = r; _id = id; }
            public Task<bool> ExistsAsync(string sql, object args, CancellationToken ct)
            {
                _r.Sent.Add((_id, sql));
                return Task.FromResult(_r.TablesWithResults.Any(t => sql.Contains(t + " ")));
            }
            public Task<int> ExecuteAsync(string sql, object? args, CancellationToken ct)
            {
                _r.Sent.Add((_id, sql));
                if (!sql.StartsWith("UPDATE")) return Task.FromResult(0);
                if (_r.FailUpdateOf is { } t && sql.Contains(t + " ")) throw new InvalidOperationException("boom");
                _r.UpdateArgs.Add(args);
                return Task.FromResult(2);
            }
        }
    }

    private static Task<int> Run(Recorder r, Action<string, Exception>? fail = null) =>
        EvidenceReconcile.RunAsync(r, Now, PostgresEvidenceBlobStore.ReconcileSql, CancellationToken.None, fail);

    private static readonly string[] Tables = { "analytics.cplm_gate_results", "analytics.cplm_long_feature_results", "analytics.cplm_short_feature_results" };

    [Fact]
    public void The_update_uses_the_two_bounds_as_parameters_not_now_minus_interval()
    {
        var sql = PostgresEvidenceBlobStore.ReconcileSql("analytics.cplm_short_feature_results");

        sql.Should().Contain("@resultsSince").And.Contain("@manifestsSince");
        sql.ToUpperInvariant().Should().NotContain("NOW() - INTERVAL");
    }

    [Fact]
    public async Task Each_table_has_its_own_transaction_with_jit_off_first_and_its_update_inside_it()
    {
        var r = new Recorder { Manifests = true };
        foreach (var t in Tables) r.TablesWithResults.Add(t);

        (await Run(r)).Should().Be(6);

        r.Transactions.Should().Be(3);
        r.Sent.Where(x => x.Tx == 0).Should().ContainSingle("the manifest probe is the only statement outside a transaction");
        foreach (var tx in Enumerable.Range(1, 3))
        {
            var inTx = r.Sent.Where(x => x.Tx == tx).Select(x => x.Sql).ToList();
            inTx.First().Should().Be("SET LOCAL jit = off");
            inTx.Should().ContainSingle(s => s.StartsWith("UPDATE"), "the UPDATE runs in the same transaction as its SET LOCAL jit = off");
        }
        r.Sent.Where(x => x.Sql.StartsWith("UPDATE")).Select(x => x.Tx).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task No_unlinked_manifest_means_no_result_probe_no_update_and_no_transaction()
    {
        var r = new Recorder { Manifests = false };
        foreach (var t in Tables) r.TablesWithResults.Add(t);

        (await Run(r)).Should().Be(0);

        r.Sent.Should().ContainSingle().Which.Sql.Should().Be(EvidenceReconcile.ManifestsProbeSql);
        r.Transactions.Should().Be(0);
    }

    [Fact]
    public async Task No_recent_result_row_means_no_update()
    {
        var r = new Recorder { Manifests = true };

        (await Run(r)).Should().Be(0);

        r.Sent.Should().NotContain(s => s.Sql.StartsWith("UPDATE"));
        r.Sent.Count(s => s.Sql.StartsWith("SELECT EXISTS") && s.Sql.Contains("@resultsSince")).Should().Be(3, "the response tier is skipped");
    }

    [Fact]
    public async Task Recent_results_and_unlinked_manifests_run_the_update_for_that_table_with_both_bounds()
    {
        var r = new Recorder { Manifests = true };
        r.TablesWithResults.Add("analytics.cplm_long_feature_results");

        var linked = await Run(r);

        linked.Should().Be(2);
        r.Sent.Where(s => s.Sql.StartsWith("UPDATE")).Should().ContainSingle().Which.Sql.Should().Contain("cplm_long_feature_results");
        var args = r.UpdateArgs.Single()!;
        args.GetType().GetProperty("resultsSince")!.GetValue(args).Should().Be(Now.AddMinutes(-20));
        args.GetType().GetProperty("manifestsSince")!.GetValue(args).Should().Be(Now.AddMinutes(-15));
    }

    [Fact]
    public async Task One_table_failing_is_logged_with_its_name_and_does_not_undo_or_block_the_others()
    {
        var r = new Recorder { Manifests = true, FailUpdateOf = "analytics.cplm_long_feature_results" };
        foreach (var t in Tables) r.TablesWithResults.Add(t);
        var failed = new List<string>();

        var linked = await Run(r, (table, _) => failed.Add(table));

        linked.Should().Be(4, "the other two tables linked 2 each");
        failed.Should().Equal("analytics.cplm_long_feature_results");
        r.Committed.Should().Be(2, "the failing table's transaction never commits; the others did");
        r.Sent.Count(s => s.Sql.StartsWith("UPDATE")).Should().Be(3, "the table after the failed one still ran");
    }
}
