using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-241: the OT side's PV slots for the preview: one count GROUP BY on slot boundaries per chunk, both ends
/// literal, row_limit stated (fake HTTP, no network).</summary>
public class OtHistorySourceSlotTests
{
    private const long F = 1_764_230_400_000;   // 2026-11-27T08:00Z, on the grid
    private const string PvSeries = "root.ot.marun.hdpe.u1.FIC101.PV";
    private const string PlantDev = "root.traverse.ua.cpa.U100_PowderProduction.FIC10401";
    private static readonly IotDbEndpoint Endpoint = new("http://ot-iotdb:18080", "reader", "secret");

    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<(string Sql, int? RowLimit)> Calls = new();
        public Func<string, string> Reply = _ => "{\"timestamps\":[]}";
        /// <summary>Never answers: waits until the request is cancelled.</summary>
        public bool Stall;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var sql = body.GetProperty("sql").GetString()!;
            Calls.Add((sql, body.TryGetProperty("row_limit", out var n) ? n.GetInt32() : null));
            if (Stall) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(sql), Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>A GROUP BY answer: windows from <paramref name="start"/> every 5 s, one count column per expression.</summary>
    private static string Windows(long start, string[] expressions, params int[][] counts) =>
        $"{{\"expressions\":[{string.Join(',', expressions.Select(e => $"\"{e}\""))}]," +
        $"\"timestamps\":[{string.Join(',', counts[0].Select((_, i) => start + i * 5000L))}]," +
        $"\"values\":[{string.Join(',', counts.Select(c => "[" + string.Join(',', c) + "]"))}]}}";

    private static OtHistorySource Series(Handler h) =>
        new(new IotDbRestQueryClient(new HttpClient(h), Endpoint), new OtIotDbLayout("root.ot.{site}.{area}.{unit}.{loop}.{param}"));

    private static readonly RegistryLoop Fic101 = new("FIC101", "uuid-1", "marun", "hdpe", "u1", "FLOW", true);

    [Fact]
    public async Task Series_layout_counts_PV_per_slot_on_slot_boundaries()
    {
        // The 5 s windows, then (review M-11) one count over the part of the first slot inside the range: it holds PV.
        var h = new Handler
        {
            Reply = sql => sql.EndsWith("5s)", StringComparison.Ordinal)
                ? Windows(F, new[] { $"count({PvSeries}.value)" }, new[] { 3, 0, 4, 0, 1, 0 })
                : Windows(F + 2300, new[] { $"count({PvSeries}.value)" }, new[] { 1 }),
        };

        var slots = await Series(h).PvSlotsAsync(Fic101, F + 2300, F + 29_000, 5, default);

        h.Calls.Should().Equal(
            ($"SELECT count(value) FROM {PvSeries} GROUP BY ([{F}, {F + 30_000}), 5s)", (int?)7),
            ($"SELECT count(value) FROM {PvSeries} GROUP BY ([{F + 2300}, {F + 5000}), 2700ms)", (int?)2));
        slots.Should().BeEquivalentTo(new[] { F, F + 10_000, F + 20_000 }, "the last, cut slot 25-29 s holds no PV: not checked");
    }

    [Fact]
    public async Task A_day_is_read_in_two_12_hour_statements_under_the_row_limit()
    {
        var h = new Handler();

        await Series(h).PvSlotsAsync(Fic101, F, F + 24 * 3_600_000L, 5, default);

        h.Calls.Should().Equal(
            ($"SELECT count(value) FROM {PvSeries} GROUP BY ([{F}, {F + 43_200_000}), 5s)", (int?)8641),
            ($"SELECT count(value) FROM {PvSeries} GROUP BY ([{F + 43_200_000}, {F + 86_400_000}), 5s)", (int?)8641));
    }

    [Fact]
    public async Task A_fine_grid_is_read_in_spans_of_at_most_10000_slots()
    {
        var h = new Handler();
        var end = F + 25_000_000;   // 25,000 one-second slots

        await Series(h).PvSlotsAsync(Fic101, F, end, 1, default);

        h.Calls.Select(c => c.Sql).Should().Equal(
            $"SELECT count(value) FROM {PvSeries} GROUP BY ([{F}, {F + 10_000_000}), 1s)",
            $"SELECT count(value) FROM {PvSeries} GROUP BY ([{F + 10_000_000}, {F + 20_000_000}), 1s)",
            $"SELECT count(value) FROM {PvSeries} GROUP BY ([{F + 20_000_000}, {end}), 1s)");
        h.Calls.Select(c => c.RowLimit).Should().Equal(10_001, 10_001, 5_001);
    }

    [Fact]
    public async Task A_preview_statement_that_stalls_is_cut_off_at_its_statement_timeout()
    {
        var h = new Handler { Stall = true };
        var source = Series(h).WithStatementTimeout(TimeSpan.FromMilliseconds(200));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var act = () => source.PvSlotsAsync(Fic101, F, F + 60_000, 5, default);

        (await act.Should().ThrowAsync<IotDbException>()).Which.IsStatementTimeout.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the HttpClient's own timeout (100 s) is not waited for");
    }

    [Fact]
    public async Task Device_layout_counts_every_pv_measurement_of_the_loops_device()
    {
        var h = new Handler
        {
            Reply = sql => sql.StartsWith("SHOW DEVICES")
                ? "{\"expressions\":null,\"column_names\":[\"Device\"],\"timestamps\":null,\"values\":[[\"" + PlantDev + "\"]]}"
                : Windows(F, new[] { $"count({PlantDev}.PV)" }, new[] { 0, 2 }),
        };
        var source = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(h), Endpoint),
            new OtIotDbLayout("root.traverse.ua.cpa.**.{loop}"), "", "", 10_000, new LoopIngestConfig().Resolve().ParamRoles,
            new OtDeviceDirectory(), "slots");

        var slots = await source.PvSlotsAsync(Fic101 with { LoopId = "FIC10401" }, F, F + 10_000, 5, default);

        h.Calls.Should().Contain(c => c.Sql == $"SELECT count(PV) FROM {PlantDev} GROUP BY ([{F}, {F + 10_000}), 5s)");
        slots.Should().BeEquivalentTo(new[] { F + 5000 });
    }

    [Fact]
    public async Task A_PV_series_IoTDB_has_never_seen_has_no_slots()
    {
        var h = new Handler { Reply = _ => "{\"code\":508,\"message\":\"Path [root.ot.marun.hdpe.u1.FIC101.PV] does not exist\"}" };

        (await Series(h).PvSlotsAsync(Fic101, F, F + 60_000, 5, default)).Should().BeEmpty();
    }
}
