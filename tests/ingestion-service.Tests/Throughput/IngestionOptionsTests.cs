using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Traverse.IngestionService.Models;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

public class IngestionOptionsTests
{
    private readonly ListLogger _log = new();
    private IngestionOptions From(params (string Key, string? Value)[] settings) => IngestionOptions.From(
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => "Ingestion:" + s.Key, s => s.Value)).Build(), _log);

    [Fact]
    public void Without_settings_the_approved_defaults_apply()
    {
        From().Should().Be(new IngestionOptions(UnregisteredPolicy.Count, 60, 2000, 50_000, 10_000, 60, 120));
        _log.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Each_setting_is_read()
    {
        From(("UnregisteredPolicy", "DeadLetter"), ("UnknownFlushSeconds", "30"), ("QueueCapacity", "500"), ("OutboxCapacity", "9"),
                ("DeadLetterCapacity", "8"), ("LagWarnSeconds", "7"), ("StallSeconds", "6"))
            .Should().Be(new IngestionOptions(UnregisteredPolicy.DeadLetter, 30, 500, 9, 8, 7, 6));
    }

    [Theory]
    [InlineData("UnregisteredPolicy", "count+sample")]
    [InlineData("UnregisteredPolicy", "1")]
    [InlineData("QueueCapacity", "0")]
    [InlineData("LagWarnSeconds", "abc")]
    public void A_wrong_value_falls_back_to_the_default_and_is_reported(string key, string value)
    {
        From((key, value)).Should().Be(new IngestionOptions());
        _log.Lines.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Error);
        _log.Lines.Single().Text.Should().Contain(key).And.Contain(value);
    }

    [Fact]
    public void An_empty_value_is_simply_the_default()   // compose passes "" for an unset variable
    {
        From(("UnregisteredPolicy", ""), ("StallSeconds", " ")).Should().Be(new IngestionOptions());
        _log.Lines.Should().BeEmpty();
    }
}
