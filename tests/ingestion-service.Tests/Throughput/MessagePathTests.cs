using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454 (CPA-DEV-ING-001): what one message may cost the only consumer.</summary>
public class MessagePathTests
{
    private readonly GateSink _sink = new();
    private readonly UnknownSourceInventory _inventory = new();
    private readonly SubscriberStatus _status = new() { ConfigId = Guid.NewGuid(), Name = "path-test" };

    private OtLoopSubscriber Subscriber()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Services:CplmApi"] = "http://127.0.0.1:1" }).Build();
        var row = new DataSourceRow
        {
            ConfigId = _status.ConfigId, Name = _status.Name, ProfileType = "MQTT_LOOP_SAMPLES",
            ConnectionUrl = "mqtt://127.0.0.1:1", Username = "x", ProfileConfig = "{}",
        };
        var db = Rig.DeadDb();
        return new OtLoopSubscriber(row, "", new LoopIngestConfig { ModeValueMap = new() { ["4"] = "AUT" } }.Resolve(),
            new[] { "OT/#" }, 1, new CplmRegistryClient(new HttpClient(), config), _sink, _inventory,
            new UnknownSourceRepository(db), new DataSourceRepository(db), _status, NullLogger.Instance,
            new LoopRegistryCache(new[] { Rig.Loop }));
    }

    [Fact]
    public async Task A_dead_letter_never_holds_up_the_next_message()
    {
        _sink.FreezeDeadLetters();
        var sub = Subscriber();

        var work = Task.Run(async () =>
        {
            for (var i = 0; i < 500; i++)
                await sub.ProcessAsync(Rig.Topic("FIC10302", "PV"), Encoding.UTF8.GetBytes("not json"), false, default);
        });

        (await Task.WhenAny(work, Task.Delay(3000))).Should().BeSameAs(work, "Kafka does not acknowledge a single dead letter");
        await work;
        _status.DeadLettered.Should().Be(500);
    }

    [Theory]
    [InlineData("not json ")]
    [InlineData("{\"value\": ")]
    [InlineData("{\"value\": 1, \"ts\": \"", "\"}")]   // the unreadable time is also the error text
    public async Task The_payload_kept_in_a_dead_letter_has_a_size_limit(string start, string end = "")
    {
        var sub = Subscriber();
        await sub.ProcessAsync(Rig.Topic("FIC10302", "PV"), Encoding.UTF8.GetBytes(start + new string('x', 1_000_000) + end), false, default);

        (await Rig.Until(() => _sink.DeadLetters.Count == 1)).Should().BeTrue();
        var letter = _sink.DeadLetters.Single().Record;
        letter.ToJson().Length.Should().BeLessThan(20_000, "10,000 letters can wait in memory");
        var kept = System.Text.Json.JsonDocument.Parse(letter.Payload).RootElement;
        kept.GetProperty("raw").GetString().Should().StartWith(start);
        kept.GetProperty("bytes").GetInt32().Should().Be(start.Length + 1_000_000 + end.Length);
    }

    [Fact]
    public async Task An_unregistered_loop_is_counted_and_not_dead_lettered()
    {
        var sub = Subscriber();

        await sub.ProcessAsync(Rig.Topic("FIC99999", "PV"), Rig.Body(10, Rig.Now), false, default);
        await sub.ProcessAsync(Rig.Topic("FIC99999", "PV"), Rig.Body(11, Rig.Now), false, default);

        _status.Parked.Should().Be(2);
        _status.DeadLettered.Should().Be(0);
        var row = _inventory.DrainPending().Should().ContainSingle().Subject;
        row.Reason.Should().Be(DlqReasons.LoopNotRegistered);
        row.SourceKey.Should().Be("HDPE|FCS0101|FIC99999");
        row.MessageCount.Should().Be(2);
        row.LastPayload.Should().Contain("\"value\":11");
    }

    [Fact]
    public async Task The_registry_is_asked_before_the_payload_is_read()
    {
        var sub = Subscriber();

        // Two faults at once: a payload naming another area, and one that is not JSON. Neither loop is ours.
        await sub.ProcessAsync(Rig.Topic("FIC99999", "PV"), Rig.Body(10, Rig.Now, area: "OTHER"), false, default);
        await sub.ProcessAsync(Rig.Topic("FIC99998", "PV"), Encoding.UTF8.GetBytes("not json"), false, default);

        _status.Parked.Should().Be(2);
        _status.DeadLettered.Should().Be(0);
        _inventory.DrainPending().Should().OnlyContain(r => r.Reason == DlqReasons.LoopNotRegistered).And.HaveCount(2);
    }

    [Theory]
    [InlineData("not json", DlqReasons.MalformedJson)]
    [InlineData("{\"value\":1,\"quality\":\"GOOD\",\"ts\":1767000000000,\"area\":\"OTHER\"}", DlqReasons.LoopIdentityMismatch)]
    public async Task A_bad_message_of_a_registered_loop_is_still_dead_lettered(string body, string reason)
    {
        var sub = Subscriber();

        await sub.ProcessAsync(Rig.Topic("FIC10302", "PV"), Encoding.UTF8.GetBytes(body), false, default);

        (await Rig.Until(() => _sink.DeadLetters.Count == 1)).Should().BeTrue();
        _sink.DeadLetters.Single().Record.Reason.Should().Be(reason);
        _sink.DeadLetters.Single().Record.Payload.Should().Contain(body.StartsWith('{') ? body : "not json");
    }
}
