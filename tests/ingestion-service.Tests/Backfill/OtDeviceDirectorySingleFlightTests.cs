using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-245 (rca-F F2, F4): concurrent cold callers share one SHOW DEVICES; every IoTDB endpoint has one in-flight
/// limit for the whole service.</summary>
public class OtDeviceDirectorySingleFlightTests
{
    private const string Dev = "root.traverse.ua.cpa.U100.FIC10401";

    private sealed class SlowShow : HttpMessageHandler
    {
        public int Shows;
        public bool Fail;
        private int _inFlight;
        public int MaxInFlight;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            if (sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal)) Interlocked.Increment(ref Shows);
            var now = Interlocked.Increment(ref _inFlight);
            lock (this) MaxInFlight = Math.Max(MaxInFlight, now);
            try { await Task.Delay(100, ct); }
            finally { Interlocked.Decrement(ref _inFlight); }
            var json = Fail ? "{\"code\":500,\"message\":\"boom\"}" : "{\"column_names\":[\"Device\"],\"values\":[[\"" + Dev + "\"]]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static IotDbRestQueryClient Client(SlowShow h) =>
        new(new HttpClient(h), new IotDbEndpoint("http://ot-single-flight:18080", "r", "x"));

    [Fact]
    public async Task Concurrent_cold_callers_share_one_listing()
    {
        var h = new SlowShow();
        var directory = new OtDeviceDirectory();

        var found = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", Client(h), default)));

        h.Shows.Should().Be(1);
        found.Should().OnlyContain(d => d.Count == 1 && d[0] == Dev);
    }

    [Fact]
    public async Task A_failed_shared_listing_fails_its_waiters_and_is_not_kept()
    {
        var h = new SlowShow { Fail = true };
        var directory = new OtDeviceDirectory();

        var calls = Enumerable.Range(0, 3)
            .Select(_ => directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", Client(h), default)).ToList();
        foreach (var call in calls) await FluentActions.Awaiting(() => call).Should().ThrowAsync<IotDbException>();
        h.Shows.Should().Be(1);

        h.Fail = false;
        (await directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", Client(h), default)).Should().ContainSingle();
        h.Shows.Should().Be(2, "the failure was not kept");
    }

    [Fact]
    public async Task An_endpoint_gate_bounds_the_statements_in_flight()
    {
        var h = new SlowShow();
        var gate = IotDbGates.For("http://ot-gate-test:18080", 2);
        var client = new IotDbRestQueryClient(new HttpClient(h), new IotDbEndpoint("http://ot-gate-test:18080", "r", "x")).WithGate(gate);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.ColumnAsync("SHOW DEVICES root.a.**", "Device", default)));

        h.MaxInFlight.Should().Be(2);
        gate.CurrentCount.Should().Be(2, "every place is given back");
        IotDbGates.For("http://ot-gate-test:18080/", 9).Should().BeSameAs(gate, "one gate per endpoint");
    }
}
