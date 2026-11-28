using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5b - what ingestion does with the run events cplm-api publishes (fake store).</summary>
public class BackfillRunEventConsumerTests
{
    private readonly FakeRunStore _store = new();
    private readonly BackfillRunEventHandler _handler;
    private readonly BackfillRunRow _row;

    public BackfillRunEventConsumerTests()
    {
        _handler = new BackfillRunEventHandler(_store, NullLogger<BackfillRunEventHandler>.Instance);
        _row = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), LoopIds = new[] { "FIC101" }, FromMs = Bf.FromMs, ToMs = Bf.FromMs + Bf.Hour,
            State = BackfillStates.Loaded, Trigger = BackfillTriggers.Manual, CreatedAt = Bf.Now.UtcDateTime,
        };
        _store.Rows.Add(_row);
    }

    private static string Event(Guid id, string state, string origin = "cplm-api", string extra = "") =>
        $"{{\"backfill_id\":\"{id}\",\"state\":\"{state}\",\"loop_ids\":[\"FIC101\"],\"from_ms\":{Bf.FromMs}," +
        $"\"to_ms\":{Bf.FromMs + Bf.Hour},\"mode\":\"FILL_GAPS\",\"published\":10,\"origin\":\"{origin}\"," +
        $"\"at\":\"2026-11-27T10:00:00.000Z\"{extra}}}";

    [Fact]
    public async Task Recalculating_event_from_cplm_api_sets_state()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "RECALCULATING"), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Recalculating);
    }

    [Fact]
    public async Task Done_event_stores_counts()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "RECALCULATING"), CancellationToken.None);
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", extra: ",\"results_updated\":1234,\"days_updated\":3"),
            CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Done);
        _row.ResultsUpdated.Should().Be(1234);
        _row.DaysUpdated.Should().Be(3);
        _row.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Done_event_stores_the_note_in_the_error_column()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE",
            extra: ",\"results_updated\":0,\"days_updated\":0,\"error\":\"results too old to recalculate\""), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Done);
        _row.Error.Should().Be("results too old to recalculate");
    }

    [Fact]
    public async Task Done_event_with_null_error_leaves_the_error_empty()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", extra: ",\"error\":null"), CancellationToken.None);
        _row.Error.Should().BeNull();
    }

    [Fact]
    public async Task Done_event_without_a_prior_recalculating_event_still_completes()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", extra: ",\"results_updated\":5,\"days_updated\":1"),
            CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Done);
    }

    [Fact]
    public async Task Failed_event_sets_failed_with_the_error_text()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "FAILED", extra: ",\"error\":\"job rejected\""), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Failed);
        _row.Error.Should().Be("job rejected");
    }

    [Fact]
    public async Task Failed_event_without_error_text_gets_a_default()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "FAILED"), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Failed);
        _row.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Own_origin_events_are_ignored()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", origin: "ingestion"), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Loaded);
    }

    [Fact]
    public async Task Unknown_backfill_id_is_ignored()
    {
        var act = () => _handler.HandleAsync(Event(Guid.NewGuid(), "DONE"), CancellationToken.None);
        await act.Should().NotThrowAsync();
        _row.State.Should().Be(BackfillStates.Loaded);
    }

    [Fact]
    public async Task A_late_event_does_not_reopen_an_ended_run()
    {
        _row.State = BackfillStates.Cancelled;
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE"), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Cancelled);
    }

    // Controller ruling (Task 1.5 fix round): the runner announces LOADED before it sets it, so cplm-api's answer can
    // find the run still VERIFYING; terminal states are never left and a run never moves backwards.
    [Fact]
    public async Task Recalculating_event_while_the_run_is_still_verifying_moves_it_on()
    {
        _row.State = BackfillStates.Verifying;
        await _handler.HandleAsync(Event(_row.BackfillId, "RECALCULATING"), CancellationToken.None);
        _row.State.Should().Be(BackfillStates.Recalculating);
    }

    [Theory]
    [InlineData(BackfillStates.Verifying, "DONE", BackfillStates.Done)]
    [InlineData(BackfillStates.Loaded, "DONE", BackfillStates.Done)]
    [InlineData(BackfillStates.Recalculating, "DONE", BackfillStates.Done)]
    [InlineData(BackfillStates.Verifying, "FAILED", BackfillStates.Failed)]
    [InlineData(BackfillStates.Loaded, "FAILED", BackfillStates.Failed)]
    [InlineData(BackfillStates.Recalculating, "FAILED", BackfillStates.Failed)]
    public async Task Done_and_failed_events_are_accepted_from_every_waiting_state(string from, string evt, string to)
    {
        _row.State = from;
        await _handler.HandleAsync(Event(_row.BackfillId, evt, extra: ",\"results_updated\":4,\"days_updated\":1"),
            CancellationToken.None);
        _row.State.Should().Be(to);
        _row.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_replayed_recalculating_after_done_changes_nothing()
    {
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", extra: ",\"results_updated\":9,\"days_updated\":2"),
            CancellationToken.None);
        var finished = _row.FinishedAt;

        await _handler.HandleAsync(Event(_row.BackfillId, "RECALCULATING"), CancellationToken.None);
        await _handler.HandleAsync(Event(_row.BackfillId, "DONE", extra: ",\"results_updated\":1,\"days_updated\":1"),
            CancellationToken.None);

        _row.State.Should().Be(BackfillStates.Done);
        (_row.ResultsUpdated, _row.DaysUpdated).Should().Be((9L, 2L));
        _row.FinishedAt.Should().Be(finished);
    }

    [Theory]
    [InlineData(BackfillStates.Done)]
    [InlineData(BackfillStates.Failed)]
    [InlineData(BackfillStates.Cancelled)]
    [InlineData(BackfillStates.Queued)]
    [InlineData(BackfillStates.Loading)]
    public async Task No_cplm_api_event_moves_a_run_that_is_ended_or_not_yet_announced(string state)
    {
        _row.State = state;
        foreach (var evt in new[] { "RECALCULATING", "DONE", "FAILED" })
            await _handler.HandleAsync(Event(_row.BackfillId, evt), CancellationToken.None);
        _row.State.Should().Be(state);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"backfill_id\":\"nope\",\"state\":\"DONE\",\"origin\":\"cplm-api\"}")]
    public async Task Malformed_events_are_skipped_without_throwing(string json)
    {
        var act = () => _handler.HandleAsync(json, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void Run_event_round_trips_through_the_one_serializer()
    {
        var evt = new BackfillRunEvent(_row.BackfillId, "DONE", new[] { "A" }, 1, 2, "FILL_GAPS", 3, "cplm-api",
            Bf.Now) { ResultsUpdated = 7, DaysUpdated = 2 };
        var back = BackfillRunEvent.TryParse(evt.ToJson());
        back.Should().NotBeNull();
        back!.BackfillId.Should().Be(_row.BackfillId);
        back.State.Should().Be("DONE");
        back.ResultsUpdated.Should().Be(7);
        back.DaysUpdated.Should().Be(2);
        back.Origin.Should().Be("cplm-api");
    }
}

/// <summary>CHG-228 - the consumer loop never lets a start-up failure stop the host.</summary>
public class BackfillRunEventConsumerStartTests
{
    [Fact]
    public async Task A_throw_while_building_the_consumer_is_retried_with_backoff_not_propagated()
    {
        var consumer = new BackfillRunEventConsumer(
            new BackfillRunEventHandler(new FakeRunStore(), NullLogger<BackfillRunEventHandler>.Instance),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NullLogger<BackfillRunEventConsumer>.Instance);
        using var cts = new CancellationTokenSource();
        var builds = 0;
        var waits = new List<TimeSpan>();

        await consumer.RunWithRetryAsync("kafka:9092", cts.Token,
            _ => { builds++; throw new InvalidOperationException("bad client config"); },
            (d, _) => { waits.Add(d); if (waits.Count == 4) cts.Cancel(); return Task.CompletedTask; });

        builds.Should().Be(4);
        waits.Select(w => w.TotalSeconds).Should().Equal(5, 10, 20, 40);
    }

    [Fact]
    public void The_consumer_reads_the_runs_topic_from_the_producers_key()   // final review M1
    {
        var none = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var set = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Kafka:BackfillRunsTopic"] = " lab.backfill.runs " }).Build();

        BackfillRunEventConsumer.TopicFrom(none).Should().Be("traverse.cpa.backfill.runs.v1");
        BackfillRunEventConsumer.TopicFrom(set).Should().Be("lab.backfill.runs");
    }

    [Fact]
    public void The_event_time_is_written_in_the_invariant_calendar_whatever_the_culture()   // final review M2
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fa-IR");
            var json = new BackfillRunEvent(Guid.NewGuid(), "LOADED", new[] { "A" }, 1, 2, "FILL_GAPS", 3, "ingestion", Bf.Now)
                .ToJson();

            System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("at").GetString()
                .Should().Be("2026-11-28T12:00:00.000Z");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }
}
