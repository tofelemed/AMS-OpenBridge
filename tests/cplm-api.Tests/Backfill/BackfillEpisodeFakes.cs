// CHG-235 (data-gap backfill, Task 4.1): in-memory stand-ins for the episode rebuild - the episode table, the official gate
// rows and the live event-frame service applying a verdict through the shared gate. No database is touched.
using Microsoft.Extensions.Logging;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class FakeEpisodeStore : IBackfillEpisodeStore
{
    private sealed record Row(GateVerdict Verdict, bool Live, Guid? Run);
    private readonly List<(string Loop, string Kind, StoredEpisode Episode)> _episodes = new();
    private readonly List<Row> _rows = new();
    private long _nextId = 100;

    public int Writes { get; private set; }
    public int SeriesReads { get; private set; }
    /// <summary>How often the official rows of a loop and kind were read (a retry reads them again).</summary>
    public int VerdictReads { get; private set; }
    public HashSet<Guid> Pending { get; } = new();
    public Dictionary<Guid, (string State, BackfillEpisodeOutcome Outcome)> Rebuilt { get; } = new();
    /// <summary>The work of a backfill marked pending (the test supplies it; the real store reads the runs).</summary>
    public Func<Guid, BackfillEpisodeWork?> WorkFor { get; set; } = _ => null;
    /// <summary>When set, a write waits for it (the live-during-rebuild test); <see cref="WriteReached"/> says it got there.</summary>
    public TaskCompletionSource? HoldWrites { get; set; }
    public TaskCompletionSource WriteReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<StoredEpisode> Episodes(string loop, string kind) =>
        _episodes.Where(e => e.Loop == loop && e.Kind == kind).Select(e => e.Episode).OrderBy(e => e.State.OpenedAt).ToList();

    public StoredEpisode Episode(long id) => _episodes.Single(e => e.Episode.Id == id).Episode;

    /// <summary>The result consumer stored this live row (the newest row of its window).</summary>
    public void AddRow(GateVerdict v) => SetRow(new Row(v, true, null));

    /// <summary>The recalculation replaced or inserted the row of this window (payload purpose BACKFILL, the run's id).</summary>
    public void Recalculated(GateVerdict v, Guid run) => SetRow(new Row(v, false, run));

    private void SetRow(Row row)
    {
        _rows.RemoveAll(r => r.Verdict.LoopId == row.Verdict.LoopId && r.Verdict.WindowKind == row.Verdict.WindowKind
                             && r.Verdict.WindowEnd == row.Verdict.WindowEnd);
        _rows.Add(row);
    }

    /// <summary>Rows past the gate-result retention are gone.</summary>
    public void DropRowsBefore(DateTime end) => _rows.RemoveAll(r => r.Verdict.WindowEnd < end);

    public IReadOnlyList<GateVerdict> Rows(string loop, string kind) =>
        _rows.Where(r => r.Verdict.LoopId == loop && r.Verdict.WindowKind == kind).OrderBy(r => r.Verdict.WindowEnd).Select(r => r.Verdict).ToList();

    public void SetActions(long id, DateTime? lastActionAt) => Replace(id, e => e with { HasActions = true, LastActionAt = lastActionAt });

    public void Tamper(long id, Func<FrameState, FrameState> change) => Replace(id, e => e with { State = change(e.State) });

    private void Replace(long id, Func<StoredEpisode, StoredEpisode> change)
    {
        var i = _episodes.FindIndex(e => e.Episode.Id == id);
        _episodes[i] = (_episodes[i].Loop, _episodes[i].Kind, change(_episodes[i].Episode));
    }

    /// <summary>What CplmEventFrameService writes for one verdict (the stored side of the live service, in memory).</summary>
    public void ApplyLive(GateVerdict v, int familyChangeWindows)
    {
        var open = Episodes(v.LoopId, v.WindowKind).Where(e => e.State.ClosedAt is null).OrderByDescending(e => e.State.OpenedAt).FirstOrDefault();
        var t = EventFrameLifecycle.Apply(open?.State, v, familyChangeWindows);
        switch (t.Kind)
        {
            case TransitionKind.Ignore: return;
            case TransitionKind.Open: Add(v.LoopId, v.WindowKind, t.Frame!); return;
            case TransitionKind.CloseAndOpen:
                Replace(open!.Id, e => e with { State = t.Closed! });
                Add(v.LoopId, v.WindowKind, t.Frame!);
                return;
            default: Replace(open!.Id, e => e with { State = t.Frame! }); return;
        }
    }

    private long Add(string loop, string kind, FrameState state)
    {
        var id = _nextId++;
        _episodes.Add((loop, kind, new StoredEpisode(id, state, "3.0.0", "2.0.0")));
        return id;
    }

    public Task MarkPendingAsync(Guid backfillId, CancellationToken ct)
    {
        if (!Rebuilt.ContainsKey(backfillId)) Pending.Add(backfillId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackfillEpisodeWork>> PendingAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackfillEpisodeWork>>(Pending.Select(id => WorkFor(id)).OfType<BackfillEpisodeWork>().ToList());

    public Task MarkRebuiltAsync(Guid backfillId, string state, BackfillEpisodeOutcome outcome, CancellationToken ct)
    {
        Pending.Remove(backfillId);
        Rebuilt[backfillId] = (state, outcome);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RecalculatedSeries>> RecalculatedSeriesAsync(IReadOnlyList<Guid> runIds, long firstMarkMs, long lastMarkMs, CancellationToken ct)
    {
        SeriesReads++;
        var (first, last) = (Utc(firstMarkMs), Utc(lastMarkMs));
        return Task.FromResult<IReadOnlyList<RecalculatedSeries>>(_rows
            .Where(r => r.Run is { } run && runIds.Contains(run) && r.Verdict.WindowEnd >= first && r.Verdict.WindowEnd <= last)
            .GroupBy(r => (r.Verdict.LoopId, r.Verdict.WindowKind))
            .Select(g => new RecalculatedSeries(g.Key.LoopId, g.Key.WindowKind, g.Min(r => r.Verdict.WindowEnd))).ToList());
    }

    public Task<IReadOnlyList<StoredEpisode>> EpisodesAsync(string loopId, string windowKind, DateTime closedFrom, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredEpisode>>(Episodes(loopId, windowKind)
            .Where(e => e.State.ClosedAt is null || e.State.ClosedAt >= closedFrom).ToList());

    public Task<IReadOnlyList<EpisodeVerdictRow>> VerdictsAsync(string loopId, string windowKind, DateTime from, CancellationToken ct)
    {
        VerdictReads++;
        return Task.FromResult<IReadOnlyList<EpisodeVerdictRow>>(_rows
            .Where(r => r.Verdict.LoopId == loopId && r.Verdict.WindowKind == windowKind && r.Verdict.WindowEnd >= from)
            .OrderBy(r => r.Verdict.WindowEnd).Select(r => new EpisodeVerdictRow(r.Verdict, r.Live)).ToList());
    }

    /// <summary>The plan's writes in the order the real store runs them (<see cref="BackfillEpisodePlan.Writes"/>), as one
    /// transaction: uq_cplm_event_frames_open (one open episode per family) is checked after every write, a delete refuses an
    /// episode with user actions (the store's lock and re-check: BackfillEpisodeSql.LockForDelete / ActedOn / Delete), and a
    /// failure rolls everything back.</summary>
    public async Task ApplyAsync(string loopId, string windowKind, BackfillEpisodePlan plan, CancellationToken ct)
    {
        WriteReached.TrySetResult();
        if (HoldWrites is not null) await HoldWrites.Task;
        var before = _episodes.ToList();
        try
        {
            foreach (var w in plan.Writes())
            {
                switch (w.Kind)
                {
                    case EpisodeWriteKind.Delete:
                        var gone = _episodes.FindIndex(e => e.Episode.Id == w.Id && !e.Episode.HasActions);
                        if (gone < 0) throw new InvalidOperationException($"episode {w.Id} has user actions or is gone: not deleted");
                        _episodes.RemoveAt(gone);
                        break;
                    case EpisodeWriteKind.Update: Replace(w.Id, e => e with { State = w.Target!.State }); break;
                    default: Add(loopId, windowKind, w.Target!.State); break;
                }
                var twice = Episodes(loopId, windowKind).Where(e => e.State.ClosedAt is null).GroupBy(e => e.State.Family).FirstOrDefault(g => g.Count() > 1);
                if (twice is not null) throw new InvalidOperationException($"two open {twice.Key} episodes after {w.Kind} {w.Id}");
            }
        }
        catch
        {
            _episodes.Clear();
            _episodes.AddRange(before);
            throw;
        }
        Writes++;
    }

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
}

/// <summary>The live event-frame service for the fake store: each verdict goes through the shared gate, as in
/// CplmEventFrameService.ApplyAsync, and the result consumer has stored its row first unless the test says otherwise.</summary>
public sealed class LiveEpisodeFeed
{
    private readonly FakeEpisodeStore _store;
    private readonly EpisodeWriteGate _gate;

    public LiveEpisodeFeed(FakeEpisodeStore store, EpisodeWriteGate gate) => (_store, _gate) = (store, gate);

    public Task ApplyAsync(GateVerdict v, bool rowStored = true)
    {
        if (rowStored) _store.AddRow(v);
        return _gate.ApplyLiveAsync(v.LoopId, v.WindowKind, v.WindowEnd, () =>
        {
            _store.ApplyLive(v, EventFrameLifecycle.FamilyChangeWindows);
            return Task.CompletedTask;
        }, CancellationToken.None);
    }
}

/// <summary>Keeps every log line (level and rendered text) so a test can check what was logged.</summary>
public sealed class ListLogger : ILogger
{
    public List<(LogLevel Level, string Text)> Lines { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
    }

    public bool Has(LogLevel level, string fragment)
    {
        lock (Lines) return Lines.Any(l => l.Level == level && l.Text.Contains(fragment, StringComparison.Ordinal));
    }
}
