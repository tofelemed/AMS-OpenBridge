// CHG-233 final review, the Db twins of BackfillGateFingerprintTests: against analytics.cplm_gate_results and
// analytics.cplm_gate_result_revision (72_ applied). Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab
// PC): tagged "Db", never run by the build lanes. Rows are tagged with their own loop id and removed.
//   B-I2  a second RECALCULATE_ALL run that recalculates the same result writes nothing: no update, no revision, the row
//         keeps the first run's id and stamp;
//   C-I3  a row on assumed historian quality inserts a missing window but never replaces a stored one.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillGateUnchangedDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_UNCHANGED_TEST_LOOP";
    private static readonly DateTime End = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private readonly Guid _first = Guid.NewGuid(), _second = Guid.NewGuid();
    private NpgsqlDataSource _db = null!;
    private BackfillGateStats _stats = null!;
    private BackfillGateWriter _writer = null!;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _stats = new BackfillGateStats();
        _writer = new BackfillGateWriter(NullLogger.Instance, _stats);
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

    private string Message(Guid run, string diagnosis = "NO_CALL", bool assumed = false) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = Loop, ["window_kind"] = "12h",
        ["windowStartMs"] = new DateTimeOffset(End.AddHours(-12)).ToUnixTimeMilliseconds(),
        ["windowEndMs"] = new DateTimeOffset(End).ToUnixTimeMilliseconds(),
        ["sample_count"] = 8640, ["diagnosis"] = diagnosis, ["purpose"] = "BACKFILL", ["calculation_source"] = "flink",
        ["bundle_hash"] = "profile:job", ["analysis_run_id"] = run.ToString(), ["result_revision"] = 1,
        ["gates"] = new { G0 = "PASS", G5 = "WARN" }, ["method_run_ids"] = new { G0 = Guid.NewGuid() },
        ["historian_quality_assumed"] = assumed,
    });

    private Task<BackfillGateAction> Persist(string json) =>
        _writer.PersistAsync(_db, JsonDocument.Parse(json).RootElement, Loop, json, CancellationToken.None);

    private async Task<(Guid? Run, string Diagnosis, int Revisions)> State()
    {
        await using var conn = await _db.OpenConnectionAsync();
        var row = await conn.QuerySingleAsync<(Guid? run, string diagnosis)>(
            "SELECT analysis_run_id, diagnosis FROM analytics.cplm_gate_results WHERE loop_id = @Loop AND purpose = 'LIVE'", new { Loop });
        var revisions = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM analytics.cplm_gate_result_revision WHERE loop_id = @Loop", new { Loop });
        return (row.run, row.diagnosis, revisions);
    }

    [Fact]
    public async Task Second_run_with_the_same_result_writes_nothing()
    {
        (await Persist(Message(_first))).Should().Be(BackfillGateAction.Insert);

        (await Persist(Message(_second))).Should().Be(BackfillGateAction.Unchanged);

        (await State()).Should().Be(((Guid?)_first, "NO_CALL", 0), "no update and no revision: the first run's row stays");
        _stats.Unchanged.Should().Be(1);
    }

    [Fact]
    public async Task Second_run_with_another_result_replaces_with_a_revision()
    {
        await Persist(Message(_first));

        (await Persist(Message(_second, "SUSPECTED_OSCILLATION"))).Should().Be(BackfillGateAction.Replace);

        (await State()).Should().Be(((Guid?)_second, "SUSPECTED_OSCILLATION", 1));
    }

    [Fact]
    public async Task Row_on_assumed_quality_inserts_but_never_replaces()
    {
        (await Persist(Message(_first, assumed: true))).Should().Be(BackfillGateAction.Insert, "a missing window may be filled");

        (await Persist(Message(_second, "SUSPECTED_OSCILLATION", assumed: true))).Should().Be(BackfillGateAction.KeptAssumedQuality);

        (await State()).Should().Be(((Guid?)_first, "NO_CALL", 0));
        _stats.KeptAssumedQuality.Should().Be(1);
    }
}
