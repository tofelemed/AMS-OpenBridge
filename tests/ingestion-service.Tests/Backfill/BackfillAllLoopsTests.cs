using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-245 (DEF-3, owner decision Q3): "All loops" is an explicit flag the server expands to the active loops; an
/// empty list never means all. Fleet Check: the preview reads loops with bounded concurrency.</summary>
public class BackfillAllLoopsTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();

    public BackfillAllLoopsTests()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _registry.Loops.Add(Bf.Loop("FIC102", active: false));
        _registry.Loops.Add(Bf.Loop("FIC103"));
    }

    private BackfillApi Api(IBackfillSourceFactory? sources = null, IHistorianPresence? ours = null) =>
        new(_store, sources ?? _sources, _registry, new BackfillPreviewer(ours ?? _ours), new FakeRunClock(), Bf.Options,
            new FakeAudit());

    private static BackfillRequest All(string[]? loopIds = null) =>
        new(Bf.SourceId, loopIds, Bf.From, Bf.From.AddHours(1), AllLoops: true);

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode!.Value;
    private static string Body(IResult r) => JsonSerializer.Serialize(((IValueHttpResult)r).Value);

    [Fact]
    public async Task Preview_all_loops_expands_to_every_active_registry_loop()
    {
        var r = await Api().PreviewAsync(All(), default);

        Status(r).Should().Be(200);
        var p = (BackfillPreviewResult)((IValueHttpResult)r).Value!;
        p.Loops.Select(l => l.LoopId).Should().Equal("FIC101", "FIC103");
        p.Skipped.Should().BeEmpty("a retired loop is not part of All loops, and no text becomes a loop id");
    }

    [Fact]
    public async Task All_loops_with_an_empty_list_is_accepted()
    {
        Status(await Api().PreviewAsync(All(Array.Empty<string>()), default)).Should().Be(200);
    }

    [Fact]
    public async Task All_loops_together_with_loop_ids_is_400()
    {
        var r = await Api().PreviewAsync(All(new[] { "FIC101" }), default);

        Status(r).Should().Be(400);
        Body(r).Should().Contain(BackfillRules.BothLoopChoices).And.Contain("loopIds");
        Status(await Api().StartAsync(All(new[] { "FIC101" }), "alice", default)).Should().Be(400);
        _store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Neither_loops_nor_all_loops_is_still_400()
    {
        var r = await Api().PreviewAsync(new BackfillRequest(Bf.SourceId, Array.Empty<string>(), Bf.From, Bf.From.AddHours(1)), default);

        Status(r).Should().Be(400);
        Body(r).Should().Contain("Enter at least one loop");
        Status(await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(1)), "alice", default)).Should().Be(400);
        _store.Rows.Should().BeEmpty("an empty list never starts a fleet-wide load");
    }

    [Fact]
    public async Task Start_all_loops_stores_the_expanded_list()
    {
        var r = await Api().StartAsync(All(), "alice", default);

        Status(r).Should().Be(202);
        _store.Rows.Should().ContainSingle().Which.LoopIds.Should().Equal("FIC101", "FIC103");
    }

    [Fact]
    public void The_request_reads_allLoops_from_camelCase_json()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = $"{{\"dataSourceId\":\"{Bf.SourceId}\",\"fromUtc\":\"2026-11-27T08:00:00Z\",\"toUtc\":\"2026-11-27T09:00:00Z\"";

        var all = JsonSerializer.Deserialize<BackfillRequest>(json + ",\"allLoops\":true}", web)!;
        var listed = JsonSerializer.Deserialize<BackfillRequest>(json + ",\"loopIds\":[\"FIC101\"]}", web)!;

        (all.AllLoops, all.LoopIds).Should().Be((true, (string[]?)null));
        (listed.AllLoops, listed.LoopIds!.Single()).Should().Be((false, "FIC101"));
    }

    [Fact]
    public async Task The_preview_reads_loops_in_parallel_but_never_more_than_six_at_once()
    {
        _registry.Loops.Clear();
        var ids = Enumerable.Range(1, 20).Select(i => $"FIC{i:000}").ToArray();
        foreach (var id in ids) _registry.Loops.Add(Bf.Loop(id));
        var probe = new ConcurrencyProbe();

        var r = await Api(probe, probe).PreviewAsync(All(), default);

        Status(r).Should().Be(200);
        ((BackfillPreviewResult)((IValueHttpResult)r).Value!).Loops.Select(l => l.LoopId).Should().Equal(ids, "in order");
        probe.MaxInFlight.Should().BeGreaterThan(1, "loops are read in parallel").And
            .BeLessThanOrEqualTo(BackfillPreviewer.MaxParallelLoops);
        BackfillPreviewer.MaxParallelLoops.Should().Be(6);
    }

    /// <summary>Both IoTDBs at once: every query waits a little and the most queries in flight together is recorded.</summary>
    private sealed class ConcurrencyProbe : IBackfillSourceFactory, IOtHistorySource, IHistorianPresence
    {
        private int _inFlight;
        private int _max;
        public int MaxInFlight => Volatile.Read(ref _max);

        private async Task<T> Query<T>(T result)
        {
            var now = Interlocked.Increment(ref _inFlight);
            for (var m = Volatile.Read(ref _max); now > m; m = Volatile.Read(ref _max))
                if (Interlocked.CompareExchange(ref _max, now, m) == m) break;
            try { await Task.Delay(15); return result; }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct) => Task.FromResult<BackfillSource?>(
            new BackfillSource(dataSourceId, this, new OtIotDbLayout(Bf.Template), new LoopIngestConfig().Resolve()));

        public Task<IReadOnlyList<HourCount>> CountPerHourAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
            Query<IReadOnlyList<HourCount>>(Array.Empty<HourCount>());
        public Task<OtDataRange> FirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
            Query(new OtDataRange(null, null));
        public Task<IReadOnlySet<long>> PvSlotsAsync(RegistryLoop loop, long fromMs, long toMs, int gridSeconds, CancellationToken ct) =>
            Query<IReadOnlySet<long>>(new HashSet<long>());
        public Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
            Query<IReadOnlySet<long>>(new HashSet<long>());
        public Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(string loopId, long fromMs, long toMs, CancellationToken ct) =>
            Query<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());
        public Task<IReadOnlyDictionary<long, int>> SlotCountsAsync(string loopId, long fromMs, long toMs, int gridSeconds,
            CancellationToken ct) => Query<IReadOnlyDictionary<long, int>>(new Dictionary<long, int>());
        public Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct) =>
            Query<IReadOnlyList<OtParameterPoint>>(Array.Empty<OtParameterPoint>());

        public async IAsyncEnumerable<OtParameterPoint> ReadAsync(RegistryLoop loop, long fromMs, long toMs,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<OtParameterPoint> ReadSeedAsync(RegistryLoop loop, long fromMs,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
