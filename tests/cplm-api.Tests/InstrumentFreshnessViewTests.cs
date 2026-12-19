// R02 review, workstream C (CHG-412, H8; R02 14): the device state the instrument screens read keeps the observation time
// (when PRM saw the state) apart from the receipt time (when CPA got the message), says how freshness is known (PRM is
// change-only: no heartbeat, D12 pending) and gives the wall-clock age of the last observation for the live screen only.
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class InstrumentFreshnessViewTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc);

    private static PrmRowFacts Real(string state, DateTime observed, DateTime received) =>
        new("FT10409", "e" + observed.Ticks, false, state, observed, received, "50", "Sensor failure", null, null, "r1", "FT-10409", "Flow");

    [Fact]
    public void Observation_time_and_receipt_time_are_kept_apart_and_the_age_is_from_the_observation()
    {
        var (s, _) = PrmStateRule.Apply(null, Real("F", T0, T0.AddHours(2)));     // a late delivery: received 2 h after it was seen
        var v = InstrumentReadSql.View(s, T0.AddHours(3))!;
        v.LastObservedAt.Should().Be(T0);
        v.LastReceivedAt.Should().Be(T0.AddHours(2));
        v.FreshnessBasis.Should().Be("CHANGE_ONLY");
        v.ObservationAgeSeconds.Should().Be(3 * 3600);
    }

    [Fact]
    public void An_unchanged_state_keeps_its_since_but_a_newer_observation_moves_the_age()
    {
        var (s1, _) = PrmStateRule.Apply(null, Real("OK", T0, T0));
        var (s2, _) = PrmStateRule.Apply(s1, Real("OK", T0.AddHours(1), T0.AddHours(1)));
        var v = InstrumentReadSql.View(s2, T0.AddHours(1).AddMinutes(5))!;
        v.StateSince.Should().Be(T0);
        v.LastObservedAt.Should().Be(T0.AddHours(1));
        v.ObservationAgeSeconds.Should().Be(300);
    }

    [Fact]
    public void Without_a_clock_there_is_no_age_and_an_imported_state_says_so()
    {
        var imported = PrmStateRule.SeedFromImport(null, "OK", T0)!;
        var v = InstrumentReadSql.View(imported with { FirstSeenAt = T0 })!;
        v.FreshnessBasis.Should().Be("IMPORTED");
        v.LastObservedAt.Should().Be(T0);
        v.ObservationAgeSeconds.Should().BeNull();
        InstrumentReadSql.View(null).Should().BeNull();
    }
}
