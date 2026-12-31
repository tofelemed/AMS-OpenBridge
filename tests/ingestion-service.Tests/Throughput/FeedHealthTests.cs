using FluentAssertions;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Throughput;

/// <summary>CHG-454 Change 3: when the feed counts as late or stopped, and when it must not.</summary>
public class FeedHealthTests
{
    private const long T0 = 1_800_000_000_000;
    private readonly FeedHealth _feed = new(new IngestionOptions(), T0);

    private static FeedInputs In(int queue = 0, long? oldestUnsent = null, bool connected = true, string? error = null) =>
        new(queue, 2000, oldestUnsent, connected, error);

    /// <summary>Every loop delivers one value with this lag, then the state is taken once a second.</summary>
    private FeedState Run(long from, int seconds, Func<int, long> lagMs, int loops = 77, Func<long, FeedInputs>? inputs = null)
    {
        FeedState s = _feed.Evaluate(from, inputs?.Invoke(from) ?? In());
        for (var now = from; now < from + seconds * 1000L; now += 1000)
        {
            for (var i = 0; i < loops; i++) { _feed.OnMessage(now); _feed.OnAdvance($"L{i}", lagMs(i), now); }
            s = _feed.Evaluate(now, inputs?.Invoke(now) ?? In());
        }
        return s;
    }

    [Fact]
    public void A_healthy_feed_is_ok_and_shows_its_lag()
    {
        var s = Run(T0, 30, i => 100 + i);
        s.Degraded.Should().BeFalse();
        s.LagP95Ms.Should().Be(173);
        s.LagMaxMs.Should().Be(176);
        _feed.LagOf("L5").Should().Be(105);
        _feed.LagOf("nobody").Should().BeNull();
    }

    [Fact]
    public void Loops_whose_values_do_not_change_are_not_lag()
    {
        Run(T0, 10, _ => 500);
        // 60 of 77 loops then stay quiet for ten minutes
        var s = Run(T0 + 10_000, 600, _ => 500, loops: 17);
        s.Degraded.Should().BeFalse();
        s.LagP95Ms.Should().Be(500);
    }

    [Fact]
    public void Lag_over_the_limit_degrades_after_ten_seconds()
    {
        Run(T0, 5, _ => 61_000).Degraded.Should().BeFalse();
        var s = Run(T0 + 5000, 10, _ => 61_000);
        s.Degraded.Should().BeTrue();
        s.Reasons.Should().ContainSingle().Which.Should().Contain("61 s");
    }

    [Fact]
    public void One_loop_with_a_wrong_clock_does_not_raise_the_alarm()
    {
        var s = Run(T0, 60, i => i == 0 ? 3_600_000 : 500);
        s.Degraded.Should().BeFalse();
        s.LagMaxMs.Should().Be(3_600_000);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(10, false)]
    [InlineData(1, true)]   // the only loop there is: then it is the feed
    public void Nor_does_it_in_a_small_plant(int loops, bool degraded)
    {
        var s = Run(T0, 60, i => i == 0 ? 3_600_000 : 500, loops);
        s.Degraded.Should().Be(degraded);
        s.LagMaxMs.Should().Be(3_600_000);
    }

    [Fact]
    public void Samples_that_wait_for_Kafka_degrade_the_feed_even_when_messages_are_fresh()
    {
        var s = Run(T0, 70, _ => 500, inputs: _ => In(oldestUnsent: T0));
        s.Degraded.Should().BeTrue();
        s.Reasons.Should().ContainSingle().Which.Should().Contain("Kafka");
        s.OldestUnsentSeconds.Should().Be(69);
    }

    [Fact]
    public void A_queue_that_stays_nearly_full_degrades_whatever_the_gateway_clock_says()
    {
        // gateway clock 132 s ahead: the measured lag is negative
        var s = Run(T0, 12, _ => -132_000, inputs: _ => In(queue: 1700));
        s.Degraded.Should().BeTrue();
        s.Reasons.Should().ContainSingle().Which.Should().Contain("1700 of 2000");
    }

    [Fact]
    public void A_short_burst_in_the_queue_is_not_a_fault()
    {
        Run(T0, 3, _ => 500, inputs: _ => In(queue: 2000));
        Run(T0 + 3000, 30, _ => 500).Degraded.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, null, "connected")]
    [InlineData(false, "not authorized", "not authorized")]
    public void No_message_at_all_for_the_stall_time_degrades_and_names_the_connection(bool connected, string? error, string expected)
    {
        Run(T0, 10, _ => 500);
        _feed.Evaluate(T0 + 128_000, In(connected: connected, error: error)).Degraded.Should().BeFalse();
        var s = _feed.Evaluate(T0 + 130_000, In(connected: connected, error: error));
        s.Degraded.Should().BeTrue();
        s.Reasons.Should().ContainSingle().Which.Should().Contain("no message").And.Contain(expected);
    }

    [Fact]
    public void A_feed_that_never_delivered_counts_from_the_start()
    {
        _feed.Evaluate(T0 + 119_000, In()).Degraded.Should().BeFalse();
        _feed.Evaluate(T0 + 121_000, In()).Degraded.Should().BeTrue();
    }

    [Fact]
    public void It_knows_how_long_each_loop_has_sent_nothing()
    {
        _feed.OnLoopMessage("A", T0 + 5000);
        _feed.SecondsWithoutMessage("a", T0 + 9000).Should().Be(4);
        _feed.SecondsWithoutMessage("never", T0 + 9000).Should().Be(9, "it counts from the start of the feed");
    }

    [Fact]
    public void It_recovers_after_a_clear_minute_not_at_the_first_good_value()
    {
        var bad = Run(T0, 20, _ => 90_000);
        bad.Degraded.Should().BeTrue();
        var held = Run(T0 + 20_000, 50, _ => 500);
        held.Degraded.Should().BeTrue();
        held.DegradedSinceMs.Should().Be(bad.DegradedSinceMs);
        held.Reasons.Should().NotBeEmpty();
        var s = Run(T0 + 70_000, 15, _ => 500);
        s.Degraded.Should().BeFalse();
        s.DegradedSinceMs.Should().BeNull();
        s.Reasons.Should().BeEmpty();
    }
}
