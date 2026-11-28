using AMS.Api.BackgroundServices;
using AMS.Api.Services;
using AMS.Infrastructure.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AMS.Tests.Integration.Historian;

/// <summary>CHG-229 - historian writer: own topic/group per consumer, quality as sixth measurement. Pure unit tests.</summary>
public class RawLoopConsumerTests
{
    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static IotDbWriteClient Client() =>
        new(new NoHttp(), Options.Create(new IotDbWriteOptions()), NullLogger<IotDbWriteClient>.Instance);

    private static readonly IOptions<CplmOptions> Cplm = Options.Create(new CplmOptions());
    private static readonly IOptions<KafkaOptions> Kafka = Options.Create(new KafkaOptions());

    [Fact]
    public void Live_and_backfill_consumers_use_their_own_topic_and_group()
    {
        var live = new RawLoopIotDbConsumer(NullLogger<RawLoopIotDbConsumer>.Instance, Client(), Cplm, Kafka);
        var back = new BackfillRawLoopIotDbConsumer(NullLogger<BackfillRawLoopIotDbConsumer>.Instance, Client(), Cplm, Kafka);

        live.Settings.Should().Be(new RawLoopConsumerSettings("traverse.cpa.loop.samples.v1", "traverse-cpa-iotdb-raw-loop"));
        back.Settings.Should().Be(new RawLoopConsumerSettings(
            "traverse.cpa.loop.samples.backfill.v1", "traverse-cpa-iotdb-raw-loop-backfill"));
    }

    [Fact]
    public void Backfill_topic_follows_configuration()
    {
        var cfg = Options.Create(new CplmOptions { BackfillSamplesTopic = "custom.backfill" });
        var back = new BackfillRawLoopIotDbConsumer(NullLogger<BackfillRawLoopIotDbConsumer>.Instance, Client(), cfg, Kafka);
        back.Settings.Topic.Should().Be("custom.backfill");
    }

    [Fact]
    public void TryParse_reads_quality()
    {
        var json = "{\"loop_id\":\"FIC-101\",\"event_ts_ms\":1000,\"pv\":1.5,\"sp\":2,\"op\":3,\"vp\":4,\"mode\":\"AUTO\",\"quality\":\"BAD\"}";
        RawLoopIotDbConsumer.TryParseSample(null, json, "root.hdpe.cpm", out var device, out var row, out var why)
            .Should().BeTrue();
        why.Should().BeNull();
        device.Should().Be("root.hdpe.cpm.FIC_101");
        row.Item1.Should().Be(1000);
        row.Item2[5].Should().Be("BAD");
    }

    [Fact]
    public void TryParse_leaves_quality_null_when_absent()
    {
        var json = "{\"loop_id\":\"L1\",\"event_ts_ms\":5,\"pv\":1}";
        RawLoopIotDbConsumer.TryParseSample(null, json, "root.x", out _, out var row, out _).Should().BeTrue();
        row.Item2.Should().HaveCount(6);
        row.Item2[5].Should().BeNull();
    }

    [Fact]
    public void Quality_is_written_as_sixth_measurement()
    {
        RawLoopIotDbConsumer.Measurements.Should().Equal("pv", "sp", "op", "vp", "mode", "quality");
        RawLoopIotDbConsumer.MeasurementTypes["quality"].Should().Be("TEXT");
        RawLoopIotDbConsumer.MeasurementTypes.Keys.Should().BeEquivalentTo(RawLoopIotDbConsumer.Measurements);
    }

    [Fact]
    public void TryParse_reports_drop_reasons()
    {
        RawLoopIotDbConsumer.TryParseSample(null, "{\"event_ts_ms\":1}", "r", out _, out _, out var why1).Should().BeFalse();
        why1.Should().Contain("loop_id");
        RawLoopIotDbConsumer.TryParseSample("k", "{\"pv\":1}", "r", out _, out _, out var why2).Should().BeFalse();
        why2.Should().Contain("event_ts_ms");
        RawLoopIotDbConsumer.TryParseSample("k", "not json", "r", out _, out _, out var why3).Should().BeFalse();
        why3.Should().Be("json");
    }
}
