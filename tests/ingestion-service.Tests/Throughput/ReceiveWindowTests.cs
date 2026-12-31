using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Server;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454: without a window of our own, a Mosquitto broker sends 20 messages and then waits for our
/// acknowledgements. On a busy host that is too slow for a plant with all its loops registered.</summary>
public class ReceiveWindowTests
{
    [Fact]
    public async Task The_loop_feed_asks_the_broker_for_a_large_window()
    {
        var port = FreePort();
        using var broker = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        var window = new TaskCompletionSource<int>();
        broker.ValidatingConnectionAsync += e => { window.TrySetResult(e.ReceiveMaximum); return Task.CompletedTask; };
        await broker.StartAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Services:CplmApi"] = "http://127.0.0.1:1" }).Build();
        var db = Rig.DeadDb();
        var row = new DataSourceRow
        {
            ConfigId = Guid.NewGuid(), Name = "window", ProfileType = "MQTT_LOOP_SAMPLES", TimeoutSeconds = 5,
            ConnectionUrl = $"mqtt://127.0.0.1:{port}", ProfileConfig = """{"mqtt":{"topics":["OT/#"],"qos":1}}""",
        };
        await using var feed = new OtLoopSubscriber(row, "", new LoopIngestConfig().Resolve(), new[] { "OT/#" }, qos: 1,
            new CplmRegistryClient(new HttpClient(), config), new GateSink(), new UnknownSourceInventory(),
            new UnknownSourceRepository(db), new DataSourceRepository(db),
            new SubscriberStatus { ConfigId = row.ConfigId, Name = row.Name }, NullLogger.Instance,
            new LoopRegistryCache(new[] { Rig.Loop }));
        await feed.StartAsync(CancellationToken.None);

        Assert.Equal(1000, await window.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await broker.StopAsync();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
    }
}
