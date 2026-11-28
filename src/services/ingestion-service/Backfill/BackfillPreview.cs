using Traverse.IngestionService.Pipeline;

namespace Traverse.IngestionService.Backfill;

/// <summary>Requested loops sorted into the ones a backfill can load and the ones it skips (with a reason).</summary>
public sealed record LoopSelection(IReadOnlyList<RegistryLoop> Loadable, IReadOnlyList<SkippedLoop> Skipped);

/// <summary>
/// CHG-228 Task 1.5: the preview. Per loop and hour (the GROUP BY buckets from the range start): expected = grid
/// steps in the hour (720 at 5 s), onOt = OT PV samples (CHG-236 ruling: PV only), inOurs = pv samples our historian
/// holds, toLoad = 0 when we already hold the hour, else min(expected, onOt) - inOurs (an estimate: the runner
/// publishes exactly the joined samples whose timestamps we do not hold). Plus the first and last OT time per loop.
/// </summary>
public sealed class BackfillPreviewer
{
    public const string UnknownLoop = "Unknown loop";
    public const string RetiredLoop = "Retired loop";
    public const string MissingPlace = "Missing site, area or unit";

    private readonly IHistorianPresence _ours;

    public BackfillPreviewer(IHistorianPresence ours) => _ours = ours;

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

    public async Task<BackfillPreviewResult> BuildAsync(BackfillSource source, LoopSelection selection,
        long fromMs, long toMs, CancellationToken ct)
    {
        var loops = new List<PreviewLoop>(selection.Loadable.Count);
        foreach (var loop in selection.Loadable)
        {
            var onOt = (await source.History.CountPerHourAsync(loop, fromMs, toMs, ct))
                .GroupBy(h => h.HourStartMs).ToDictionary(g => g.Key, g => g.First().Count);
            var span = await source.History.FirstLastAsync(loop, fromMs, toMs, ct);
            var inOurs = await _ours.CountPerHourAsync(loop.LoopId, fromMs, toMs, ct);
            var gridSeconds = source.SettingsOf(loop.LoopId).GridSeconds;   // Task 1.2e: the loop's own live grid
            var hours = BackfillTime.Hours(fromMs, toMs).Select(h =>
            {
                var expected = BackfillTime.Expected(h.From, h.To, gridSeconds);
                var ot = onOt.GetValueOrDefault(h.From);
                var ours = inOurs.GetValueOrDefault(h.From);
                var toLoad = ours >= expected ? 0 : Math.Max(0, Math.Min(expected, ot) - ours);
                return new PreviewHour(BackfillTime.Iso(h.From), expected, ot, ours, toLoad);
            }).ToList();
            loops.Add(new PreviewLoop(loop.LoopId, Iso(span.FirstMs), Iso(span.LastMs), hours));
        }
        return new BackfillPreviewResult(loops, selection.Skipped);
    }

    private static string? Iso(long? ms) => ms is { } v ? BackfillTime.Iso(v) : null;
}
