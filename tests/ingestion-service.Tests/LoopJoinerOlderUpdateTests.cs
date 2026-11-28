using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService;

/// <summary>CHG-228 Task 1.2e (P2): the live joiner never lets an older message replace a newer value. A replayed old
/// message (inside the 300 s late-routing skew, or an in-order gateway flush) used to overwrite the member, and the next
/// tuple carried the old value under a fresh tuple time. An older update is now ignored and counted
/// (ingestion_joiner_older_ignored_total by role); a newer one is taken; an equal timestamp still overwrites.</summary>
public class LoopJoinerOlderUpdateTests
{
    private static readonly RegistryLoop Loop = new("FIC20101", "uuid-FIC20101", "hdpe", "a", "u1", "FIC", true);
    private static readonly LoopIngestSettings Cfg = new LoopIngestConfig().Resolve();   // grid 5 s
    private const long T0 = 1_756_600_000_000;   // on the 5 s grid

    private static OtLoopPayload P(double? value, string? raw, long ts, string quality = "GOOD") =>
        new(value, raw, "", quality, ts, null, 0, null, null, null, null, null, null, null);

    private static void Member(LoopJoiner j, string role, double value, long ts, string quality = "GOOD") =>
        j.Accept(Loop, "FCS0101", new MappedParameter(role, role is "pv" or "sp" or "op" or "vp", value, null),
            P(value, value.ToString(System.Globalization.CultureInfo.InvariantCulture), ts, quality), Cfg, ts);

    private static void Mode(LoopJoiner j, string mode, long ts) =>
        j.Accept(Loop, "FCS0101", new MappedParameter("mode", true, null, mode), P(null, mode, ts), Cfg, ts);

    private static LoopJoiner Complete(long ts)
    {
        var j = new LoopJoiner();
        Member(j, "pv", 1, ts); Member(j, "sp", 2, ts); Member(j, "op", 3, ts);
        return j;
    }

    [Fact]
    public void An_older_member_update_is_ignored_and_counted()
    {
        var j = Complete(T0 + 2_000);
        var before = IngestionMetrics.JoinerOlderIgnoredCount("pv");

        Member(j, "pv", 99, T0 + 1_000, quality: "BAD");   // a replayed older PV

        var t = Assert.Single(j.Tick(T0 + 5_000, Cfg));
        Assert.Equal(1, t.Pv);
        Assert.Equal("GOOD", t.Quality);
        Assert.Equal(T0 + 2_000, t.EventTsMs);
        Assert.Equal(T0 + 2_000, j.NewestMemberTsMs(Loop.LoopId, "pv"));
        Assert.Equal(1, j.OlderIgnored);
        Assert.True(IngestionMetrics.JoinerOlderIgnoredCount("pv") >= before + 1);
    }

    [Fact]
    public void An_older_value_never_rides_the_next_tuple_under_a_fresh_time()
    {
        var j = Complete(T0 + 1_000);
        Assert.Single(j.Tick(T0 + 5_000, Cfg));

        Member(j, "pv", 99, T0 + 500);                     // older than the PV already published
        Assert.Empty(j.Tick(T0 + 10_000, Cfg));            // nothing advanced: no tuple
        Member(j, "sp", 2.5, T0 + 6_000);                  // SP advances

        var t = Assert.Single(j.Tick(T0 + 15_000, Cfg));
        Assert.Equal(1, t.Pv);
        Assert.Equal(2.5, t.Sp);
        Assert.Equal(T0 + 6_000, t.EventTsMs);
    }

    [Fact]
    public void A_newer_member_update_is_taken()
    {
        var j = Complete(T0 + 1_000);
        Member(j, "pv", 7, T0 + 2_000);

        var t = Assert.Single(j.Tick(T0 + 5_000, Cfg));
        Assert.Equal(7, t.Pv);
        Assert.Equal(0, j.OlderIgnored);
    }

    [Fact]
    public void An_equal_timestamp_overwrites_as_before()
    {
        var j = Complete(T0 + 1_000);
        Member(j, "pv", 8, T0 + 1_000, quality: "BAD");

        var t = Assert.Single(j.Tick(T0 + 5_000, Cfg));
        Assert.Equal(8, t.Pv);
        Assert.Equal("BAD", t.Quality);
        Assert.Equal(0, j.OlderIgnored);
    }

    [Fact]
    public void An_older_extra_is_ignored_and_counted_under_its_own_role()
    {
        const string role = "older_probe";   // an extras role no other test uses: its counter is exact
        var j = Complete(T0 + 1_000);
        Member(j, role, 10, T0 + 2_000);
        var before = IngestionMetrics.JoinerOlderIgnoredCount(role);

        Member(j, role, 11, T0 + 1_500);

        var t = Assert.Single(j.Tick(T0 + 5_000, Cfg));
        Assert.Equal(10, t.Extras[role]);
        Assert.Equal(before + 1, IngestionMetrics.JoinerOlderIgnoredCount(role));
    }

    [Fact]
    public void An_older_mode_is_ignored_and_counted()
    {
        var j = Complete(T0 + 1_000);
        Mode(j, "AUT", T0 + 2_000);
        var before = IngestionMetrics.JoinerOlderIgnoredCount("mode");

        Mode(j, "MAN", T0 + 1_500);

        var t = Assert.Single(j.Tick(T0 + 5_000, Cfg));
        Assert.Equal("AUT", t.Mode);
        Assert.Equal("AUT", t.Roles!["mode"].ModeNative);
        Assert.Equal(T0 + 2_000, j.NewestMemberTsMs(Loop.LoopId, "mode"));
        Assert.Equal(1, j.OlderIgnored);
        Assert.True(IngestionMetrics.JoinerOlderIgnoredCount("mode") >= before + 1);
    }

    [Fact]
    public void A_newer_mode_is_taken_and_an_equal_one_overwrites()
    {
        var j = Complete(T0 + 1_000);
        Mode(j, "AUT", T0 + 1_000);
        Mode(j, "CAS", T0 + 2_000);
        Assert.Equal("CAS", Assert.Single(j.Tick(T0 + 5_000, Cfg)).Mode);

        Member(j, "pv", 1.5, T0 + 6_000);
        Mode(j, "MAN", T0 + 2_000);   // same instant as CAS
        Assert.Equal("MAN", Assert.Single(j.Tick(T0 + 10_000, Cfg)).Mode);
        Assert.Equal(0, j.OlderIgnored);
    }

    [Fact]
    public void The_first_value_of_a_role_is_always_taken()
    {
        var j = Complete(T0 + 5_000);
        Member(j, "vp", 4, T0 + 1_000);   // older than every other member, but VP has no value yet
        Mode(j, "AUT", T0 + 1_000);

        var t = Assert.Single(j.Tick(T0 + 10_000, Cfg));
        Assert.Equal(4, t.Vp);
        Assert.Equal("AUT", t.Mode);
        Assert.Equal(0, j.OlderIgnored);
    }
}
