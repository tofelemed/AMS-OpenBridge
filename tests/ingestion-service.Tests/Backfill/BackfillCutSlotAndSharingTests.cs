using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>v2.10.2 review follow-ups: M-11 a slot the range cuts counts in the preview only when the run can fill it
/// (preview to-load = what the run publishes); M-12 one caller's cancel or time-out never reaches the other callers of a
/// shared SHOW DEVICES; M-13 the endpoint gate never loses or adds a place.</summary>
public class BackfillCutSlotAndSharingTests
{
    private static readonly long F = Bf.FromMs;   // 08:00:00Z, on the 5 s grid

    /// <summary>Off-grid ranges at g = 5 s (offsets in ms from 08:00:00). For example 0-12 s has three slots: 0-5, 5-10 and
    /// 10-12 (cut). Rule: a cut slot counts only when OT PV lies in its part inside the range and, for a slot cut by the
    /// end, none lies after the end up to the slot's end (the run joins the slot at its end, and that newer point is
    /// outside the range), and our side holds no row anywhere in the slot (the run's occupancy rule).</summary>
    [Theory]
    [InlineData(0, 12_000, new long[] { 1000, 6000, 11_000 }, new long[0], 3)]           // PV in 10-12: filled
    [InlineData(0, 12_000, new long[] { 1000, 6000, 13_000 }, new long[0], 2)]           // PV only after the end
    [InlineData(0, 12_000, new long[] { 1000, 6000, 11_000, 13_500 }, new long[0], 2)]   // the joined point is past the end
    [InlineData(0, 12_000, new long[] { 1000, 6000, 11_000 }, new long[] { 14_000 }, 2)] // we hold a row in that slot
    [InlineData(2000, 10_000, new long[] { 1000, 6000 }, new long[0], 1)]                // PV only before the start
    [InlineData(2000, 10_000, new long[] { 3000, 6000 }, new long[0], 2)]                // PV in the covered part
    public async Task M11_a_cut_slot_counts_only_when_the_run_can_fill_it(long fromOff, long toOff, long[] pv, long[] ours, int fills)
    {
        var sources = new FakeSources();
        var historian = new FakeHistorian();
        var registry = new FakeRegistry();
        var store = new FakeRunStore();
        var publisher = new FakePublisher();
        registry.Loops.Add(Bf.Loop("FIC101"));
        var seed = F - Bf.Hour;
        sources.History.Points["FIC101"] = new[] { new OtParameterPoint("SP", seed, 45, "45", "GOOD"),
                new OtParameterPoint("OP", seed, 30, "30", "GOOD"), new OtParameterPoint("MODE", seed, 1, "1", "GOOD") }
            .Concat(pv.Select(o => new OtParameterPoint("PV", F + o, 40, "40", "GOOD"))).ToList();
        historian.Add("FIC101", ours.Select(o => F + o));
        var (from, to) = (F + fromOff, F + toOff);
        var api = new BackfillApi(store, sources, registry, new BackfillPreviewer(historian), new FakeRunClock(), Bf.Options, new FakeAudit());

        var r = await api.PreviewAsync(new BackfillRequest(Bf.SourceId, new[] { "FIC101" },
            DateTimeOffset.FromUnixTimeMilliseconds(from), DateTimeOffset.FromUnixTimeMilliseconds(to)), default);
        await store.TryStartAsync(new NewBackfillRun(Bf.SourceId, new[] { "FIC101" }, from, to, BackfillTriggers.Manual, "t"), default);
        var clock = new FakeRunClock { OnDelay = _ => historian.Add("FIC101", publisher.Delivered.Select(t => t.EventTsMs)) };
        await new BackfillRunner(store, sources, registry, historian, new BackfillPreviewer(historian), () => publisher,
            new FakeRollup(), clock, Bf.Options, NullLogger<BackfillRunner>.Instance).RunOnceAsync(default);

        ((BackfillPreviewResult)((IValueHttpResult)r).Value!).Loops.Single().Hours.Sum(h => h.ToLoad).Should().Be(fills);
        publisher.Delivered.Should().HaveCount(fills, "the preview's to-load is what the run publishes");
        publisher.Delivered.Should().OnlyContain(t => t.EventTsMs >= from && t.EventTsMs < to);
    }

    [Fact]
    public async Task M11_the_OT_reader_checks_a_cut_slot_inside_and_after_the_end()
    {
        var sqls = new List<string>();
        var handler = new Answer(sqls, sql =>
        {
            var m = Regex.Match(sql, @"GROUP BY \(\[(\d+), (\d+)\), (\d+)(ms|s)\)");
            var (a, b) = (long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value));
            if (m.Groups[4].Value == "s") return Windows(a, 5000, 1, 1, 2);                // 08:00:00, :05, :10
            return Windows(a, b - a, 1);                                                    // PV inside, and PV after the end
        });
        var source = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(handler), new IotDbEndpoint("http://ot:1", "r", "x")),
            new OtIotDbLayout(Bf.Template));

        var slots = await source.PvSlotsAsync(Bf.Loop("FIC101"), F, F + 12_000, 5, default);

        slots.Should().BeEquivalentTo(new[] { F, F + 5000 }, "PV after 12 s would be the joined sample of slot 10-15");
        sqls.Should().Contain(s => s.EndsWith($"GROUP BY ([{F + 10_000}, {F + 12_000}), 2000ms)"))
            .And.Contain(s => s.EndsWith($"GROUP BY ([{F + 12_000}, {F + 15_001}), 3001ms)"));
    }

    private static string Windows(long start, long step, params int[] counts) =>
        $"{{\"expressions\":[\"count(x.value)\"],\"timestamps\":[{string.Join(',', counts.Select((_, i) => start + i * step))}]," +
        $"\"values\":[[{string.Join(',', counts)}]]}}";

    private sealed class Answer(List<string> sqls, Func<string, string> reply, int delayMs = 0) : HttpMessageHandler
    {
        public int Shows;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            lock (sqls) sqls.Add(sql);
            if (sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal)) Interlocked.Increment(ref Shows);
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(sql), Encoding.UTF8, "application/json") };
        }
    }

    private const string Listing = "{\"column_names\":[\"Device\"],\"values\":[[\"root.traverse.ua.cpa.U1.FIC10401\"]]}";

    [Fact]
    public async Task M12_a_caller_that_cancels_does_not_cancel_the_shared_listing_for_the_others()
    {
        var handler = new Answer(new List<string>(), _ => Listing, delayMs: 300);
        var client = new IotDbRestQueryClient(new HttpClient(handler), new IotDbEndpoint("http://ot-m12a:1", "r", "x"));
        var directory = new OtDeviceDirectory();
        using var aCancels = new CancellationTokenSource(50);

        var a = directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", client, aCancels.Token);
        var b = directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", client, default);

        await FluentActions.Awaiting(() => a).Should().ThrowAsync<OperationCanceledException>();
        (await b).Should().ContainSingle();
        handler.Shows.Should().Be(1);
    }

    [Fact]
    public async Task M12_a_callers_statement_timeout_is_its_own_wait_not_the_listings()
    {
        var handler = new Answer(new List<string>(), _ => Listing, delayMs: 300);
        var plain = new IotDbRestQueryClient(new HttpClient(handler), new IotDbEndpoint("http://ot-m12b:1", "r", "x"));
        var directory = new OtDeviceDirectory();

        var a = directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", plain.WithStatementTimeout(TimeSpan.FromMilliseconds(100)), default);
        var b = directory.DevicesOfAsync("src", "root.traverse.ua.cpa", "FIC10401", plain, default);

        (await FluentActions.Awaiting(() => a).Should().ThrowAsync<IotDbException>()).Which.IsStatementTimeout.Should().BeTrue();
        (await b).Should().ContainSingle();
        handler.Shows.Should().Be(1);
    }

    [Fact]
    public async Task M13_a_caller_cancelled_while_queued_at_the_gate_neither_loses_nor_adds_a_place()
    {
        var release = new TaskCompletionSource();
        var handler = new Gated(release.Task);
        var gate = IotDbGates.For("http://ot-m13:1", 1);
        var client = new IotDbRestQueryClient(new HttpClient(handler), new IotDbEndpoint("http://ot-m13:1", "r", "x")).WithGate(gate);
        using var cancel = new CancellationTokenSource();

        var first = client.ColumnAsync("SHOW DEVICES root.a.**", "Device", default);   // holds the only place
        var queued = client.ColumnAsync("SHOW DEVICES root.b.**", "Device", cancel.Token);
        cancel.Cancel();
        await FluentActions.Awaiting(() => queued).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        await first;

        gate.CurrentCount.Should().Be(1);
        var timedOut = client.WithStatementTimeout(TimeSpan.FromMilliseconds(100));
        handler.Stall = true;
        (await FluentActions.Awaiting(() => timedOut.ColumnAsync("SHOW DEVICES root.c.**", "Device", default))
            .Should().ThrowAsync<IotDbException>()).Which.IsStatementTimeout.Should().BeTrue();
        gate.CurrentCount.Should().Be(1, "a statement that timed out gives its place back");
    }

    private sealed class Gated(Task release) : HttpMessageHandler
    {
        public bool Stall;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Stall) await Task.Delay(Timeout.Infinite, ct);
            await release.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Listing, Encoding.UTF8, "application/json") };
        }
    }
}
