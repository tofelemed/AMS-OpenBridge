// CHG-238 fix round 1 (review I-1, M-5): /health during a real Postgres outage. Its own database probe fails, so it answers
// 503 - and that answer must still carry the consumers block: which consumers wait, since when, the attempt, the last error
// and the counters. Waiting consumers alone never make the status Degraded (the compose healthcheck greps "Healthy"; the API
// still serves while, say, the disk is full). No database: the data source points at a closed local port.
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class HealthReportTests
{
    private readonly ConsumerHeartbeat _beats = new();
    private readonly ConsumerRetryStats _retries = new();

    private IServiceProvider Services() => new ServiceCollection().AddSingleton(_retries).BuildServiceProvider();

    private void ResultsWaiting()
    {
        foreach (var name in new[] { "results", "frames" }) _beats.Report(name, ConsumerDbRetry.WaitingPhase);
        _retries.For("results").OnTransient("NpgsqlException: Failed to connect to db:5432", newRecord: true);
    }

    private static JsonElement Json(object body) =>
        JsonDocument.Parse(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

    [Fact]
    public async Task health_endpoint_shows_waiting_consumers_while_the_database_is_down()
    {
        ResultsWaiting();
        await using var db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);

        var health = await HealthReport.BuildAsync(db, _beats, ConsumerRig.Guard(_beats), Services(), consumersEnabled: true);

        health.StatusCode.Should().Be(503, "the API cannot serve without its database");
        var body = Json(health.Body);
        body.GetProperty("status").GetString().Should().Be("Unhealthy");
        body.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        var consumers = body.GetProperty("consumers");
        consumers.GetProperty("waitingForDatabase").GetBoolean().Should().BeTrue();
        var results = consumers.GetProperty("results");
        results.GetProperty("phase").GetString().Should().Be("WAITING_FOR_DATABASE");
        var database = results.GetProperty("database");
        database.GetProperty("state").GetString().Should().Be("WAITING_FOR_DATABASE");
        database.GetProperty("attempt").GetInt32().Should().Be(1);
        database.GetProperty("waitingSinceUtc").ValueKind.Should().Be(JsonValueKind.String);
        database.GetProperty("lastError").GetString().Should().Contain("Failed to connect");
        database.GetProperty("retriedRecords").GetInt64().Should().Be(1);
        database.GetProperty("skippedRecords").GetInt64().Should().Be(0);
        JsonSerializer.Serialize(health.Body).Should().NotContain("Healthy", "the compose healthcheck greps that word, case-sensitive");
    }

    [Fact]
    public void Waiting_consumers_do_not_degrade_the_status()
    {
        ResultsWaiting();

        var (consumers, degraded) = HealthReport.Consumers(_beats, ConsumerRig.Guard(_beats), Services(), consumersEnabled: true);

        degraded.Should().BeFalse("the API still serves reads; docker must not mark the container unhealthy for a wait");
        Json(consumers).GetProperty("waitingForDatabase").GetBoolean().Should().BeTrue("the wait is shown in the consumers block");
    }

    [Fact]
    public void A_consumer_that_never_started_still_degrades_the_status()
    {
        _beats.Report("frames", "CONSUMING");
        HealthReport.Consumers(_beats, ConsumerRig.Guard(_beats), Services(), consumersEnabled: true).Degraded.Should().BeTrue();
    }
}
