using System.Text.Json;
using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.5: drives MANUAL and AUTO backfill runs, one at a time, oldest first.
/// <list type="number">
/// <item>QUEUED -> LOADING. The publisher is resolved here, at run start, so a missing Kafka fails the run, never the
/// host. The preview is stored once.</item>
/// <item>LOADING: per loop, per hour of the range, on the loop's grid slots (CHG-241, <see cref="BackfillSlots"/>). An
/// hour whose every slot our historian already holds is skipped whole. Otherwise the OT side is read (seeds before the
/// prior boundary, then up to one grid step past the hour) and joined like live; a joined sample is published only when
/// its slot is empty on our side and nothing was published into that slot earlier in the run, with its raw OT time.
/// FlushAsync comes before the cursor moves: a failed delivery fails the run with the cursor where it was. Cancel is
/// honoured at each loop-hour boundary.</item>
/// <item>VERIFYING: <see cref="BackfillVerifier"/> (shared with the late-sample router, Task 1.7): poll our counts
/// until every loaded hour holds what it held before plus what was published (timeout
/// Backfill:VerifyTimeoutMinutes), run the rollup hook, publish the LOADED run event, then set LOADED. An AUTO run that
/// published nothing ends DONE "nothing to load" instead and announces nothing (final review I2).</item>
/// </list>
/// A transient read error (a timeout or dropped connection on either IoTDB or the registry) is tried again after 5 s,
/// 30 s and 120 s before it fails the run (<see cref="TransientReads"/>, final review I4). A restart resumes LOADING
/// after the cursor and re-enters VERIFYING. Assumes one ingestion-service process.
/// </summary>
public sealed class BackfillRunner : BackgroundService
{
    public const string NotConfirmed = BackfillVerifier.NotConfirmed;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly IBackfillRunStore _store;
    private readonly IBackfillSourceFactory _sources;
    private readonly IBackfillRegistry _registry;
    private readonly IHistorianPresence _ours;
    private readonly BackfillPreviewer _previewer;
    private readonly Func<IBackfillPublisher> _publisherFactory;
    private readonly BackfillVerifier _verifier;
    private readonly IBackfillRunClock _clock;
    private readonly BackfillOptions _options;
    private readonly ILogger<BackfillRunner> _log;

    public BackfillRunner(IBackfillRunStore store, IBackfillSourceFactory sources, IBackfillRegistry registry,
        IHistorianPresence ours, BackfillPreviewer previewer, Func<IBackfillPublisher> publisherFactory,
        IRollupRebuilder rollup, IBackfillRunClock clock, BackfillOptions options, ILogger<BackfillRunner> log)
    {
        _store = store;
        _sources = sources;
        _registry = registry;
        _ours = ours;
        _previewer = previewer;
        _publisherFactory = publisherFactory;
        _verifier = new BackfillVerifier(store, ours, rollup, clock, options, log);
        _clock = clock;
        _options = options;
        _log = log;
    }

    private volatile RunState? _current;

    /// <summary>Task 6.1e (/health): the run being driven right now (state and counts as of this moment), or null.</summary>
    public Health.ActiveRunInfo? ActiveRun() => _current is { } r
        ? new Health.ActiveRunInfo(r.Id, r.State, r.Row.Trigger, BackfillTime.Iso(r.Row.FromMs), BackfillTime.Iso(r.Row.ToMs),
            r.Row.LoopIds.Length, r.Read, r.Published, r.Skipped,
            BackfillTime.Iso(r.StartedAt.UtcDateTime))
        : null;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            bool worked;
            try { worked = await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Backfill runner pass failed: {Message} - retrying", ex.Message);
                worked = false;
            }
            if (worked) continue;
            try { await _clock.DelayAsync(TimeSpan.FromSeconds(_options.PollSeconds), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Takes the next runnable run and drives it as far as it goes. False when there was none. A host stop
    /// (<paramref name="ct"/> cancelled) propagates and leaves the run where it was, to resume after the restart.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var row = await _store.NextRunnableAsync(ct);
        if (row is null) return false;
        var run = new RunState(row) { StartedAt = _clock.UtcNow };
        _current = run;
        try
        {
            await DriveAsync(run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "Backfill {Id} failed in {State}", run.Id, run.State);
            await _store.TryTransitionAsync(run.Id, run.State, BackfillStates.Failed, ex.Message, CancellationToken.None);
            await DrainAsync(run.Publisher, CancellationToken.None);
        }
        finally
        {
            _current = null;
        }
        // A run still VERIFYING after its pass (LOADED could not be stored) is taken again after the poll delay, not at
        // once, so a failing database is not hammered with announcements.
        return run.State != BackfillStates.Verifying;
    }

    /// <summary>The producer latches a failed delivery: PublishAsync keeps throwing it and only FlushAsync clears it
    /// (Task 1.4). Drained after a failure, and at every run start for a delivery report that arrived late (a sample
    /// queued by a run that already ended), so one Kafka outage never fails the runs after it. Those samples belong to
    /// hours whose cursor never moved, so a resume loads them again.</summary>
    private async Task DrainAsync(IBackfillPublisher? publisher, CancellationToken ct)
    {
        if (publisher is null) return;
        try { await publisher.FlushAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning("Backfill publisher: cleared an earlier delivery error ({Message})", ex.Message);
        }
    }

    private async Task DriveAsync(RunState run, CancellationToken ct)
    {
        var publisher = run.Publisher = _publisherFactory();
        await DrainAsync(publisher, ct);
        var source = await ReadAsync(() => OpenSourceAsync(run.Row, ct), "opening the plant history source", ct);
        IReadOnlyList<string>? loaded = null;
        // CHG-228 Task 1.2c: only a run that still loads asks the OT side (device lookup). A loaded run is verified
        // against our own historian alone, so it finishes while the OT IoTDB is unreachable.
        if (run.State is BackfillStates.Queued or BackfillStates.Loading)
        {
            var selection = await ReadAsync(async () => await BackfillPreviewer.ClassifyAsync(run.Row.LoopIds,
                await _registry.LoopsAsync(ct), source, ct), "reading the loop list", ct);
            if (selection.Loadable.Count == 0) throw new InvalidOperationException("None of these loops can be loaded");
            BackfillLoopSettings.Log(_log, run.Id, source, selection.Loadable);   // Task 1.2e: each loop's grid and why
            if (run.State == BackfillStates.Queued)
            {
                if (!await _store.TryTransitionAsync(run.Id, BackfillStates.Queued, BackfillStates.Loading, null, ct)) return;
                run.State = BackfillStates.Loading;
            }
            if (!run.Row.HasPreview)
            {
                var preview = await ReadAsync(() => _previewer.BuildAsync(source, selection, run.Row.FromMs, run.Row.ToMs, ct),
                    "building the preview", ct);
                await _store.SavePreviewAsync(run.Id, JsonSerializer.Serialize(preview, WebJson), ct);
            }
            if (!await LoadAsync(run, source, selection.Loadable, publisher, ct)) return;
            var note = run.SkippedLoops.Count == 0 ? null
                : "Skipped during the load: " + string.Join("; ", run.SkippedLoops.Select(kv => $"{kv.Key} ({kv.Value})"));
            if (!await _store.TryTransitionAsync(run.Id, BackfillStates.Loading, BackfillStates.Verifying, note, ct)) return;
            run.State = BackfillStates.Verifying;
            loaded = selection.Loadable.Select(l => l.LoopId).ToList();
        }
        if (run.State != BackfillStates.Verifying) return;
        if (await _verifier.EndIfNothingLoadedAsync(run.Row, run.Published, ct))
        {
            run.State = BackfillStates.Done;
            return;
        }
        // Final review I4: a resumed VERIFYING run reads the registry inside the verifier, where an error is "not
        // confirmed yet" (cplm-api restarting must not fail a run whose data is loaded).
        if (await _verifier.VerifyAndAnnounceAsync(run.Row, async c => loaded ?? BackfillPreviewer.Classify(run.Row.LoopIds,
                    await _registry.LoopsAsync(c), source.Layout).Loadable.Select(l => l.LoopId).ToList(),
                run.Published, publisher, run.Row.FromMs, run.Row.ToMs, ct))
            run.State = BackfillStates.Loaded;
    }

    private async Task<BackfillSource> OpenSourceAsync(BackfillRunRow row, CancellationToken ct) =>
        await _sources.OpenAsync(row.DataSourceId, ct)
        ?? throw new InvalidOperationException("The data source is missing or is not a plant history source");

    private Task<T> ReadAsync<T>(Func<Task<T>> read, string what, CancellationToken ct) =>
        TransientReads.RetryAsync(read, _clock, _log, what, ct);

    /// <summary>False when the run left LOADING meanwhile (cancelled). Task 1.2e: each loop is joined, skipped and counted
    /// on its own settings (<see cref="BackfillSource.SettingsOf"/>): the grid of the live source that feeds it.</summary>
    private async Task<bool> LoadAsync(RunState run, BackfillSource source, IReadOnlyList<RegistryLoop> loops,
        IBackfillPublisher publisher, CancellationToken ct)
    {
        var backfillId = run.Id.ToString();
        // CHG-241: per loop, the slots this run published into (a slot cut by an hour edge is met by two hours), and the
        // seeds carried to the loop's next hour (F5a: the OT seeds are read once per loop per run).
        var claimedByLoop = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        var carries = new Dictionary<string, SeedCarry>(StringComparer.Ordinal);
        foreach (var loop in loops)
        foreach (var (from, to) in BackfillTime.Hours(run.Row.FromMs, run.Row.ToMs))
        {
            var settings = source.SettingsOf(loop.LoopId);
            var gridSeconds = settings.GridSeconds;
            if (run.Cursor.IsDone(loop.LoopId, from)) continue;
            // Cancel takes effect here: every hour before this one is complete and acknowledged.
            if (await LeftAsync(run.Id, BackfillStates.Loading, ct)) return false;

            if (run.SkippedLoops.ContainsKey(loop.LoopId))
            {
                run.Skipped += BackfillTime.Expected(from, to, gridSeconds);
                continue;
            }
            HourRead read;
            try
            {
                var carry = carries.GetValueOrDefault(loop.LoopId);
                read = await ReadAsync(() => ReadHourAsync(source, loop, settings, from, to, carry, ct),
                    $"reading {loop.LoopId} at {BackfillTime.Iso(from)}", ct);
            }
            catch (OtDeviceUnresolvedException ex)
            {
                SkipLoop(run, loop.LoopId, ex.Reason, from, to, gridSeconds);   // the listing refreshed after the check
                continue;
            }
            if (read.Skip is { } reason)
            {
                // The device vanished or doubled mid-run (CHG-228 Task 1.2c): the hour is NOT marked done. The loop is
                // skipped for the rest of the run, counted in skippedCount, with its reason in the run's note.
                SkipLoop(run, loop.LoopId, reason, from, to, gridSeconds);
                continue;
            }
            var published = 0;
            if (read.Points is null)
                run.Skipped += read.Slots;   // every slot held: those samples count as already here, the OT side is not read
            else
            {
                run.Read += read.Read;
                carries[loop.LoopId] = read.Carry!;
                if (!claimedByLoop.TryGetValue(loop.LoopId, out var claimed)) claimedByLoop[loop.LoopId] = claimed = new HashSet<long>();
                foreach (var tuple in BackfillJoiner.Join(loop, "", read.Points, from, to, settings, backfillId))
                {
                    // CHG-241, fill gaps only: one sample per empty slot, never into a slot we hold.
                    if (!BackfillSlots.TryClaim(tuple.EventTsMs, gridSeconds, read.Occupied, claimed)) { run.Skipped++; continue; }
                    await publisher.PublishAsync(tuple, ct);
                    published++;
                }
            }
            // Everything of this hour is acknowledged before the cursor moves past it (throws on a failed delivery).
            await publisher.FlushAsync(ct);
            run.Published += published;
            run.Cursor.MarkDone(loop.LoopId, from);
            // HeldBefore is our ROW count in [from, to): no published sample shares a time with a held row (its slot was
            // empty) or with another published one (one per slot), so the verifier's target rows = held + published.
            var hour = published > 0 ? new BackfillRunHour(run.Id, loop.LoopId, from, read.HeldRows, published) : null;
            // Not cancellable: Kafka already holds this hour, so a host stop must not lose the cursor move.
            await _store.SaveProgressAsync(run.Id, run.Progress, hour, CancellationToken.None);
        }
        if (run.SkippedLoops.Count > 0) await _store.SaveProgressAsync(run.Id, run.Progress, null, CancellationToken.None);
        return true;
    }

    /// <summary>Every read of one loop-hour, before anything of it is published, so the whole read is retried as one
    /// (final review I4). Occupied: the slots our historian holds (per-slot counts over the whole slots that meet the hour,
    /// the preview's own rule); HeldRows: our rows inside the hour; Slots: the slots that meet the hour. Points is null when
    /// every slot is held (the OT side is not read); Skip is the OT side's reason when the loop's device vanished or
    /// doubled; Carry: the seeds of the loop's next hour.</summary>
    private sealed record HourRead(IReadOnlySet<long> Occupied, int HeldRows, int Slots, List<OtParameterPoint>? Points,
        int Read, string? Skip, SeedCarry? Carry = null);

    private async Task<HourRead> ReadHourAsync(BackfillSource source, RegistryLoop loop, Models.LoopIngestSettings settings,
        long from, long to, SeedCarry? carry, CancellationToken ct)
    {
        var gridSeconds = settings.GridSeconds;
        var counts = await _ours.SlotCountsAsync(loop.LoopId, from, to, gridSeconds, ct);
        var occupied = BackfillSlots.Occupied(counts);
        var slots = BackfillSlots.Meeting(from, to, gridSeconds).Count();
        // CHG-241: skipped whole only when no slot is empty (an hour of 725 rows in 700 slots is read, not skipped).
        if (BackfillSlots.AllOccupied(from, to, gridSeconds, occupied)) return new HourRead(occupied, 0, slots, null, 0, null);
        if (await source.History.SkipReasonAsync(loop, ct) is { } reason) return new HourRead(occupied, 0, slots, null, 0, reason);
        // Our rows in [from, to) before the load: on the grid the hour's slots tile it exactly; off the grid (a gap range)
        // the hour's own count, the bucket the verifier reads.
        var heldRows = BackfillSlots.Cover(from, to, gridSeconds) == (from, to) ? counts.Values.Sum()
            : (await _ours.CountPerHourAsync(loop.LoopId, from, to, ct)).GetValueOrDefault(from);
        // BackfillJoiner contract: each parameter's last point at or before the boundary preceding the hour (seeds
        // first), then every point up to one grid step past the hour. OtDeviceUnresolvedException passes through.
        var grid = gridSeconds * 1000L;
        var prior = LoopJoiner.NextGridBoundary(from - 1, gridSeconds) - grid;
        var points = new List<OtParameterPoint>();
        if (carry is not null && carry.NextFromMs == from) points.AddRange(carry.Seeds);   // F5a: carried, not read again
        else await foreach (var p in source.History.ReadSeedAsync(loop, prior + 1, ct)) points.Add(p);
        var seeds = points.Count;
        await foreach (var p in source.History.ReadAsync(loop, prior + 1, to + grid, ct)) points.Add(p);
        return new HourRead(occupied, heldRows, slots, points, points.Count - seeds, null, SeedCarry.After(points, to, settings));
    }

    private static void SkipLoop(RunState run, string loopId, string reason, long from, long to, int gridSeconds)
    {
        run.SkippedLoops[loopId] = reason;
        run.Skipped += BackfillTime.Expected(from, to, gridSeconds);
    }

    private async Task<bool> LeftAsync(Guid id, string state, CancellationToken ct) =>
        await _store.GetStateAsync(id, ct) != state;

    private sealed class RunState
    {
        public RunState(BackfillRunRow row)
        {
            Row = row;
            State = row.State;
            Cursor = BackfillCursor.FromJson(row.Cursor);
            Read = row.ReadCount;
            Published = row.PublishedCount;
            Skipped = row.SkippedCount;
        }

        public BackfillRunRow Row { get; }
        public Guid Id => Row.BackfillId;
        public string State { get; set; }
        public BackfillCursor Cursor { get; }
        public DateTimeOffset StartedAt { get; init; }
        public long Read { get; set; }
        public long Published { get; set; }
        public long Skipped { get; set; }
        /// <summary>Loops dropped mid-run, with the reason (Task 1.2c).</summary>
        public Dictionary<string, string> SkippedLoops { get; } = new(StringComparer.Ordinal);
        /// <summary>Set once resolved, so the failure path can drain it.</summary>
        public IBackfillPublisher? Publisher { get; set; }
        public BackfillProgress Progress => new(Cursor, Read, Published, Skipped);
    }
}
