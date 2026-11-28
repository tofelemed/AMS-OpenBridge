// CHG-233 (Task 6.1f): /health carries a "backfill" part - the recalculation (queue, active, last finished, monitor), the
// backfill counters and the evidence archive's recalculated-set pass. It is in the 200 answer and in the 503 one; the status
// logic is unchanged. No database: the data source points at a closed local port.
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Tests.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class HealthReportBackfillTests
{
    private readonly ConsumerHeartbeat _beats = new();
    private readonly BackfillGateStats _gate = new();
    private readonly EvidenceArchiveStats _archive = new();
    private readonly BackfillRecalcHealth _recalc = new(new FakeBackfillStore());

    private IServiceProvider Services() => new ServiceCollection()
        .AddSingleton(new ConsumerRetryStats()).AddSingleton(_gate).AddSingleton(_archive).AddSingleton(_recalc)
        .AddSingleton<BackfillTopicDrops>().BuildServiceProvider();

    private static JsonElement Json(object body) =>
        JsonDocument.Parse(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

    [Fact]
    public async Task The_503_answer_carries_the_backfill_part_without_querying_the_database()
    {
        var failing = Guid.NewGuid();
        _gate.On(BackfillGateAction.DroppedNoRun, null);
        _gate.On(BackfillGateAction.Unchanged, null);
        _gate.On(BackfillGateAction.Replace, failing);
        _archive.OnBackfillPass(probed: 40, waiting: 3);
        _recalc.OnPass(DateTimeOffset.Parse("2026-11-28T14:05:10Z"));
        await using var db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);

        var health = await HealthReport.BuildAsync(db, _beats, ConsumerRig.Guard(_beats), Services(), consumersEnabled: true);

        health.StatusCode.Should().Be(503, "the status logic is unchanged");
        var backfill = Json(health.Body).GetProperty("backfill");
        backfill.GetProperty("recalculation").GetProperty("error").GetString().Should().Be("DatabaseUnavailable");
        backfill.GetProperty("recalculation").GetProperty("monitor").GetProperty("lastPassUtc").ValueKind.Should().Be(JsonValueKind.String);
        var counters = backfill.GetProperty("counters");
        counters.GetProperty("gateRowsDroppedNoRun").GetInt64().Should().Be(1);
        counters.GetProperty("unchangedSkipped").GetInt64().Should().Be(1);
        counters.GetProperty("revisionsWritten").GetInt64().Should().Be(1);
        counters.GetProperty("topicGuardDrops").GetInt64().Should().Be(0);
        var archive = backfill.GetProperty("evidenceArchive");
        archive.GetProperty("probedLastPass").GetInt32().Should().Be(40);
        archive.GetProperty("waitingSets").GetInt32().Should().Be(3);
    }

    [Fact]
    public void Evidence_archive_pass_counts_are_the_last_pass_not_a_total()
    {
        _archive.OnBackfillPass(probed: 40, waiting: 3);
        _archive.OnBackfillPass(probed: 5, waiting: 0);
        (_archive.BackfillProbedLastPass, _archive.BackfillWaitingSets).Should().Be((5, 0));
    }

    [Fact]
    public async Task Without_the_services_registered_the_part_still_answers()
    {
        await using var db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
        var empty = new ServiceCollection().AddSingleton(new ConsumerRetryStats()).BuildServiceProvider();

        var health = await HealthReport.BuildAsync(db, _beats, ConsumerRig.Guard(_beats), empty, consumersEnabled: true);

        var backfill = Json(health.Body).GetProperty("backfill");
        backfill.GetProperty("recalculation").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
