using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Pipeline;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236: the gap register in memory. It applies changes the way DataGapStore's SQL does: an insert that
/// meets the same (source, loop, start) is skipped; a close or delete finds the row by its id or by that key.</summary>
internal sealed class FakeGapStore : IDataGapStore
{
    public readonly List<DataGap> Rows = new();
    /// <summary>ApplyAsync throws this many more times (Postgres down).</summary>
    public int FailNext;
    /// <summary>Every ApplyAsync call, failed or not.</summary>
    public int Calls;
    /// <summary>Successful ApplyAsync calls (one transaction each).</summary>
    public int Batches;
    /// <summary>Runs after GetAsync has returned its row (a concurrent change between read and write).</summary>
    public Action<Guid>? AfterGet;

    public Task ApplyAsync(IReadOnlyList<GapChange> changes, CancellationToken ct)
    {
        lock (Rows)
        {
            Calls++;
            if (FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("postgres down");
            }
            Batches++;
            foreach (var change in changes) Apply(change);
        }
        return Task.CompletedTask;
    }

    private void Apply(GapChange change)
    {
        if (change.Kind == GapChangeKind.Open)
        {
            if (!Rows.Any(r => Key(r) == Key(change.Gap))) Rows.Add(change.Gap);
            return;
        }
        var i = Rows.FindIndex(r => r.EndMs is null && (r.GapId == change.Gap.GapId || Key(r) == Key(change.Gap)));
        if (i < 0) return;
        var row = Rows[i];
        if (change.Kind == GapChangeKind.Delete && row.State == GapStates.Open && row.BackfillId is null)
            Rows.RemoveAt(i);
        else if (change.EndMs is { } end)
            Rows[i] = row with { EndMs = end, State = row.State == GapStates.Open ? GapStates.Closed : row.State };
        else if (change.Kind == GapChangeKind.Delete && row.LoopId is not null
                 && row.State is GapStates.Open or GapStates.Waiting or GapStates.Loading)
            Rows[i] = row with { Reason = GapReasons.MergedAway };   // a merge replaced a taken row (Task 5.2 merges it)
    }

    public Task OpenAsync(DataGap gap, CancellationToken ct) => ApplyAsync(new[] { GapChange.Open(gap) }, ct);

    public Task CloseAsync(DataGap gap, long endMs, CancellationToken ct) => ApplyAsync(new[] { GapChange.Close(gap, endMs) }, ct);

    private static (Guid, string, long) Key(DataGap g) => (g.DataSourceId, g.LoopId ?? "", g.StartMs);

    public Task<IReadOnlyList<DataGap>> ListOpenAsync(Guid dataSourceId, CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(
                Rows.Where(r => r.DataSourceId == dataSourceId && r.EndMs is null).ToList());
    }

    public Task<IReadOnlyList<DataGap>> ListOverlappingAsync(Guid dataSourceId, long fromMs, long toMs, CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(Rows
                .Where(r => r.DataSourceId == dataSourceId && r.StartMs < toMs && (r.EndMs is null || r.EndMs > fromMs))
                .OrderBy(r => r.StartMs).ToList());
    }

    public Task<IReadOnlyList<DataGap>> ListDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(Rows
                .Where(r => r.State is GapStates.Open or GapStates.Closed or GapStates.Waiting
                            && (r.NextCheckAt is null || r.NextCheckAt <= now.UtcDateTime))
                .OrderBy(r => r.StartMs).ToList());
    }

    public Task<DataGap?> GetAsync(Guid gapId, CancellationToken ct)
    {
        DataGap? row;
        lock (Rows) row = Rows.FirstOrDefault(r => r.GapId == gapId);
        AfterGet?.Invoke(gapId);   // a test moves the row on after the caller has read it
        return Task.FromResult(row);
    }

    public Task<IReadOnlyList<DataGap>> ListAsync(IReadOnlyList<string>? states, long? fromMs, int limit, CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(Rows
                .Where(r => (states is not { Count: > 0 } || states.Contains(r.State)) && (fromMs is null || r.EndMs is null || r.EndMs >= fromMs))
                .OrderByDescending(r => r.StartMs).Take(limit).ToList());
    }

    public Task<IReadOnlyList<DataGap>> ListByStateAsync(string state, CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(Rows.Where(r => r.State == state).OrderBy(r => r.StartMs).ToList());
    }

    public Task<IReadOnlyList<DataGap>> ListMergedAwayAsync(CancellationToken ct)
    {
        lock (Rows)
            return Task.FromResult<IReadOnlyList<DataGap>>(Rows
                .Where(r => r.Reason == GapReasons.MergedAway && r.EndMs is null && r.LoopId is not null).ToList());
    }

    /// <summary>As the SQL: compare-and-set on the state; the start may move but never onto another row's key nor to
    /// or past the end; the end is the detector's and is never written here.</summary>
    public Task<bool> UpdateAsync(DataGap gap, string expectedState, CancellationToken ct)
    {
        lock (Rows)
        {
            var i = Rows.FindIndex(r => r.GapId == gap.GapId);
            if (i < 0 || Rows[i].State != expectedState) return Task.FromResult(false);
            var row = Rows[i];
            if (row.EndMs is { } end && gap.StartMs >= end) return Task.FromResult(false);
            if (Rows.Any(o => o.GapId != row.GapId && Key(o) == Key(row with { StartMs = gap.StartMs })))
                return Task.FromResult(false);
            Rows[i] = row with
            {
                State = gap.State, OtCountLast = gap.OtCountLast, OtChecks = gap.OtChecks,
                Reason = row.Reason == GapReasons.MergedAway && row.EndMs is null ? row.Reason : gap.Reason,
                NextCheckAt = gap.NextCheckAt, BackfillId = gap.BackfillId, StartMs = gap.StartMs,
            };
            return Task.FromResult(true);
        }
    }

    /// <summary>As the SQL: the newest whole-source row of the source still open after the row's start, then
    /// <see cref="GapMerge.Plan"/>.</summary>
    public Task<bool> MergeIntoSourceWideAsync(DataGap row, CancellationToken ct)
    {
        lock (Rows)
        {
            var i = Rows.FindIndex(r => r.GapId == row.GapId && r.EndMs is null && r.Reason == GapReasons.MergedAway);
            if (i < 0) return Task.FromResult(false);
            var stored = Rows[i];
            var w = Rows.Where(r => r.DataSourceId == stored.DataSourceId && r.LoopId is null
                                    && (r.EndMs is null || r.EndMs > stored.StartMs))
                .OrderByDescending(r => r.StartMs).FirstOrDefault();
            if (GapMerge.Plan(stored, w) is not { } plan) return Task.FromResult(false);
            if (plan.SourceWideStartMs is { } s && !Rows.Any(o => o.GapId != w!.GapId && Key(o) == Key(w with { StartMs = s })))
                Rows[Rows.IndexOf(w!)] = w! with { StartMs = s, OtCountLast = null, OtChecks = 0 };
            if (plan.CloseRowAtMs is { } c)
                Rows[i] = stored with { EndMs = c, State = GapStates.Closed, Reason = null, BackfillId = null, NextCheckAt = null };
            else
                Rows.RemoveAt(i);
            return Task.FromResult(true);
        }
    }

    public Task<bool> SetStateAsync(Guid gapId, string state, string? reason, Guid? backfillId, CancellationToken ct)
    {
        lock (Rows)
        {
            var i = Rows.FindIndex(r => r.GapId == gapId);
            if (i < 0) return Task.FromResult(false);
            Rows[i] = Rows[i] with
            {
                State = state, Reason = reason ?? Rows[i].Reason, BackfillId = backfillId ?? Rows[i].BackfillId,
            };
            return Task.FromResult(true);
        }
    }
}

/// <summary>CHG-236: one detector for one data source, over the fake register, a registry and a fake wall clock.</summary>
internal sealed class GapRig
{
    public static readonly Guid Source = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000236");
    public const long Minute = 60_000;

    /// <summary>The wall clock the detector reads.</summary>
    public long Now = 1_764_230_400_000;
    public readonly FakeGapStore Store = new();
    public readonly LoopRegistryCache Registry;
    public readonly GapDetector Detector;
    private readonly List<string> _loops;
    private readonly HashSet<string> _retired = new();

    public GapRig(params string[] loops) : this(new GapOptions(), loops) { }

    public GapRig(GapOptions options, params string[] loops) : this(options, NullLoggerFactory.Instance, loops) { }

    public GapRig(GapOptions options, ILoggerFactory loggers, params string[] loops)
    {
        _loops = loops.ToList();
        Registry = new LoopRegistryCache(loops.Select(l => Loop(l)).ToList());
        Detector = new GapDetectorFactory(Store, options, loggers, () => Now).Create(Source, "gap-test", Registry)!;
    }

    public static RegistryLoop Loop(string id, bool active = true) => new(id, null, "hdpe", null, null, "FLOW", active);

    public static string[] Loops(int count) => Enumerable.Range(1, count).Select(i => $"FIC{i:000}").ToArray();

    /// <summary>Each loop sends one sample stamped 200 ms behind the wall clock.</summary>
    public void Live(params string[] loops)
    {
        foreach (var loop in loops) Detector.OnSample(loop, Now - 200);
    }

    /// <summary>Moves the wall clock to <paramref name="to"/> in 10 s steps (the subscriber sweeps every second):
    /// the <paramref name="alive"/> loops send at every step and the detector sweeps. Nothing is written.</summary>
    public void Advance(long to, params string[] alive)
    {
        while (Now < to)
        {
            Now = Math.Min(to, Now + 10_000);
            Live(alive);
            Detector.Sweep(Now);
        }
    }

    /// <summary><see cref="Advance"/>, then one write of everything the sweeps decided.</summary>
    public async Task RunUntil(long to, params string[] alive)
    {
        Advance(to, alive);
        (await Detector.FlushAsync()).Should().BeTrue();
    }

    public DataGap Single() => Store.Rows.Should().ContainSingle().Subject;

    /// <summary>A registry refresh that lists the loop as inactive (retired).</summary>
    public async Task Retire(string loopId)
    {
        _retired.Add(loopId);
        var json = JsonSerializer.Serialize(new
        {
            loops = _loops.Select(id => new { loopId = id, site = "hdpe", loopType = "FLOW", isActive = !_retired.Contains(id) }),
        });
        var client = new CplmRegistryClient(new HttpClient(new JsonHandler(json)), new ConfigurationBuilder().Build());
        (await Registry.RefreshAsync(client, NullLogger.Instance, default)).Should().BeTrue();
    }

    private sealed class JsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}

/// <summary>Keeps every log line (level and rendered text) of every logger it makes.</summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    public readonly List<(LogLevel Level, string Text)> Lines = new();

    public IEnumerable<string> At(LogLevel level, string contains)
    {
        lock (Lines) return Lines.Where(l => l.Level == level && l.Text.Contains(contains)).Select(l => l.Text).ToList();
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }

    private sealed class Logger(CapturingLoggerFactory owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (owner.Lines) owner.Lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
