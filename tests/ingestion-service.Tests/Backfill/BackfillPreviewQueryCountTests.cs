using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241 / CHG-245 (rca-F F1-F2): what a Check costs on both IoTDBs, with the real readers over SQL-recording
/// fake endpoints. Per loop: the OT hourly count, two first/last LIMIT 1 reads, and per 12 h span one per-slot count on each
/// IoTDB; never raw rows, never seeds. A stalled loop is listed as "Not checked in time" and the answer is still 200.</summary>
public class BackfillPreviewQueryCountTests
{
    private const string PlantTemplate = "root.traverse.ua.cpa.**.{loop}";
    private const string Dev = "root.traverse.ua.cpa.U100_PowderProduction.FIC10401";
    private static readonly DateTimeOffset From = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);   // in the past for the time guard

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<string> Sqls = new();
        public Func<string, string> Reply = _ => "{\"timestamps\":[]}";
        /// <summary>Statements containing this text never answer (they wait until cancelled).</summary>
        public string? StallOn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            lock (Sqls) Sqls.Add(sql);
            if (StallOn is { } s && sql.Contains(s, StringComparison.Ordinal)) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(sql), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Sources(IOtHistorySource history, OtIotDbLayout layout) : IBackfillSourceFactory
    {
        public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct) =>
            Task.FromResult<BackfillSource?>(new BackfillSource(Bf.SourceId, history, layout, new LoopIngestConfig().Resolve()));
    }

    private static readonly IotDbEndpoint Endpoint = new("http://ot-iotdb:18080", "reader", "x");

    private static (BackfillApi Api, Recorder Ot, Recorder Ours) PlantRig(BackfillOptions? options = null)
    {
        var ot = new Recorder
        {
            Reply = sql => sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal)
                ? "{\"column_names\":[\"Device\"],\"values\":[[\"" + Dev + "\"]]}" : "{\"timestamps\":[]}",
        };
        var ours = new Recorder();
        var layout = new OtIotDbLayout(PlantTemplate, "ms");
        var history = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(ot), Endpoint), layout, "", "", 10_000,
            new LoopIngestConfig().Resolve().ParamRoles, new OtDeviceDirectory(), "count-test");
        var presence = HistorianPresence.FromConfig(new ConfigurationBuilder().Build(), new HttpClient(ours));
        var registry = new FakeRegistry();
        registry.Loops.Add(new RegistryLoop("FIC10401", "uuid", "marun", "hdpe", "u1", "FLOW", true));
        var o = options ?? new BackfillOptions();
        return (new BackfillApi(new FakeRunStore(), new Sources(history, layout), registry, new BackfillPreviewer(presence, o),
            new FakeRunClock(), o, new FakeAudit()), ot, ours);
    }

    private static BackfillRequest Hours(int hours, params string[] loops) =>
        new(Bf.SourceId, loops.Length == 0 ? new[] { "FIC10401" } : loops, From, From.AddHours(hours));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(24, 2)]
    [InlineData(168, 14)]
    public async Task One_loop_preview_costs_4_statements_plus_2_per_12_hours(int hours, int spans)
    {
        var (api, ot, ours) = PlantRig();

        var r = await api.PreviewAsync(Hours(hours), default);

        ((IStatusCodeHttpResult)r).StatusCode.Should().Be(200);
        ot.Sqls.Should().HaveCount(4 + spans, "SHOW DEVICES, the hourly count, first and last, one per-slot count per 12 h");
        ours.Sqls.Should().HaveCount(spans, "one per-slot count per 12 h, never a statement per hour");
    }

    [Fact]
    public async Task Preview_never_reads_raw_OT_points_or_seeds()
    {
        var (api, ot, ours) = PlantRig();

        await api.PreviewAsync(Hours(24), default);

        ot.Sqls.Should().NotContain(s => s.Contains("LIMIT 10") || s.Contains("SHOW TIMESERIES"), "no seed lookups");
        ot.Sqls.Where(s => s.StartsWith("SELECT", StringComparison.Ordinal))
            .Should().OnlyContain(s => s.Contains("GROUP BY") || s.EndsWith(" LIMIT 1"), "aggregates, or one boundary row");
        ours.Sqls.Should().OnlyContain(s => s.StartsWith("SELECT count(pv) FROM ") && s.Contains("GROUP BY ([") && s.EndsWith("), 5s)"));
        var lowerBounds = ot.Sqls.Concat(ours.Sqls)
            .SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s, @"(?:time >= |GROUP BY \(\[)(\d+)").Select(m => long.Parse(m.Groups[1].Value)))
            .ToList();
        lowerBounds.Should().NotBeEmpty().And.OnlyContain(t => t >= From.ToUnixTimeMilliseconds(), "nothing reaches back before the range");
    }

    [Fact]
    public async Task A_loop_not_finished_within_the_budget_is_listed_as_not_checked_and_the_answer_is_200()
    {
        var (api, ot, _) = PlantRig(new BackfillOptions(PreviewBudgetSeconds: 1));
        ot.StallOn = "GROUP BY ([";   // the loop's hourly count never answers
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var r = await api.PreviewAsync(Hours(24), default);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        ((IStatusCodeHttpResult)r).StatusCode.Should().Be(200);
        var p = (BackfillPreviewResult)((IValueHttpResult)r).Value!;
        p.Loops.Should().BeEmpty();
        p.Skipped.Should().Equal(new SkippedLoop("FIC10401", BackfillPreviewer.NotCheckedInTime));
    }

    [Fact]
    public async Task Finished_loops_are_kept_when_another_loop_runs_out_of_time()
    {
        var registry = new FakeRegistry();
        foreach (var id in new[] { "FIC001", "FIC002", "FIC003" }) registry.Loops.Add(Bf.Loop(id));
        var ot = new Recorder { StallOn = ".FIC003." };   // series layout: root.ot.marun.hdpe.u1.FIC003.PV
        var layout = new OtIotDbLayout(Bf.Template);
        var history = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(ot), Endpoint), layout);
        var options = new BackfillOptions(PreviewStatementSeconds: 1);   // the statement timeout, not the budget, cuts it off
        var api = new BackfillApi(new FakeRunStore(), new Sources(history, layout), registry,
            new BackfillPreviewer(new FakeHistorian(), options), new FakeRunClock(), options, new FakeAudit());

        var r = await api.PreviewAsync(Hours(1, "FIC001", "FIC002", "FIC003"), default);

        ((IStatusCodeHttpResult)r).StatusCode.Should().Be(200);
        var p = (BackfillPreviewResult)((IValueHttpResult)r).Value!;
        p.Loops.Select(l => l.LoopId).Should().Equal("FIC001", "FIC002");
        p.Skipped.Should().Equal(new SkippedLoop("FIC003", BackfillPreviewer.NotCheckedInTime));
    }

    [Fact]
    public void Preview_limits_come_from_configuration_with_40_and_10_seconds_by_default()
    {
        new BackfillOptions().Should().Match<BackfillOptions>(o => o.PreviewBudgetSeconds == 40 && o.PreviewStatementSeconds == 10);
        var c = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backfill:PreviewBudgetSeconds"] = "30", ["Backfill:PreviewStatementSeconds"] = "5",
        }).Build();
        BackfillOptions.From(c).Should().Match<BackfillOptions>(o => o.PreviewBudgetSeconds == 30 && o.PreviewStatementSeconds == 5);
        HistorianPresence.ClientTimeout.Should().Be(TimeSpan.FromSeconds(30));
    }
}
