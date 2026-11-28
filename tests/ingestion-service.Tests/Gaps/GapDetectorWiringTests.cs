using System.Globalization;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.1: the subscriber hands the detector only what the live joiner accepted (controller ruling):
/// late-routed and dead-lettered messages never open or close a gap. Driven through the subscriber's own message path.</summary>
public class GapDetectorSubscriberTests
{
    private static readonly RegistryLoop Loop = new("FIC10302", "aaaa", "hdpe", "section_100", "u1001", "FIC", true);

    private sealed class NoSink : ILoopSampleSink
    {
        public bool Enabled => true;
        public Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct) => Task.CompletedTask;
        public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private static (OtLoopSubscriber Subscriber, LateSampleGuardTests.FakeLateRouter Router) Subscriber(GapDetectorFactory gaps)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:CplmApi"] = "http://127.0.0.1:1",
        }).Build();
        var dead = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=1");
        var row = new DataSourceRow
        {
            ConfigId = GapRig.Source, Name = "gap-door-test", ProfileType = "MQTT_LOOP_SAMPLES",
            ConnectionUrl = "mqtt://127.0.0.1:1", Username = "x", ProfileConfig = "{}",
        };
        var settings = new LoopIngestConfig { ModeValueMap = new() { ["4"] = "AUT" } }.Resolve();
        var router = new LateSampleGuardTests.FakeLateRouter();
        var subscriber = new OtLoopSubscriber(row, "", settings, new[] { "OT/#" }, 1,
            new CplmRegistryClient(new HttpClient(), config), new NoSink(), new UnknownSourceInventory(),
            new UnknownSourceRepository(dead), new DataSourceRepository(dead),
            new SubscriberStatus { ConfigId = row.ConfigId, Name = row.Name }, NullLogger.Instance,
            new LoopRegistryCache(new[] { Loop }), lateRouter: router, gaps: gaps);
        return (subscriber, router);
    }

    private static Task Send(OtLoopSubscriber s, string param, double value, long ts, bool retained = false) =>
        s.ProcessAsync($"OT/HDPE/FCS0101/Flow/FIC10302/PIDParams/{param}", Encoding.UTF8.GetBytes(
            $"{{\"value\":{value.ToString(CultureInfo.InvariantCulture)},\"quality\":\"GOOD\",\"ts\":{ts}}}"), retained, default);

    [Fact]
    public async Task Only_samples_the_live_joiner_accepted_reach_the_detector()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (subscriber, router) = Subscriber(new GapDetectorFactory(new FakeGapStore(), new GapOptions(),
            NullLoggerFactory.Instance, () => now));
        var detector = subscriber.Gaps!;
        var ts = now - 1000;
        foreach (var p in new[] { "PV", "SP", "OP", "MODE" })
            await Send(subscriber, p, p == "MODE" ? 4 : 40, ts);
        detector.SamplesObserved.Should().Be(4);

        await Send(subscriber, "PV", 12, ts - 301_000);                          // late: routed
        await Send(subscriber, "PV", 12, now + 3_600_000);                       // beyond the future limit: DLQ
        await Send(subscriber, "PV", 12, ts, retained: false);                   // live (not newer: changes nothing)
        await Send(subscriber, "SP", 41, ts - 3_600_000, retained: true);        // retained: live

        router.Offers.Should().ContainSingle();
        detector.SamplesObserved.Should().Be(6, "the late and the dead-lettered message never reach it");
    }
}

/// <summary>CHG-236 Task 5.1: the real DI and the Gaps:* settings.</summary>
public class GapDetectorWiringTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddLogging();
        services.AddSingleton(NpgsqlDataSource.Create("Host=nowhere;Database=none"));
        services.AddDataGaps();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    [Fact]
    public void Defaults_are_10_minutes_90_percent_within_5_minutes()
    {
        using var sp = Build(new());

        sp.GetRequiredService<GapOptions>().Should().Be(new GapOptions(
            Enabled: true, OpenAfterMinutes: 10, SourceWideShare: 0.9, SourceWideWindowMinutes: 5));
        sp.GetRequiredService<IDataGapStore>().Should().BeOfType<DataGapStore>();
        sp.GetRequiredService<GapDetectorFactory>().Create(Guid.NewGuid(), "x", new LoopRegistryCache()).Should().NotBeNull();
    }

    [Fact]
    public void Settings_override_the_defaults_and_Enabled_false_gives_no_detector()
    {
        using var sp = Build(new()
        {
            ["Gaps:OpenAfterMinutes"] = "15", ["Gaps:SourceWideShare"] = "0.8", ["Gaps:SourceWideWindowMinutes"] = "3",
            ["Gaps:Enabled"] = "false",
        });

        sp.GetRequiredService<GapOptions>().Should().Be(new GapOptions(false, 15, 0.8, 3));
        sp.GetRequiredService<GapDetectorFactory>().Create(Guid.NewGuid(), "x", new LoopRegistryCache()).Should().BeNull();
    }

    [Fact]
    public void Out_of_range_settings_fall_back_to_the_defaults()
    {
        using var sp = Build(new()
        {
            ["Gaps:OpenAfterMinutes"] = "0", ["Gaps:SourceWideShare"] = "1.5", ["Gaps:SourceWideWindowMinutes"] = "-1",
        });

        sp.GetRequiredService<GapOptions>().Should().Be(new GapOptions());
    }
}
