using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.3 - the offline joiner must give the samples live ingestion would have produced.</summary>
public class BackfillJoinerTests
{
    private static readonly RegistryLoop Loop = new("FIC10302", "aaaa-bbbb", "hdpe",
        "section_100", "u1001", "FIC", true);
    private static readonly LoopIngestSettings Cfg = new LoopIngestConfig().Resolve(); // grid 5 s
    private const long T0 = 1_756_600_000_000;
    private const string Id = "11111111-2222-3333-4444-555555555555";

    private static OtParameterPoint Pt(string p, long ts, double v, string? q = "GOOD") =>
        new(p, ts, v, v.ToString(System.Globalization.CultureInfo.InvariantCulture), q);

    /// <summary>PV every 2 s, SP/OP every 7 s, MODE once, VP every 11 s; ordered by time.</summary>
    private static List<OtParameterPoint> Series(long from, long to, long holeFrom = -1, long holeTo = -1)
    {
        var pts = new List<OtParameterPoint> { Pt("MODE", from, 1) };
        for (var t = from; t < to; t += 1000)
        {
            var k = (t - from) / 1000;
            if (t >= holeFrom && t < holeTo) continue;
            if (k % 2 == 0) pts.Add(Pt("PV", t, 40 + k * 0.1));
            if (k % 7 == 0) { pts.Add(Pt("SP", t, 42)); pts.Add(Pt("OP", t, 30 + k * 0.01, k % 21 == 0 ? "BAD" : "GOOD")); }
            if (k % 11 == 0) pts.Add(Pt("VP", t, 29 + k * 0.01));
        }
        return pts.OrderBy(p => p.TsMs).ToList();
    }

    private static OtLoopPayload Payload(OtParameterPoint p) =>
        new(p.NumericValue, p.RawValue, null, p.Quality, p.TsMs, null, 0, null, null, null, null, null, null, null);

    private static List<LoopTuple> Live(IReadOnlyList<OtParameterPoint> pts, long from, long to)
    {
        var j = new LoopJoiner();
        var output = new List<LoopTuple>();
        var i = 0;
        for (var now = from; now <= to; now += 1000)
        {
            while (i < pts.Count && pts[i].TsMs <= now)
            {
                var p = pts[i++];
                if (LoopParameterMapper.TryMap(p.Parameter, Payload(p), Cfg, out var m, out _))
                    j.Accept(Loop, "FCS0101", m!, Payload(p), Cfg, p.TsMs);
            }
            output.AddRange(j.Tick(now, Cfg));
        }
        return output;
    }

    private static object[] Key(LoopTuple t) => new object?[] { t.LoopId, t.EventTsMs, t.Pv, t.Sp, t.Op, t.Vp, t.Mode, t.Quality }!;

    [Fact]
    public void Same_points_give_same_tuples_as_live_path()
    {
        var pts = Series(T0, T0 + 300_000);
        var live = Live(pts, T0, T0 + 330_000).Where(t => t.EventTsMs < T0 + 300_000).ToList();
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, T0, T0 + 300_000, Cfg, Id).ToList();
        live.Should().NotBeEmpty();
        offline.Select(Key).Should().BeEquivalentTo(live.Select(Key), o => o.WithStrictOrdering());
    }

    [Fact]
    public void No_tuples_inside_a_hole_in_the_OT_data()
    {
        var pts = Series(T0, T0 + 300_000, T0 + 100_000, T0 + 160_000);
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, T0, T0 + 300_000, Cfg, Id).ToList();
        offline.Should().NotBeEmpty();
        offline.Where(t => t.EventTsMs >= T0 + 100_000 && t.EventTsMs < T0 + 160_000).Should().BeEmpty();
        offline.Select(t => t.EventTsMs).Should().OnlyHaveUniqueItems().And.BeInAscendingOrder();
    }

    [Fact]
    public void Lookback_points_seed_but_are_not_emitted()
    {
        var from = T0 + 600_000;
        var pts = new List<OtParameterPoint>
        {
            Pt("SP", from - 300_000, 50), Pt("OP", from - 290_000, 25), Pt("MODE", from - 280_000, 1),
            Pt("PV", from + 1_000, 60), // first point inside the window; SP/OP are held from the lookback
        };
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, from, from + 60_000, Cfg, Id).ToList();
        var t = offline.Should().ContainSingle().Subject;
        t.EventTsMs.Should().Be(from + 1_000);
        t.Sp.Should().Be(50);
        t.Op.Should().Be(25);
        offline.Should().OnlyContain(x => x.EventTsMs >= from && x.EventTsMs < from + 60_000);
    }

    [Fact]
    public void Tuples_are_marked_historical_with_backfill_id()
    {
        var pts = Series(T0, T0 + 60_000);
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, T0, T0 + 60_000, Cfg, Id).ToList();
        offline.Should().NotBeEmpty().And.OnlyContain(t => t.Historical && t.BackfillId == Id);
        using var doc = System.Text.Json.JsonDocument.Parse(offline[0].ToJson());
        doc.RootElement.GetProperty("historical").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("backfill_id").GetString().Should().Be(Id);
    }

    [Fact]
    public void Live_tuple_json_is_unchanged()
    {
        var live = Live(Series(T0, T0 + 60_000), T0, T0 + 60_000);
        live.Should().NotBeEmpty();
        foreach (var t in live)
        {
            var json = t.ToJson();
            json.Should().NotContain("historical").And.NotContain("backfill_id");
            // the same tuple flagged historical = the live JSON plus the two keys appended
            var flagged = (t with { Historical = true, BackfillId = Id }).ToJson();
            flagged.Should().Be(json[..^1] + ",\"historical\":true,\"backfill_id\":\"" + Id + "\"}");
        }
    }

    [Fact]
    public void Join_over_two_windows_equals_join_over_the_whole()
    {
        var pts = Series(T0, T0 + 400_000);
        var (a, b, c) = (T0, T0 + 102_500, T0 + 300_000);   // b is off the grid on purpose
        long EndOf(long to) => (to + 4_999) / 5_000 * 5_000;
        List<OtParameterPoint> Fed(long to) => pts.Where(p => p.TsMs <= EndOf(to)).ToList();
        var whole = BackfillJoiner.Join(Loop, "FCS0101", Fed(c), a, c, Cfg, Id).ToList();
        var parts = BackfillJoiner.Join(Loop, "FCS0101", Fed(b), a, b, Cfg, Id)
            .Concat(BackfillJoiner.Join(Loop, "FCS0101", Fed(c), b, c, Cfg, Id)).ToList();
        whole.Should().NotBeEmpty();
        parts.Select(Key).Should().BeEquivalentTo(whole.Select(Key), o => o.WithStrictOrdering());
        // the whole document (roles block with held flags and ages) must match, not just the 8 key fields
        parts.Select(t => t.ToJson()).Should().Equal(whole.Select(t => t.ToJson()));
        whole.Should().Contain(t => t.ToJson().Contains("\"held\":true"));
    }

    [Fact]
    public void Non_finite_values_are_dropped_like_live()
    {
        var pts = Series(T0, T0 + 60_000);
        pts.Add(new OtParameterPoint("PV", T0 + 31_000, double.NaN, "NaN", "GOOD"));
        pts.Add(new OtParameterPoint("SP", T0 + 32_000, double.PositiveInfinity, "Infinity", "GOOD"));
        pts = pts.OrderBy(p => p.TsMs).ToList();
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, T0, T0 + 60_000, Cfg, Id).ToList();
        offline.Should().NotBeEmpty();
        offline.Should().OnlyContain(t => double.IsFinite(t.Pv) && double.IsFinite(t.Sp));
        offline.Select(t => t.ToJson()).ToList().Should().HaveCount(offline.Count);   // ToJson would throw on NaN
        offline.Should().NotContain(t => t.EventTsMs == T0 + 31_000 || t.EventTsMs == T0 + 32_000);
    }

    [Fact]
    public void Seeds_of_any_age_are_held_not_aged_out()
    {
        var from = T0 + 21_600_000 + 600_000;
        var pts = new List<OtParameterPoint>
        {
            Pt("MODE", from - 7 * 3_600_000, 4), Pt("SP", from - 6 * 3_600_000, 50), Pt("OP", from - 6 * 3_600_000, 25),
            Pt("PV", from + 2_000, 60),
        };
        var cfg = new LoopIngestConfig { ModeValueMap = new() { ["4"] = "CAS" } }.Resolve();
        var offline = BackfillJoiner.Join(Loop, "FCS0101", pts, from, from + 60_000, cfg, Id).ToList();
        var t = offline.Should().ContainSingle().Subject;
        (t.Sp, t.Op, t.Mode).Should().Be((50d, 25d, "CAS"));
    }
}
