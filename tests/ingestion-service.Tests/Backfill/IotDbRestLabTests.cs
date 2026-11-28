using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2d - one read-only paged read of the lab IoTDB (needs LAB_IOTDB_URL/USER/PASSWORD; skipped otherwise).</summary>
[Trait("Category", "Lab")]
public class IotDbRestLabTests
{
    private sealed class Counting : DelegatingHandler
    {
        public int Requests;
        public Counting() : base(new HttpClientHandler()) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        { Interlocked.Increment(ref Requests); return base.SendAsync(r, ct); }
    }

    [Fact]
    public async Task Paged_read_of_a_full_device_returns_every_row_without_a_708()
    {
        var url = Environment.GetEnvironmentVariable("LAB_IOTDB_URL");
        if (string.IsNullOrEmpty(url)) return;
        var h = new Counting();
        var client = new IotDbRestQueryClient(new HttpClient(h) { Timeout = TimeSpan.FromMinutes(3) },
            new IotDbEndpoint(url, Environment.GetEnvironmentVariable("LAB_IOTDB_USER")!, Environment.GetEnvironmentVariable("LAB_IOTDB_PASSWORD")!));
        var presence = new HistorianPresence(client, "root.hdpev2.cpm");
        var now = DateTimeOffset.UtcNow;   // a real range: the last 30 days (an absurd bound makes IoTDB walk billions of partition slots)
        var stamps = await presence.TimestampsAsync("FIC10405", now.AddDays(-30).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds(), CancellationToken.None);
        Console.WriteLine($"LAB rows={stamps.Count} pages={h.Requests} (page size {IotDbRestQueryClient.DefaultPageRows})");
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "lab1_2d.txt"), $"rows={stamps.Count} pages={h.Requests}");
        if (stamps.Count > IotDbRestQueryClient.DefaultPageRows) h.Requests.Should().BeGreaterThanOrEqualTo(2);   // more than one page, no 708
        stamps.Count.Should().BeGreaterThan(0);
    }
}
