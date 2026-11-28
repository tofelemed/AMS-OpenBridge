using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5 - our historian, read through a second IotDbRestQueryClient (fake HTTP, no network).</summary>
public class HistorianPresenceTests
{
    private const long From = 1_764_230_400_000; // 2026-11-27T08:00Z

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<string> Sqls = new();
        public readonly List<string> Urls = new();
        public string? Auth;
        public Func<string, string> Reply = _ => "{\"timestamps\":[]}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            Auth = request.Headers.Authorization?.ToString();
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            Sqls.Add(sql);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Reply(sql), Encoding.UTF8, "application/json"),
            };
        }
    }

    private static HistorianPresence Presence(FakeHandler h, string? prefix = "root.hdpev2.cpm") =>
        HistorianPresence.FromConfig(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IotDb:RestUrl"] = "http://our-iotdb:8181",
            ["IotDb:Username"] = "writer",
            ["IotDb:Password"] = "pw",
            ["IotDb:LoopRootPrefix"] = prefix,
        }).Build(), new HttpClient(h));

    private static string Rows(string column, long[] ts, long[] values) =>
        $"{{\"expressions\":[\"{column}\"],\"timestamps\":[{string.Join(',', ts)}],\"values\":[[{string.Join(',', values)}]]}}";

    [Theory]
    [InlineData("FIC10401", "FIC10401")]
    [InlineData("PIC30611", "PIC30611")]
    [InlineData("FIC-10409", "FIC_10409")]
    [InlineData("101FIC", "_101FIC")]
    [InlineData("", "unknown")]
    [InlineData("   ", "unknown")]
    public void SafeNode_matches_the_historian_writer(string loopId, string node) =>
        HistorianPresence.SafeNode(loopId).Should().Be(node);

    [Fact]
    public void Device_is_the_writers_prefix_plus_the_safe_node_name()
    {
        Presence(new FakeHandler()).DeviceOf("FIC-10409").Should().Be("root.hdpev2.cpm.FIC_10409");
        Presence(new FakeHandler(), "root.plant.cpm.").DeviceOf("101FIC").Should().Be("root.plant.cpm._101FIC");
        Presence(new FakeHandler(), null).DeviceOf("FIC10401").Should().Be("root.site1.cpm.FIC10401");
    }

    [Fact]
    public void A_prefix_that_is_not_an_iotdb_path_is_refused() =>
        FluentActions.Invoking(() => Presence(new FakeHandler(), "root.x; DELETE")).Should().Throw<ArgumentException>();

    [Fact]
    public async Task CountPerHour_counts_pv_in_hour_buckets_from_the_range_start()
    {
        var h = new FakeHandler
        {
            Reply = _ => Rows("count(root.hdpev2.cpm.FIC101.pv)", new[] { From, From + 3_600_000 }, new long[] { 700, 12 }),
        };

        var counts = await Presence(h).CountPerHourAsync("FIC101", From, From + 7_200_000, default);

        h.Sqls.Single().Should().Be(
            $"SELECT count(pv) FROM root.hdpev2.cpm.FIC101 GROUP BY ([{From}, {From + 7_200_000}), 1h)");
        counts.Should().BeEquivalentTo(new Dictionary<long, int> { [From] = 700, [From + 3_600_000] = 12 });
        h.Urls.Single().Should().Be("http://our-iotdb:8181/rest/v2/query");
        h.Auth.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("writer:pw")));
    }

    [Fact]
    public async Task Timestamps_pages_by_time_and_returns_the_pv_stamps_in_range()
    {
        var h = new FakeHandler();
        h.Reply = sql => sql.Contains($"time >= {From}")
            ? Rows("root.hdpev2.cpm.FIC101.pv", new[] { From + 1000, From + 6000 }, new long[] { 1, 2 })
            : Rows("root.hdpev2.cpm.FIC101.pv", new[] { From + 11000 }, new long[] { 3 });

        var ts = await new HistorianPresence(new IotDbRestQueryClient(new HttpClient(h),
            new IotDbEndpoint("http://our-iotdb:8181", "u", "p")), "root.hdpev2.cpm", pageRows: 2)
            .TimestampsAsync("FIC101", From, From + 3_600_000, default);

        ts.Should().BeEquivalentTo(new[] { From + 1000, From + 6000, From + 11000 });
        h.Sqls.Should().Equal(
            $"SELECT pv FROM root.hdpev2.cpm.FIC101 WHERE time >= {From} AND time < {From + 3_600_000} ORDER BY time ASC LIMIT 2",
            $"SELECT pv FROM root.hdpev2.cpm.FIC101 WHERE time > {From + 6000} AND time < {From + 3_600_000} ORDER BY time ASC LIMIT 2");
    }

    [Fact]
    public async Task A_loop_our_historian_has_never_seen_holds_nothing()
    {
        var h = new FakeHandler { Reply = _ => "{\"code\":508,\"message\":\"Path [root.hdpev2.cpm.NEW1.pv] does not exist\"}" };

        (await Presence(h).TimestampsAsync("NEW1", From, From + 3_600_000, default)).Should().BeEmpty();
        (await Presence(h).CountPerHourAsync("NEW1", From, From + 3_600_000, default)).Should().BeEmpty();
        (await Presence(h).LastRowBeforeAsync("NEW1", From, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Last_row_before_maps_our_measurements_to_seed_parameters()
    {
        // CHG-228 Task 1.7: late-run seeds. VP absent (null) is left out; quality rides on every point.
        const string d = "root.hdpev2.cpm.FIC101";
        var h = new FakeHandler
        {
            Reply = _ => $"{{\"expressions\":[\"{d}.pv\",\"{d}.sp\",\"{d}.op\",\"{d}.vp\",\"{d}.mode\",\"{d}.quality\"]," +
                         $"\"timestamps\":[{From - 4000}],\"values\":[[40.5],[42],[30.25],[null],[\"AUT\"],[\"UNCERTAIN\"]]}}",
        };

        var seeds = await Presence(h).LastRowBeforeAsync("FIC101", From, default);

        h.Sqls.Single().Should().MatchRegex(  // 1.2d: a seed read has a lower bound (the lookback floor), never open
            $"^SELECT pv, sp, op, vp, mode, quality FROM {System.Text.RegularExpressions.Regex.Escape(d)} WHERE time >= -?[0-9]+ AND time < {From} ORDER BY time DESC LIMIT 1$");
        seeds.Should().BeEquivalentTo(new[]
        {
            new OtParameterPoint("PV", From - 4000, 40.5, "40.5", "UNCERTAIN"),
            new OtParameterPoint("SP", From - 4000, 42, "42", "UNCERTAIN"),
            new OtParameterPoint("OP", From - 4000, 30.25, "30.25", "UNCERTAIN"),
            new OtParameterPoint("MODE", From - 4000, null, "AUT", "UNCERTAIN"),
        }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Last_row_before_is_empty_when_nothing_is_older()
    {
        var h = new FakeHandler();   // {"timestamps":[]}

        (await Presence(h).LastRowBeforeAsync("FIC101", From, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_outage_of_our_historian_is_not_mistaken_for_no_data()
    {
        var h = new FakeHandler { Reply = _ => "{\"code\":500,\"message\":\"internal error\"}" };

        await FluentActions.Awaiting(() => Presence(h).TimestampsAsync("FIC101", From, From + 1000, default))
            .Should().ThrowAsync<IotDbException>();
    }
}
