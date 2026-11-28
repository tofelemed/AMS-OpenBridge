// CHG-235 final review B, minor 7 (deferred 4.2B #2): the backfill response writer must not commit the deletes of the
// gap-censored events it replaces when the new event's row was not written. The row writer is replaced through the writer's
// seam by one that writes nothing and answers false. Needs the traverse_cplm database (CPLM_TEST_DB, Port=5436 on the lab
// PC): tagged "Db", never run by the build lanes. Rows are tagged with their own loop id and removed.
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

[Trait("Category", "Db")]
public sealed class BackfillResponseNotWrittenDbTests : IAsyncLifetime
{
    private const string Loop = "ZZ_BACKFILL_RESPONSE_NOT_WRITTEN_LOOP";
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 1_800_000;
    private readonly Guid _liveRun = Guid.NewGuid(), _newRun = Guid.NewGuid();
    private NpgsqlDataSource _db = null!;

    public Task InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(TestDb.ConnectionString());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        {
            await conn.ExecuteAsync("DELETE FROM analytics.system_model WHERE loop_id = @Loop", new { Loop });
            await conn.ExecuteAsync("DELETE FROM analytics.response_metric WHERE method_run_id = ANY(@runs)", new { runs = new[] { _liveRun, _newRun } });
            await conn.ExecuteAsync("DELETE FROM analytics.response_event WHERE loop_id = @Loop", new { Loop });
        }
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Event_row_not_written_keeps_the_events_it_would_replace()
    {
        var liveId = Guid.NewGuid();
        var store = new ResponseResultStore(_db);
        (await store.ApplyAsync(BackfillResponseJson.Make(liveId, _liveRun, T0 - 60_000, T0 + 30_000, "CENSORED", "SOURCE_GAP", "LIVE", "", Loop),
            CancellationToken.None)).Should().BeTrue();
        var writer = new BackfillResponseWriter(NullLogger.Instance, null, (_, _, _, _, _, _, _, _, _) => Task.FromResult(false));
        var json = BackfillResponseJson.Make(Guid.NewGuid(), _newRun, T0, TEnd, "COMPLETE", "", "BACKFILL", Guid.NewGuid().ToString(), Loop);

        var action = await writer.PersistAsync(_db, JsonDocument.Parse(json).RootElement, json,
            Guid.Parse(JsonDocument.Parse(json).RootElement.GetProperty("event_id").GetString()!), _newRun, CancellationToken.None);

        action.Should().Be(BackfillResponseAction.Skip);
        await using var conn = await _db.OpenConnectionAsync();
        (await conn.QuerySingleAsync<Guid>("SELECT event_id FROM analytics.response_event WHERE loop_id = @Loop", new { Loop }))
            .Should().Be(liveId, "the delete of the gap-censored event was rolled back with the missing insert");
        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM analytics.response_metric WHERE method_run_id = @_liveRun", new { _liveRun }))
            .Should().Be(1, "its quantities stay too");
    }
}
