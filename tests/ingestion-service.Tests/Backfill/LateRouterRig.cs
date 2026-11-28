using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.7 - the late-sample router over the in-memory fakes, shared by its test classes.</summary>
internal sealed class LateRig
{
    public const long Min = 60_000;
    public static readonly long T = (Bf.Now - TimeSpan.FromHours(2)).ToUnixTimeMilliseconds();   // on the hour
    public static readonly RegistryLoop Loop = Bf.Loop("FIC101");
    public static readonly LoopIngestSettings Settings = new LoopIngestConfig().Resolve();
    public static readonly LateSource Source = new(Bf.SourceId, "plant-mqtt", Settings);

    public readonly FakeRunStore Store = new();
    public readonly FakeHistorian Ours = new();
    public readonly FakePublisher Publisher = new();
    public readonly FakeRunClock Clock = new();
    public readonly FakeRollup Rollup = new();
    public readonly FakeDlq Dlq = new();

    public BackfillOptions Backfill = Bf.Options;   // CHG-228 Task 1.5c

    public LateSampleRouter Router(int maxBuffered = 20_000) => new(Store, Ours,
        new BackfillVerifier(Store, Ours, Rollup, Clock, Bf.Options, NullLogger.Instance), () => Publisher, Dlq,
        Clock, new LateRoutingOptions(MaxBufferedPerLoop: maxBuffered), Backfill, NullLogger<LateSampleRouter>.Instance);

    /// <summary>PV, SP and OP every 5 s at +1 s (no MODE: it comes from our historian's row).</summary>
    public static List<OtParameterPoint> Burst(long from, long to, params string[] parameters)
    {
        var names = parameters.Length == 0 ? new[] { "PV", "SP", "OP" } : parameters;
        var pts = new List<OtParameterPoint>();
        for (var t = from + 1000; t < to; t += 5000)
            foreach (var p in names) pts.Add(new OtParameterPoint(p, t, p == "PV" ? 40 : p == "SP" ? 42 : 30, null, "GOOD"));
        return pts;
    }

    /// <summary>Our historian's row: PV 39, SP 41, OP 29, MODE AUT.</summary>
    public void SeedRow(long ts, double sp = 41, string loopId = "FIC101")
    {
        if (!Ours.Rows.TryGetValue(loopId, out var rows)) Ours.Rows[loopId] = rows = new List<OtParameterPoint>();
        rows.AddRange(new[]
        {
            new OtParameterPoint("PV", ts, 39, "39", "GOOD"), new OtParameterPoint("SP", ts, sp, null, "GOOD"),
            new OtParameterPoint("OP", ts, 29, "29", "GOOD"), new OtParameterPoint("MODE", ts, null, "AUT", "GOOD"),
        });
    }

    /// <summary>The join the router must perform for these points (seeded with our row before the first one).</summary>
    public List<long> Expected(List<OtParameterPoint> points, string loopId = "FIC101")
    {
        var first = points.Min(p => p.TsMs);
        var seedTs = Ours.Rows[loopId].Where(p => p.TsMs < first).Max(p => p.TsMs);
        return BackfillJoiner.Join(Bf.Loop(loopId), "FCS0101", Ours.Rows[loopId].Where(p => p.TsMs == seedTs)
                .Concat(points.OrderBy(p => p.TsMs)), first, points.Max(p => p.TsMs) + 1, Settings, "x")
            .Select(t => t.EventTsMs).ToList();
    }

    public static void Offer(LateSampleRouter router, IEnumerable<OtParameterPoint> points, string loopId = "FIC101")
    {
        foreach (var p in points) router.Offer(Bf.Loop(loopId), "FCS0101", p, Source);
    }

    public List<BackfillRunRow> LateRuns() => Store.Rows.Where(r => r.Trigger == BackfillTriggers.LateLive).ToList();
    public BackfillRunRow Row(Guid id) => Store.Rows.Single(r => r.BackfillId == id);

    /// <summary>One router pass at Bf.Now + <paramref name="sinceNow"/>, then waits for any VERIFYING step it started.</summary>
    public async Task At(LateSampleRouter router, TimeSpan sinceNow)
    {
        Clock.UtcNow = Bf.Now + sinceNow;
        await router.PumpAsync(default);
        await router.WhenClosedAsync();
    }
}

internal sealed class FakeDlq : ILoopSampleSink
{
    public readonly List<(string Key, DeadLetterRecord Record)> Records = new();
    public bool Enabled => true;
    public Task PublishTupleAsync(LoopTuple tuple, CancellationToken ct) => throw new NotSupportedException();
    public Task PublishDeadLetterAsync(string key, DeadLetterRecord record, CancellationToken ct)
    {
        lock (Records) Records.Add((key, record));
        return Task.CompletedTask;
    }
}
