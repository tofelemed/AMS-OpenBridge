// CHG-233 (data-gap backfill, Task 3.4): in-memory stand-ins for the recalculation flow - the analysis-run / gate-result
// store, the run-event producer and the Flink side of ICplmRecomputeService. No database, Kafka or Flink is touched.
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Infrastructure;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;

namespace Traverse.CplmApi.Tests.Backfill;

public class FakeBackfillStore : IBackfillRecalcStore
{
    public List<BackfillLoop> Loops { get; } = new();
    public int Persistence { get; set; }
    public BackfillBundleHistory Bundles { get; set; } = BackfillBundleHistory.None;
    public List<StoredGateWindow> Stored { get; } = new();
    public List<BackfillRunRow> Runs { get; } = new();
    public HashSet<Guid> Closed { get; } = new();
    public List<UpdatedGateWindow> Updated { get; } = new();
    public List<(DateOnly Day, Guid RunId)> Invalidated { get; } = new();
    /// <summary>cpm.loop_link rows (from, to): peers for the loop batches (Task 6.2g).</summary>
    public List<(string From, string To)> Links { get; } = new();
    public Task<BackfillLoopLinks> LinksAsync(IReadOnlyList<string> loopIds, CancellationToken ct) =>
        Task.FromResult(new BackfillLoopLinks(Links.Where(l => loopIds.Contains(l.From) || loopIds.Contains(l.To)).ToList()));

    public Task<IReadOnlyList<BackfillLoop>> LoopsAsync(IReadOnlyList<string> loopIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillLoop>>(Loops.Where(l => loopIds.Contains(l.LoopId)).ToList());

    public Task<int> PersistenceWindowsAsync(IReadOnlyList<string> loopIds, CancellationToken ct) => Task.FromResult(Persistence);

    public Task<BackfillBundleHistory> BundlesAsync(IReadOnlyCollection<string> sites, long untilMs, CancellationToken ct) => Task.FromResult(Bundles);

    public Task<IReadOnlyList<StoredGateWindow>> StoredWindowsAsync(IReadOnlyList<string> loopIds, IReadOnlyList<string> windowKinds,
        long firstMarkMs, long lastMarkMs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredGateWindow>>(Stored.Where(s => loopIds.Contains(s.LoopId) && windowKinds.Contains(s.WindowKind)
            && s.WindowEndMs >= firstMarkMs && s.WindowEndMs <= lastMarkMs).ToList());

    public Task<IReadOnlyList<BackfillRunRow>> RunsAsync(Guid backfillId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillRunRow>>(Runs.Where(r => r.Info.BackfillId == backfillId).ToList());

    public virtual Task<IReadOnlyList<BackfillRunRow>> OpenRunsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillRunRow>>(Runs.Where(r => !Closed.Contains(r.Info.BackfillId)).ToList());

    public Task MarkRunAsync(Guid analysisRunId, string state, string? error, CancellationToken ct)
    {
        var i = Runs.FindIndex(r => r.AnalysisRunId == analysisRunId);
        Runs[i] = Runs[i] with { State = state, Error = error };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UpdatedGateWindow>> UpdatedWindowsAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UpdatedGateWindow>>(Updated.Where(u => runIds.Contains(u.AnalysisRunId) && u.WindowEndMs >= firstMarkMs && u.WindowEndMs <= lastMarkMs).ToList());

    public Task InvalidateDaysAsync(IReadOnlyList<(DateOnly Day, Guid RunId)> days, CancellationToken ct)
    {
        Invalidated.AddRange(days);
        return Task.CompletedTask;
    }

    public Task CloseAsync(Guid backfillId, CancellationToken ct)
    {
        Closed.Add(backfillId);
        return Task.CompletedTask;
    }

    public Task SetResultEndOffsetsAsync(Guid analysisRunId, IReadOnlyDictionary<int, long> endOffsets, long seenMs, CancellationToken ct)
    {
        var i = Runs.FindIndex(r => r.AnalysisRunId == analysisRunId);
        Runs[i] = Runs[i] with { ResultEndOffsets = endOffsets, FinishedSeenMs = seenMs };
        return Task.CompletedTask;
    }

    /// <summary>When a queue marker is written (final review B-I1; the real store takes the database's now()).</summary>
    public DateTimeOffset QueueAt { get; set; } = DateTimeOffset.Parse("2026-11-28T14:05:10Z");

    /// <summary>The marker as the real store writes and reads it back (BackfillRecalcQueue.Manifest through ParseRun).</summary>
    public Task QueueAsync(BackfillRecalcPlan plan, CancellationToken ct)
    {
        var manifest = System.Text.Json.JsonSerializer.Serialize(BackfillRecalcQueue.Manifest(plan));
        Runs.Add(BackfillRecalcStore.ParseRun(Guid.NewGuid(), BackfillRecalcQueue.QueuedState, null, QueueAt.UtcDateTime, null, manifest)!);
        return Task.CompletedTask;
    }

    /// <summary>The queue marker of a backfill, or null.</summary>
    public BackfillRunRow? Marker(Guid backfillId) => Runs.SingleOrDefault(r => r.QueueMarker && r.Info.BackfillId == backfillId);
}

/// <summary>The gate-results topic's end offsets, as the test sets them (empty = nothing to wait for).</summary>
public sealed class FakeGateResultsEndOffsets : IGateResultsEndOffsets
{
    public Dictionary<int, long> EndOffsets { get; set; } = new();
    public int Snapshots { get; private set; }

    public Task<IReadOnlyDictionary<int, long>> EndOffsetsAsync(CancellationToken ct)
    {
        Snapshots++;
        return Task.FromResult<IReadOnlyDictionary<int, long>>(new Dictionary<int, long>(EndOffsets));
    }
}

public sealed class FakeRunEventPublisher : IBackfillRunEventPublisher
{
    public List<BackfillRunEvent> Events { get; } = new();

    public Task PublishAsync(BackfillRunEvent evt, CancellationToken ct)
    {
        Events.Add(evt);
        return Task.CompletedTask;
    }
}

/// <summary>The Flink side of ICplmRecomputeService: a submission registers a run in the fake store (as the real core path
/// registers its analysis_run row); job states are set by the test (default RUNNING).</summary>
public class BackfillRecomputeStub : DispatchProxy
{
    public FakeBackfillStore Store { get; set; } = null!;
    /// <summary>The (segment, chunk) of each submission, in order (CHG-233 3.4b).</summary>
    public List<(int Segment, int Chunk)> Submitted { get; } = new();
    /// <summary>The segments submitted, as the job would receive them.</summary>
    public List<BackfillRecalcSegment> Segments { get; } = new();
    public Dictionary<string, string> JobStates { get; } = new();
    public Exception? FailSubmit { get; set; }
    /// <summary>Final review B-I1: names each backfill's jobs apart (several backfills in one test); null = job-0, job-1, ...</summary>
    public Func<Guid, string>? JobPrefix { get; set; }
    /// <summary>When a submitted run is registered (the real core path takes the database's now()); final review (b) times a job
    /// from it.</summary>
    public DateTimeOffset SubmitAt { get; set; } = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    /// <summary>The plans submitted, in order (final review C-I2: their window kinds).</summary>
    public List<BackfillRecalcPlan> Plans { get; } = new();
    /// <summary>The jobs cancelled (final review b), in order; <see cref="RefuseCancel"/> = Flink refuses or cannot be reached.</summary>
    public List<string> Cancelled { get; } = new();
    public bool RefuseCancel { get; set; }

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        if (m?.Name == nameof(ICplmRecomputeService.StartBackfillRecalcAsync))
        {
            var plan = (BackfillRecalcPlan)args![0]!;
            if (FailSubmit is not null) return Task.FromException<IReadOnlyList<CplmRecomputeHandle>>(FailSubmit);
            Plans.Add(plan);
            var handles = new List<CplmRecomputeHandle>();
            foreach (var s in plan.Segments.Where(s => s.HasWork))
            {
                Submitted.Add((s.Index, s.Chunk));
                Segments.Add(s);
                var run = Guid.NewGuid();
                var job = s.Chunk == 0 ? $"job-{s.Index}" : $"job-{s.Index}.{s.Chunk}";   // job-0, job-0.1, job-1, ...
                if (JobPrefix is not null) job = JobPrefix(plan.Info.BackfillId) + job;
                Store.Runs.Add(new BackfillRunRow(run, "SUBMITTED", job, SubmitAt, null, s.Index, plan.FirstMarkMs, plan.LastMarkMs, plan.Info)
                    { TargetEnds = BackfillRecalcPlanner.TargetEnds(s), Chunk = s.Chunk, MaxLoopsPerJob = plan.MaxLoopsPerJob, EvidenceEnabled = plan.EvidenceEnabled });
                handles.Add(new CplmRecomputeHandle(run.ToString("N")[..12], job, "backfill:" + plan.Info.BackfillId, run, "BACKFILL"));
            }
            return Task.FromResult<IReadOnlyList<CplmRecomputeHandle>>(handles);
        }
        if (m?.Name == nameof(ICplmRecomputeService.GetJobStateAsync))
            return Task.FromResult(JobStates.TryGetValue((string)args![0]!, out var state) ? state : "RUNNING");
        if (m?.Name == nameof(ICplmRecomputeService.CancelJobAsync))
        {
            if (RefuseCancel) return Task.FromResult(false);
            Cancelled.Add((string)args![0]!);
            return Task.FromResult(true);
        }
        throw new NotSupportedException(m?.Name);
    }
}

public sealed record BackfillRecalcRig(BackfillRunEventConsumer Consumer, BackfillRecalcMonitor Monitor, FakeBackfillStore Store,
    BackfillRecomputeStub Flink, FakeRunEventPublisher Published, FakeGateResultsEndOffsets EndOffsets, GateResultsPositions Positions)
{
    /// <summary>CHG-233 (3.4b): more hours of marks than any plan holds (13 days of gate history + 24 h): one job per
    /// deployment segment, for the tests that are about something other than the 48 h chunking.</summary>
    public const int WholeRangeHours = 14 * 24;

    /// <summary>Cplm:Backfill with chunking out of the way (<see cref="WholeRangeHours"/>).</summary>
    public static BackfillRecalcOptions OneJobPerSegment() => new() { MaxMarkHoursPerJob = WholeRangeHours };

    /// <param name="episodes">CHG-235 (Task 4.1): the episode rebuild the monitor triggers after DONE (null = none).</param>
    /// <param name="settings">Cplm:Backfill (default values when null).</param>
    public static BackfillRecalcRig Create(PlantClock? clock = null, BackfillEpisodeRebuilder? episodes = null, BackfillRecalcOptions? settings = null,
        bool withHealth = false)
    {
        var endOffsets = new FakeGateResultsEndOffsets();
        var positions = new GateResultsPositions();
        var store = new FakeBackfillStore();
        var health = withHealth ? new BackfillRecalcHealth(store) : null;   // /health recalculation part (Task 6.1f)
        var recompute = DispatchProxy.Create<ICplmRecomputeService, BackfillRecomputeStub>();
        var flink = (BackfillRecomputeStub)(object)recompute;
        flink.Store = store;
        var published = new FakeRunEventPublisher();
        var options = Options.Create(settings ?? new BackfillRecalcOptions());
        var starter = new BackfillRecalcStarter(store, recompute, published, options, NullLogger<BackfillRecalcStarter>.Instance, health);
        var heartbeat = new ConsumerHeartbeat();
        var guard = new SingleMemberGuard(NullLogger<SingleMemberGuard>.Instance, heartbeat, "unused:9092");
        var consumer = new BackfillRunEventConsumer(NullLogger<BackfillRunEventConsumer>.Instance, Options.Create(new KafkaOptions()),
            options, heartbeat, guard, store, starter);
        var gateStats = new BackfillGateStats();   // CHG-242: the result consumer's per-run kept tally (the DONE note)
        var monitor = new BackfillRecalcMonitor(NullLogger<BackfillRecalcMonitor>.Instance, options, store, recompute, starter,
            clock ?? PlantClock.Utc, endOffsets, positions, episodes, health, gateStats);
        return new BackfillRecalcRig(consumer, monitor, store, flink, published, endOffsets, positions)
            { Settings = options.Value, Clock = clock, Health = health, Starter = starter, GateStats = gateStats };
    }

    public BackfillRecalcOptions Settings { get; private init; } = new();
    public PlantClock? Clock { get; private init; }
    public BackfillRecalcHealth? Health { get; private init; }
    public BackfillRecalcStarter Starter { get; private init; } = null!;
    /// <summary>CHG-242: what the result consumer counted per run (the test records kept rows here).</summary>
    public BackfillGateStats GateStats { get; private init; } = new();

    /// <summary>Final review B-I1: cplm-api restarted - a new consumer and monitor (nothing kept in memory) over the same
    /// database (store), Flink, Kafka and result consumer.</summary>
    public BackfillRecalcRig Restarted()
    {
        var recompute = (ICplmRecomputeService)(object)Flink;
        var options = Options.Create(Settings);
        var starter = new BackfillRecalcStarter(Store, recompute, Published, options, NullLogger<BackfillRecalcStarter>.Instance);
        var heartbeat = new ConsumerHeartbeat();
        var guard = new SingleMemberGuard(NullLogger<SingleMemberGuard>.Instance, heartbeat, "unused:9092");
        var consumer = new BackfillRunEventConsumer(NullLogger<BackfillRunEventConsumer>.Instance, Options.Create(new KafkaOptions()),
            options, heartbeat, guard, Store, starter);
        var gateStats = new BackfillGateStats();   // process memory: the tally of the old process is gone
        var monitor = new BackfillRecalcMonitor(NullLogger<BackfillRecalcMonitor>.Instance, options, Store, recompute, starter,
            Clock ?? PlantClock.Utc, EndOffsets, Positions, gateStats: gateStats);
        return this with { Consumer = consumer, Monitor = monitor, GateStats = gateStats };
    }
}
