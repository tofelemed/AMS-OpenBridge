// CHG-238: the result consumer (gate results, short / long features) runs every record through ConsumerDbRetry. These tests
// drive the real hosted service's record step (HandleAsync) with Postgres unreachable (port 1) and Kafka never contacted
// (the handle only seeks and stores locally; on an unassigned partition both fail and are logged, which changes nothing).
// The Db-tagged twin at the bottom needs the traverse_cplm database: compiled by the build lanes, never run there.
using System.Text.Json;
using Confluent.Kafka;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ResultConsumerRetryTests : IAsyncLifetime
{
    private const string GateTopic = "traverse.cpa.clpm.gate.results.v1";
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
    private readonly GateResultsPositions _positions = new();
    private readonly BackfillGateStats _backfill = new();
    private readonly ConsumerRetryStats _retries = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _db.DisposeAsync();

    internal static string Gate(string purpose = "LIVE", string? runId = null) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["loop_id"] = "FIC-101", ["window_kind"] = "12h", ["windowStartMs"] = 1_763_596_800_000L, ["windowEndMs"] = 1_763_640_000_000L,
        ["sample_count"] = 8640, ["diagnosis"] = "NO_CALL", ["purpose"] = purpose, ["calculation_source"] = "flink",
        ["bundle_hash"] = "profile:live", ["analysis_run_id"] = runId,
    });

    private CplmResultConsumerService Consumer() => new(
        NullLogger<CplmResultConsumerService>.Instance, ConsumerRig.Kafka, Options.Create(new CplmOptions()),
        Options.Create(new FeaturePartitionOptions()), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()),
        _backfill, _positions, _db, retryStats: _retries);

    [Fact]
    public async Task position_tracker_does_not_pass_an_unpersisted_record()
    {
        var consumer = Consumer();

        // offset 5 cannot be stored (the database is away): no position for its partition
        (await consumer.HandleAsync(ConsumerRig.Record(GateTopic, 0, 5, Gate()), CancellationToken.None)).Should().Be(RecordOutcome.Retrying);
        _positions.Processed().Should().NotContainKey(0);
        GateResultsPositions.Passed(new Dictionary<int, long> { [0] = 6 }, _positions.Processed()).Should().BeFalse();

        // a later record of the same partition (an empty one, normally passed at once) must not move it past offset 5
        (await consumer.HandleAsync(ConsumerRig.Record(GateTopic, 0, 6, ""), CancellationToken.None)).Should().Be(RecordOutcome.Retrying);
        _positions.Processed().Should().NotContainKey(0);

        // a record deliberately skipped (unparseable) on another partition does count as done
        (await consumer.HandleAsync(ConsumerRig.Record(GateTopic, 1, 3, "{not json"), CancellationToken.None)).Should().Be(RecordOutcome.Skipped);
        _positions.Processed().Should().Equal(new Dictionary<int, long> { [1] = 3 });
        _retries.Snapshot("results")!.Should().Match<ConsumerRetrySnapshot>(s =>
            s.State == "WAITING_FOR_DATABASE" && s.RetriedRecords == 1 && s.SkippedRecords == 1);
    }

    [Fact]
    public async Task backfill_row_is_retried_by_the_consumer_not_dropped()
    {
        var json = Gate("BACKFILL", "6f1d2c3b-0000-4000-8000-000000000238");

        (await Consumer().HandleAsync(ConsumerRig.Record(GateTopic, 2, 40, json), CancellationToken.None)).Should().Be(RecordOutcome.Retrying);

        _backfill.Failed.Should().Be(0, "a database outage is not a refused row: nothing is counted lost");
        _positions.Processed().Should().NotContainKey(2, "the backfill DONE check must wait for this row");
        _retries.Snapshot("results")!.RetriedRecords.Should().Be(1);
    }

    [Fact]
    public void retry_after_partial_commit_creates_no_second_row()
    {
        // A LIVE gate (or feature) record is written by ONE autocommitted statement: it either committed or it did not - there
        // is no partial commit. If it committed and the reply was lost, the retry runs the same statement again, and the
        // statement upserts on the table's unique key, every part of which is bound from the record alone: the same row is
        // updated in place. (A recalculated row: one transaction, and a redelivery of the run's own row is skipped -
        // BackfillGateUpsertTests.Redelivered_backfill_row_writes_no_second_revision.)
        const string key = "ON CONFLICT (loop_id, window_kind, window_end, source, bundle_hash) DO UPDATE";
        CplmResultConsumerService.GateUpsertSql.Should().Contain(key).And.NotContain(";");
        Traverse.CplmApi.Data.CplmFeatureUpsertSql.Short.Should().Contain(key).And.NotContain(";");
        Traverse.CplmApi.Data.CplmFeatureUpsertSql.Long.Should().Contain(key).And.NotContain(";");

        var root = JsonDocument.Parse(Gate()).RootElement;
        object?[] KeyOf()
        {
            using var cmd = new NpgsqlCommand();
            CplmResultConsumerService.BindGateParameters(cmd, root, "FIC-101", Gate());
            return new[] { "loopId", "windowKind", "winEnd", "source", "bundleHash" }.Select(p => cmd.Parameters[p].Value).ToArray();
        }
        KeyOf().Should().Equal(KeyOf(), "the first try and the retry address the same row");
    }
}

/// <summary>CHG-238 on the database: the commit landed, the reply was lost, the record is read again.</summary>
[Trait("Category", "Db")]
public sealed class ResultConsumerRetryDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_CHG238_RETRY_LOOP";
    private NpgsqlDataSource _db = null!;

    public Task InitializeAsync() { _db = NpgsqlDataSource.Create(TestDb.ConnectionString()); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
            await conn.ExecuteAsync("DELETE FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop });
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task retry_after_partial_commit_creates_no_second_row_on_the_database()
    {
        var json = ResultConsumerRetryTests.Gate().Replace("FIC-101", Loop);
        var root = JsonDocument.Parse(json).RootElement;
        for (var attempt = 0; attempt < 2; attempt++)   // the first try (committed, reply lost) and the retry
        {
            await using var conn = await _db.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(CplmResultConsumerService.GateUpsertSql, conn);
            CplmResultConsumerService.BindGateParameters(cmd, root, Loop, json);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var read = await _db.OpenConnectionAsync();
        (await read.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.cplm_gate_results WHERE loop_id = @Loop", new { Loop }))
            .Should().Be(1);
    }
}
