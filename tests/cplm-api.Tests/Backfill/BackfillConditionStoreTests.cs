// CHG-235 (data-gap backfill, Task 4.3 Part B): BackfillConditionWriter skips a record without analysis_run_id, and the
// run's OPEN / UPDATE records, before any connection is opened. Nothing listens on port 1: opening a connection throws, so
// a pass proves the database was never touched.
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillConditionStoreTests
{
    private const string Loop = "ZZ_BACKFILL_CONDITION_LOOP";
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 10_800_000;
    private static readonly string Run = Guid.NewGuid().ToString();

    private static NpgsqlDataSource Unreachable() =>
        NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1");

    [Fact]
    public async Task condition_event_without_run_id_skipped()
    {
        await using var db = Unreachable();
        var log = new ListLog();
        var json = BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", "BACKFILL", "");

        var action = await new BackfillConditionWriter(log).PersistAsync(db, json, ConditionEventStore.Parse(json)!, CancellationToken.None);

        action.Should().Be(BackfillConditionAction.Skip);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("without analysis_run_id"));
    }

    [Theory]
    [InlineData("OPEN")]
    [InlineData("UPDATE")]
    public async Task Open_or_update_record_of_a_run_is_skipped_without_the_database(string state)
    {
        await using var db = Unreachable();
        var json = BackfillConditionJson.Make(Loop, state, T0, T0 + 60_000, null, "", "BACKFILL", Run);

        (await new BackfillConditionWriter(new ListLog()).PersistAsync(db, json, ConditionEventStore.Parse(json)!, CancellationToken.None))
            .Should().Be(BackfillConditionAction.Skip);
    }

    // the consumer's routing by topic (backfill topic -> writer, misplaced records dropped): BackfillTopicRoutingTests.cs
}
