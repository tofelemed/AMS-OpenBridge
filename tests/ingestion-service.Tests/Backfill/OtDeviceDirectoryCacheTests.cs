using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2c - the device cache: the scope carries a credential hash, and an empty or failed listing
/// is not kept for the hour.</summary>
public class OtDeviceDirectoryCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 6, 0, 0, TimeSpan.Zero);
    private const string Dev = "root.traverse.ua.cpa.U100.FIC1";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = T0;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Shows;
        public string[] Devices = Array.Empty<string>();
        public bool Fail;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Shows++;
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var col = string.Join(',', Devices.Select(d => JsonSerializer.Serialize(d)));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"column_names\":[\"Device\"],\"timestamps\":null,\"values\":[[" + col + "]]}",
                    Encoding.UTF8, "application/json"),
            });
        }
    }

    private static IotDbRestQueryClient Client(Handler h) =>
        new(new HttpClient(h), new IotDbEndpoint("http://ot:18080", "reader", "secret"));

    private static Task<IReadOnlyList<string>> Find(OtDeviceDirectory d, Handler h, string scope = "s") =>
        d.DevicesOfAsync(scope, "root.traverse.ua.cpa", "FIC1", Client(h), default);

    [Fact]
    public void Scope_changes_with_user_or_password_and_never_holds_the_password()
    {
        var id = Guid.NewGuid();
        var a = OtDeviceDirectory.ScopeOf(id, "http://ot", "reader", "secret");
        OtDeviceDirectory.ScopeOf(id, "http://ot", "reader", "secret").Should().Be(a);
        OtDeviceDirectory.ScopeOf(id, "http://ot", "reader", "other").Should().NotBe(a);
        OtDeviceDirectory.ScopeOf(id, "http://ot", "admin", "secret").Should().NotBe(a);
        a.Should().NotContain("secret");
    }

    [Fact]
    public async Task A_listing_with_devices_is_kept_for_an_hour()
    {
        var clock = new Clock();
        var d = new OtDeviceDirectory(clock);
        var h = new Handler { Devices = new[] { Dev } };
        (await Find(d, h)).Should().ContainSingle();
        clock.Now = T0.AddMinutes(59);
        await Find(d, h);
        h.Shows.Should().Be(1);
    }

    [Fact]
    public async Task An_empty_listing_is_kept_for_a_minute_only()
    {
        var clock = new Clock();
        var d = new OtDeviceDirectory(clock);
        var h = new Handler();   // a reader user without schema rights sees no devices
        (await Find(d, h)).Should().BeEmpty();
        clock.Now = T0.AddSeconds(30);
        await Find(d, h);
        h.Shows.Should().Be(1);

        h.Devices = new[] { Dev };   // the right was granted
        clock.Now = T0.AddMinutes(1);
        (await Find(d, h)).Should().ContainSingle();
        h.Shows.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_listing_is_not_cached()
    {
        var d = new OtDeviceDirectory(new Clock());
        var h = new Handler { Fail = true };
        var act = () => Find(d, h);
        await act.Should().ThrowAsync<Exception>();
        h.Fail = false;
        h.Devices = new[] { Dev };
        (await Find(d, h)).Should().ContainSingle();
        h.Shows.Should().Be(2);
    }

    [Fact]
    public async Task Another_credential_lists_again()
    {
        var d = new OtDeviceDirectory(new Clock());
        var h = new Handler { Devices = new[] { Dev } };
        await Find(d, h, "src|url|hashA");
        await Find(d, h, "src|url|hashB");
        h.Shows.Should().Be(2);
    }
}
