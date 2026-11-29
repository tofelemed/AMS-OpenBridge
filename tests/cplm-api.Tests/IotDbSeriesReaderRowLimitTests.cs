// CHG-228 follow-up: IoTDB 1.3.2 REST answers code 708 for any result of row_limit rows or more (default 10,000), so every
// raw-series query must carry its own row_limit (LIMIT + 1, never above 200,001), and a 708 answer is an error, never "no data".
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class IotDbSeriesReaderRowLimitTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        public string Reply = "{\"expressions\":[],\"timestamps\":[]}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Reply) };
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static IotDbSeriesReader Reader(Capture c) => new(new Factory(c),
        Options.Create(new IotDbWriteOptions { RestUrl = "http://iotdb:18080", Password = "x" }), Options.Create(new EvidenceArchiveOptions()));

    private static (string Sql, int RowLimit) Sent(Capture c)
    {
        var b = JsonDocument.Parse(c.Body!).RootElement;
        return (b.GetProperty("sql").GetString()!, b.GetProperty("row_limit").GetInt32());
    }

    [Theory]
    [InlineData(17_280, 17_281)]
    [InlineData(200_000, 200_001)]
    [InlineData(1, 2)]
    public async Task The_query_body_carries_row_limit_one_above_its_own_limit(int maxRows, int expected)
    {
        var c = new Capture();
        await Reader(c).ReadSeriesAsync("root.x.d", TraceSource.Query, 0, 1000, maxRows, CancellationToken.None);
        var (sql, rowLimit) = Sent(c);
        rowLimit.Should().Be(expected);
        sql.Should().EndWith($"limit {maxRows}");
    }

    [Fact]
    public async Task A_limit_above_the_cap_is_lowered_in_the_sql_and_row_limit_never_exceeds_200001()
    {
        var c = new Capture();
        await Reader(c).ReadSeriesAsync("root.x.d", TraceSource.Query, 0, 1000, 5_000_000, CancellationToken.None);
        var (sql, rowLimit) = Sent(c);
        rowLimit.Should().Be(200_001);
        sql.Should().EndWith("limit 200000");
    }

    [Fact]
    public async Task A_708_answer_is_an_error_never_an_empty_trace()
    {
        var c = new Capture { Reply = "{\"code\":708,\"message\":\"row_limit exceeded\"}" };
        var s = await Reader(c).ReadSeriesAsync("root.x.d", TraceSource.Query, 0, 1000, 20_000, CancellationToken.None);
        s.Degraded.Should().BeTrue();
        s.Error.Should().Contain("708");
        s.Timestamps.Should().BeEmpty();
    }
}
