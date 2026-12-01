// CHG-242 (v2.10.2, owner decision Q2), the Db twin of the rule tests: with Cplm:Backfill:AssumedQualityMayReplace on, a
// recalculated result on assumed historian quality that holds MORE samples replaces the stored live row through the same
// path as every replacement - the old version goes to analytics.cplm_gate_result_revision first (one row, carrying the
// replacing run), the row takes the run's id and sample count. The same count is kept and writes nothing.
// Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes.
// Rows are tagged with their own loop id and removed.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillGateAssumedReplaceDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_ASSUMED_REPLACE_TEST_LOOP";
    private static readonly DateTime End = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private readonly Guid _first = Guid.NewGuid(), _second = Guid.NewGuid();
    private NpgsqlDataSource _db = null!;
    private BackfillGateStats _stats = null!;
    private BackfillGateWriter _writer = null!;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _stats = new BackfillGateStats();
        _writer = new BackfillGateWriter(NullLogger.Instance, _stats, assumedQualityMayReplace: true);
        await using var conn = await _db.OpenConnectionAsync();
        foreach (var run in new[] { _first, _second })
            await conn.ExecuteAsync("""
                INSERT INTO analytics.analysis_run (analysis_run_id, loop_id, purpose, state, manifest)
                VALUES (@run, '*', 'BACKFILL', 'RUNNING', jsonb_build_object('mode', 'RECALCULATE_ALL'))
                """, new { run });
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.analysis_run WHERE analysis_run_id = ANY(@runs)", new { runs = new[] { _first, _second } });
        }
        await _db.DisposeAsync();
    }

    private string Message(Guid run, int samples, bool assumed) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = Loop, ["window_kind"] = "12h",
        ["windowStartMs"] = new DateTimeOffset(End.AddHours(-12)).ToUnixTimeMilliseconds(),
        ["windowEndMs"] = new DateTimeOffset(End).ToUnixTimeMilliseconds(),
        ["sample_count"] = samples, ["diagnosis"] = "NO_CALL", ["purpose"] = "BACKFILL", ["calculation_source"] = "flink",
        ["bundle_hash"] = "profile:job", ["analysis_run_id"] = run.ToString(), ["result_revision"] = 1,
        ["gates"] = new { G0 = "PASS" }, ["method_run_ids"] = new { G0 = Guid.NewGuid() },
        ["historian_quality_assumed"] = assumed,
    });

    private Task<BackfillGateAction> Persist(string json) =>
        _writer.PersistAsync(_db, JsonDocument.Parse(json).RootElement, Loop, json, CancellationToken.None);

    [Fact]
    public async Task More_samples_on_assumed_quality_replace_with_exactly_one_revision()
    {
        (await Persist(Message(_first, 680, assumed: false))).Should().Be(BackfillGateAction.Insert);

        (await Persist(Message(_second, 720, assumed: true))).Should().Be(BackfillGateAction.Replace);

        await using var conn = await _db.OpenConnectionAsync();
        var row = await conn.QuerySingleAsync<(Guid? run, int samples, string? stamp)>("""
            SELECT analysis_run_id, sample_count, payload->>'recalculated_at' FROM analytics.cplm_gate_results
            WHERE loop_id = @Loop AND purpose = 'LIVE' AND source = 'flink'
            """, new { Loop });
        (row.run, row.samples).Should().Be(((Guid?)_second, 720));
        row.stamp.Should().NotBeNullOrEmpty("a replaced row is stamped as every replacement is");
        var revisions = (await conn.QueryAsync<(Guid? run, int oldSamples)>(
            "SELECT analysis_run_id, old_sample_count FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop })).ToList();
        revisions.Should().Equal(new[] { ((Guid?)_second, 680) }, "exactly one revision: the old version, carrying the replacing run");
        (_stats.Replaced, _stats.KeptAssumedQuality).Should().Be((1L, 0L));
    }

    [Fact]
    public async Task Same_samples_on_assumed_quality_are_kept_and_write_nothing()
    {
        await Persist(Message(_first, 680, assumed: false));

        (await Persist(Message(_second, 680, assumed: true))).Should().Be(BackfillGateAction.KeptAssumedQuality);

        await using var conn = await _db.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<Guid?>("SELECT analysis_run_id FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop }))
            .Should().Be(_first);
        (await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop }))
            .Should().Be(0);
        _stats.KeptAssumedQualityOf(new[] { _second }).Should().Be(1, "the DONE note's per-run count");
    }
}
