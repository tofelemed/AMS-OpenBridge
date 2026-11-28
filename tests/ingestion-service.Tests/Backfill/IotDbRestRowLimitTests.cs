using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2d - IoTDB 1.3.2 refuses any answer of row_limit rows or more (code 708, HTTP 200): every
/// request states a row_limit above its LIMIT, a refusal throws, and the page size defaults to 50000 (fake HTTP).</summary>
public class IotDbRestRowLimitTests
{
    private const string Template = "root.ot.{site}.{area}.{unit}.{loop}.{param}";
    private static readonly RegistryLoop Loop = new("FIC101", "uuid-1", "marun", "hdpe", "u1", "FLOW", true);
    private static readonly IotDbEndpoint Endpoint = new("http://ot-iotdb:18080", "reader", "secret");
    private const string Refused = "{\"code\":708,\"message\":\"Dataset row size exceeded the given max row size (10000)\"}";

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<JsonElement> Bodies = new();
        public Func<JsonElement, string> Reply = _ => "{\"timestamps\":[]}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
            Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(body), Encoding.UTF8, "application/json") };
        }
    }

    private static int LimitOf(JsonElement b)
    {
        var sql = b.GetProperty("sql").GetString()!;
        var i = sql.LastIndexOf("LIMIT ", StringComparison.Ordinal);
        return i < 0 ? -1 : int.Parse(sql[(i + 6)..].Split(' ')[0]);
    }

    /// <summary>A server that, like IoTDB 1.3.2, refuses a result of row_limit rows or more.</summary>
    private static string Server(JsonElement b, int available)
    {
        var limit = LimitOf(b);
        var cap = b.TryGetProperty("row_limit", out var r) ? r.GetInt32() : 10000;
        var m = System.Text.RegularExpressions.Regex.Match(b.GetProperty("sql").GetString()!, @"time (>=?) (\d+)");
        var first = !m.Success ? 1 : long.Parse(m.Groups[2].Value) + (m.Groups[1].Value == ">" ? 1 : 0);
        first = Math.Max(first, 1);                                  // rows are timestamps 1..available
        var left = (int)Math.Max(0, available - first + 1);
        var n = Math.Min(left, limit < 0 ? left : limit);
        if (n >= cap) return Refused;
        var ts = Enumerable.Range(0, n).Select(i => first + i);
        var vs = Enumerable.Repeat("1.5", n);
        return $"{{\"expressions\":[\"root.ot.marun.hdpe.u1.FIC101.PV.value\"],\"timestamps\":[{string.Join(',', ts)}],\"values\":[[{string.Join(',', vs)}]]}}";
    }

    private static OtHistorySource Source(FakeHandler h, int? pageRows = null)
    {
        var client = new IotDbRestQueryClient(new HttpClient(h), Endpoint);
        var layout = new OtIotDbLayout(Template, "ms");
        return pageRows is { } p ? new OtHistorySource(client, layout, "value", "", p) : new OtHistorySource(client, layout, "value", "");
    }

    private static async Task<int> Count(IAsyncEnumerable<OtParameterPoint> e)
    {
        var n = 0;
        await foreach (var _ in e) n++;
        return n;
    }

    [Fact]
    public async Task Every_query_carries_a_row_limit_above_its_LIMIT()
    {
        var h = new FakeHandler { Reply = b => Server(b, 25) };
        await Count(Source(h, 10).ReadAsync(Loop, 0, 1_000_000, default));
        await Source(h).FirstLastAsync(Loop, 0, 1_000_000, default);
        h.Bodies.Should().NotBeEmpty().And.OnlyContain(b => b.EnumerateObject().Any(p => p.Name == "row_limit"));
        h.Bodies.Where(b => LimitOf(b) > 0).Should().OnlyContain(b => b.GetProperty("row_limit").GetInt32() > LimitOf(b));
        h.Bodies.Where(b => LimitOf(b) == 10).Should().OnlyContain(b => b.GetProperty("row_limit").GetInt32() == 11);
    }

    [Fact]
    public async Task A_refusal_body_throws_with_its_code_and_is_not_transient()
    {
        var h = new FakeHandler { Reply = _ => Refused };
        var client = new IotDbRestQueryClient(new HttpClient(h), Endpoint);
        var ex = (await FluentActions.Awaiting(() => client.QueryAsync("SELECT x FROM root.a LIMIT 5", CancellationToken.None, null))
            .Should().ThrowAsync<IotDbException>()).Which;
        ex.Code.Should().Be(708);
        ex.Message.Should().Contain("708").And.Contain("row size");
        ex.IsTransient.Should().BeFalse();
        TransientReads.IsTransient(ex, default).Should().BeFalse();
        new IotDbException("IoTDB HTTP 503: busy").IsTransient.Should().BeTrue();
        new IotDbException("IoTDB 701: query is time out", code: 701).IsTransient.Should().BeTrue();
        await FluentActions.Awaiting(() => client.ColumnAsync("SHOW DEVICES root.**", "Device", default))
            .Should().ThrowAsync<IotDbException>();
    }

    [Fact]
    public async Task A_full_page_leads_to_the_next_page_and_a_short_page_ends_it()
    {
        var h = new FakeHandler { Reply = b => Server(b, 24) };
        var points = await Count(Source(h, 10).ReadAsync(Loop, 0, 1_000_000, default));
        var parameters = h.Bodies.Count / 3;   // per parameter: 10 + 10 + a short page of 4, then it stops
        h.Bodies.Count.Should().Be(parameters * 3);
        points.Should().Be(24 * parameters);
    }

    [Fact]
    public async Task A_page_of_exactly_the_limit_is_accepted_and_paging_continues()
    {
        // 10 rows at LIMIT 10 pass only because row_limit is 11; the next page is empty and ends the read.
        var h = new FakeHandler { Reply = b => Server(b, 10) };
        var points = await Count(Source(h, 10).ReadAsync(Loop, 0, 1_000_000, default));
        var parameters = h.Bodies.Count / 2;   // per parameter: the full page, then an empty one
        h.Bodies.Count.Should().Be(parameters * 2);
        parameters.Should().BeGreaterThan(0);
        points.Should().Be(10 * parameters);
    }

    [Fact]
    public async Task The_page_size_defaults_to_50000()
    {
        IotDbRestQueryClient.DefaultPageRows.Should().Be(50000);
        new IotDbHistoryConfig().PageRows.Should().Be(50000);
        var h = new FakeHandler { Reply = b => Server(b, 3) };
        await Count(Source(h).ReadAsync(Loop, 0, 1_000_000, default));
        LimitOf(h.Bodies[0]).Should().Be(50000);
        h.Bodies[0].GetProperty("row_limit").GetInt32().Should().Be(50001);

        var h2 = new FakeHandler { Reply = b => Server(b, 3) };
        var presence = new HistorianPresence(new IotDbRestQueryClient(new HttpClient(h2), Endpoint), "root.hdpev2.cpm");
        await presence.TimestampsAsync("FIC101", 0, 1000, default);
        LimitOf(h2.Bodies[0]).Should().Be(50000);
        h2.Bodies[0].GetProperty("row_limit").GetInt32().Should().Be(50001);
    }

    [Fact]
    public async Task Other_queries_get_a_small_explicit_row_limit_and_the_guard_refuses_a_big_one()
    {
        var h = new FakeHandler { Reply = _ => "{\"column_names\":[\"Device\"],\"values\":[[\"root.a.b\"]]}" };
        var client = new IotDbRestQueryClient(new HttpClient(h), Endpoint);
        await client.ColumnAsync("SHOW DEVICES root.**", "Device", default);
        h.Bodies[0].GetProperty("row_limit").GetInt32().Should().Be(10_001);

        h.Reply = _ => Server(h.Bodies[^1], 1);
        await client.QueryAsync("SELECT pv FROM root.a ORDER BY time DESC LIMIT 1", default);
        await client.QueryAsync("SELECT pv FROM root.a ORDER BY time DESC LIMIT 10", true, default);
        h.Bodies[1].GetProperty("row_limit").GetInt32().Should().Be(2);
        h.Bodies[2].GetProperty("row_limit").GetInt32().Should().Be(11);

        var count = 0;
        h.Bodies.Count.Should().Be(3);
        count = h.Bodies.Count;
        await FluentActions.Awaiting(() => client.QueryAsync("SELECT pv FROM root.a LIMIT 50000", CancellationToken.None, 50_002))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => client.QueryAsync("SELECT pv FROM root.a LIMIT 60000", default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => client.QueryAsync("SHOW VERSION", default))
            .Should().ThrowAsync<ArgumentException>();   // no LIMIT: it must state its own limit
        h.Bodies.Count.Should().Be(count);                // none of them was sent
    }

    [Fact]
    public async Task A_configured_page_size_above_the_cap_is_clamped()
    {
        var h = new FakeHandler { Reply = b => Server(b, 3) };
        await Count(Source(h, 200_000).ReadAsync(Loop, 0, 1_000_000, default));
        LimitOf(h.Bodies[0]).Should().Be(50_000);
    }
}
