// CHG-238: the sibling consumers had the result consumer's defect - a failed record's offset was left unstored, but the loop
// read on, so the next stored offset passed it. Each now runs its records through the same ConsumerDbRetry. These tests drive
// each real hosted service's record step with Postgres unreachable (port 1): the record must come back Retrying (sought back,
// offset not stored) and /health must show the consumer waiting. The recalculated (backfill-topic) records are retried too.
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Tests.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class ConsumerDbRetrySiblingTests : IAsyncLifetime
{
    private const long T0 = 1_789_600_000_000;
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
    private readonly ConsumerRetryStats _retries = new();
    private readonly CplmOptions _options = new();
    private static readonly string Run = Guid.NewGuid().ToString();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _db.DisposeAsync();

    private void ShowsWaiting(string consumer, RecordOutcome outcome)
    {
        outcome.Should().Be(RecordOutcome.Retrying, "a database outage seeks back to the record; its offset is not stored");
        var s = _retries.Snapshot(consumer)!;
        s.State.Should().Be(ConsumerRetryState.WaitingForDatabase);
        s.Attempt.Should().Be(1);
        s.RetriedRecords.Should().Be(1);
        s.SkippedRecords.Should().Be(0, "an outage never skips a record");
    }

    private CplmConditionConsumerService Conditions() => new(NullLogger<CplmConditionConsumerService>.Instance, ConsumerRig.Kafka,
        Options.Create(_options), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), _db, retryStats: _retries);

    private CplmResponseConsumerService Response() => new(NullLogger<CplmResponseConsumerService>.Instance, ConsumerRig.Kafka,
        Options.Create(_options), new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), new ResponseResultStore(_db),
        retryStats: _retries);

    [Fact]
    public async Task frame_consumer_retries_a_verdict_while_the_database_is_away()
    {
        var frames = new CplmEventFrameService(NullLogger<CplmEventFrameService>.Instance, ConsumerRig.Kafka, Options.Create(_options),
            new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), new ConfigurationBuilder().Build(), new EpisodeWriteGate(),
            _db, _retries);

        var outcome = await frames.HandleAsync(ConsumerRig.Record(_options.GateResultsTopic, 0, 7, ResultConsumerRetryTests.Gate()),
            CancellationToken.None);

        ShowsWaiting("frames", outcome);
    }

    [Fact]
    public async Task condition_consumer_retries_a_live_condition_while_the_database_is_away()
    {
        var live = BackfillConditionJson.Make("FIC-101", "CLOSED", T0, T0 + 600_000, T0 + 600_000, "LEFT_LIMIT", null, null);
        ShowsWaiting("conditions", await Conditions().HandleAsync(ConsumerRig.Record(_options.ConditionTopic, 0, 3, live), CancellationToken.None));
    }

    [Fact]
    public async Task condition_consumer_retries_a_recalculated_condition_while_the_database_is_away()
    {
        var recalculated = BackfillConditionJson.Make("FIC-101", "CLOSED", T0, T0 + 600_000, T0 + 600_000, "LEFT_LIMIT", "BACKFILL", Run);
        ShowsWaiting("conditions",
            await Conditions().HandleAsync(ConsumerRig.Record(_options.ConditionBackfillTopic, 0, 4, recalculated), CancellationToken.None));
    }

    [Fact]
    public async Task response_consumer_retries_a_live_event_while_the_database_is_away()
    {
        var live = BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), T0, T0 + 1_800_000, "COMPLETE", "", "LIVE", "");
        ShowsWaiting("response", await Response().HandleAsync(ConsumerRig.Record(_options.ResponseTopic, 0, 9, live), CancellationToken.None));
    }

    [Fact]
    public async Task response_consumer_retries_a_recalculated_event_while_the_database_is_away()
    {
        var recalculated = BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), T0, T0 + 1_800_000, "COMPLETE", "", "BACKFILL", Run);
        ShowsWaiting("response",
            await Response().HandleAsync(ConsumerRig.Record(_options.ResponseBackfillTopic, 0, 2, recalculated), CancellationToken.None));
    }

    [Fact]
    public async Task an_unparseable_response_record_is_skipped_and_counted()
    {
        (await Response().HandleAsync(ConsumerRig.Record(_options.ResponseTopic, 0, 1, "{not json"), CancellationToken.None))
            .Should().Be(RecordOutcome.Skipped);
        _retries.Snapshot("response")!.SkippedRecords.Should().Be(1);
    }

    [Fact]
    public void Each_postgres_consumer_holds_the_shared_retry()
    {
        foreach (var type in new[] { typeof(CplmResultConsumerService), typeof(CplmEventFrameService), typeof(CplmConditionConsumerService),
                                     typeof(CplmResponseConsumerService) })
        {
            type.GetField("_retry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.FieldType
                .Should().Be(typeof(ConsumerDbRetry), type.Name);
            type.GetConstructors().Single().GetParameters().Should()
                .Contain(p => p.ParameterType == typeof(ConsumerRetryStats) && p.HasDefaultValue, "the container hands each one the /health registry");
        }
    }
}
