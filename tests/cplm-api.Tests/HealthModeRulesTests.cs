// CHG-304 (loop types H2): the watch-only switch - effective mode, the per-unit timeline from the site and unit history, the
// 14-day guard and the request check. Pure, no database.
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class HealthModeRulesTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();
    private static long _id;

    private static HealthModeChange Site(string? from, string to, DateTime at) =>
        new(++_id, "SITE", "*", from, to, "admin", at, null, false);

    private static HealthModeChange Unit(string unit, string? from, string? to, DateTime at) =>
        new(++_id, "UNIT", unit, from, to, "admin", at, null, false);

    [Fact]
    public void No_row_is_watch_and_a_unit_override_wins_over_the_site()
    {
        HealthModeRules.Effective(null, null).Should().Be("WATCH");
        HealthModeRules.Effective("ENFORCE", null).Should().Be("ENFORCE");
        HealthModeRules.Effective("ENFORCE", "WATCH").Should().Be("WATCH");
        HealthModeRules.Effective(null, "ENFORCE").Should().Be("ENFORCE");
    }

    [Fact]
    public void No_history_is_one_watch_step_from_zero()
    {
        var t = HealthModeRules.Timeline("U1", Array.Empty<HealthModeChange>());
        t.Should().Equal(new HealthModeStep("WATCH", 0));
        HealthModeRules.ModeAt(t, T0).Should().Be("WATCH");
    }

    [Fact]
    public void The_timeline_follows_the_unit_override_when_there_is_one_else_the_site()
    {
        var history = new[]
        {
            Site(null, "ENFORCE", T0),                         // site on
            Unit("U1", null, "WATCH", T0.AddDays(1)),          // U1 held back
            Unit("U2", null, "WATCH", T0.AddDays(1)),          // another unit: ignored for U1
            Site("ENFORCE", "WATCH", T0.AddDays(2)),           // site off: U1 already WATCH, no step
            Unit("U1", "WATCH", "ENFORCE", T0.AddDays(3)),     // U1 on by itself
            Unit("U1", "ENFORCE", null, T0.AddDays(4)),        // override cleared: U1 follows the site (WATCH)
        };
        var u1 = HealthModeRules.Timeline("U1", history);
        u1.Should().Equal(
            new HealthModeStep("WATCH", 0), new HealthModeStep("ENFORCE", Ms(T0)), new HealthModeStep("WATCH", Ms(T0.AddDays(1))),
            new HealthModeStep("ENFORCE", Ms(T0.AddDays(3))), new HealthModeStep("WATCH", Ms(T0.AddDays(4))));
        HealthModeRules.ModeAt(u1, T0.AddHours(1)).Should().Be("ENFORCE");
        HealthModeRules.ModeAt(u1, T0.AddDays(3.5)).Should().Be("ENFORCE");
        HealthModeRules.ModeAt(u1, T0.AddDays(5)).Should().Be("WATCH");

        var u3 = HealthModeRules.Timeline("u3", history);   // no override: the site only
        u3.Should().Equal(new HealthModeStep("WATCH", 0), new HealthModeStep("ENFORCE", Ms(T0)), new HealthModeStep("WATCH", Ms(T0.AddDays(2))));
        HealthModeRules.Timeline(null, history).Should().Equal(u3, "a loop without a unit follows the site");
    }

    [Fact]
    public void Two_changes_in_one_millisecond_keep_the_last_and_the_timeline_keeps_the_last_50_steps()
    {
        var same = HealthModeRules.Timeline("U1", new[] { Site(null, "ENFORCE", T0), Site("ENFORCE", "WATCH", T0) });
        same.Should().Equal(new HealthModeStep("WATCH", 0));

        var flips = Enumerable.Range(1, 80).Select(i => Site(i % 2 == 1 ? "WATCH" : "ENFORCE", i % 2 == 1 ? "ENFORCE" : "WATCH", T0.AddHours(i))).ToList();
        var t = HealthModeRules.Timeline("U1", flips);
        t.Should().HaveCount(50);
        t[^1].Should().Be(new HealthModeStep("WATCH", Ms(T0.AddHours(80))));
        t.Select(s => s.FromMs).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Enforce_needs_14_days_of_watching_unless_a_shorter_watch_is_confirmed()
    {
        var now = T0.AddDays(20);
        HealthModeRules.EnforceRefusal("Unit U1", now.AddDays(-14), now, false).Should().BeNull("exactly 14 days is enough");
        HealthModeRules.EnforceRefusal("Unit U1", now.AddDays(-30), now, false).Should().BeNull();
        HealthModeRules.EnforceRefusal("Unit U1", now.AddDays(-13.9), now, false).Should().Contain("watched for 13 days").And.Contain("14 days");
        HealthModeRules.EnforceRefusal("Unit U1", now.AddDays(-1), now, false).Should().Contain("1 day.");
        HealthModeRules.EnforceRefusal("Unit U1", null, now, false).Should().Contain("no linked device");
        HealthModeRules.EnforceRefusal("Unit U1", null, now, true).Should().BeNull("the person confirmed a shorter watch");
        HealthModeRules.WatchDays(now.AddDays(-3.5), now).Should().Be(3);
        HealthModeRules.WatchDays(null, now).Should().BeNull();
    }

    [Theory]
    [InlineData("site", null, "enforce", "SITE", "ENFORCE")]
    [InlineData("UNIT", "U1", null, "UNIT", null)]           // clears the override
    [InlineData("unit", "U1", " watch ", "UNIT", "WATCH")]
    public void A_valid_request_is_normalised(string scope, string? unit, string? mode, string expScope, string? expMode) =>
        HealthModeStore.Check(new HealthModeRequest(scope, unit, mode, null, null)).Should().Be((expScope, expMode));

    [Theory]
    [InlineData("PLANT", null, "WATCH")]
    [InlineData("SITE", null, null)]          // the site cannot be cleared
    [InlineData("SITE", null, "ON")]
    [InlineData("UNIT", null, "WATCH")]       // no unit
    public void An_invalid_request_is_refused_with_a_sentence(string scope, string? unit, string? mode) =>
        FluentActions.Invoking(() => HealthModeStore.Check(new HealthModeRequest(scope, unit, mode, null, null)))
            .Should().Throw<InstrumentValidationException>().Which.Message.Should().EndWith(".");
}
