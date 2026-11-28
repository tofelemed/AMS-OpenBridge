using System.Net;
using System.Text;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 1.2d round 3 - a time range outside [now - 400 d, now + 1 d], or open at one end, is refused before it is sent.</summary>
public class IotDbTimeGuardTests
{
    private sealed class Fixed : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    }

    private static readonly long Now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private const string Dev = "root.hdpev2.cpm.FIC10405";

    private sealed class Counting : HttpMessageHandler
    {
        public int Sent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"timestamps\":[]}", Encoding.UTF8, "application/json") });
        }
    }

    private static (IotDbRestQueryClient, Counting) Client(string precision = "ms")
    {
        var h = new Counting();
        return (new IotDbRestQueryClient(new HttpClient(h), new IotDbEndpoint("http://x", "u", "p"),
            new IotDbTimeGuard(new Fixed(), 400, precision)), h);
    }

    [Theory]
    [InlineData("0", "1000")]                                   // epoch start
    [InlineData("0", "4611686018427387903")]                    // the query that ran the lab DataNode out of heap
    [InlineData("-9223372036854775808", "9223372036854775807")] // long.MinValue .. MaxValue
    [InlineData("1763000000000", "253402300799000")]            // year 9999 upper bound
    public async Task Absurd_bounds_throw_and_nothing_is_sent(string lo, string hi)
    {
        var (c, h) = Client();
        await FluentActions.Awaiting(() => c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {lo} AND time < {hi} ORDER BY time ASC LIMIT 100", default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => c.QueryAsync($"SELECT count(pv) FROM {Dev} GROUP BY ([{lo}, {hi}), 1h)", default, 100))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        h.Sent.Should().Be(0);
    }

    [Fact]
    public async Task An_open_range_throws_and_a_real_one_passes()
    {
        var (c, h) = Client();
        await FluentActions.Awaiting(() => c.QueryAsync($"SELECT pv FROM {Dev} WHERE time < {Now} ORDER BY time DESC LIMIT 1", default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {Now - 401L * 86_400_000} AND time < {Now} LIMIT 10", default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();   // 401 days back
        h.Sent.Should().Be(0);
        await c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {Now - 30L * 86_400_000} AND time < {Now} LIMIT 10", default);
        await c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {c.LookbackFloorRaw} AND time < {Now} ORDER BY time DESC LIMIT 1", default);
        h.Sent.Should().Be(2);   // and SHOW has no time condition at all
        await c.ColumnAsync("SHOW DEVICES root.**", "Device", default);
        h.Sent.Should().Be(3);
    }

    [Fact]
    public async Task Bounds_are_judged_in_the_servers_unit_and_the_default_is_400_days()
    {
        IotDbTimeGuard.StandardLookbackDays.Should().Be(400);
        var (c, h) = Client("ns");
        await c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {(Now - 1000) * 1_000_000} AND time < {Now * 1_000_000} LIMIT 10", default);
        await FluentActions.Awaiting(() => c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= 0 AND time < {Now * 1_000_000} LIMIT 10", default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        h.Sent.Should().Be(1);
    }

    [Fact]
    public async Task Seed_reads_carry_a_lower_bound_inside_the_window()
    {
        var h = new Counting();
        var sqls = new List<string>();
        var spy = new SpyHandler(sqls);
        var client = new IotDbRestQueryClient(new HttpClient(spy), new IotDbEndpoint("http://x", "u", "p"), new IotDbTimeGuard(new Fixed(), 400));
        var presence = new HistorianPresence(client, "root.hdpev2.cpm");
        await presence.LastRowBeforeAsync("FIC10405", Now, default);
        sqls.Should().ContainSingle().Which.Should().Contain($"time >= {Now - 400L * 86_400_000} AND time < {Now}");
        h.Sent.Should().Be(0);
    }

    // <T> = tab, <N> = newline in the statements below.
    private static string Ws(string s) => s.Replace("<T>", "\t").Replace("<N>", "\n");
    private static string Ok(string pred) => Ws($"SELECT pv FROM {Dev} WHERE {pred} LIMIT 10");

    [Theory]
    [InlineData("time<T>>=<T>0<T>AND<T>time<T><<T>1000")]                                // tabs (the guard must still see them)
    [InlineData("time>=0<N>AND<N>time<1000")]                                            // newlines, no spaces
    [InlineData("TIME  >=  0   AND   time   <   9223372036854775807")]                  // upper case, runs of spaces
    [InlineData("time BETWEEN 0 AND 1000")]
    [InlineData("time<N>between<T>0<T>and<T>4611686018427387903")]
    [InlineData("time = 0")]
    [InlineData("time >= now() - 1d AND time < now()")]                                  // now(): cannot be bounded
    [InlineData("time >= 1764230400000 AND time < 1764230400000 + 3600000")]            // an expression
    [InlineData("time IN (1, 2, 3)")]
    [InlineData("time >= 1764230400000 AND time != 5")]
    [InlineData("time >= 1764230400000")]                                                // open at one end
    public async Task Whitespace_variants_between_now_and_unparseable_forms_all_throw_unsent(string pred)
    {
        var (c, h) = Client();
        await FluentActions.Awaiting(() => c.QueryAsync(Ok(pred), default)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        h.Sent.Should().Be(0);
    }

    [Theory]
    [InlineData("GROUP BY ([0,<N>1000), 1h)")]
    [InlineData("GROUP<T>BY<T>(<T>[<T>0 ,<T>4611686018427387903<T>]<T>,<T>1h)")]        // closed [a,b]
    [InlineData("GROUP BY ([now() - 1d, now()), 1h)")]
    [InlineData("GROUP BY ([1764230400000, 1764230400000 + 3600000), 1h)")]
    public async Task Group_by_ranges_in_any_form_are_judged_or_refused(string group)
    {
        var (c, h) = Client();
        await FluentActions.Awaiting(() => c.QueryAsync(Ws($"SELECT count(pv) FROM {Dev} {group}"), default, 100))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        h.Sent.Should().Be(0);
    }

    [Fact]
    public async Task Legitimate_pager_count_between_and_closed_range_sql_passes()
    {
        var (c, h) = Client();
        var a = Now - 3_600_000;
        await c.QueryAsync($"SELECT pv FROM {Dev} WHERE time >= {a} AND time < {Now} ORDER BY time ASC LIMIT 50000", default, 50_001);
        await c.QueryAsync(Ws($"SELECT pv FROM {Dev} WHERE<T>time<N>><T>{a}<T>AND<T>time<T><={Now} ORDER BY time ASC LIMIT 10"), default);
        await c.QueryAsync($"SELECT pv FROM {Dev} WHERE time BETWEEN {a} AND {Now} LIMIT 10", default);
        await c.QueryAsync($"SELECT count(pv) FROM {Dev} GROUP BY ([{a}, {Now}), 1h)", default, 100);
        await c.QueryAsync(Ws($"SELECT count(pv) FROM {Dev} GROUP BY ([{a},<N>{Now}], 1h)"), default, 100);
        await c.QueryAsync($"SELECT time, pv FROM {Dev} ORDER BY time DESC LIMIT 1", default);   // the word time, no predicate
        h.Sent.Should().Be(6);
    }

    [Fact]
    public async Task Non_queries_are_guarded_too_and_the_rollup_SQL_passes_with_a_real_range()
    {
        var h = new Counting();
        var client = new IotDbRestQueryClient(new HttpClient(h), new IotDbEndpoint("http://x", "u", "p"), new IotDbTimeGuard(new Fixed(), 400));
        var rollup = new RollupRebuilder(client, "root.hdpev2.cpm", "root.hdpe.kpi", true);
        await FluentActions.Awaiting(() => rollup.RebuildAsync("FIC-101", 0, Now, default)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => rollup.RebuildAsync("FIC-101", Now - 3_600_000, long.MaxValue / 2, default)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        h.Sent.Should().Be(0);
        await rollup.RebuildAsync("FIC-101", Now - 3_600_000, Now, default);
        h.Sent.Should().Be(1);
    }

    private sealed class SpyHandler(List<string> sqls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            sqls.Add(System.Text.Json.JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"timestamps\":[]}", Encoding.UTF8, "application/json") };
        }
    }
}
