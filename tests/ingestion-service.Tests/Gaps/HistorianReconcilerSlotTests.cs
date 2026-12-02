using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-241: the daily historian check judges an hour by the 5 s slots our historian holds, the rule the backfill
/// fills by, not by its row count. Plant fact (1 Dec): live wrote 573 rows in 573 of 720 slots in a normal hour. Now is
/// 10:30 UTC, so the checked hours are the 72 ending at 08:00; the loops have data from hour 60 on (the first hour with
/// data is never checked).</summary>
public class HistorianReconcilerSlotTests
{
    private const long Hour = 3_600_000;
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 30, 0, TimeSpan.Zero);
    private static readonly long To = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long From = To - 72 * Hour;

    private readonly FakeGapStore _gaps = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();

    /// <summary>One hour of rows: the first <paramref name="slots"/> 5 s slots hold a row at +1 s; the first
    /// rows - slots of them hold a second one at +3 s.</summary>
    private static IEnumerable<long> HourRows(long hour, int slots, int rows) =>
        Enumerable.Range(0, slots).SelectMany(k => k < rows - slots
            ? new[] { hour + k * 5000L + 1000, hour + k * 5000L + 3000 }
            : new[] { hour + k * 5000L + 1000 });

    private void Loop(string id, Dictionary<int, (int Slots, int Rows)>? special = null)
    {
        _registry.Loops.Add(Bf.Loop(id));
        for (var h = 60; h < 72; h++)
        {
            var (slots, rows) = special is not null && special.TryGetValue(h, out var s) ? s : (720, 720);
            _ours.Add(id, HourRows(From + h * Hour, slots, rows));
        }
    }

    private Task<int> RunAsync() => new HistorianReconciler(_gaps, _ours, new Sources(), new Catalog(_registry),
        _registry, new FakeRunClock { UtcNow = Now }, new ReconcileOptions(TimeSpan.FromHours(1), 3), new GapOptions(),
        NullLogger<HistorianReconciler>.Instance).RunOnceAsync(default);

    [Fact]
    public async Task An_hour_is_judged_by_its_slots_not_its_rows()
    {
        Loop("A", new() { [65] = (640, 760), [68] = (573, 573) });    // 760 rows look complete by rows; 640 slots do not
        Loop("B", new() { [66] = (720, 1228), [67] = (690, 690) });   // 1,228 rows in 720 slots, 690 slots (95.8 %): complete
        Loop("C");

        await RunAsync();

        _gaps.Rows.Select(r => (r.LoopId, r.StartMs, r.EndMs)).Order().Should().Equal(
            ("A", From + 65 * Hour, (long?)(From + 66 * Hour)), ("A", From + 68 * Hour, (long?)(From + 69 * Hour)));
        _gaps.Rows.Should().OnlyContain(r => r.Origin == GapOrigins.Reconcile && r.State == GapStates.Closed);
    }

    [Fact]
    public async Task An_hour_of_573_rows_in_573_slots_counts_573_of_720()
    {
        Loop("A", new() { [68] = (573, 573) });

        var slots = BackfillSlots.PerHour(BackfillSlots.Occupied(await _ours.SlotCountsAsync("A", From, To, 5, default)), From, To, 5);

        slots[From + 68 * Hour].Should().Be(573);
        slots[From + 67 * Hour].Should().Be(720);
        ReconcileRules.MissingHours(slots, From, To, 720).Should().Equal(From + 68 * Hour);
    }

    [Fact]
    public async Task Our_historian_counts_pv_per_slot_never_reading_raw_rows()
    {
        var hour = From + 68 * Hour;
        // count(pv) per 5 s window: hour 1 has 573 slots with one row, hour 2 has 700 slots of which 60 hold two.
        var counts = Enumerable.Range(0, 720).Select(k => k < 573 ? 1 : 0)
            .Concat(Enumerable.Range(0, 720).Select(k => k < 60 ? 2 : k < 700 ? 1 : 0)).ToArray();
        var handler = new WindowsHandler(counts);
        var presence = HistorianPresence.FromConfig(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["IotDb:LoopRootPrefix"] = "root.hdpev2.cpm" }).Build(), new HttpClient(handler));

        var slots = await presence.SlotCountsAsync("FIC101", hour, hour + 2 * Hour, 5, default);

        BackfillSlots.PerHour(BackfillSlots.Occupied(slots), hour, hour + 2 * Hour, 5)
            .Should().Equal(new Dictionary<long, int> { [hour] = 573, [hour + Hour] = 700 });
        slots.Values.Sum().Should().Be(573 + 760, "the counts also give the rows");
        handler.Calls.Should().ContainSingle().Which.Should().Be(
            ($"SELECT count(pv) FROM root.hdpev2.cpm.FIC101 GROUP BY ([{hour}, {hour + 2 * Hour}), 5s)", 1441));
    }

    [Fact]
    public async Task A_day_of_our_slots_is_two_12_hour_statements()
    {
        var handler = new WindowsHandler(Array.Empty<int>());
        var presence = HistorianPresence.FromConfig(new ConfigurationBuilder().Build(), new HttpClient(handler));

        await presence.SlotCountsAsync("FIC101", From, From + 24 * Hour, 5, default);

        handler.Calls.Select(c => c.RowLimit).Should().Equal(8641, 8641);
        handler.Calls.Should().OnlyContain(c => c.Sql.StartsWith("SELECT count(pv) FROM ") && c.Sql.EndsWith("), 5s)"));
    }

    /// <summary>Answers each GROUP BY with one window per 5 s from its start, counts taken in order from
    /// <paramref name="counts"/> (0 once they run out).</summary>
    private sealed class WindowsHandler(int[] counts) : HttpMessageHandler
    {
        public readonly List<(string Sql, int RowLimit)> Calls = new();
        private int _next;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var sql = body.GetProperty("sql").GetString()!;
            Calls.Add((sql, body.GetProperty("row_limit").GetInt32()));
            var m = System.Text.RegularExpressions.Regex.Match(sql, @"GROUP BY \(\[(\d+), (\d+)\), 5s\)");
            var (a, b) = (long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value));
            var windows = Enumerable.Range(0, (int)((b - a) / 5000)).ToList();
            var json = $"{{\"expressions\":[\"count(root.hdpev2.cpm.FIC101.pv)\"],\"timestamps\":[{string.Join(',', windows.Select(i => a + i * 5000L))}]," +
                       $"\"values\":[[{string.Join(',', windows.Select(_ => _next < counts.Length ? counts[_next++] : 0))}]]}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Sources : IReconcileSources
    {
        public Task<IReadOnlyList<ReconcileSource>> ActiveAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReconcileSource>>(new[] { new ReconcileSource(GapRig.Source, 5) });
    }

    private sealed class Catalog(FakeRegistry registry) : ILoopFeedState
    {
        public Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(registry.Loops.ToDictionary(l => l.LoopId,
                _ => Now.ToUnixTimeMilliseconds(), StringComparer.OrdinalIgnoreCase));
    }
}
