using System.Runtime.CompilerServices;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5 - in-memory stand-ins for Postgres, both IoTDBs, Kafka, the registry and the clock.</summary>
internal static class Bf
{
    public const long Hour = 3_600_000;
    public static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset From = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);
    public static long FromMs => From.ToUnixTimeMilliseconds();
    public static readonly Guid SourceId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    public const string Template = "root.ot.{site}.{area}.{unit}.{loop}.{param}";

    public static RegistryLoop Loop(string id, bool active = true, string? area = "hdpe", string? unit = "u1") =>
        new(id, "uuid-" + id, "marun", area, unit, "FLOW", active);

    public static BackfillRequest Request(DateTimeOffset from, DateTimeOffset to, params string[] loops) =>
        new(SourceId, loops, from, to);

    /// <summary>PV, SP and OP every 5 s at +1 s, MODE once: exactly one live tuple per 5 s grid step.</summary>
    public static List<OtParameterPoint> Series(long fromMs, long toMs)
    {
        var pts = new List<OtParameterPoint> { new("MODE", fromMs, 4, "4", "GOOD") };
        for (var t = fromMs + 1000; t < toMs; t += 5000)
        {
            pts.Add(new OtParameterPoint("PV", t, 40, "40", "GOOD"));
            pts.Add(new OtParameterPoint("SP", t, 42, "42", "GOOD"));
            pts.Add(new OtParameterPoint("OP", t, 30, "30", "GOOD"));
        }
        return pts.OrderBy(p => p.TsMs).ToList();
    }

    public static BackfillOptions Options => new();

    /// <summary>CHG-228 Task 1.2e: FIC101 is fed by a live source on the 5 s grid, FIC201 by one on the 10 s grid.</summary>
    public static LoopSettingsPlan TwoGrids() => new(new LoopIngestConfig { GridSeconds = 2 }.Resolve(), BackfillLoopSettings.NoLiveSource,
        new Dictionary<string, LoopReplaySettings>
        {
            ["FIC101"] = new(new LoopIngestConfig { GridSeconds = 5 }.Resolve(), "live source 'Gateway A'"),
            ["FIC201"] = new(new LoopIngestConfig { GridSeconds = 10 }.Resolve(), "live source 'Gateway B'"),
        });
}

internal sealed class FakeHistory : IOtHistorySource
{
    public readonly Dictionary<string, List<OtParameterPoint>> Points = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Loop, long From, long To)> Reads = new();
    public Exception? CountFails;
    /// <summary>CHG-228 Task 1.2c: the OT side's device check (null = loadable); SkipChecks counts the calls.</summary>
    public Func<RegistryLoop, int, string?>? SkipFor;
    public int SkipChecks;
    /// <summary>A reason makes ReadAsync throw as the device reader does when its listing refreshed after the check.</summary>
    public Func<string?>? ReadUnresolved;
    /// <summary>Final review I4: the next reads throw these, one each (a timeout, a dropped connection).</summary>
    public readonly Queue<Exception> ReadFaults = new();

    public Task<string?> SkipReasonAsync(RegistryLoop loop, CancellationToken ct) =>
        Task.FromResult(SkipFor?.Invoke(loop, ++SkipChecks));

    private IEnumerable<OtParameterPoint> Of(RegistryLoop loop) =>
        Points.TryGetValue(loop.LoopId, out var l) ? l : Enumerable.Empty<OtParameterPoint>();

    public Task<IReadOnlyList<HourCount>> CountPerHourAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        if (CountFails is not null) throw CountFails;
        var list = new List<HourCount>();
        for (var h = fromMs; h < toMs; h += Bf.Hour)
        {
            var end = Math.Min(h + Bf.Hour, toMs);
            var n = Of(loop).Count(x => x.Parameter == OtHistorySource.CountParameter && x.TsMs >= h && x.TsMs < end);
            list.Add(new HourCount(h, n));
        }
        return Task.FromResult<IReadOnlyList<HourCount>>(list);
    }

    /// <summary>CHG-241: the slots meeting [from, to) with a PV point, cut slots by the run's rule (review M-11); not a read
    /// (Reads is untouched).</summary>
    public Task<IReadOnlySet<long>> PvSlotsAsync(RegistryLoop loop, long fromMs, long toMs, int gridSeconds, CancellationToken ct)
    {
        var (a, b) = BackfillSlots.Cover(fromMs, toMs, gridSeconds);
        var pv = Of(loop).Where(p => p.Parameter == OtHistorySource.CountParameter && p.TsMs >= a && p.TsMs < b + 1)
            .Select(p => p.TsMs).ToList();
        var slots = BackfillSlots.Occupied(pv.Where(t => t < b), gridSeconds);
        foreach (var cut in BackfillSlots.CutSlots(fromMs, toMs, gridSeconds))
            if (!BackfillSlots.Fillable(pv.Any(t => t >= cut.InsideFromMs && t < cut.InsideToMs),
                    cut.AfterFromMs is { } f && pv.Any(t => t >= f && t <= cut.AfterToMs!.Value)))
                slots.Remove(cut.Slot);
        return Task.FromResult<IReadOnlySet<long>>(slots);
    }

    public Task<OtDataRange> FirstLastAsync(RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        var inRange = Of(loop).Where(p => OtHistorySource.RangeParameters.Contains(p.Parameter)
                                          && p.TsMs >= fromMs && p.TsMs < toMs).ToList();
        return Task.FromResult(inRange.Count == 0
            ? new OtDataRange(null, null)
            : new OtDataRange(inRange.Min(p => p.TsMs), inRange.Max(p => p.TsMs)));
    }

    public async IAsyncEnumerable<OtParameterPoint> ReadAsync(RegistryLoop loop, long fromMs, long toMs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadUnresolved?.Invoke() is { } gone) throw new OtDeviceUnresolvedException(loop.LoopId, gone);
        if (ReadFaults.TryDequeue(out var fault)) throw fault;
        Reads.Add((loop.LoopId, fromMs, toMs));
        foreach (var p in Of(loop).Where(p => p.TsMs >= fromMs && p.TsMs < toMs)) yield return p;
        await Task.CompletedTask;
    }

    /// <summary>CHG-241 (F5a): ReadSeedAsync calls.</summary>
    public int SeedReads;

    public async IAsyncEnumerable<OtParameterPoint> ReadSeedAsync(RegistryLoop loop, long fromMs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        SeedReads++;
        var seeds = OtHistorySource.ReadParameters
            .Select(p => Of(loop).Where(x => x.Parameter == p && x.TsMs < fromMs).LastOrDefault())
            .Where(x => x is not null).OrderBy(x => x!.TsMs);
        foreach (var s in seeds) yield return s!;
        await Task.CompletedTask;
    }
}

/// <summary>Our historian: the timestamps of pv per loop.</summary>
internal sealed class FakeHistorian : IHistorianPresence
{
    public readonly Dictionary<string, SortedSet<long>> Held = new(StringComparer.OrdinalIgnoreCase);
    public int CountCalls;
    /// <summary>CHG-228 Task 1.7: the next count reads throw these, one each (an outage or an HTTP timeout).</summary>
    public readonly Queue<Exception> CountFaults = new();

    public void Add(string loopId, IEnumerable<long> ts)
    {
        if (!Held.TryGetValue(loopId, out var set)) Held[loopId] = set = new SortedSet<long>();
        foreach (var t in ts) set.Add(t);
    }

    private SortedSet<long> Of(string loopId) => Held.TryGetValue(loopId, out var s) ? s : new SortedSet<long>();

    public Task<IReadOnlyDictionary<long, int>> CountPerHourAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CountCalls++;
        if (CountFaults.TryDequeue(out var fault)) throw fault;
        var d = new Dictionary<long, int>();
        for (var h = fromMs; h < toMs; h += Bf.Hour)
            d[h] = Of(loopId).GetViewBetween(h, Math.Min(h + Bf.Hour, toMs) - 1).Count;
        return Task.FromResult<IReadOnlyDictionary<long, int>>(d);
    }

    public Task<IReadOnlySet<long>> TimestampsAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlySet<long>>(new HashSet<long>(Of(loopId).GetViewBetween(fromMs, toMs - 1)));
    }

    /// <summary>CHG-241: rows per slot over the whole slots meeting [from, to) (empty slots left out); SlotReads counts the calls.</summary>
    public Task<IReadOnlyDictionary<long, int>> SlotCountsAsync(string loopId, long fromMs, long toMs, int gridSeconds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref SlotReads);
        var (a, b) = BackfillSlots.Cover(fromMs, toMs, gridSeconds);
        return Task.FromResult<IReadOnlyDictionary<long, int>>(Of(loopId).GetViewBetween(a, b - 1)
            .GroupBy(t => BackfillSlots.SlotOf(t, gridSeconds)).ToDictionary(g => g.Key, g => g.Count()));
    }

    public int SlotReads;

    /// <summary>CHG-228 Task 1.7: our rows as seed points (PV/SP/OP/VP/MODE), per loop.</summary>
    public readonly Dictionary<string, List<OtParameterPoint>> Rows = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Loop, long Before)> SeedCalls = new();

    public Task<IReadOnlyList<OtParameterPoint>> LastRowBeforeAsync(string loopId, long beforeMs, CancellationToken ct)
    {
        SeedCalls.Add((loopId, beforeMs));
        var older = Rows.TryGetValue(loopId, out var l) ? l.Where(p => p.TsMs < beforeMs).ToList() : new();
        if (older.Count == 0) return Task.FromResult<IReadOnlyList<OtParameterPoint>>(Array.Empty<OtParameterPoint>());
        var newest = older.Max(p => p.TsMs);
        return Task.FromResult<IReadOnlyList<OtParameterPoint>>(older.Where(p => p.TsMs == newest).ToList());
    }
}

/// <summary>Models BackfillSampleProducer's latch (Task 1.4): a failed delivery is remembered; PublishAsync then throws
/// without clearing it, and only a (throwing) FlushAsync clears it. The runner drains once at every run start, so
/// flush 0 of a run is that drain.</summary>
internal sealed class FakePublisher : IBackfillPublisher
{
    public readonly List<LoopTuple> Queued = new();
    public readonly List<LoopTuple> Delivered = new();
    public readonly List<BackfillRunEvent> Events = new();
    public int Flushes;
    public int Offered;
    /// <summary>That flush (0-based, across runs) reports a failed delivery.</summary>
    public int? FailFlushAt;
    /// <summary>That sample (0-based, across runs) is never delivered: its error latches.</summary>
    public int? FailDeliveryAt;
    public Exception? FailEvent;
    public Action<LoopTuple>? OnPublish;
    public Action<int>? AfterFlush;
    /// <summary>Runs after the event is published (recorded): a throw there is a crash after the publish.</summary>
    public Action<BackfillRunEvent>? OnEvent;
    private Exception? _latched;

    /// <summary>A late delivery report of a sample queued earlier (for example by a run that already ended).</summary>
    public void Latch(string why) => _latched = new Exception(why);

    private static Exception Undelivered(Exception e) =>
        new InvalidOperationException("A backfill sample was not delivered to Kafka: " + e.Message, e);

    public Task PublishAsync(LoopTuple tuple, CancellationToken ct)
    {
        if (_latched is not null) throw Undelivered(_latched);   // thrown, not cleared
        if (FailDeliveryAt == Offered++)
        {
            _latched = new Exception("broker down");
            return Task.CompletedTask;
        }
        Queued.Add(tuple);
        OnPublish?.Invoke(tuple);
        return Task.CompletedTask;
    }

    public Task PublishRunEventAsync(BackfillRunEvent evt, CancellationToken ct)
    {
        if (FailEvent is not null) throw FailEvent;
        Events.Add(evt);
        OnEvent?.Invoke(evt);
        return Task.CompletedTask;
    }

    public Task FlushAsync(CancellationToken ct)
    {
        var index = Flushes++;
        var failure = _latched ?? (FailFlushAt == index ? new Exception("broker down") : null);
        _latched = null;                 // a throwing flush clears the latch
        if (failure is not null)
        {
            Queued.Clear();              // this hour's samples count as not delivered
            throw Undelivered(failure);
        }
        Delivered.AddRange(Queued);
        Queued.Clear();
        AfterFlush?.Invoke(index);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRunClock : IBackfillRunClock
{
    public DateTimeOffset UtcNow { get; set; } = Bf.Now;
    public int Delays;
    public Action<int>? OnDelay;

    public Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        UtcNow += delay;
        OnDelay?.Invoke(++Delays);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRegistry : IBackfillRegistry
{
    public readonly List<RegistryLoop> Loops = new();
    /// <summary>Final review I4: the next calls throw these, one each (cplm-api restarting).</summary>
    public readonly Queue<Exception> Faults = new();
    public Task<IReadOnlyList<RegistryLoop>> LoopsAsync(CancellationToken ct) => Faults.TryDequeue(out var fault)
        ? Task.FromException<IReadOnlyList<RegistryLoop>>(fault)
        : Task.FromResult<IReadOnlyList<RegistryLoop>>(Loops);
}

internal sealed class FakeSources : IBackfillSourceFactory
{
    public readonly FakeHistory History = new();
    public Exception? OpenFails;
    /// <summary>CHG-228 Task 1.2e: the per-loop settings the factory resolved (null = the defaults for every loop).</summary>
    public LoopSettingsPlan? Loops { get; init; }
    public Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct) =>
        OpenFails is not null ? throw OpenFails : Task.FromResult(dataSourceId == Bf.SourceId ? Source() : null);

    private BackfillSource Source()
    {
        var source = new BackfillSource(Bf.SourceId, History, new OtIotDbLayout(Bf.Template), new LoopIngestConfig().Resolve());
        return Loops is null ? source : source with { Loops = Loops };
    }
}

internal sealed class FakeRollup : IRollupRebuilder
{
    public readonly List<(string Loop, long From, long To)> Calls = new();
    public Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct)
    {
        Calls.Add((loopId, fromMs, toMs));
        return Task.CompletedTask;
    }
}

internal sealed class FakeAudit : IAuditEmitter
{
    public readonly List<string> Events = new();
    public void Emit(string eventType, string userId, string entityId, object? after = null) => Events.Add(eventType);
}

/// <summary>The run register in memory, with the same start rule and resume hand-over as the Postgres store.</summary>
internal sealed class FakeRunStore : IBackfillRunStore
{
    public readonly List<BackfillRunRow> Rows = new();
    public readonly List<BackfillRunHour> Hours = new();
    public Func<DateTime> Now = () => Bf.Now.UtcDateTime;

    private static BackfillRunRow Copy(BackfillRunRow r) => new()
    {
        BackfillId = r.BackfillId, DataSourceId = r.DataSourceId, LoopIds = r.LoopIds.ToArray(), FromMs = r.FromMs,
        ToMs = r.ToMs, Mode = r.Mode, State = r.State, Trigger = r.Trigger, ReadCount = r.ReadCount,
        PublishedCount = r.PublishedCount, SkippedCount = r.SkippedCount, Cursor = r.Cursor,
        HasPreview = r.Preview is not null, PreviewSkipped = SkippedOf(r.Preview), Error = r.Error, CreatedBy = r.CreatedBy,
        CreatedAt = r.CreatedAt, FinishedAt = r.FinishedAt, GapIds = r.GapIds?.ToArray(),
    };

    /// <summary>The store's <c>(preview -> 'skipped')::text</c>: the preview's skipped list as JSON, null without a preview.</summary>
    private static string? SkippedOf(string? preview)
    {
        if (preview is null) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(preview);
        return doc.RootElement.TryGetProperty("skipped", out var skipped) ? skipped.GetRawText() : null;
    }

    private BackfillRunRow? Find(Guid id) => Rows.FirstOrDefault(r => r.BackfillId == id);

    public Task<StartResult> TryStartAsync(NewBackfillRun run, CancellationToken ct)
    {
        var decision = BackfillStartRule.Decide(run.Trigger, Rows.Count(r => BackfillStates.IsActive(r.State)));
        if (decision == StartDecision.Conflict) return Task.FromResult(new StartResult(decision, null));
        var carry = BackfillStartRule.ResumeFor(run, Rows.Where(r => BackfillStartRule.SameRequest(r, run))
            .OrderByDescending(r => r.CreatedAt).FirstOrDefault());
        var row = new BackfillRunRow
        {
            BackfillId = Guid.NewGuid(), DataSourceId = run.DataSourceId, LoopIds = run.LoopIds.ToArray(),
            FromMs = run.FromMs, ToMs = run.ToMs, Mode = run.Mode, State = BackfillStates.Queued, Trigger = run.Trigger,
            CreatedBy = run.CreatedBy, CreatedAt = Now().AddTicks(Rows.Count), GapIds = run.GapIds?.ToArray(),
            Cursor = carry?.Cursor ?? "{}", ReadCount = carry?.ReadCount ?? 0,
            PublishedCount = carry?.PublishedCount ?? 0, SkippedCount = carry?.SkippedCount ?? 0,
        };
        if (carry is not null)
            Hours.AddRange(Hours.Where(h => h.BackfillId == carry.BackfillId).ToList()
                .Select(h => h with { BackfillId = row.BackfillId }));
        Rows.Add(row);
        return Task.FromResult(new StartResult(decision, row.BackfillId));
    }

    public Task<BackfillRunRow?> GetAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Find(id) is { } r ? Copy(r) : null);

    public Task<string?> GetStateAsync(Guid id, CancellationToken ct) => Task.FromResult(Find(id)?.State);

    /// <summary>CHG-236 Task 5.2: the FAILED runs whose gap_ids hold the gap (the attempt limit).</summary>
    public Task<int> CountFailedForGapAsync(Guid gapId, CancellationToken ct) =>
        Task.FromResult(Rows.Count(r => r.State == BackfillStates.Failed && r.GapIds?.Contains(gapId) == true));

    /// <summary>Final re-review N1 / Task 1.2g: the loops a FAILED run published samples for inside the range.</summary>
    public Task<IReadOnlyList<string>> FailedLoadSharedLoopsAsync(Guid exceptId, IReadOnlyList<string> loopIds, long fromMs, long toMs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Rows.Where(r => r.BackfillId != exceptId && r.State == BackfillStates.Failed
                                                              && r.PublishedCount > 0 && r.FromMs < toMs && r.ToMs > fromMs)
            .SelectMany(r => r.LoopIds).Intersect(loopIds).OrderBy(l => l, StringComparer.Ordinal).ToList());

    /// <summary>CHG-236 Task 5.2: the newest run whose gap_ids hold the gap.</summary>
    public Task<BackfillRunRow?> LatestForGapAsync(Guid gapId, CancellationToken ct) =>
        Task.FromResult(Rows.Where(r => r.GapIds?.Contains(gapId) == true).OrderByDescending(r => r.CreatedAt)
            .Select(Copy).FirstOrDefault());

    public Task<IReadOnlyList<BackfillRunRow>> ListAsync(int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillRunRow>>(
            Rows.OrderByDescending(r => r.CreatedAt).Take(limit).Select(Copy).ToList());

    public Task<BackfillRunRow?> NextRunnableAsync(CancellationToken ct) =>
        Task.FromResult(Rows
            .Where(r => BackfillStates.IsActive(r.State) && r.Trigger is BackfillTriggers.Manual or BackfillTriggers.Auto)
            .OrderBy(r => r.State == BackfillStates.Queued ? 1 : 0).ThenBy(r => r.CreatedAt)
            .Select(Copy).FirstOrDefault());

    /// <summary>CHG-228 Task 1.7: (from, to) -> an exception to throw instead of moving the run (a database blip).</summary>
    public Func<string, string, Exception?>? TransitionFault;
    public Exception? ActiveRunsFault;

    public Task<IReadOnlyList<BackfillRunRow>> ActiveRunsAsync(string trigger, CancellationToken ct)
    {
        if (ActiveRunsFault is { } fault) { ActiveRunsFault = null; throw fault; }
        return Task.FromResult<IReadOnlyList<BackfillRunRow>>(Rows
            .Where(r => r.Trigger == trigger && BackfillStates.IsActive(r.State)).OrderBy(r => r.CreatedAt).Select(Copy).ToList());
    }

    public Task<bool> TryTransitionAsync(Guid id, string from, string to, string? error, CancellationToken ct)
    {
        if (TransitionFault?.Invoke(from, to) is { } fault) throw fault;
        var r = Find(id);
        if (r is null || r.State != from) return Task.FromResult(false);
        r.State = to;
        if (error is not null) r.Error = error;
        if (BackfillStates.IsEnd(to)) r.FinishedAt = Now();
        return Task.FromResult(true);
    }

    public Task<bool> TryCompleteRecalculationAsync(Guid id, long? resultsUpdated, long? daysUpdated, string? note, CancellationToken ct)
    {
        var r = Find(id);
        if (r is null || r.State is not (BackfillStates.Verifying or BackfillStates.Loaded or BackfillStates.Recalculating))
            return Task.FromResult(false);
        r.State = BackfillStates.Done;
        r.ResultsUpdated = resultsUpdated;
        r.DaysUpdated = daysUpdated;
        r.Error = BackfillRunNotes.Join(r.Error, note);   // as the SQL (review M-4)
        r.FinishedAt = Now();
        return Task.FromResult(true);
    }

    public Task<bool> TryCancelAsync(Guid id, CancellationToken ct) => Task.FromResult(TryCancel(id));

    public bool TryCancel(Guid id)
    {
        var r = Find(id);
        if (r is null || !BackfillStates.IsActive(r.State)) return false;
        r.State = BackfillStates.Cancelled;
        r.FinishedAt = Now();
        return true;
    }

    public Task SaveProgressAsync(Guid id, BackfillProgress progress, BackfillRunHour? hour, CancellationToken ct)
    {
        var r = Find(id)!;
        r.Cursor = progress.Cursor.ToJson();
        r.ReadCount = progress.Read;
        r.PublishedCount = progress.Published;
        r.SkippedCount = progress.Skipped;
        if (hour is not null)
        {
            Hours.RemoveAll(h => h.BackfillId == id && h.LoopId == hour.LoopId && h.HourMs == hour.HourMs);
            Hours.Add(hour);
        }
        return Task.CompletedTask;
    }

    public Task SaveRangeAsync(Guid id, IReadOnlyList<string> loopIds, long fromMs, long toMs, CancellationToken ct)
    {
        var r = Find(id);
        if (r is { Trigger: BackfillTriggers.LateLive })
        {
            r.LoopIds = loopIds.ToArray();
            r.FromMs = Math.Min(r.FromMs, fromMs);
            r.ToMs = Math.Max(r.ToMs, toMs);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackfillRunHour>> ListHoursAsync(Guid id, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillRunHour>>(Hours.Where(h => h.BackfillId == id).ToList());

    public Task SavePreviewAsync(Guid id, string previewJson, CancellationToken ct)
    {
        Find(id)!.Preview = previewJson;
        return Task.CompletedTask;
    }
}
