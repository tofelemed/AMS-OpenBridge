// CHG-455 - the performance KPIs keep the last complete picture when data stops. The rule on its own (no database): a loop is
// current with a complete result at most FreshSeconds old (or while CHG-226 keeps its result during a refill); fewer than half
// of the delivering loops current = the picture of the last time at which half of them were.
using FluentAssertions;
using Traverse.CplmApi.Services.Kpi;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class FleetKpiPictureTests
{
    private static readonly KpiThresholds T = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    /// <summary>One loop by the age (minutes) of its last complete result; null = it never had one.</summary>
    private static KpiLoop Loop(double? resultAgeMin, double? newestAgeMin = null, bool lastStored = false)
    {
        var at = resultAgeMin is { } a ? Now.AddMinutes(-a) : (DateTimeOffset?)null;
        var newest = newestAgeMin is { } n ? Now.AddMinutes(-n) : at;
        return FleetKpiClassifier.Classify(new KpiLoopRow
        {
            LoopId = $"L{Guid.NewGuid():N}"[..10], WindowEnd = newest,
            Diagnosis = newest is null ? null : newestAgeMin is null || lastStored ? "NO_CALL" : "INSUFFICIENT_DATA",
            LastVerdictWindowEnd = at, LastVerdictDiagnosis = at is null ? null : "NO_CALL", LastStored = lastStored,
        }, T, Now);
    }

    private static IEnumerable<KpiLoop> Loops(int n, double? resultAgeMin, double? newestAgeMin = null) =>
        Enumerable.Range(0, n).Select(_ => Loop(resultAgeMin, newestAgeMin));

    private static FleetKpiPicture.Choice Choose(params IEnumerable<KpiLoop>[] loops) => FleetKpiPicture.Choose(loops.SelectMany(l => l), T, Now);

    [Fact]
    public void Running_is_the_present_with_the_newest_complete_result()
    {
        Choose(Loops(3, 10), Loops(1, 25)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-10), false));
    }

    [Fact]
    public void Half_of_the_loops_current_is_still_the_present_and_fewer_is_the_last_picture()
    {
        Choose(Loops(5, 10), Loops(5, 200)).LastPicture.Should().BeFalse("5 of 10");
        Choose(Loops(4, 10), Loops(6, 200)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-200), true), "at that time all ten were current");
    }

    [Fact]
    public void When_everything_stopped_the_picture_is_the_last_time_half_of_the_loops_had_a_result()
    {
        Choose(Loops(10, 300)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-300), true));
        // one loop went on for an hour after the others: the plant's picture is not that one loop's
        Choose(Loops(1, 240), Loops(9, 300)).PictureAt.Should().Be(Now.AddMinutes(-300));
    }

    [Fact]
    public void The_freshness_limit_itself_is_current()
    {
        Choose(Loops(2, 60)).LastPicture.Should().BeFalse();
        Choose(Loops(2, 60.1)).LastPicture.Should().BeTrue();
    }

    [Fact]
    public void Data_back_but_the_windows_still_incomplete_keeps_the_last_picture()
    {
        Choose(Loops(10, 300, newestAgeMin: 5)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-300), true));
    }

    [Fact]
    public void The_first_loop_to_recover_after_a_long_gap_does_not_empty_the_page()
    {
        // stopped 4 h, refilled 11.4 h: the last complete results are 15.4 h old when the first loop is complete again
        Choose(Loops(1, 5), Loops(9, 15.4 * 60, newestAgeMin: 5)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-15.4 * 60), true));
    }

    [Fact]
    public void Loops_that_stopped_long_ago_and_loops_never_judged_do_not_hold_the_picture_back()
    {
        Choose(Loops(2, 10), Loops(20, 25 * 60), Loops(20, null)).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-10), false),
            "older than two window lengths before the newest result: not delivering any more");
    }

    [Fact]
    public void The_limit_follows_the_window()
    {
        var day = T with { WindowKind = "24h" };
        var loops = Loops(2, 10).Concat(Loops(20, 25 * 60)).ToList();
        FleetKpiPicture.Choose(loops, day, Now).LastPicture.Should().BeTrue("25 h is within two 24 h windows");
    }

    [Fact]
    public void A_loop_kept_at_its_last_result_while_the_engine_refills_counts_as_current()   // CHG-226 stays as it was
    {
        var refilling = Enumerable.Range(0, 10).Select(_ => Loop(120, newestAgeMin: 5, lastStored: true));
        Choose(refilling).Should().Be(new FleetKpiPicture.Choice(Now.AddMinutes(-120), false), "the time shown is the kept results'");
    }

    [Fact]
    public void Without_any_complete_result_there_is_no_picture_time()
    {
        Choose(Loops(3, null), Loops(3, null, newestAgeMin: 5)).Should().Be(new FleetKpiPicture.Choice(null, false));
        Choose().Should().Be(new FleetKpiPicture.Choice(null, false));
    }

    [Theory]
    [InlineData("not-assessable", true)]
    [InlineData("stale", true)]
    [InlineData("never-evaluated", true)]
    [InlineData("all", true)]
    [InlineData("capability", true)]
    [InlineData("acceptable", false)]
    [InlineData("assessed", false)]
    [InlineData("cascade-open", false)]
    [InlineData("bar-stale", false)]   // the bar is one partition: all of it from one picture
    public void The_cards_that_say_data_has_stopped_are_always_as_of_now(string key, bool asOfNow) =>
        FleetKpiPicture.AlwaysNow(key).Should().Be(asOfNow);
}
