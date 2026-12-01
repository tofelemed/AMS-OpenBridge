using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>Requested loops sorted into the ones a backfill can load and the ones it skips (with a reason).</summary>
public sealed record LoopSelection(IReadOnlyList<RegistryLoop> Loadable, IReadOnlyList<SkippedLoop> Skipped);

/// <summary>
/// CHG-228 Task 1.5, slot rule CHG-241 (v2.10.2): the preview. Per loop and hour (the GROUP BY buckets from the range
/// start), on the loop's grid (<see cref="BackfillSlots"/>): expected = grid slots the hour owns (720 at 5 s), onOt = OT
/// PV samples (CHG-236 ruling: PV only), inOurs = slots our historian already holds, toLoad = slots empty on our side that
/// hold at least one OT PV point. That is what the runner publishes: one sample per empty slot (a slot where only SP, OP
/// or MODE changed on the OT side is the one, rare, difference). Plus the first and last OT time per loop.
/// <list type="bullet">
/// <item>Statements per loop, whatever the range: the OT hourly PV count, the two first/last reads (LIMIT 1), and per span
/// of at most 12 h one per-slot count on each IoTDB (<see cref="BackfillSlots.QuerySpans"/>). Never raw rows, never seeds.
/// The OT per-slot count is skipped when we hold every slot.</item>
/// <item>CHG-245: loops are read in parallel, at most <see cref="MaxParallelLoops"/> at a time; every statement is cut off
/// after Backfill:PreviewStatementSeconds (10 s) and the whole preview after Backfill:PreviewBudgetSeconds (40 s, below
/// nginx's 60 s). A loop not finished by then is listed in skipped as <see cref="NotCheckedInTime"/>, and the answer is
/// still 200 with the loops that finished.</item>
/// </list>
/// </summary>
public sealed class BackfillPreviewer
{
    public const string UnknownLoop = "Unknown loop";
    public const string RetiredLoop = "Retired loop";
    public const string MissingPlace = "Missing site, area or unit";
    /// <summary>CHG-245 (F1): the skip reason of a loop the preview could not finish within its time.</summary>
    public const string NotCheckedInTime = "Not checked in time";

    /// <summary>CHG-245: loops read at once. A fleet Check (59 loops x 24 h) made about 180 sequential IoTDB queries and
    /// could pass nginx's 60 s; each loop's own queries stay in sequence, so at most this many queries are in flight
    /// against each IoTDB (the OT one is another product's production historian).</summary>
    public const int MaxParallelLoops = 6;

    private static readonly IReadOnlySet<long> NoSlots = new HashSet<long>();

    private readonly IHistorianPresence _ours;
    private readonly BackfillOptions _options;

    public BackfillPreviewer(IHistorianPresence ours) : this(ours, new BackfillOptions()) { }

    public BackfillPreviewer(IHistorianPresence ours, BackfillOptions options)
    {
        _ours = ours;
        _options = options;
    }

    private TimeSpan StatementTimeout => TimeSpan.FromSeconds(_options.PreviewStatementSeconds);

    /// <summary>Unknown and retired loops are skipped, and so is a loop the path pattern cannot be filled for (its
    /// registry row lacks a field the pattern uses). Loadable loops carry the registry's own spelling.</summary>
    public static LoopSelection Classify(IEnumerable<string> loopIds, IReadOnlyList<RegistryLoop> registry, OtIotDbLayout layout)
    {
        var byId = registry.GroupBy(l => l.LoopId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var loadable = new List<RegistryLoop>();
        var skipped = new List<SkippedLoop>();
        foreach (var id in loopIds.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!byId.TryGetValue(id, out var loop)) { skipped.Add(new SkippedLoop(id, UnknownLoop)); continue; }
            if (!loop.IsActive) { skipped.Add(new SkippedLoop(loop.LoopId, RetiredLoop)); continue; }
            try { _ = layout.SeriesFor(loop, "PV"); }
            catch (InvalidOperationException) { skipped.Add(new SkippedLoop(loop.LoopId, MissingPlace)); continue; }
            loadable.Add(loop);
        }
        return new LoopSelection(loadable, skipped);
    }

    /// <summary>CHG-228 Task 1.2b: <see cref="Classify"/>, then the OT side's own check: with a <c>**</c> path pattern a
    /// loop whose device is missing or found twice is skipped with that reason (one cached device listing per source).
    /// Used by the preview, the start, the runner and the automatic backfill.</summary>
    public static async Task<LoopSelection> ClassifyAsync(IEnumerable<string> loopIds, IReadOnlyList<RegistryLoop> registry,
        BackfillSource source, CancellationToken ct)
    {
        var first = Classify(loopIds, registry, source.Layout);
        var loadable = new List<RegistryLoop>(first.Loadable.Count);
        var skipped = new List<SkippedLoop>(first.Skipped);
        foreach (var loop in first.Loadable)
            if (await source.History.SkipReasonAsync(loop, ct) is { } reason) skipped.Add(new SkippedLoop(loop.LoopId, reason));
            else loadable.Add(loop);
        return new LoopSelection(loadable, skipped);
    }

    /// <summary>Loops in the selection's order; the ones not finished within <paramref name="budget"/> (default
    /// Backfill:PreviewBudgetSeconds) or whose statement ran past Backfill:PreviewStatementSeconds are added to skipped as
    /// <see cref="NotCheckedInTime"/>. Any other failure (a refused statement) is thrown: the API answers 502.</summary>
    public async Task<BackfillPreviewResult> BuildAsync(BackfillSource source, LoopSelection selection,
        long fromMs, long toMs, CancellationToken ct, TimeSpan? budget = null)
    {
        var ot = source.History.WithStatementTimeout(StatementTimeout);
        var ours = _ours.WithStatementTimeout(StatementTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget ?? TimeSpan.FromSeconds(_options.PreviewBudgetSeconds));
        var loops = new PreviewLoop?[selection.Loadable.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, loops.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelLoops, CancellationToken = ct },
            async (i, _) =>
            {
                try { loops[i] = await BuildLoopAsync(source, ot, ours, selection.Loadable[i], fromMs, toMs, deadline.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested && OutOfTime(ex)) { /* listed as not checked in time */ }
            });
        var late = selection.Loadable.Where((_, i) => loops[i] is null).Select(l => new SkippedLoop(l.LoopId, NotCheckedInTime));
        return new BackfillPreviewResult(loops.OfType<PreviewLoop>().ToList(), selection.Skipped.Concat(late).ToList());
    }

    /// <summary>The budget ran out, a statement ran past its timeout, or the HttpClient gave up (also a time-out).</summary>
    private static bool OutOfTime(Exception ex) =>
        ex is OperationCanceledException or TimeoutException || ex is IotDbException { IsStatementTimeout: true };

    private async Task<PreviewLoop> BuildLoopAsync(BackfillSource source, IOtHistorySource ot, IHistorianPresence ours,
        RegistryLoop loop, long fromMs, long toMs, CancellationToken ct)
    {
        var grid = source.SettingsOf(loop.LoopId).GridSeconds;   // Task 1.2e: the loop's own live grid
        var onOt = (await ot.CountPerHourAsync(loop, fromMs, toMs, ct))
            .GroupBy(h => h.HourStartMs).ToDictionary(g => g.Key, g => g.First().Count);
        var span = await ot.FirstLastAsync(loop, fromMs, toMs, ct);
        var occupied = BackfillSlots.Occupied(await ours.SlotCountsAsync(loop.LoopId, fromMs, toMs, grid, ct));
        // Every slot held: nothing to load, so the OT slots are not read.
        var otSlots = BackfillSlots.AllOccupied(fromMs, toMs, grid, occupied)
            ? NoSlots : await ot.PvSlotsAsync(loop, fromMs, toMs, grid, ct);
        var hours = BackfillTime.Hours(fromMs, toMs).Select(h =>
        {
            int owned = 0, held = 0, toLoad = 0;
            foreach (var slot in BackfillSlots.Owned(h.From, h.To, fromMs, grid))
            {
                owned++;
                if (occupied.Contains(slot)) held++;
                else if (otSlots.Contains(slot)) toLoad++;
            }
            return new PreviewHour(BackfillTime.Iso(h.From), owned, onOt.GetValueOrDefault(h.From), held, toLoad);
        }).ToList();
        return new PreviewLoop(loop.LoopId, Iso(span.FirstMs), Iso(span.LastMs), hours);
    }

    private static string? Iso(long? ms) => ms is { } v ? BackfillTime.Iso(v) : null;
}
