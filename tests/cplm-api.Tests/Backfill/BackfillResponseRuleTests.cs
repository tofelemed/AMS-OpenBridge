// CHG-235 (data-gap backfill, Task 4.2 Part B): a System Response event captured over a gap by the bounded recalculation
// (purpose BACKFILL, analysis_run_id set) is stored by cplm-api's response store, without a database here:
//   no stored event                                         -> inserted (stored purpose LIVE, the run's id kept);
//   the same event id already stored by this run            -> skipped (inserted once);
//   a live event censored by the gap (CENSORED / SOURCE_GAP) overlapping the new span -> replaced, recorded on the new event;
//   an accepted event, another censor reason, or a reviewed event -> never touched;
//   no analysis_run_id                                      -> skipped before any database work.
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillResponseRuleTests
{
    private static readonly Guid Run = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid OtherRun = Guid.Parse("99999999-8888-4777-8666-555555555555");
    private static readonly Guid NewEvent = Guid.Parse("aaaaaaaa-0000-5000-8000-000000000001");
    private static readonly Guid NewMethodRun = Guid.Parse("aaaaaaaa-0000-5000-8000-0000000000f1");
    private const long T0 = 1_789_600_000_000;
    private const long TEnd = T0 + 1_800_000;   // 30 min response

    private static IncomingResponseEvent Incoming(Guid? eventId = null, string capture = "COMPLETE", string censor = "") =>
        new(eventId ?? NewEvent, NewMethodRun, T0, TEnd, Run, capture, censor);

    private static StoredResponseEvent Stored(Guid id, long t0, long? tEnd, string capture, string censor = "",
        Guid? runId = null, bool reviewed = false) =>
        new(id, Guid.NewGuid(), t0, tEnd, capture, censor, runId, reviewed);

    private static StoredResponseEvent GapCensoredLive(Guid? id = null, long? t0 = null, long? tEnd = null) =>
        Stored(id ?? Guid.NewGuid(), t0 ?? T0, tEnd ?? T0 + 120_000, "CENSORED", "SOURCE_GAP");

    [Fact]
    public void backfill_event_inserted_once()
    {
        BackfillResponseRule.Decide(Incoming(), Array.Empty<StoredResponseEvent>()).Action
            .Should().Be(BackfillResponseAction.Insert);
        // the redelivered message (or the same run's second pass) finds its own row: nothing is written again
        var own = Stored(NewEvent, T0, TEnd, "COMPLETE", runId: Run);
        BackfillResponseRule.Decide(Incoming(), new[] { own }).Action.Should().Be(BackfillResponseAction.Skip);
    }

    [Fact]
    public void censored_live_event_replaced_and_recorded()
    {
        // the same step under the same bundle names the same event: the live row is replaced in place
        var sameId = GapCensoredLive(NewEvent);
        var d = BackfillResponseRule.Decide(Incoming(), new[] { sameId });
        d.Action.Should().Be(BackfillResponseAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(sameId);

        // another id (another bundle hash or a step found one sample apart) overlapping the new span is replaced as well
        var otherId = GapCensoredLive(t0: T0 - 60_000, tEnd: T0 + 30_000);
        d = BackfillResponseRule.Decide(Incoming(), new[] { otherId });
        d.Action.Should().Be(BackfillResponseAction.Replace);
        d.Replaced.Should().ContainSingle().Which.EventId.Should().Be(otherId.EventId);

        // the record: the replaced events are written onto the new event's stored result, with the time it was stored
        var json = BackfillResponseJson.Make(NewEvent, NewMethodRun, T0, TEnd, "COMPLETE", "", "BACKFILL", Run.ToString());
        var stamped = JsonNode.Parse(BackfillResponseRule.StampPayload(json, new DateTimeOffset(2026, 11, 28, 9, 30, 0, TimeSpan.Zero), d.Replaced))!;
        stamped["recalculated_at"]!.GetValue<string>().Should().Be("2026-11-28T09:30:00.000Z");
        var replaced = stamped["replaced_events"]!.AsArray().Should().ContainSingle().Subject!;
        replaced["event_id"]!.GetValue<string>().Should().Be(otherId.EventId.ToString());
        replaced["method_run_id"]!.GetValue<string>().Should().Be(otherId.MethodRunId.ToString());
        replaced["t0_ms"]!.GetValue<long>().Should().Be(otherId.T0Ms);
        replaced["censor_reason"]!.GetValue<string>().Should().Be("SOURCE_GAP");
        stamped["purpose"]!.GetValue<string>().Should().Be("BACKFILL");   // the wire payload is kept as received
    }

    [Fact]
    public void censored_event_replaced_once()
    {
        // after the replacement the store holds the run's own row: the redelivery is skipped, no second record
        var own = Stored(NewEvent, T0, TEnd, "COMPLETE", runId: Run);
        BackfillResponseRule.Decide(Incoming(), new[] { own }).Action.Should().Be(BackfillResponseAction.Skip);
    }

    [Fact]
    public void reviewed_event_never_replaced()
    {
        // a gap-censored event a reviewed model was created from keeps its row (same id: the whole event is skipped)
        var reviewed = Stored(NewEvent, T0, T0 + 120_000, "CENSORED", "SOURCE_GAP", reviewed: true);
        BackfillResponseRule.Decide(Incoming(), new[] { reviewed }).Action.Should().Be(BackfillResponseAction.Skip);

        // a reviewed gap-censored event with another id overlapping the new one is not replaced either
        var reviewedOther = Stored(Guid.NewGuid(), T0 - 60_000, T0 + 30_000, "CENSORED", "SOURCE_GAP", reviewed: true);
        var d = BackfillResponseRule.Decide(Incoming(), new[] { reviewedOther });
        d.Replaced.Should().BeEmpty();
    }

    [Theory]
    [InlineData("COMPLETE", "")]
    [InlineData("REJECTED", "CAPTURE_TOO_SHORT")]
    [InlineData("CENSORED", "MODE_TRANSFER")]
    [InlineData("CENSORED", "TUNING_CHANGED")]
    public void Accepted_or_otherwise_censored_event_is_never_touched(string capture, string censor)
    {
        // the same id: skipped
        BackfillResponseRule.Decide(Incoming(), new[] { Stored(NewEvent, T0, TEnd, capture, censor) }).Action
            .Should().Be(BackfillResponseAction.Skip);
        // another id overlapping (not the same step): the new event goes in beside it, the stored one is not replaced
        var beside = Stored(Guid.NewGuid(), T0 - 600_000, T0 + 10_000, capture, censor);
        var d = BackfillResponseRule.Decide(Incoming(), new[] { beside });
        d.Action.Should().Be(BackfillResponseAction.Insert);
        d.Replaced.Should().BeEmpty();
    }

    [Fact]
    public void Same_step_already_recorded_live_under_another_id_is_not_stored_twice()
    {
        // a bundle change between the live capture and the recalculation gives the same step another id
        var live = Stored(Guid.NewGuid(), T0, T0 + 900_000, "COMPLETE");
        BackfillResponseRule.Decide(Incoming(), new[] { live }).Action.Should().Be(BackfillResponseAction.Skip);
    }

    [Fact]
    public void Gap_censored_event_that_does_not_overlap_is_left_alone()
    {
        var before = GapCensoredLive(t0: T0 - 7_200_000, tEnd: T0 - 3_600_000);
        var d = BackfillResponseRule.Decide(Incoming(), new[] { before });
        d.Action.Should().Be(BackfillResponseAction.Insert);
        d.Replaced.Should().BeEmpty();
    }

    [Fact]
    public void Event_censored_by_a_gap_again_never_replaces_a_gap_censored_one()
    {
        // the historian still has a hole: the recalculated capture is no better than the live one
        var live = GapCensoredLive(NewEvent);
        BackfillResponseRule.Decide(Incoming(capture: "CENSORED", censor: "SOURCE_GAP"), new[] { live }).Action
            .Should().Be(BackfillResponseAction.Skip);
        var other = GapCensoredLive(t0: T0 - 60_000, tEnd: T0 + 30_000);
        BackfillResponseRule.Decide(Incoming(capture: "CENSORED", censor: "SOURCE_GAP"), new[] { other }).Action
            .Should().Be(BackfillResponseAction.Skip);
    }

    [Fact]
    public void Gap_censored_event_of_an_earlier_run_is_replaced_by_a_later_run()
    {
        // a first backfill loaded part of the gap; the second loads the rest and completes the event
        var earlier = Stored(NewEvent, T0, T0 + 120_000, "CENSORED", "SOURCE_GAP", runId: OtherRun);
        var d = BackfillResponseRule.Decide(Incoming(), new[] { earlier });
        d.Action.Should().Be(BackfillResponseAction.Replace);
        d.Replaced.Should().ContainSingle().Which.Should().Be(earlier);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-run")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void event_without_run_id_skipped(string? raw)
        => BackfillResponseRule.RunIdOf(raw).Should().BeNull();

    [Fact]
    public void Live_upsert_keeps_a_recalculated_event_from_a_late_gap_censored_record()
    {
        // the guard on the live path's ON CONFLICT: only a live record (no run id) censored by the gap onto a recalculated
        // LIVE row is kept out; every other re-delivery still updates its row
        ResponseResultStore.UpsertSql.Should().Contain(BackfillResponseRule.LiveUpsertGuard);
        BackfillResponseRule.LiveUpsertGuard.Should().Contain("analytics.response_event.analysis_run_id IS NOT NULL")
            .And.Contain("analytics.response_event.purpose = 'LIVE'")
            .And.Contain("EXCLUDED.analysis_run_id IS NULL")
            .And.Contain("EXCLUDED.capture_state = 'CENSORED'")
            .And.Contain("EXCLUDED.censor_reason = 'SOURCE_GAP'");
    }

    [Fact]
    public void Backfilled_model_takes_its_event_end_as_its_time()
    {
        // the model readers (as-of list, review queue, retention keep sets, latest dead time) order by system_model.created_at
        BackfillResponseRule.ModelDataTimeMs(Incoming()).Should().Be(TEnd);
        BackfillResponseRule.ModelDataTimeMs(Incoming() with { TEndMs = 0 }).Should().Be(T0);
        BackfillResponseRule.ModelDataTimeMs(Incoming() with { T0Ms = 0, TEndMs = 0 }).Should().BeNull();
    }

    [Fact]
    public void Model_insert_dates_a_backfilled_model_by_its_data_time_and_a_live_one_now()
    {
        ResponseResultStore.ModelUpsertSql.Should().Contain("COALESCE(to_timestamp(@createdAtMs::float8 / 1000), now())");
        ResponseResultStore.ModelUpsertSql.Should().NotContain("created_at = EXCLUDED", "a re-delivery never moves a model in time");
    }

    [Fact]
    public void Run_id_is_read_from_the_payload()
        => BackfillResponseRule.RunIdOf(Run.ToString()).Should().Be(Run);

    [Fact]
    public void Incoming_event_is_read_from_the_wire_payload()
    {
        var json = BackfillResponseJson.Make(NewEvent, NewMethodRun, T0, TEnd, "CENSORED", "SOURCE_GAP", "BACKFILL", Run.ToString());
        using var doc = JsonDocument.Parse(json);
        var e = BackfillResponseRule.Incoming(doc.RootElement, NewEvent, NewMethodRun, Run);
        e.Should().Be(new IncomingResponseEvent(NewEvent, NewMethodRun, T0, TEnd, Run, "CENSORED", "SOURCE_GAP"));
    }
}

/// <summary>The store's entry point routes a BACKFILL record; one without a run id is skipped before any connection opens.</summary>
public sealed class BackfillResponseStoreTests
{
    [Fact]
    public async Task event_without_run_id_skipped()
    {
        // nothing listens on port 1: opening a connection would throw, so a pass proves the database was never touched
        await using var unreachable = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1");
        var log = new StoreLog();
        var store = new ResponseResultStore(unreachable, log);
        var json = BackfillResponseJson.Make(Guid.NewGuid(), Guid.NewGuid(), 1_789_600_000_000, 1_789_600_900_000, "COMPLETE", "", "BACKFILL", "");

        (await store.ApplyAsync(json, CancellationToken.None)).Should().BeTrue("the record is handled (skipped), its offset goes on");
        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("without analysis_run_id"));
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

/// <summary>A G12Result record as the response job writes it (G12Result.toJson), trimmed to what the store reads.</summary>
internal static class BackfillResponseJson
{
    public static string Make(Guid eventId, Guid methodRunId, long t0, long tEnd, string capture, string censor, string purpose,
        string analysisRunId, string loop = "ZZ_BACKFILL_RESPONSE_LOOP", string modelState = "NONE", double deadTime = 4.0)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["loop_id"] = loop, ["path_id"] = "OP_TO_PV", ["event_id"] = eventId.ToString(),
            ["method_id"] = "G12.SYSTEM_RESPONSE", ["method_version"] = "1.0.0",
            ["evaluation_state"] = capture == "COMPLETE" ? "EVALUATED" : "CENSORED", ["eligibility"] = "ELIGIBLE",
            ["finding"] = capture == "COMPLETE" ? "RESPONSE_CHARACTERISED" : censor, ["model_state"] = modelState,
            ["subgates"] = new Dictionary<string, object?>
            {
                ["B"] = new Dictionary<string, object?>
                {
                    ["state"] = "EVALUATED",
                    ["outputs"] = new Dictionary<string, object?> { ["event_type"] = "INPUT_TEST", ["capture_state"] = capture, ["censor_reason"] = censor },
                },
            },
            ["metrics"] = new object[]
            {
                new Dictionary<string, object?> { ["quantity_id"] = "dead_time", ["value"] = deadTime, ["unit"] = "s", ["method"] = "OE_LM_DELAY_PROFILE" },
            },
            ["controller_snapshot_ref"] = "", ["method_run_id"] = methodRunId.ToString(), ["bundle_hash"] = "g12:abc",
            ["dataset_hash"] = "ds:1", ["purpose"] = purpose, ["analysis_run_id"] = analysisRunId,
            ["context_revision"] = 0, ["result_revision"] = 1,
            ["window_start_ms"] = t0, ["window_end_ms"] = tEnd, ["emitted_at_ms"] = tEnd + 1_000,
        });
}
