using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.Tests.IngestionService.Backfill;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.2: the scheduler over the fake gap register, the fake run register, a registry, an OT
/// history that answers counts from a function, and a fake wall clock. The gaps belong to the live MQTT source
/// <see cref="Live"/>; automatic runs read the OT IoTDB source <see cref="Ot"/>.</summary>
internal sealed class AutoBackfillRig
{
    public const long Minute = 60_000;
    public const long Hour = 3_600_000;
    public static readonly TimeSpan Check = TimeSpan.FromMinutes(15);
    public static readonly Guid Live = GapRig.Source;
    public static readonly Guid Ot = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000236");

    public readonly FakeGapStore Gaps;
    public readonly FakeRunStore Runs = new();
    public readonly FakeRegistry Registry = new();
    public readonly FakeRunClock Clock = new();
    public readonly CountingOtSource Sources = new();
    public readonly List<Guid> OtSources = new() { Ot };
    /// <summary>ingestion.loop_state per live source (config_id -> loop ids); no entry = a row for every registry loop
    /// (as at the plant). An empty list = a source without rows.</summary>
    public readonly Dictionary<Guid, List<string>> SourceLoops = new();
    /// <summary>CHG-253: loop_state.last_emitted_ts_ms per loop; a loop not listed was delivering just now (the clock).</summary>
    public readonly Dictionary<string, long> LastEmitted = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Replaces <see cref="Sources"/> as the OT source factory when set.</summary>
    public IBackfillSourceFactory? SourceFactory;
    public readonly List<(DataGap Gap, string Reason)> Notices = new();
    public AutoBackfillOptions Options = new(AutoEnabled: true);
    public BackfillOptions Backfill = new();   // CHG-228 Task 1.5c: Backfill:RecalcMode under test

    public AutoBackfillRig(params string[] loops) : this(new FakeGapStore(), loops) { }

    public AutoBackfillRig(FakeGapStore gaps, params string[] loops)
    {
        Gaps = gaps;
        foreach (var loop in loops.Length == 0 ? new[] { "FIC101", "FIC102", "FIC103" } : loops)
            Registry.Loops.Add(Bf.Loop(loop));
        Runs.Now = () => Clock.UtcNow.UtcDateTime;
    }

    public long NowMs => Clock.UtcNow.ToUnixTimeMilliseconds();

    public AutoBackfillScheduler Scheduler() => new(Gaps, Runs, SourceFactory ?? Sources, Registry, new Catalog(OtSources),
        FeedState, new Notifier(Notices), Clock, Options, new GapOptions(), Backfill,
        NullLogger<AutoBackfillScheduler>.Instance);

    /// <summary>FIC001 stops at t0, the other nine at t0 + 4 min. At t0 + 12.5 min only FIC001's gap is open (opened at
    /// t0 + 10 min); the others open at t0 + 14 min, inside the 5 minute window, so the merge replaces FIC001's row.</summary>
    public static async Task<DataGap> FirstLoopGapThenOthersSilentAsync(GapRig live)
    {
        var loops = GapRig.Loops(10);
        live.Live(loops);
        var t0 = live.Now;
        await live.RunUntil(t0 + 4 * Minute, loops[1..]);
        await live.RunUntil(t0 + 12 * Minute + 30_000);
        return live.Single();
    }

    public Task CheckAsync() => Scheduler().CheckOnceAsync(default);

    /// <summary>Checks, then moves the clock on by one check interval.</summary>
    public async Task ChecksAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await CheckAsync();
            Clock.UtcNow += Check;
        }
    }

    public DataGap Add(string? loopId, long startMs, long? endMs, string? state = null, Guid? backfillId = null)
    {
        var gap = new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = Live, LoopId = loopId, StartMs = startMs, EndMs = endMs,
            State = state ?? (endMs is null ? GapStates.Open : GapStates.Closed), Origin = GapOrigins.Live,
            BackfillId = backfillId, CreatedAt = Clock.UtcNow.UtcDateTime.AddHours(-1),
        };
        lock (Gaps.Rows) Gaps.Rows.Add(gap);
        return gap;
    }

    public DataGap Row(Guid gapId)
    {
        lock (Gaps.Rows) return Gaps.Rows.Single(r => r.GapId == gapId);
    }

    /// <summary>The OT side holds this share of every 5 s grid step of every loop.</summary>
    public void OtHolds(double share) =>
        Sources.Count = (_, from, to) => (int)Math.Round(share * BackfillTime.Expected(from, to, 5));

    private sealed class Catalog(List<Guid> ids) : IOtSourceCatalog
    {
        public Task<IReadOnlyList<Guid>> ActiveOtSourcesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(ids.ToList());
    }

    /// <summary>The fake ingestion.loop_state (<see cref="SourceLoops"/>, <see cref="LastEmitted"/>).</summary>
    public ILoopFeedState FeedState => new LoopStates(this);

    private sealed class LoopStates(AutoBackfillRig rig) : ILoopFeedState
    {
        public Task<IReadOnlyDictionary<string, long>> LastEmittedAsync(Guid liveSourceId, CancellationToken ct)
        {
            var ids = rig.SourceLoops.TryGetValue(liveSourceId, out var listed) ? listed
                : rig.Registry.Loops.Select(l => l.LoopId).ToList();
            var last = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids) last[id] = rig.LastEmitted.TryGetValue(id, out var ts) ? ts : rig.NowMs;
            return Task.FromResult<IReadOnlyDictionary<string, long>>(last);
        }
    }

    private sealed class Notifier(List<(DataGap, string)> notices) : IGapNotifier
    {
        public Task NotifyAsync(DataGap gap, string reason, CancellationToken ct)
        {
            notices.Add((gap, reason));
            return Task.CompletedTask;
        }
    }
}

/// <summary>Opens every OT source id as a history that answers per-loop counts from <see cref="Count"/> (one bucket per
/// call: the scheduler only sums them).</summary>
internal sealed class CountingOtSource : IBackfillSourceFactory, IOtHistorySource
{
    public Func<string, long, long, int> Count = (_, _, _) => 0;
    public readonly List<(string Loop, long From, long To)> Counted = new();
    public Exception? CountFails;
    /// <summary>CHG-228 Task 1.2e: the per-loop settings the factory resolved (null = the defaults for every loop).</summary>
    public LoopSettingsPlan? Loops;

    public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct)
    {
        var source = new BackfillSource(dataSourceId, this, new OtIotDbLayout(Bf.Template), new LoopIngestConfig().Resolve());
        return Task.FromResult<BackfillSource?>(Loops is null ? source : source with { Loops = Loops });
    }

    public Task<IReadOnlyList<HourCount>> CountPerHourAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        if (CountFails is not null) throw CountFails;
        Counted.Add((loop.LoopId, fromMs, toMs));
        return Task.FromResult<IReadOnlyList<HourCount>>(new[] { new HourCount(fromMs, Count(loop.LoopId, fromMs, toMs)) });
    }

    public Task<OtDataRange> FirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<IReadOnlySet<long>> PvSlotsAsync(RegistryLoop loop, long fromMs, long toMs, int gridSeconds, CancellationToken ct) =>
        throw new NotSupportedException();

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

/// <summary>The real <see cref="OtHistorySource"/> over a fake OT IoTDB REST endpoint that answers every count query with
/// <see cref="PerHour"/>(parameter) per hour bucket.</summary>
internal sealed class IotDbCountSource : IBackfillSourceFactory
{
    public Func<string, int> PerHour = _ => 0;
    public readonly List<string> Sqls = new();

    public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct)
    {
        var client = new IotDbRestQueryClient(new HttpClient(new Handler(this)),
            new IotDbEndpoint("http://ot-iotdb:18080", "reader", "x"));
        var layout = new OtIotDbLayout(Bf.Template);
        return Task.FromResult<BackfillSource?>(new BackfillSource(dataSourceId, new OtHistorySource(client, layout), layout,
            new LoopIngestConfig().Resolve()));
    }

    private sealed class Handler(IotDbCountSource owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            owner.Sqls.Add(sql);
            var m = Regex.Match(sql, @"FROM (\S+) GROUP BY \(\[(\d+), (\d+)\), 1h\)");
            m.Success.Should().BeTrue("only count queries are expected here: " + sql);
            var param = m.Groups[1].Value.Split('.')[^1].Trim('`');
            var hours = new List<long>();
            for (var h = long.Parse(m.Groups[2].Value); h < long.Parse(m.Groups[3].Value); h += 3_600_000) hours.Add(h);
            var json = $"{{\"expressions\":[\"count(x.value)\"],\"timestamps\":[{string.Join(',', hours)}]," +
                       $"\"values\":[[{string.Join(',', hours.Select(_ => owner.PerHour(param)))}]]}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
