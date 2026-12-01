using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>v2.10.2 cross-lane review follow-ups: M-3 plain text on a time-out, M-4 the DONE note is added to an earlier
/// note, M-7 the run list names its data source, M-8 All loops on a source without active loops.</summary>
public class BackfillReviewFollowUpTests
{
    private const string Dev = "root.traverse.ua.cpa.U100_PowderProduction.FIC10401";

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode!.Value;
    private static string Body(IResult r) => JsonSerializer.Serialize(((IValueHttpResult)r).Value);

    /// <summary>SHOW DEVICES answers only after 3 s; everything else at once.</summary>
    private sealed class SlowListing : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            var show = sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal);
            if (show) await Task.Delay(3000, ct);
            var json = show ? "{\"column_names\":[\"Device\"],\"values\":[[\"" + Dev + "\"]]}" : "{\"timestamps\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Sources(IOtHistorySource history, OtIotDbLayout layout) : IBackfillSourceFactory
    {
        public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct) =>
            Task.FromResult<BackfillSource?>(new BackfillSource(Bf.SourceId, history, layout, new LoopIngestConfig().Resolve()));
    }

    [Fact]
    public async Task M3_a_device_lookup_that_runs_out_of_time_reads_as_plain_text()
    {
        var layout = new OtIotDbLayout("root.traverse.ua.cpa.**.{loop}");
        var history = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(new SlowListing()),
                new IotDbEndpoint("http://ot-m3:18080", "r", "x")), layout, "", "", 10_000,
            new LoopIngestConfig().Resolve().ParamRoles, new OtDeviceDirectory(), "m3");
        var registry = new FakeRegistry();
        registry.Loops.Add(new RegistryLoop("FIC10401", "uuid", "marun", "hdpe", "u1", "FLOW", true));
        var options = new BackfillOptions(PreviewStatementSeconds: 1);
        var api = new BackfillApi(new FakeRunStore(), new Sources(history, layout), registry,
            new BackfillPreviewer(new FakeHistorian(), options), new FakeRunClock(), options, new FakeAudit());

        var r = await api.PreviewAsync(new BackfillRequest(Bf.SourceId, new[] { "FIC10401" },
            new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero)), default);

        Status(r).Should().Be(502);
        Body(r).Should().Contain(BackfillApi.NoAnswerInTime).And.NotContain("IoTDB").And.NotContain("statement");
    }

    [Fact]
    public void M3_a_statement_time_out_names_no_backend()
    {
        var ex = IotDbRestQueryClient.StatementTimedOut(TimeSpan.FromSeconds(10), new TaskCanceledException());

        ex.IsStatementTimeout.Should().BeTrue();
        ex.Message.Should().Be("The history did not answer within 10 s");
    }

    [Fact]
    public async Task M4_the_DONE_note_is_added_to_the_earlier_note_never_put_in_its_place()
    {
        var store = new FakeRunStore();
        var row = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), LoopIds = new[] { "FIC101", "FIC102" }, FromMs = Bf.FromMs, ToMs = Bf.FromMs + Bf.Hour,
            State = BackfillStates.Loaded, Trigger = BackfillTriggers.Manual, CreatedAt = Bf.Now.UtcDateTime,
            Error = "Skipped during the load: FIC102 (Not found on the OT side)",
        };
        store.Rows.Add(row);
        var handler = new BackfillRunEventHandler(store, NullLogger<BackfillRunEventHandler>.Instance);

        await handler.HandleAsync($"{{\"backfill_id\":\"{row.BackfillId}\",\"state\":\"DONE\",\"loop_ids\":[\"FIC101\"]," +
            $"\"from_ms\":{Bf.FromMs},\"to_ms\":{Bf.FromMs + Bf.Hour},\"mode\":\"RECALCULATE_ALL\",\"published\":10," +
            "\"origin\":\"cplm-api\",\"at\":\"2026-11-27T10:00:00.000Z\",\"results_updated\":0,\"days_updated\":0," +
            "\"error\":\"results kept\"}", CancellationToken.None);

        row.State.Should().Be(BackfillStates.Done);
        row.Error.Should().Be("Skipped during the load: FIC102 (Not found on the OT side); results kept");
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("earlier", null, "earlier")]
    [InlineData("earlier", "", "earlier")]
    [InlineData(null, "done", "done")]
    [InlineData("", "done", "done")]
    [InlineData("earlier", "done", "earlier; done")]
    public void M4_notes_join_as_the_store_does(string? earlier, string? note, string? joined) =>
        BackfillRunNotes.Join(earlier, note).Should().Be(joined);

    [Fact]
    public async Task M7_each_run_list_item_names_its_data_source_and_its_gaps()
    {
        var store = new FakeRunStore();
        var gap = Guid.NewGuid();
        await store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, Bf.FromMs, Bf.FromMs + Bf.Hour,
            BackfillTriggers.Manual, "alice"), default);                                       // the panel's own run
        store.Rows[0].State = BackfillStates.Done;
        await store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC102" }, Bf.FromMs, Bf.FromMs + Bf.Hour,
            BackfillTriggers.Manual, "bob", new[] { gap }), default);                         // a gap-list Retry, MANUAL too
        var api = new BackfillApi(store, new FakeSources(), new FakeRegistry(), new BackfillPreviewer(new FakeHistorian()),
            new FakeRunClock(), Bf.Options, new FakeAudit());

        var list = JsonDocument.Parse(JsonSerializer.Serialize(((IValueHttpResult)await api.ListAsync(default)).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;   // the API's camelCase

        list.EnumerateArray().Should().OnlyContain(i => i.GetProperty("dataSourceId").GetGuid() == Bf.SourceId);
        var retry = list.EnumerateArray().Single(i => i.GetProperty("createdBy").GetString() == "bob");
        retry.GetProperty("gapIds").EnumerateArray().Select(g => g.GetGuid()).Should().Equal(gap);
        list.EnumerateArray().Single(i => i.GetProperty("createdBy").GetString() == "alice")
            .GetProperty("gapIds").ValueKind.Should().Be(JsonValueKind.Null, "a panel run carries no gaps");
    }

    [Fact]
    public async Task M8_all_loops_on_a_source_without_active_loops_is_400_in_plain_text()
    {
        var registry = new FakeRegistry();
        registry.Loops.Add(Bf.Loop("FIC102", active: false));
        var store = new FakeRunStore();
        var api = new BackfillApi(store, new FakeSources(), registry, new BackfillPreviewer(new FakeHistorian()),
            new FakeRunClock(), Bf.Options, new FakeAudit());
        var all = new BackfillRequest(Bf.SourceId, null, Bf.From, Bf.From.AddHours(1), AllLoops: true);

        var preview = await api.PreviewAsync(all, default);
        var start = await api.StartAsync(all, "alice", default);

        Status(preview).Should().Be(400);
        Body(preview).Should().Contain("This source has no active loops").And.Contain("loopIds");
        Status(start).Should().Be(400);
        store.Rows.Should().BeEmpty();
    }
}
