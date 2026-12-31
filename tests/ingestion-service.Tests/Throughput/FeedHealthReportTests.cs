using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454: the feed part of /health. A late feed is Degraded with HTTP 200; only a lost database is a 503.</summary>
public class FeedHealthReportTests
{
    private static SubscriberStatus Source(string name, bool degraded, params (string Loop, long Quiet)[] loops) => new()
    {
        ConfigId = Guid.NewGuid(), Name = name, ProfileType = "MQTT_LOOP_SAMPLES",
        Feed = new FeedState(degraded, degraded ? new[] { "data arrives 95 s late (worst loop 120 s)" } : Array.Empty<string>(),
            degraded ? 1_800_000_000_000 : null, 95_000, 120_000, 3, 12, 2000, 1, StallSeconds: 120),
        LoopHealth = loops.Select(l => new LoopHealthRow(l.Loop, LoopHealthState.Silent, LoopHealthRow.RequiredRoles,
            Array.Empty<string>(), false, null, null, null, 0, null, null) { SecondsWithoutMessage = l.Quiet }).ToList(),
    };

    [Theory]
    [InlineData(true, false, "Healthy", 200)]
    [InlineData(true, true, "Degraded", 200)]
    [InlineData(false, false, "Unhealthy", 503)]
    [InlineData(false, true, "Unhealthy", 503)]
    public void The_status_word_and_code(bool database, bool feedDegraded, string word, int code) =>
        FeedHealthReport.Overall(database, feedDegraded).Should().Be((word, code));

    [Fact]
    public void One_late_source_degrades_the_part_and_shows_its_numbers()
    {
        var (degraded, payload) = FeedHealthReport.Build(new[] { Source("good", false), Source("late", true) });

        degraded.Should().BeTrue();
        var json = JsonSerializer.SerializeToElement(payload);
        json.GetProperty("status").GetString().Should().Be("Degraded");
        var late = json.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "late");
        late.GetProperty("feed").GetProperty("lagP95Seconds").GetDouble().Should().Be(95);
        late.GetProperty("feed").GetProperty("reasons")[0].GetString().Should().Contain("95 s late");
    }

    [Fact]
    public void Loops_without_data_are_counted_and_the_first_names_shown_without_degrading()
    {
        var loops = Enumerable.Range(1, 25).Select(i => ($"FIC{i:000}", 121L)).Reverse()
            .Append(("FIC900", 120L)).Append(("FIC901", 0L)).ToArray();   // these two are within the limit
        var (degraded, payload) = FeedHealthReport.Build(new[] { Source("a", false, loops) });

        degraded.Should().BeFalse();
        var source = JsonSerializer.SerializeToElement(payload).GetProperty("sources")[0];
        source.GetProperty("loopsWithoutData").GetInt32().Should().Be(25);
        source.GetProperty("loopsWithoutDataNames").EnumerateArray().Select(n => n.GetString())
            .Should().Equal(Enumerable.Range(1, 10).Select(i => $"FIC{i:000}"));
    }

    [Fact]
    public void Without_a_measured_feed_the_part_is_not_there()
    {
        var health = new SubscriberStatus { ConfigId = Guid.NewGuid(), Name = "prm", ProfileType = "MQTT_PRM" };
        FeedHealthReport.Build(new[] { health }).Should().Be((false, null));
    }
}
