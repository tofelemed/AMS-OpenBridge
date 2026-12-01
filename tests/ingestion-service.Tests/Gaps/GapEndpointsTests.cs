using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.4: the gap list endpoints over the fake gap and run registers (no host, no database).</summary>
public class GapEndpointsTests
{
    private const long Minute = 60_000;
    private readonly AutoBackfillRig _rig = new();

    private GapApi Api(AutoBackfillOptions? auto = null, BackfillOptions? backfill = null) => new(_rig.Gaps, _rig.Runs, _rig.Registry,
        new OtCatalog(_rig.OtSources), new LoopStates(_rig.SourceLoops), _rig.Clock, backfill ?? new BackfillOptions(),
        auto ?? new AutoBackfillOptions(), new FakeAudit());

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode!.Value;
    private static object? Value(IResult r) => ((IValueHttpResult)r).Value;
    private long Ms(TimeSpan ago) => _rig.NowMs - (long)ago.TotalMilliseconds;

    private static string Permission(IEnumerable<Endpoint> all, string method, string pathPart) =>
        all.Single(e => e is RouteEndpoint r && r.RoutePattern.RawText!.Contains(pathPart)
                        && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method))
            .Metadata.GetOrderedMetadata<IAuthorizeData>().Single().Policy!;

    [Fact]
    public async Task Retry_requires_manage_and_puts_gap_to_LOADING()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Api());
        var app = builder.Build();
        app.MapGapEndpoints();
        var all = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ToList();
        Permission(all, "POST", "/retry").Should().Be("ingestion.manage");
        Permission(all, "POST", "/dismiss").Should().Be("ingestion.manage");
        Permission(all, "GET", "/gaps").Should().Be("ingestion.view");

        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);
        var result = await Api().RetryAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(202);
        var id = (Guid)Value(result)!.GetType().GetProperty("backfillId")!.GetValue(Value(result))!;
        var row = _rig.Row(gap.GapId);
        row.State.Should().Be(GapStates.Loading);
        row.BackfillId.Should().Be(id);
        var run = _rig.Runs.Rows.Single();
        run.Trigger.Should().Be(BackfillTriggers.Manual);
        run.CreatedBy.Should().Be("alice");
        run.GapIds.Should().Equal(gap.GapId);
        run.LoopIds.Should().Equal("FIC101");
        run.DataSourceId.Should().Be(AutoBackfillRig.Ot);
        run.FromMs.Should().Be(gap.StartMs);
        run.ToMs.Should().Be(gap.EndMs);
    }

    [Theory]
    [InlineData("RECALCULATE_ALL")]
    [InlineData("FILL_GAPS")]
    public async Task Retry_run_gets_the_configured_recalculation_mode(string mode)   // CHG-228 Task 1.5c
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);

        await Api(backfill: new BackfillOptions(RecalcMode: mode)).RetryAsync(gap.GapId, "alice", default);

        _rig.Runs.Rows.Should().ContainSingle().Which.Mode.Should().Be(mode);
    }

    [Fact]
    public async Task Retry_on_open_gap_loads_up_to_10_min_before_now_and_the_gap_stays_open_from_the_loaded_end()
    {
        // Final review I1: MQTT down since 08:00; at 10:00 a person retries the open gap.
        _rig.Options = new AutoBackfillOptions();   // the shipped switches: automatic backfill off
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(2)), null);
        var result = await Api().RetryAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(202);
        var run = _rig.Runs.Rows.Single();
        (run.FromMs, run.ToMs).Should().Be((gap.StartMs, _rig.NowMs - 10 * Minute));
        run.GapIds.Should().Equal(gap.GapId);
        _rig.Row(gap.GapId).Should().BeEquivalentTo(gap, "the gap stays OPEN and run-less while its part loads");

        // The run loads 08:00-09:50; at the next check the gap still open starts at the loaded end.
        run.State = BackfillStates.Loaded;
        _rig.Clock.UtcNow += AutoBackfillRig.Check;
        await _rig.CheckAsync();
        _rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Open, StartMs = run.ToMs, EndMs = (long?)null, BackfillId = (Guid?)null,
        });

        // The link returns at 11:00, the run is recalculated: the rest is still a gap, never RECALCULATED.
        run.State = BackfillStates.Done;
        var end = _rig.NowMs + 45 * Minute;
        await _rig.Gaps.CloseAsync(_rig.Row(gap.GapId), end, default);
        _rig.Clock.UtcNow += TimeSpan.FromHours(1);
        await _rig.CheckAsync();
        _rig.Row(gap.GapId).Should().BeEquivalentTo(new
        {
            State = GapStates.Waiting, StartMs = run.ToMs, EndMs = (long?)end, BackfillId = (Guid?)null,
        }, "09:50-11:00 is loaded by a later run or a person");

        // A second Retry loads only the rest.
        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(202);
        _rig.Runs.Rows[1].Should().BeEquivalentTo(new { FromMs = run.ToMs, ToMs = end });
        _rig.Row(gap.GapId).State.Should().Be(GapStates.Loading, "a closed gap waits for its run");
    }

    [Fact]
    public async Task Retry_on_open_gap_starts_after_an_earlier_load_of_it()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(3)), null);
        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(202);
        var first = _rig.Runs.Rows.Single();
        first.State = BackfillStates.Recalculating;   // loaded; the scheduler has not moved the row yet
        _rig.Clock.UtcNow += TimeSpan.FromHours(1);

        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(202);

        _rig.Runs.Rows[1].Should().BeEquivalentTo(new { FromMs = first.ToMs, ToMs = _rig.NowMs - 10 * Minute });
    }

    [Fact]
    public async Task Retry_on_source_wide_gap_loads_the_loops_of_its_source()
    {
        _rig.SourceLoops[AutoBackfillRig.Live] = new List<string> { "FIC101", "FIC103" };
        var gap = _rig.Add(null, Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.NotOnOt);

        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(202);

        _rig.Runs.Rows.Single().LoopIds.Should().Equal("FIC101", "FIC103");
    }

    [Fact]
    public async Task Retry_returns_409_when_a_run_is_active()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);
        Status(await Api().RetryAsync(_rig.Add("FIC102", Ms(TimeSpan.FromHours(3)), Ms(TimeSpan.FromHours(2))).GapId,
            "bob", default)).Should().Be(202);

        var result = await Api().RetryAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(409);
        _rig.Runs.Rows.Should().HaveCount(1);
        _rig.Row(gap.GapId).State.Should().Be(GapStates.Waiting);
    }

    [Fact]
    public async Task Retry_of_a_gap_being_loaded_returns_409_and_starts_no_run()
    {
        // CHG-251 review I-1: the gap stays LOADING until the scheduler's next check after its run ended; a second Retry
        // in that time must not start a duplicate run over the same range.
        var loading = Guid.NewGuid();
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Loading, loading);

        var result = await Api().RetryAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(409);
        Value(result)!.GetType().GetProperty("error")!.GetValue(Value(result)).Should().Be("This gap is being loaded");
        _rig.Runs.Rows.Should().BeEmpty();
        _rig.Row(gap.GapId).Should().BeEquivalentTo(new { State = GapStates.Loading, BackfillId = (Guid?)loading });
    }

    [Theory]
    [InlineData(GapStates.Recalculated)]
    [InlineData(GapStates.Dismissed)]
    public async Task Retry_on_recalculated_gap_returns_400(string state)
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), state);

        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(400);

        _rig.Runs.Rows.Should().BeEmpty();
        _rig.Row(gap.GapId).State.Should().Be(state);
    }

    [Fact]
    public async Task Retry_overrides_the_automatic_age_limit_but_not_the_span_and_age_limits_of_a_run()
    {
        // 100 h old: past the automatic 72 h, TOO_OLD, yet a person may load it.
        var old = _rig.Add("FIC101", Ms(TimeSpan.FromHours(101)), Ms(TimeSpan.FromHours(100)), GapStates.TooOld);
        Status(await Api().RetryAsync(old.GapId, "alice", default)).Should().Be(202);
        _rig.Runs.Rows.Single().State = BackfillStates.Done;

        var tooLong = _rig.Add("FIC102", Ms(TimeSpan.FromDays(9)), Ms(TimeSpan.FromDays(1)), GapStates.Waiting);
        var longResult = await Api().RetryAsync(tooLong.GapId, "alice", default);
        Status(longResult).Should().Be(400);
        Value(longResult)!.ToString().Should().Contain("7 days");

        var beyondAge = _rig.Add("FIC103", Ms(TimeSpan.FromDays(95)), Ms(TimeSpan.FromDays(94)), GapStates.TooOld);
        var ageResult = await Api().RetryAsync(beyondAge.GapId, "alice", default);
        Status(ageResult).Should().Be(400);
        Value(ageResult)!.ToString().Should().Contain("90 days");
        _rig.Runs.Rows.Should().HaveCount(1);
    }

    [Fact]
    public async Task Retry_without_a_single_plant_history_source_returns_400()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)));
        _rig.OtSources.Clear();
        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(400);

        _rig.OtSources.AddRange(new[] { AutoBackfillRig.Ot, Guid.NewGuid() });
        Status(await Api().RetryAsync(gap.GapId, "alice", default)).Should().Be(400);
        Status(await Api(new AutoBackfillOptions(OtSourceId: AutoBackfillRig.Ot)).RetryAsync(gap.GapId, "alice", default))
            .Should().Be(202);
    }

    [Fact]
    public async Task Retry_and_Dismiss_return_404_for_an_unknown_gap()
    {
        Status(await Api().RetryAsync(Guid.NewGuid(), "alice", default)).Should().Be(404);
        Status(await Api().DismissAsync(Guid.NewGuid(), "alice", default)).Should().Be(404);
    }

    [Fact]
    public async Task Dismiss_sets_DISMISSED()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);

        Status(await Api().DismissAsync(gap.GapId, "alice", default)).Should().Be(204);

        _rig.Row(gap.GapId).State.Should().Be(GapStates.Dismissed);
        _rig.Row(gap.GapId).Reason.Should().Be("dismissed by alice");
    }

    [Fact]
    public async Task Dismiss_of_an_already_ended_gap_is_a_204_no_op()
    {
        var done = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Recalculated);
        var dismissed = _rig.Add("FIC102", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Dismissed);
        await _rig.Gaps.SetStateAsync(dismissed.GapId, GapStates.Dismissed, "dismissed by bob", null, default);

        Status(await Api().DismissAsync(done.GapId, "alice", default)).Should().Be(204);
        Status(await Api().DismissAsync(dismissed.GapId, "alice", default)).Should().Be(204);

        _rig.Row(done.GapId).State.Should().Be(GapStates.Recalculated);
        _rig.Row(dismissed.GapId).Reason.Should().Be("dismissed by bob");
    }

    [Fact]
    public async Task List_filters_by_state_and_from()
    {
        var oldClosed = _rig.Add("FIC101", Ms(TimeSpan.FromHours(30)), Ms(TimeSpan.FromHours(29)), GapStates.Recalculated);
        var waiting = _rig.Add("FIC102", Ms(TimeSpan.FromHours(10)), Ms(TimeSpan.FromHours(9)), GapStates.Waiting);
        var open = _rig.Add(null, Ms(TimeSpan.FromHours(2)), null);
        var loading = _rig.Add("FIC103", Ms(TimeSpan.FromHours(6)), Ms(TimeSpan.FromHours(5)), GapStates.Loading,
            Guid.NewGuid());

        var all = Rows(await Api().ListAsync(null, null, default));
        all.Select(g => g.GapId).Should().Equal(open.GapId, loading.GapId, waiting.GapId, oldClosed.GapId)
            .And.Subject.Should().NotBeEmpty("newest first");

        Rows(await Api().ListAsync("waiting,LOADING", null, default)).Select(g => g.GapId)
            .Should().Equal(loading.GapId, waiting.GapId);
        var from = DateTimeOffset.FromUnixTimeMilliseconds(Ms(TimeSpan.FromHours(12))).ToString("o");
        Rows(await Api().ListAsync(null, from, default)).Select(g => g.GapId)
            .Should().Equal(open.GapId, loading.GapId, waiting.GapId);
        Rows(await Api().ListAsync("OPEN", from, default)).Select(g => g.GapId).Should().Equal(open.GapId);
        Status(await Api().ListAsync("nonsense", null, default)).Should().Be(400);
        Status(await Api().ListAsync(null, "not a time", default)).Should().Be(400);
    }

    [Fact]
    public async Task Dismiss_does_not_overwrite_a_state_that_changed_after_it_was_read()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);
        _rig.Gaps.AfterGet = id => _rig.Gaps.SetStateAsync(id, GapStates.Recalculated, null, null, default).Wait();

        var result = await Api().DismissAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(409);
        Value(result)!.ToString().Should().Contain("changed");
        _rig.Row(gap.GapId).State.Should().Be(GapStates.Recalculated);
    }

    [Fact]
    public async Task Retry_cancels_its_run_and_returns_409_when_the_gap_changed_meanwhile()
    {
        var gap = _rig.Add("FIC101", Ms(TimeSpan.FromHours(5)), Ms(TimeSpan.FromHours(4)), GapStates.Waiting);
        _rig.Gaps.AfterGet = id => _rig.Gaps.SetStateAsync(id, GapStates.Dismissed, "dismissed by bob", null, default).Wait();

        var result = await Api().RetryAsync(gap.GapId, "alice", default);

        Status(result).Should().Be(409);
        Value(result)!.ToString().Should().Contain("changed");
        _rig.Row(gap.GapId).State.Should().Be(GapStates.Dismissed);
        _rig.Row(gap.GapId).BackfillId.Should().BeNull();
        _rig.Runs.Rows.Single().State.Should().Be(BackfillStates.Cancelled, "no run stays unlinked");
    }

    [Fact]
    public async Task An_unknown_state_filter_returns_400_naming_the_field()
    {
        var result = await Api().ListAsync("OPEN,bogus", null, default);

        Status(result).Should().Be(400);
        Value(result)!.ToString().Should().Contain("BOGUS").And.Contain("state");
    }

    [Fact]
    public async Task List_gives_the_contract_json_with_null_loop_for_a_whole_source_gap()
    {
        var id = Guid.NewGuid();
        var gap = _rig.Add(null, Ms(TimeSpan.FromHours(2)), null, GapStates.Loading, id);

        var dto = Rows(await Api().ListAsync(null, null, default)).Single();
        dto.LoopId.Should().BeNull();
        dto.EndUtc.Should().BeNull();
        dto.BackfillId.Should().Be(id);
        dto.StartUtc.Should().Be(BackfillTime.Iso(gap.StartMs));
        var json = System.Text.Json.JsonSerializer.Serialize(dto, new System.Text.Json.JsonSerializerOptions(
            System.Text.Json.JsonSerializerDefaults.Web));
        json.Should().Contain("\"gapId\"").And.Contain("\"startUtc\"").And.Contain("\"endUtc\":null")
            .And.Contain("\"origin\":\"LIVE\"").And.Contain("\"backfillId\"");
    }

    [Fact]
    public async Task List_is_capped_at_500_rows()
    {
        for (var i = 0; i < 510; i++) _rig.Add("FIC101", 1_000_000 + i, 2_000_000 + i);
        Rows(await Api().ListAsync(null, null, default)).Should().HaveCount(500);
    }

    private static List<GapDto> Rows(IResult r) => ((IEnumerable<GapDto>)Value(r)!).ToList();

    private sealed class OtCatalog(List<Guid> ids) : IOtSourceCatalog
    {
        public Task<IReadOnlyList<Guid>> ActiveOtSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(ids.ToList());
    }

    private sealed class LoopStates(Dictionary<Guid, List<string>> bySource) : ISourceLoopCatalog
    {
        public Task<IReadOnlySet<string>> LoopIdsAsync(Guid liveSourceId, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(
                bySource.TryGetValue(liveSourceId, out var ids) ? ids : new List<string>(), StringComparer.OrdinalIgnoreCase));
    }
}
