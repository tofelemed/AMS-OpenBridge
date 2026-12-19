// CHG-429 (SME review R02 H4 / 12.4): the per-loop short-feature KPI reads leave out the windows that overlap the
// loop's not-usable PV time (F / invalid or C on the PV lane). Pure tests of the mask (the engine's HealthTimeline.mask
// reading), the overlap rule, the SQL choice and the historian refill; the DB-backed check is PvHealthMaskDbTests.
using FluentAssertions;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.Data;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class PvHealthMaskTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime M(int minutes) => T0.AddMinutes(minutes);

    private static PvLaneRecord Rec(int from, int? to, string elig, string desc = "", int rev = 0, int emitted = 0) =>
        new(M(from), to is int t ? M(t) : null, elig, desc == "" ? elig : desc, rev, M(emitted));

    [Fact]
    public void A_lane_without_ineligible_time_has_no_spans()
    {
        PvHealthMask.Spans(new[] { Rec(0, 60, "ELIGIBLE"), Rec(60, null, "LIMITED"), Rec(70, 80, "UNKNOWN") })
            .Should().BeEmpty();
        PvHealthMask.Spans(Array.Empty<PvLaneRecord>()).Should().BeEmpty();
    }

    [Fact]
    public void F_is_invalid_and_C_is_function_check()
    {
        var spans = PvHealthMask.Spans(new[]
        {
            Rec(0, 10, "ELIGIBLE"), Rec(10, 20, "INELIGIBLE"), Rec(20, 30, "ELIGIBLE"), Rec(30, 40, "INELIGIBLE", "LIMITED"),
        });
        spans.Should().Equal(new PvMaskSpan(M(10), M(20), PvHealthMask.Invalid), new PvMaskSpan(M(30), M(40), PvHealthMask.FunctionCheck));
    }

    [Fact]
    public void An_open_ineligible_interval_stays_open()
    {
        PvHealthMask.Spans(new[] { Rec(0, 10, "ELIGIBLE"), Rec(10, null, "INELIGIBLE") })
            .Should().Equal(new PvMaskSpan(M(10), null, PvHealthMask.Invalid));
    }

    [Fact]
    public void A_higher_revision_rewrites_only_the_past_it_covers()
    {
        // the device was F from 0 to 60; a late correction (revision 1) says 20..30 was usable
        var spans = PvHealthMask.Spans(new[] { Rec(0, 60, "INELIGIBLE"), Rec(20, 30, "ELIGIBLE", rev: 1) });
        spans.Should().Equal(new PvMaskSpan(M(0), M(20), PvHealthMask.Invalid), new PvMaskSpan(M(30), M(60), PvHealthMask.Invalid));

        // and a correction to F inside a usable interval masks just that part
        PvHealthMask.Spans(new[] { Rec(0, 60, "ELIGIBLE"), Rec(20, 30, "INELIGIBLE", rev: 2) })
            .Should().Equal(new PvMaskSpan(M(20), M(30), PvHealthMask.Invalid));
    }

    [Fact]
    public void At_the_same_revision_the_later_start_wins_so_an_unclosed_old_interval_stops_matching()
    {
        // the F interval's close was never mirrored (to_at NULL); a newer usable state started at 30
        PvHealthMask.Spans(new[] { Rec(0, null, "INELIGIBLE"), Rec(30, null, "ELIGIBLE") })
            .Should().Equal(new PvMaskSpan(M(0), M(30), PvHealthMask.Invalid));
    }

    [Fact]
    public void Same_start_and_revision_the_later_emission_wins()
    {
        PvHealthMask.Spans(new[] { Rec(0, 30, "INELIGIBLE", emitted: 1), Rec(0, 30, "ELIGIBLE", emitted: 2) }).Should().BeEmpty();
        PvHealthMask.Spans(new[] { Rec(0, 30, "ELIGIBLE", emitted: 1), Rec(0, 30, "INELIGIBLE", emitted: 2) })
            .Should().Equal(new PvMaskSpan(M(0), M(30), PvHealthMask.Invalid));
    }

    [Fact]
    public void Adjacent_spans_merge_only_with_the_same_condition()
    {
        PvHealthMask.Spans(new[] { Rec(0, 10, "INELIGIBLE"), Rec(10, 20, "INELIGIBLE"), Rec(20, 30, "INELIGIBLE", "LIMITED") })
            .Should().Equal(new PvMaskSpan(M(0), M(20), PvHealthMask.Invalid), new PvMaskSpan(M(20), M(30), PvHealthMask.FunctionCheck));
    }

    [Fact]
    public void The_sweep_starts_at_its_lower_bound()
    {
        // rows that ended before the bound were not fetched: nothing before it is claimed
        PvHealthMask.Spans(new[] { Rec(0, 100, "INELIGIBLE") }, M(40))
            .Should().Equal(new PvMaskSpan(M(40), M(100), PvHealthMask.Invalid));
    }

    [Fact]
    public void A_long_lane_history_is_swept_correctly()
    {
        // 2000 alternating 1-minute states (a chatty device): every odd minute is masked
        var recs = Enumerable.Range(0, 2000).Select(k => Rec(k, k + 1, k % 2 == 1 ? "INELIGIBLE" : "ELIGIBLE")).ToList();
        var spans = PvHealthMask.Spans(recs);
        spans.Should().HaveCount(1000);
        spans.Should().OnlyContain(s => (s.To!.Value - s.From) == TimeSpan.FromMinutes(1) && (int)(s.From - T0).TotalMinutes % 2 == 1);
    }

    [Fact]
    public void A_window_is_masked_when_it_overlaps_a_span_half_open()
    {
        var spans = new[] { new PvMaskSpan(M(10), M(20), PvHealthMask.Invalid) };
        PvHealthMask.Covers(spans, M(5), M(10)).Should().BeFalse("the window ends where the span starts");
        PvHealthMask.Covers(spans, M(20), M(25)).Should().BeFalse("the window starts where the span ends");
        PvHealthMask.Covers(spans, M(5), M(11)).Should().BeTrue();
        PvHealthMask.Covers(spans, M(19), M(25)).Should().BeTrue();
        PvHealthMask.Covers(spans, M(12), M(15)).Should().BeTrue("inside");
        PvHealthMask.Covers(spans, M(0), M(60)).Should().BeTrue("around");
        PvHealthMask.Covers(spans, M(0), null).Should().BeFalse("no window end: served as before");
        PvHealthMask.Covers(spans, null, M(10)).Should().BeTrue("no start: the instant window_end");
        PvHealthMask.Covers(spans, null, M(20)).Should().BeFalse();
        PvHealthMask.Covers(new[] { new PvMaskSpan(M(10), null, PvHealthMask.FunctionCheck) }, M(500), M(501)).Should().BeTrue("open span");
        PvHealthMask.Covers(Array.Empty<PvMaskSpan>(), M(0), M(60)).Should().BeFalse();
    }

    [Fact]
    public void Window_lengths_come_from_the_catalogue()
    {
        PvHealthMask.WindowLength("1m").Should().Be(TimeSpan.FromMinutes(1));
        PvHealthMask.WindowLength("60m").Should().Be(TimeSpan.FromMinutes(60));
        PvHealthMask.WindowLength("2d").Should().BeNull();
    }

    [Fact]
    public void Without_spans_the_read_is_the_unchanged_short_sql()
    {
        var (sql, param) = KpiReads.ShortQuery(Array.Empty<PvMaskSpan>(), "L1", "5m", null, null, null, 12);
        sql.Should().BeSameAs(KpiSql.Short);
        param.GetType().GetProperties().Select(p => p.Name).Should().BeEquivalentTo("loopId", "resolution", "from", "to", "limit", "before");
    }

    [Fact]
    public void With_spans_the_masked_sql_gets_the_span_arrays()
    {
        var spans = new[] { new PvMaskSpan(M(10), M(20), PvHealthMask.Invalid), new PvMaskSpan(M(30), null, PvHealthMask.FunctionCheck) };
        var (sql, param) = KpiReads.ShortQuery(spans, "L1", "5m", null, null, null, 12);
        sql.Should().BeSameAs(KpiSql.ShortMasked);
        var p = param.GetType();
        ((DateTime[])p.GetProperty("maskFrom")!.GetValue(param)!).Should().Equal(M(10), M(30));
        var to = (DateTime[])p.GetProperty("maskTo")!.GetValue(param)!;
        to.Should().Equal(M(20), PvHealthMask.OpenEnd);
        to.Should().OnlyContain(t => t.Kind == DateTimeKind.Utc);
    }

    [Fact]
    public void The_masked_sql_is_the_short_sql_plus_the_filter_before_the_limit()
    {
        KpiSql.Short.Should().NotContain("@maskFrom");
        KpiSql.ShortMasked.Should().Contain(KpiSql.ShortMaskFilter.Trim());
        KpiSql.ShortMasked.Replace(KpiSql.ShortMaskFilter + "\n", "").Should().Be(KpiSql.Short);
        KpiSql.ShortMasked.IndexOf("NOT EXISTS", StringComparison.Ordinal)
            .Should().BeLessThan(KpiSql.ShortMasked.IndexOf("LIMIT @limit", StringComparison.Ordinal));
        KpiSql.Short.Should().EndWith("ORDER BY window_end DESC NULLS LAST LIMIT @limit");
    }

    [Fact]
    public void The_lane_sql_reads_the_engines_pv_lane_only()
    {
        PvHealthMask.LaneSql.Should().Contain("c.signal_role = 'PV'")
            .And.Contain("c.health_mode IS NOT NULL")
            .And.Contain("c.eligibility <> 'NOT_CONFIGURED'")
            .And.Contain("lower(c.loop_id) = lower(@loopId)")
            .And.Contain("x.eligibility = 'INELIGIBLE'");
    }

    [Fact]
    public void The_mask_range_covers_every_window_the_read_can_return()
    {
        var from = new DateTimeOffset(M(100));
        var (lo, hi) = KpiReads.MaskRange("15m", from, new DateTimeOffset(M(200)), new DateTimeOffset(M(150)));
        lo.Should().Be(M(85), "a 15m window ending at `from` starts 15 minutes earlier");
        hi.Should().Be(M(150), "before is tighter than to");
        KpiReads.MaskRange("15m", null, new DateTimeOffset(M(200)), null).Should().Be(((DateTime?)null, (DateTime?)M(200).AddMilliseconds(1)));
        KpiReads.MaskRange("15m", null, null, null).Should().Be(((DateTime?)null, (DateTime?)null));
    }

    // ── historian part (layout v2): masked windows are skipped there too ────────────────────────────────────────────

    private static readonly TimeSpan Step = TimeSpan.FromMinutes(5);

    /// <summary>Historian points (window ends) at End - k*Step for k in [0, Points), honouring from ≤ time &lt; before, newest first.</summary>
    private sealed class FakeIotDb : IIotDbReader
    {
        public static readonly DateTime End = M(600);
        public readonly List<(long? Before, int Limit)> Calls = new();
        public int Points { get; init; } = 40;

        public Task<IotDbRows> ReadNewestAsync(string device, IReadOnlyList<string> columns, long? fromMs, long? beforeMs,
            int limit, string? predicate, CancellationToken ct)
        {
            Calls.Add((beforeMs, limit));
            var rows = Enumerable.Range(0, Points)
                .Select(k => new DateTimeOffset(End - k * Step).ToUnixTimeMilliseconds())
                .Where(ms => (fromMs is null || ms >= fromMs) && (beforeMs is null || ms < beforeMs))
                .OrderByDescending(ms => ms).Take(limit)
                .Select(ms => new IotDbRow(ms, new Dictionary<string, object?> { ["mae"] = 1.0 })).ToList();
            return Task.FromResult(new IotDbRows(rows, false, null));
        }
    }

    private static KpiHistoryReader Reader(FakeIotDb fake) =>
        new(fake, Options.Create(new IotDbWriteOptions { Layout = "v2", KpiDatabase = "root.k", ShortKpiDatabase = "root.ks" }));

    private static DateTime EndOf(object row) => (DateTime)((IDictionary<string, object?>)row)["window_end"]!;

    [Fact]
    public async Task Without_a_mask_the_historian_is_read_once_as_before()
    {
        var fake = new FakeIotDb();
        var r = await Reader(fake).ExtendKpisAsync("L1", "5m", false, null, null, null, 6, new List<object>(), default,
            Array.Empty<PvMaskSpan>());
        fake.Calls.Should().ContainSingle();
        r.Rows.Should().HaveCount(6);
        r.Cursor.Should().BeNull();
    }

    [Fact]
    public async Task Masked_historian_windows_are_skipped_and_the_page_is_refilled()
    {
        var fake = new FakeIotDb();
        // windows (5m, end = start + 5) ending at 600, 595, ... ; mask [586, 595) hits the windows ending 595 and 590
        var mask = new[] { new PvMaskSpan(M(586), M(595), PvHealthMask.Invalid) };
        var r = await Reader(fake).ExtendKpisAsync("L1", "5m", false, null, null, null, 6, new List<object>(), default, mask);

        r.Rows.Select(EndOf).Should().Equal(M(600), M(585), M(580), M(575), M(570), M(565));
        r.HistorianCount.Should().Be(6);
        fake.Calls.Should().HaveCount(2);
        fake.Calls[1].Should().Be((new DateTimeOffset(M(575)).ToUnixTimeMilliseconds(), 2));
        r.Cursor.Should().BeNull("the page is full: the usual cursor applies");
    }

    [Fact]
    public async Task A_long_masked_stretch_stops_after_the_read_cap_with_a_cursor()
    {
        var fake = new FakeIotDb();
        var mask = new[] { new PvMaskSpan(M(0), M(10_000), PvHealthMask.FunctionCheck) };   // every window masked
        var r = await Reader(fake).ExtendKpisAsync("L1", "5m", false, null, null, null, 3, new List<object>(), default, mask);

        r.Rows.Should().BeEmpty();
        fake.Calls.Should().HaveCount(KpiHistoryReader.MaxMaskedReads);
        r.Cursor.Should().Be(new DateTimeOffset(FakeIotDb.End - (KpiHistoryReader.MaxMaskedReads * 3 - 1) * Step),
            "the next page continues below the oldest point read");
    }

    [Fact]
    public async Task The_end_of_the_historian_stops_the_refill_without_a_cursor()
    {
        var fake = new FakeIotDb { Points = 4 };
        var mask = new[] { new PvMaskSpan(M(0), M(10_000), PvHealthMask.Invalid) };
        var r = await Reader(fake).ExtendKpisAsync("L1", "5m", false, null, null, null, 6, new List<object>(), default, mask);
        r.Rows.Should().BeEmpty();
        fake.Calls.Should().ContainSingle("the first read came back short: nothing older");
        r.Cursor.Should().BeNull();
    }

    [Fact]
    public async Task Long_reads_ignore_the_mask()
    {
        var fake = new FakeIotDb();
        var mask = new[] { new PvMaskSpan(M(0), M(10_000), PvHealthMask.Invalid) };
        var r = await Reader(fake).ExtendKpisAsync("L1", "12h", true, null, null, null, 3, new List<object>(), default, mask);
        r.Rows.Should().HaveCount(3);
    }
}
