// CHG-235 (data-gap backfill, controller ruling 28 Nov): recalculated condition and System Response events never travel on
// the live topics (live Flink jobs, Fusion among them, read those). They come on their own topics, read only by cplm-api:
//   traverse.cpa.clpm.condition.backfill.v1 and traverse.cpa.clpm.response.results.backfill.v1.
// Each consumer subscribes to both: a record on the backfill topic must carry purpose BACKFILL and goes to the backfill
// writer; a record without it there is dropped and counted; a purpose BACKFILL record on the live topic is dropped and
// counted too. Nothing listens on port 1: a record that reaches the database throws, so "no throw" proves it never did.
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillConditionTopicTests
{
    private const string LiveTopic = "traverse.cpa.clpm.condition.v1";
    private const string BackfillTopic = "traverse.cpa.clpm.condition.backfill.v1";
    private const string Loop = "ZZ_BACKFILL_CONDITION_LOOP";
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 10_800_000;
    private static readonly string Run = Guid.NewGuid().ToString();

    private static NpgsqlDataSource Unreachable() =>
        NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1");

    private static string Recalculated(string? runId) =>
        BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", "BACKFILL", runId);

    private static string Live() => BackfillConditionJson.Make(Loop, "CLOSED", T0, TEnd, TEnd, "LEFT_LIMIT", null, null);

    [Fact]
    public void Defaults_name_the_backfill_topic_and_the_consumer_reads_both()
    {
        var options = new CplmOptions();
        options.ConditionBackfillTopic.Should().Be(BackfillTopic);
        new BackfillTopicGuard("conditions", options.ConditionTopic, options.ConditionBackfillTopic, new ListLog()).Topics
            .Should().Equal(LiveTopic, BackfillTopic);
    }

    [Fact]
    public async Task Record_on_the_backfill_topic_goes_to_the_backfill_writer()
    {
        await using var db = Unreachable();
        var log = new ListLog();
        var guard = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, log);

        // no run id: the writer skips it with its own warning, before any connection
        await CplmConditionConsumerService.ApplyAsync(db, new BackfillConditionWriter(log), guard, log, BackfillTopic, Recalculated(null), CancellationToken.None);

        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("without analysis_run_id"));
        guard.BackfillOnLiveDropped.Should().Be(0);
        guard.LiveOnBackfillDropped.Should().Be(0);
    }

    [Fact]
    public async Task Backfill_record_on_the_live_topic_is_dropped_and_counted()
    {
        await using var db = Unreachable();
        var log = new ListLog();
        var guard = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, log);

        // a complete record with a run id: the writer would open a connection (and throw) if it got there
        await CplmConditionConsumerService.ApplyAsync(db, new BackfillConditionWriter(log), guard, log, LiveTopic, Recalculated(Run), CancellationToken.None);

        guard.BackfillOnLiveDropped.Should().Be(1);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("dropped"));
    }

    [Fact]
    public async Task Live_record_on_the_backfill_topic_is_dropped_and_counted()
    {
        await using var db = Unreachable();
        var log = new ListLog();
        var guard = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, log);

        await CplmConditionConsumerService.ApplyAsync(db, new BackfillConditionWriter(log), guard, log, BackfillTopic, Live(), CancellationToken.None);
        await CplmConditionConsumerService.ApplyAsync(db, new BackfillConditionWriter(log), guard, log, BackfillTopic, Live(), CancellationToken.None);

        guard.LiveOnBackfillDropped.Should().Be(2);
    }

    [Fact]
    public async Task Live_record_on_the_live_topic_still_goes_to_the_live_upsert()
    {
        await using var db = Unreachable();
        var log = new ListLog();
        var guard = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, log);
        var act = () => CplmConditionConsumerService.ApplyAsync(db, new BackfillConditionWriter(log), guard, log, LiveTopic, Live(), CancellationToken.None);
        await act.Should().ThrowAsync<NpgsqlException>("the live record goes to the database, unchanged");
    }
}

public sealed class BackfillResponseTopicTests
{
    private const string LiveTopic = "traverse.cpa.clpm.response.results.v1";
    private const string BackfillTopic = "traverse.cpa.clpm.response.results.backfill.v1";
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 1_800_000;

    private static string Recalculated(string runId) =>
        BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), T0, TEnd, "COMPLETE", "", "BACKFILL", runId);

    private static string Live() => BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), T0, TEnd, "COMPLETE", "", "LIVE", "");

    private static (ResponseResultStore Store, StoreLog Log, NpgsqlDataSource Db) Store()
    {
        var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1");
        var log = new StoreLog();
        return (new ResponseResultStore(db, log), log, db);
    }

    [Fact]
    public void Defaults_name_the_backfill_topic_and_the_consumer_reads_both()
    {
        var options = new CplmOptions();
        options.ResponseBackfillTopic.Should().Be(BackfillTopic);
        new BackfillTopicGuard("response", options.ResponseTopic, options.ResponseBackfillTopic, new ListLog()).Topics
            .Should().Equal(LiveTopic, BackfillTopic);
    }

    [Fact]
    public async Task Record_on_the_backfill_topic_goes_to_the_backfill_writer()
    {
        var (store, log, db) = Store();
        await using var _ = db;
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new ListLog());

        (await CplmResponseConsumerService.ApplyAsync(store, guard, BackfillTopic, Recalculated(""), CancellationToken.None)).Should().BeTrue();

        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("without analysis_run_id"));
        guard.LiveOnBackfillDropped.Should().Be(0);
    }

    [Fact]
    public async Task Backfill_record_on_the_live_topic_is_dropped_and_counted()
    {
        var (store, _, db) = Store();
        await using var __ = db;
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new ListLog());

        // a record with a run id: the backfill writer would open a connection (and throw) if it got there
        (await CplmResponseConsumerService.ApplyAsync(store, guard, LiveTopic, Recalculated(Guid.NewGuid().ToString()), CancellationToken.None))
            .Should().BeTrue("the record is handled (dropped), its offset goes on");
        guard.BackfillOnLiveDropped.Should().Be(1);
    }

    [Fact]
    public async Task Live_record_on_the_backfill_topic_is_dropped_and_counted()
    {
        var (store, _, db) = Store();
        await using var __ = db;
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new ListLog());

        (await CplmResponseConsumerService.ApplyAsync(store, guard, BackfillTopic, Live(), CancellationToken.None)).Should().BeTrue();
        guard.LiveOnBackfillDropped.Should().Be(1);
    }

    [Fact]
    public async Task Live_record_on_the_live_topic_still_goes_to_the_live_store()
    {
        var (store, _, db) = Store();
        await using var __ = db;
        var guard = new BackfillTopicGuard("response", LiveTopic, BackfillTopic, new ListLog());
        var act = () => CplmResponseConsumerService.ApplyAsync(store, guard, LiveTopic, Live(), CancellationToken.None);
        await act.Should().ThrowAsync<NpgsqlException>("the live record goes to the database, unchanged");
    }

    private sealed class StoreLog : ILogger<ResponseResultStore>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>The routing table itself, and a misconfigured backfill topic that must never swallow live records.</summary>
public sealed class BackfillConditionTopicGuardTests
{
    [Theory]
    [InlineData(false, false, BackfillRoute.Live)]
    [InlineData(true, true, BackfillRoute.Backfill)]
    [InlineData(true, false, BackfillRoute.DropLiveOnBackfillTopic)]
    [InlineData(false, true, BackfillRoute.DropBackfillOnLiveTopic)]
    public void Routes_by_topic_and_purpose(bool fromBackfillTopic, bool backfillRecord, BackfillRoute route)
        => BackfillTopicGuard.Route(fromBackfillTopic, backfillRecord).Should().Be(route);

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("traverse.cpa.clpm.condition.v1")]
    public void A_blank_or_live_backfill_topic_is_not_read_and_live_records_stay_live(string backfillTopic)
    {
        var log = new ListLog();
        var guard = new BackfillTopicGuard("conditions", "traverse.cpa.clpm.condition.v1", backfillTopic, log);
        guard.Topics.Should().Equal("traverse.cpa.clpm.condition.v1");
        guard.Classify("traverse.cpa.clpm.condition.v1", backfillRecord: false).Should().Be(BackfillRoute.Live);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Error);
    }
}

internal sealed class ListLog : ILogger
{
    public List<(LogLevel Level, string Text)> Lines { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Add((logLevel, formatter(state, exception)));
}
