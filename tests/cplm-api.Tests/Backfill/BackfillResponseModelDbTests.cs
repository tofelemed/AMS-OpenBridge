// CHG-235 (data-gap backfill, Task 4.2 Part B, coordinator ruling 2): a system model built from a recalculated (BACKFILL)
// response event is dated by its event's data time (event end), not by when it was written. Every model reader orders by
// system_model.created_at (the as-of list, the review shortlist, the retention keep sets, the latest validated dead time),
// so a backfilled model from 2 days ago never becomes "the latest" while a newer live model exists, and it is the model
// of its own period.
// Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab PC): tagged "Db", never run by the build lanes.
// Rows carry this test's own loop and site and are removed; the retention case uses 3650-day-old data and a 3600-day
// window (as ResponseModelRetentionTests), so the lab's own models are never touched.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Traverse.CplmApi.Controllers;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Config;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillResponseModelDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_RESPONSE_MODEL_LOOP";
    private const string Site = "zz-backfill-response-site";
    private readonly Guid _run = Guid.NewGuid();
    private readonly List<Guid> _methodRuns = new();
    private NpgsqlDataSource _db = null!;
    private ResponseResultStore _store = null!;

    public async Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        _store = new ResponseResultStore(_db);
        await Cleanup();
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("INSERT INTO cpm.loop_registry (loop_id, display_name, site, loop_type, is_active) VALUES (@Loop, 'backfill model test', @Site, 'FIC', TRUE)",
            new { Loop, Site });
    }

    public async Task DisposeAsync()
    {
        await Cleanup();
        await _db.DisposeAsync();
    }

    private async Task Cleanup()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM analytics.response_metric WHERE method_run_id = ANY(@runs)", new { runs = _methodRuns.ToArray() });
        await conn.ExecuteAsync("DELETE FROM analytics.system_model WHERE loop_id = @Loop", new { Loop });
        await conn.ExecuteAsync("DELETE FROM analytics.response_event WHERE loop_id = @Loop", new { Loop });
        await conn.ExecuteAsync("DELETE FROM cpm.loop_registry WHERE loop_id = @Loop", new { Loop });
    }

    /// <summary>One COMPLETE event with a VALIDATED model through the store; returns the model id (v5 of its method run).</summary>
    private async Task<Guid> EventWithModel(string purpose, string runId, DateTimeOffset end, double deadTime)
    {
        var methodRun = Guid.NewGuid();
        _methodRuns.Add(methodRun);
        var endMs = end.ToUnixTimeMilliseconds();
        var json = BackfillResponseJson.Make(Guid.NewGuid(), methodRun, endMs - 1_800_000, endMs, "COMPLETE", "", purpose, runId, Loop,
            "VALIDATED", deadTime);
        (await _store.ApplyAsync(json, CancellationToken.None)).Should().BeTrue();
        return Guid.Parse(ResultIdentityUuid.V5("model|" + methodRun));
    }

    private Task<Guid> Live(DateTimeOffset end, double deadTime) => EventWithModel("LIVE", "", end, deadTime);

    private Task<Guid> Backfilled(DateTimeOffset end, double deadTime) => EventWithModel("BACKFILL", _run.ToString(), end, deadTime);

    private async Task<DateTime> CreatedAt(Guid modelId)
    {
        await using var conn = await _db.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<DateTime>("SELECT created_at FROM analytics.system_model WHERE model_id = @modelId", new { modelId });
    }

    /// <summary>GET /loops/{loop}/models?at=... : the model ids in the order the endpoint returns them.</summary>
    private async Task<List<Guid>> ModelsAsOf(DateTimeOffset at)
    {
        var result = await new CpmModelsController(_db, new NoAudit()).List(Loop, at, null, null, 50, CancellationToken.None);
        var body = JsonSerializer.SerializeToElement(((OkObjectResult)result).Value);
        return body.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("modelId").GetGuid()).ToList();
    }

    [Fact]
    public async Task backfilled_model_from_2_days_ago_is_not_the_latest_when_a_newer_live_model_exists()
    {
        var now = DateTimeOffset.UtcNow;
        var live = await Live(now.AddHours(-1), deadTime: 5.0);
        var end = now.AddDays(-2);
        var backfilled = await Backfilled(end, deadTime: 9.0);   // written after the live one

        (await CreatedAt(backfilled)).Should().BeCloseTo(end.UtcDateTime, TimeSpan.FromSeconds(1), "dated by its event end");
        // A live model is dated by the database clock (now()) when it is written, so "as of now" is read after the writes and with
        // a margin for host/database clock skew (the lab database runs in WSL); the backfilled one is 2 days back, far outside it.
        (await ModelsAsOf(DateTimeOffset.UtcNow.AddHours(1))).First().Should().Be(live, "the newest model as of now is the live one");
        var row = (await ModelReviewQueue.ReadAsync(_db, Site, 100, CancellationToken.None)).Should().ContainSingle().Subject;
        row.Candidate.ModelId.Should().Be(live, "the review shortlist proposes the newest unreviewed VALIDATED model");
        row.PendingCount.Should().Be(2, "the backfilled model still waits for its normal review");
        (await new LoopValueReads(_db, new ConfigurationBuilder().Build()).ReadAsync(Loop, CancellationToken.None)).DeadTimeS
            .Should().Be(5.0, "the latest validated dead time is the live model's");
    }

    [Fact]
    public async Task backfilled_model_is_the_model_of_its_own_period()
    {
        var now = DateTimeOffset.UtcNow;
        await Live(now.AddHours(-1), deadTime: 5.0);
        var end = now.AddDays(-2);
        var backfilled = await Backfilled(end, deadTime: 9.0);

        (await ModelsAsOf(end.AddMinutes(1))).Should().Equal(new[] { backfilled }, "as of its period only the backfilled model existed");
    }

    [Fact]
    public async Task backfilled_model_is_not_kept_as_the_newest_by_retention()
    {
        var live = await Live(DateTimeOffset.UtcNow.AddHours(-1), deadTime: 5.0);
        var backfilled = await Backfilled(DateTimeOffset.UtcNow.AddDays(-3650), deadTime: 9.0);

        await ResponseRetention.PurgeModelsAsync(_db, 3600, 1000, CancellationToken.None);

        await using var conn = await _db.OpenConnectionAsync();
        var left = (await conn.QueryAsync<Guid>("SELECT model_id FROM analytics.system_model WHERE loop_id = @Loop", new { Loop })).ToList();
        left.Should().Equal(new[] { live }, "an old unreviewed backfilled model is neither the newest nor the newest VALIDATED");
    }

    private sealed class NoAudit : ICplmAuditEmitter
    {
        public void Emit(string eventType, string userId, string entityType, string entityId, object? after = null) { }
    }
}
