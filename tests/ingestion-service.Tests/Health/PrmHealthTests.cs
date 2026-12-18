// CHG-284 (loop types H1.5): the PRM adapter's pure decision - time correction, event_id dedupe, comm loss (code 30)
// never F, failure code 50 = F, settings-driven codes, tag key, refusals, and a contract-v1 snapshot. No broker, no Kafka.
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Health;
using Traverse.IngestionService.Health.Prm;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;
using Outcome = Traverse.IngestionService.Health.InstrumentalHealthSubscriber.Outcome;

namespace Traverse.Tests.IngestionService.Health;

public class PrmHealthTests
{
    private const string Topic = "prm/data/relay-1/device_diagnostics";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    private sealed class FakeSink : IInstrumentalHealthSink
    {
        public bool Enabled => true;
        public Task PublishAsync(string key, string json, CancellationToken ct) => Task.CompletedTask;
        public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private static PrmHealthSubscriber Subscriber(PrmHealthConfig? cfg = null)
    {
        var row = new DataSourceRow { ConfigId = Guid.NewGuid(), Name = "prm", Username = "cpa-prm-ro", ProfileType = "MQTT_PRM" };
        var status = new SubscriberStatus { ConfigId = row.ConfigId, Name = row.Name, ProfileType = row.ProfileType };
        return new PrmHealthSubscriber(row, "pw", PrmHealthConfig.Resolve(cfg), new[] { "prm/data/+/device_diagnostics" }, 1,
            new FakeSink(), status, NullLogger.Instance);
    }

    private static byte[] Msg(string tag = "FT-10409", string eventId = "6f1c2b0e-0000-4000-8000-000000000001", string code = "50",
        string category = "F", string tsStart = "\"2026-12-18T10:30:00Z\"", string timestamp = "\"2026-12-18T07:05:00+00:00\"",
        bool numericCode = false)
    {
        var codeJson = numericCode ? code : $"\"{code}\"";
        return Encoding.UTF8.GetBytes($$$"""
            {"timestamp":{{{timestamp}}},"data":{"event_id":"{{{eventId}}}","device_id":4711,"tag_name":"{{{tag}}}","plant":"HDPE",
             "area":"A1","unit":"100","device_type_code":"FLOW","model":"EJA110","manufacturer_name":"Yokogawa",
             "event_type":"Patrol Result","fault_code":{{{codeJson}}},"fault_description":"Sensor failure","fault_cause":"Open circuit",
             "fault_remedy":"Replace sensor","fault_category":"Device","ne107_category":"{{{category}}}","severity":3,
             "ts_start":{{{tsStart}}},"ts_end":"1970-01-01T00:00:00Z","active_flag":true,"source_vendor":"Yokogawa",
             "source_code":"PRM","ingestion_timestamp":"2026-12-18T07:05:01Z"}}
            """);
    }

    private static (Outcome Outcome, JsonObject? Record, DeadLetterRecord? Dlq, string? Key) Run(PrmHealthSubscriber s, byte[] body,
        string topic = Topic, DateTimeOffset? at = null)
    {
        var o = s.ProcessOne(topic, body, false, at ?? Now, out var key, out var json, out var dlq);
        return (o, json is null ? null : JsonNode.Parse(json)!.AsObject(), dlq, key);
    }

    private static JsonObject Obs(JsonObject r) => r["observation"]!.AsObject();
    private static JsonObject Prm(JsonObject r) => r["gateway"]!["prm"]!.AsObject();

    [Theory]
    [InlineData("2026-12-18T10:30:00Z", "2026-12-18T07:00:00.000Z")]
    [InlineData("2026-12-18T10:30:00+00:00", "2026-12-18T07:00:00.000Z")]
    [InlineData("2026-12-18T10:30:00", "2026-12-18T07:00:00.000Z")]
    [InlineData("2026-12-18 02:00:00.500Z", "2026-12-17T22:30:00.500Z")]
    public void Ts_start_is_tehran_wall_clock_corrected_to_utc(string raw, string expected)
    {
        var t = PrmHealthTranslator.CorrectTsStart(raw, TimeSpan.FromMinutes(210));
        PrmHealthTranslator.Iso(t!.Value).Should().Be(expected);
    }

    [Fact]
    public void Real_failure_becomes_a_complete_F_snapshot_with_corrected_times()
    {
        var (outcome, rec, _, key) = Run(Subscriber(), Msg());
        outcome.Should().Be(Outcome.Forward);
        key.Should().Be("FT-10409");
        var o = Obs(rec!);
        o["observed_at"]!.GetValue<string>().Should().Be("2026-12-18T07:00:00.000Z");
        o["verified_at"]!.GetValue<string>().Should().Be("2026-12-18T07:05:00.000Z");
        o["state_complete"]!.GetValue<bool>().Should().BeTrue();
        o["producer_id"]!.GetValue<string>().Should().Be(PrmHealthTranslator.ProducerId);
        o["state"]!["active_flags"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("F");
        o["state"]!["measurement_impact"]!.GetValue<string>().Should().Be("INVALID");
        o["state"]!["diagnostics"]!.AsArray().Should().HaveCount(1);
        Prm(rec!)["state"]!.GetValue<string>().Should().Be("F");
        Prm(rec!)["comm_loss"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Same_event_id_twice_is_a_duplicate()
    {
        var s = Subscriber();
        Run(s, Msg()).Outcome.Should().Be(Outcome.Forward);
        Run(s, Msg(timestamp: "\"2026-12-18T08:05:00Z\"")).Outcome.Should().Be(Outcome.Duplicate);
    }

    [Fact]
    public void Code_30_is_comm_loss_never_F_even_when_labelled_F()
    {
        var (outcome, rec, _, _) = Run(Subscriber(), Msg(code: "30", category: "F"));
        outcome.Should().Be(Outcome.Forward);
        var o = Obs(rec!);
        o["state_complete"]!.GetValue<bool>().Should().BeFalse();
        o["state"]!["active_flags"]!.AsArray().Should().BeEmpty();
        o["state"]!["collection_state"]!.GetValue<string>().Should().Be("OFFLINE");
        o["state"]!["measurement_impact"]!.GetValue<string>().Should().Be("UNKNOWN");
        o["state"]!["diagnostics"]!.AsArray().Should().BeEmpty();
        Prm(rec!)["comm_loss"]!.GetValue<bool>().Should().BeTrue();
        Prm(rec!)["state"].Should().BeNull();
    }

    [Fact]
    public void Real_F_right_after_code_30_has_the_larger_sequence()
    {
        var s = Subscriber();
        var first = Run(s, Msg(code: "30", eventId: "ev-1"), at: Now);
        var second = Run(s, Msg(code: "50", eventId: "ev-2"), at: Now);   // same millisecond: the real row still wins
        var third = Run(s, Msg(code: "50", eventId: "ev-3", tsStart: "\"2026-12-18T09:00:00Z\""), at: Now.AddSeconds(1));
        var seq = (JsonObject r) => Obs(r)["sequence"]!.GetValue<long>();
        seq(second.Record!).Should().BeGreaterThan(seq(first.Record!));
        seq(third.Record!).Should().BeGreaterThan(seq(second.Record!));
    }

    [Fact]
    public void Code_20_ok_is_valid_without_diagnostics()
    {
        var o = Obs(Run(Subscriber(), Msg(code: "20", category: "ok")).Record!);
        o["state"]!["active_flags"]!.AsArray().Should().BeEmpty();
        o["state"]!["measurement_impact"]!.GetValue<string>().Should().Be("VALID");
        o["state"]!["collection_state"]!.GetValue<string>().Should().Be("VERIFIED");
        o["state"]!["diagnostics"]!.AsArray().Should().BeEmpty();
        o["state_complete"]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [InlineData("40", "C", "DEGRADED")]
    [InlineData("40", "S", "DEGRADED")]
    [InlineData("40", "M", "VALID")]
    public void Other_codes_use_the_exporter_category(string code, string category, string impact)
    {
        var o = Obs(Run(Subscriber(), Msg(code: code, category: category)).Record!);
        o["state"]!["active_flags"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal(category);
        o["state"]!["measurement_impact"]!.GetValue<string>().Should().Be(impact);
    }

    [Fact]
    public void Code_50_is_F_whatever_the_category()
    {
        var rec = Run(Subscriber(), Msg(code: "50", category: "M")).Record!;
        Prm(rec)["state"]!.GetValue<string>().Should().Be("F");
    }

    [Fact]
    public void Numeric_fault_code_is_accepted()
    {
        var rec = Run(Subscriber(), Msg(code: "30", numericCode: true)).Record!;
        Prm(rec)["fault_code"]!.GetValue<string>().Should().Be("30");
        Prm(rec)["comm_loss"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void Codes_are_settings()
    {
        var s = Subscriber(new PrmHealthConfig { CommLossCodes = new() { "99" } });
        var rec = Run(s, Msg(code: "30", category: "F")).Record!;
        Prm(rec)["comm_loss"]!.GetValue<bool>().Should().BeFalse();
        Prm(rec)["state"]!.GetValue<string>().Should().Be("F");
        Prm(Run(s, Msg(code: "99", eventId: "ev-99")).Record!)["comm_loss"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void Tag_key_ignores_case_and_spaces()
    {
        var (_, rec, _, key) = Run(Subscriber(), Msg(tag: " ft 10409 "));
        key.Should().Be("FT10409");
        Obs(rec!)["device_id"]!.GetValue<string>().Should().Be("FT10409");
        Prm(rec!)["tag_name"]!.GetValue<string>().Should().Be(" ft 10409 ");
    }

    [Theory]
    [InlineData("FT/10409")]
    [InlineData("-FT10409")]
    public void Odd_tag_is_refused_tag_invalid(string tag)
    {
        var r = Run(Subscriber(), Msg(tag: tag));
        r.Outcome.Should().Be(Outcome.DeadLetter);
        r.Dlq!.Reason.Should().Be(PrmDlqReasons.TagInvalid);
    }

    [Fact]
    public void Bad_category_is_schema_invalid_but_comm_loss_needs_none()
    {
        Run(Subscriber(), Msg(code: "40", category: "X")).Dlq!.Reason.Should().Be(PrmDlqReasons.SchemaInvalid);
        Run(Subscriber(), Msg(code: "30", category: "X")).Outcome.Should().Be(Outcome.Forward);
    }

    [Fact]
    public void Missing_parts_and_wrong_topics_are_refused()
    {
        var s = Subscriber();
        Run(s, Msg(), topic: "prm/data/relay-1/other").Dlq!.Reason.Should().Be(PrmDlqReasons.TopicShape);
        Run(s, Encoding.UTF8.GetBytes("not json")).Dlq!.Reason.Should().Be(PrmDlqReasons.NotJson);
        Run(s, Encoding.UTF8.GetBytes("{\"timestamp\":\"x\"}")).Dlq!.Reason.Should().Be(PrmDlqReasons.SchemaInvalid);
        Run(s, Msg(eventId: "")).Dlq!.Reason.Should().Be(PrmDlqReasons.SchemaInvalid);
        Run(s, Msg(tag: "")).Dlq!.Reason.Should().Be(PrmDlqReasons.SchemaInvalid);
    }

    [Fact]
    public void Missing_ts_start_falls_back_to_the_export_time_with_a_flag()
    {
        var rec = Run(Subscriber(), Msg(tsStart: "null")).Record!;
        Obs(rec)["observed_at"]!.GetValue<string>().Should().Be("2026-12-18T07:05:00.000Z");
        rec["gateway"]!["flags"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Contain(PrmHealthTranslator.FlagTsStartMissing);
    }

    [Theory]
    [InlineData("50", "F")]
    [InlineData("30", "F")]
    [InlineData("20", "OK")]
    [InlineData("40", "C")]
    public void Output_observation_validates_against_the_v1_contract(string code, string category)
    {
        var rec = Run(Subscriber(), Msg(code: code, category: category)).Record!;
        var obs = Obs(rec);
        var topic = new HealthTopic(HealthTopicKind.State, "default", "default", obs["device_id"]!.GetValue<string>(), null);
        var settings = new InstrumentalHealthConfig { TenantId = "default", SiteId = "default", AllowedSourceIds = new() { "prm" } }.Resolve()
            with { MaxSkewSeconds = int.MaxValue };
        var verdict = InstrumentalHealthValidator.Validate(topic, Encoding.UTF8.GetBytes(obs.ToJsonString()), settings, Now, out _);
        verdict.Ok.Should().BeTrue(verdict.Detail);
    }

    [Fact]
    public void Config_defaults_and_validation()
    {
        var d = PrmHealthConfig.Resolve(null);
        d.CommLossCodes.Should().BeEquivalentTo("30");
        d.FailureCodes.Should().BeEquivalentTo("50");
        d.TsStartOffset.Should().Be(TimeSpan.FromMinutes(210));
        d.ScanIntervalSeconds.Should().Be(86_400);
        d.SourceId.Should().Be("prm");
        PrmHealthConfig.Validate(null).Should().BeNull();
        PrmHealthConfig.Validate(new PrmHealthConfig { TsStartOffset = "3:30" })!.Value.Field.Should().Be("prm.ts_start_offset");
        PrmHealthConfig.Validate(new PrmHealthConfig { ScanIntervalSeconds = 90_000 })!.Value.Field.Should().Be("prm.scan_interval_s");
        PrmHealthConfig.Validate(new PrmHealthConfig { SourceId = "bad id" })!.Value.Field.Should().Be("prm.source_id");
        PrmHealthConfig.Validate(new PrmHealthConfig { CommLossCodes = new() })!.Value.Field.Should().Be("prm.comm_loss_codes");
        PrmHealthConfig.Validate(new PrmHealthConfig { CommLossCodes = new() { "30" }, FailureCodes = new() { "30" } })!.Value.Field
            .Should().Be("prm.failure_codes");
        PrmHealthConfig.Validate(new PrmHealthConfig { TsStartOffset = "-01:00", CommLossCodes = new() { "30", "31" } }).Should().BeNull();
        PrmHealthConfig.ParseOffset("-01:00").Should().Be(TimeSpan.FromHours(-1));
    }

    [Fact]
    public void Profile_is_registered_with_the_prm_topic_and_validated()
    {
        var p = ProfileRegistry.All.Single(x => x.ProfileType == "MQTT_PRM");
        p.DefaultTopics.Should().Equal("prm/data/+/device_diagnostics");
        p.Destination.Should().Be("traverse.cpa.instrument.health.v1");
        var cfg = new ProfileConfig { Mqtt = new MqttConfig { Topics = new() { "prm/data/+/device_diagnostics" } }, Prm = new PrmHealthConfig { TsStartOffset = "bad" } };
        DataSourceValidation.ValidateMerged("prm", "cpa-prm-ro", "mqtt://emqx:1883", 30, false, "MQTT_PRM", cfg)!.Value.Field
            .Should().Be("prm.ts_start_offset");
    }
}
