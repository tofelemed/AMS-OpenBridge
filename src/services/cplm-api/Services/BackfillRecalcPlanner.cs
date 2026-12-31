using System.Text.Json.Nodes;
using Traverse.CplmApi.Services.Backfill;
using Traverse.CplmApi.Services.Kpi;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - plans the bounded recalculation once a backfill has loaded. Pure: no database, no
/// Kafka, no Flink (BackfillRecalcStarter feeds it; tests call it directly).
///   firstMark = the first 15-min mark after <c>from</c> (the window ending at <c>from</c> holds none of the loaded data);
///   lastMark  = min(<c>to</c> floored + 24 h, now floored);
///   readFrom  = firstMark - 24 h - P x 15 min, P = max(3, the loops' largest persistenceWindows) - the persistence history;
///   a first mark older than now - 13 days (gate retention - 1) is historian only: nothing is recalculated.
/// Targets: the marks of the fused window kinds (Cplm:Backfill:WindowKinds = the live Fusion job's fuse-window-kinds, default
/// 12 h / 24 h; no 4 h gate result exists) whose LIVE / flink row is INSUFFICIENT_DATA (up to lastMark) or missing - a missing
/// mark later than now - 30 min is left to the live job, which writes it within minutes (two writers with different
/// configuration hashes would give two rows for one window). RECALCULATE_ALL also takes the complete rows.
/// Segments: the range is cut only where a configuration deployment took effect (a window decides at its end, as the engine
/// does); loops governed by the same bundle over the same marks share one segment. The segment's bundle goes to the job as the
/// deployed bundle's own layer values, exactly what the live engine applies (ruling, 28 Nov).
/// Chunks (CHG-233 3.4b): the job holds each loop's whole read range in memory, so every segment is split again, from its first
/// mark, into chunks of at most Cplm:Backfill:MaxMarkHoursPerJob (48) hours of marks - one Flink submission each. A chunk
/// warms up on its own (readFrom = chunk first mark - 24 h - P x 15 min, as for the whole run) and carries only its targets.
/// </summary>
public static class BackfillRecalcPlanner
{
    public const long MarkMs = 15 * 60_000L;
    public const long DayMs = 24 * 3_600_000L;
    /// <summary>Gate results are kept 14 days; a first mark older than 13 days is not recalculated.</summary>
    public const int HistorianOnlyAfterDays = 13;
    public const int MinPersistenceWindows = 3;
    public const long LiveGraceMs = 30 * 60_000L;
    public const string TooOld = "results too old to recalculate";
    /// <summary>The kinds the live Fusion job fuses by default (fuse-window-kinds); the plan takes Cplm:Backfill:WindowKinds.</summary>
    public static readonly IReadOnlyList<string> DefaultWindowKinds = BackfillRecalcOptions.ParseWindowKinds(null);

    /// <summary>
    /// How far before its first mark a job reads: the first mark's 24 h window, plus the warm-up marks whose verdicts feed the
    /// persistence history. CHG-421 (SME review R02 15.1): persistence counts DISJOINT windows, so the history must reach back
    /// (P - 1) windows of the longest fused kind (24 h) - the old P marks would leave a recalculated window with fewer votes than
    /// live had (live and recalculation must agree). Never less than the old P marks. CHG-457: live now skips windows it could not
    /// judge and looks back up to 96 h for complete ones; the warm-up stays, because a recalculation reads the repaired historian,
    /// where the windows of this range are complete. A loop in manual for longer than this range can keep one vote fewer than live.
    /// </summary>
    public static long WarmupMs(int persistenceWindows) =>
        DayMs + Math.Max(persistenceWindows * MarkMs, (persistenceWindows - 1L) * DayMs);

    public static long FloorMark(long ms) => ms - (((ms % MarkMs) + MarkMs) % MarkMs);

    public static long CeilMark(long ms)
    {
        var floor = FloorMark(ms);
        return floor == ms ? ms : floor + MarkMs;
    }

    /// <summary>The marks of the backfill [<paramref name="fromMs"/>, <paramref name="toMs"/>) as of <paramref name="nowMs"/>.</summary>
    public static BackfillRecalcWindow Window(long fromMs, long toMs, long nowMs, int persistenceWindows)
    {
        var first = FloorMark(fromMs) + MarkMs;
        var last = Math.Min(FloorMark(toMs) + DayMs, FloorMark(nowMs));
        var p = Math.Max(MinPersistenceWindows, persistenceWindows);
        return new BackfillRecalcWindow(first, last, first - WarmupMs(p), p, first < nowMs - HistorianOnlyAfterDays * DayMs);
    }

    /// <summary>The whole plan. <paramref name="persistenceWindows"/> = the largest the loops' live results carry;
    /// <paramref name="windowKinds"/> = the fused kinds (Cplm:Backfill:WindowKinds; null = 12h, 24h);
    /// <paramref name="maxMarkHoursPerJob"/> = Cplm:Backfill:MaxMarkHoursPerJob (null or below 1 = 48);
    /// <paramref name="maxLoopsPerJob"/> = Cplm:Backfill:MaxLoopsPerJob (null or below 1 = no limit);
    /// <paramref name="evidenceEnabled"/> = Cplm:Backfill:EvidenceEnabled (CHG-239).</summary>
    public static BackfillRecalcPlan Plan(BackfillRunInfo info, IReadOnlyList<BackfillLoop> loops, int persistenceWindows,
        BackfillBundleHistory bundles, IReadOnlyList<StoredGateWindow> stored, IReadOnlyList<string>? windowKinds = null,
        int? maxMarkHoursPerJob = null, int? maxLoopsPerJob = null, bool evidenceEnabled = true, BackfillBatchingInput? batching = null, bool sendGap = true)
    {
        var used = batching is null ? null : new Dictionary<int, IReadOnlyList<IReadOnlyList<string>>>();   // 6.2g: the marker
        var kinds = windowKinds ?? DefaultWindowKinds;
        var recorded = maxLoopsPerJob is >= 1 and var max ? max : 0;   // 6.2d: written on every part, read back by a replan
        var window = Window(info.FromMs, info.ToMs, info.PlanAtMs, persistenceWindows);
        if (window.HistorianOnly || window.Empty || loops.Count == 0)
            return new BackfillRecalcPlan(info, loops, window, Array.Empty<BackfillRecalcSegment>())
                { WindowKinds = kinds, MaxLoopsPerJob = recorded, EvidenceEnabled = evidenceEnabled, BatchesBySegment = used,
                  GapFromMs = sendGap ? info.FromMs : null, GapToMs = sendGap ? info.ToMs : null };
        var targets = Targets(loops.Select(l => l.LoopId), window.FirstMarkMs, window.LastMarkMs, info.PlanAtMs, info.Mode, stored, kinds);
        return new BackfillRecalcPlan(info, loops, window, Segments(loops, window, bundles, targets, kinds, maxMarkHoursPerJob, maxLoopsPerJob, batching, used))
            { WindowKinds = kinds, MaxLoopsPerJob = recorded, EvidenceEnabled = evidenceEnabled, BatchesBySegment = used,
                  GapFromMs = sendGap ? info.FromMs : null, GapToMs = sendGap ? info.ToMs : null };
    }

    /// <summary>CHG-233 (6.2d): a part's loops (ordinal order) cut into batches of at most <paramref name="maxLoopsPerJob"/>, of
    /// near-equal size (161 / 20 = 8 x 18 + 17); null or below 1 = one batch. Peers need no grouping: the job reads a loop's
    /// peers from the historian itself (RecalcLoopFn.read), so a relationship may span batches.</summary>
    public static IReadOnlyList<IReadOnlyList<BackfillLoop>> Batches(IReadOnlyList<BackfillLoop> loops, int? maxLoopsPerJob)
    {
        if (maxLoopsPerJob is not { } max || max < 1 || loops.Count <= max) return new[] { loops };
        var count = (loops.Count + max - 1) / max;
        var (size, extra) = (loops.Count / count, loops.Count % count);
        var batches = new List<IReadOnlyList<BackfillLoop>>();
        for (int i = 0, at = 0; i < count; i++)
        {
            var n = size + (i < extra ? 1 : 0);
            batches.Add(loops.Skip(at).Take(n).ToList());
            at += n;
        }
        return batches;
    }

    /// <summary>The marks one job calculates at most (CHG-233 3.4b): <paramref name="maxMarkHoursPerJob"/> hours, 48 when unset
    /// or below 1.</summary>
    public static long ChunkMs(int? maxMarkHoursPerJob) =>
        (maxMarkHoursPerJob is >= 1 and var hours ? hours : BackfillRecalcOptions.DefaultMaxMarkHoursPerJob) * 3_600_000L;

    /// <summary>The windows the job must emit (see the class summary for the rule), of the fused kinds only: the live Fusion
    /// job writes no other kind (its fuse-window-kinds, default 12h, 24h), so a 4 h target would add a row live never writes.</summary>
    public static IReadOnlyList<BackfillTarget> Targets(IEnumerable<string> loopIds, long firstMarkMs, long lastMarkMs, long nowMs,
        string mode, IEnumerable<StoredGateWindow> stored, IReadOnlyList<string>? windowKinds = null)
    {
        var kinds = windowKinds ?? DefaultWindowKinds;
        var recalculateAll = BackfillGateRule.NormalizeMode(mode) == BackfillGateRule.RecalculateAll;
        var rows = new Dictionary<(string, string, long), bool>();
        foreach (var s in stored) rows[(s.LoopId, s.WindowKind, s.WindowEndMs)] = s.Incomplete;
        var liveCutoff = nowMs - LiveGraceMs;
        var targets = new List<BackfillTarget>();
        foreach (var loop in loopIds.Distinct(StringComparer.Ordinal))
            foreach (var kind in kinds)
                for (var mark = firstMarkMs; mark <= lastMarkMs; mark += MarkMs)
                {
                    var target = rows.TryGetValue((loop, kind, mark), out var incomplete) ? incomplete || recalculateAll : mark <= liveCutoff;
                    if (target) targets.Add(new BackfillTarget(loop, kind, mark));
                }
        return targets;
    }

    /// <summary>
    /// The bundle governing <paramref name="loop"/> for a window ending at <paramref name="markMs"/>, the engine's way
    /// (EffectiveBundleSelector): LOOP over PROFILE over SITE; within a scope the newest effective at or before the mark (a
    /// later deployment with the same time wins); a LOOP version that inherits passes to the scope above. Null = none.
    /// </summary>
    public static BackfillDeployment? InForce(IReadOnlyList<BackfillDeployment> oldestFirst, BackfillLoop loop, long markMs)
    {
        foreach (var (kind, reference) in new[] { ("LOOP", loop.LoopId), ("PROFILE", loop.ProfileId), ("SITE", "") })
        {
            BackfillDeployment? best = null;
            foreach (var d in oldestFirst)
                if (d.EffectiveFromMs <= markMs && d.ScopeKind == kind && d.Site == loop.Site && (kind == "SITE" || d.ScopeRef == reference))
                    best = d;
            if (best is null || best.Inherits) continue;
            return best;
        }
        return null;
    }

    /// <summary>The submissions: each loop's range cut where its governing bundle changes, then loops with the same marks and
    /// bundle grouped, whatever their class pack (ruling, 28 Nov). Ordered by first mark, last mark, bundle; indexes 0..n-1.
    /// Each segment is then split from its first mark into chunks of at most <see cref="ChunkMs"/> of marks (3.4b), chunk
    /// numbers 0..m-1 within the segment; a chunk with no target stays in the list (no work) so the numbers never move.</summary>
    public static IReadOnlyList<BackfillRecalcSegment> Segments(IReadOnlyList<BackfillLoop> loops, BackfillRecalcWindow window,
        BackfillBundleHistory bundles, IReadOnlyList<BackfillTarget> targets, IReadOnlyList<string>? windowKinds = null,
        int? maxMarkHoursPerJob = null, int? maxLoopsPerJob = null, BackfillBatchingInput? batching = null,
        IDictionary<int, IReadOnlyList<IReadOnlyList<string>>>? batchesUsed = null)
    {
        var kindCount = (windowKinds ?? DefaultWindowKinds).Count;
        var chunkMs = ChunkMs(maxMarkHoursPerJob);
        var (first, last) = (window.FirstMarkMs, window.LastMarkMs);
        var deployments = bundles.Deployments.OrderBy(d => d.EffectiveFromMs).ToList();   // stable: same time keeps creation order
        var starts = new List<long> { first };
        starts.AddRange(deployments.Select(d => CeilMark(d.EffectiveFromMs)).Where(m => m > first && m <= last).Distinct().OrderBy(m => m));

        var pieces = new List<(long From, long To, string? Hash, BackfillLoop Loop)>();
        foreach (var loop in loops)
        {
            (long From, long To, string? Hash)? open = null;
            for (var i = 0; i < starts.Count; i++)
            {
                var to = i + 1 < starts.Count ? starts[i + 1] - MarkMs : last;
                var hash = InForce(deployments, loop, starts[i])?.ContentHash;
                if (open is { } o && o.Hash == hash) { open = (o.From, to, hash); continue; }
                if (open is { } done) pieces.Add((done.From, done.To, done.Hash, loop));
                open = (starts[i], to, hash);
            }
            if (open is { } final) pieces.Add((final.From, final.To, final.Hash, loop));
        }

        var byLoop = targets.GroupBy(t => t.LoopId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var segments = new List<BackfillRecalcSegment>();
        var index = 0;
        foreach (var g in pieces.GroupBy(p => (p.From, p.To, p.Hash))
                     .OrderBy(g => g.Key.From).ThenBy(g => g.Key.To).ThenBy(g => g.Key.Hash ?? "", StringComparer.Ordinal))
        {
            var segmentLoops = g.Select(p => p.Loop).OrderBy(l => l.LoopId, StringComparer.Ordinal).ToList();
            var segmentTargets = segmentLoops.SelectMany(l => byLoop.TryGetValue(l.LoopId, out var t) ? t : new List<BackfillTarget>())
                .Where(t => t.WindowEndMs >= g.Key.From && t.WindowEndMs <= g.Key.To).ToList();
            var properties = g.Key.Hash is null ? null : bundles.Properties(g.Key.Hash);
            // CHG-233 (6.2d): each time chunk is cut into loop batches, one job each; the batch is folded into the chunk number
            // (time chunk x batches + batch), so a part stays identified by (segment, chunk) and every stored number is stable
            // 6.2g: a new backfill keeps linked loops in one batch; a re-plan reads the batches back; no input = the sorted cut
            var (batches, recordedSlots) = batching is null ? (Batches(segmentLoops, maxLoopsPerJob), -1) : BackfillLoopBatching.Cut(segmentLoops, maxLoopsPerJob, index, batching);
            if (recordedSlots < 0) recordedSlots = batches.Count;
            var trailing = batches.Count - recordedSlots;   // 6.2g fix 2: batches of loops added since the record, numbered after the recorded range
            var timeChunks = (int)((g.Key.To - g.Key.From) / chunkMs) + 1;
            if (batchesUsed is not null) batchesUsed[index] = batches.Select(b => (IReadOnlyList<string>)b.Select(l => l.LoopId).ToList()).ToList();
            var tc = 0;
            for (var from = g.Key.From; from <= g.Key.To; from += chunkMs)
            {
                // CHG-233 (3.4b): one job per chunk, warmed up before its own first mark, with only the targets inside it
                var to = Math.Min(from + chunkMs - MarkMs, g.Key.To);
                var chunkTargets = segmentTargets.Where(t => t.WindowEndMs >= from && t.WindowEndMs <= to).ToList();
                for (var position = 0; position < batches.Count; position++)
                {
                    var batch = batches[position];
                    // recorded slots: time chunk x recordedSlots + position (as recorded); trailing batches after the whole recorded range
                    var chunk = position < recordedSlots ? tc * recordedSlots + position
                        : timeChunks * recordedSlots + tc * trailing + (position - recordedSlots);
                    if (batch.Count == 0) continue;   // 6.2g fix: an emptied recorded batch keeps its chunk number, runs no job
                    var ids = batch.Select(l => l.LoopId).ToHashSet(StringComparer.Ordinal);
                    var batchTargets = batches.Count == 1 ? chunkTargets : chunkTargets.Where(t => ids.Contains(t.LoopId)).ToList();
                    var everyMark = (long)batch.Count * kindCount * ((to - from) / MarkMs + 1);
                    segments.Add(new BackfillRecalcSegment(index, batch, from, to, from - WarmupMs(window.PersistenceWindows),
                        properties is null ? null : g.Key.Hash, properties,
                        batchTargets.Count == everyMark ? null : Ranges(batchTargets), batchTargets.Count, chunk));
                }
                tc++;
            }
            index++;
        }
        return segments;
    }

    /// <summary>
    /// The deployed bundle's own values exactly as the live engine applies them (EffectiveBundleSelector.apply on the bundle
    /// that ConfigDeploymentService broadcast with its <c>layers</c> verbatim): the SITE, PROFILE and LOOP layer contents in the
    /// bundle's layer order; a null or RESET_TO_INHERITED value leaves the lower one; FACTORY and REGIME are not applied (the
    /// class pack and registry stay the job's base, as live). BoundedBundle.apply takes one flat object, and some profile
    /// fields are set by two keys (G5 / G6.period_min_s -> tauMinS; G5 / G7 / G9 cycles -> minValidCycles), so a key a later
    /// layer writes again moves to the end: per field, the last write wins as it does layer by layer.
    /// </summary>
    public static string LiveBundleProperties(string layersJson)
    {
        var merged = new JsonObject();
        if (JsonNode.Parse(layersJson) is not JsonArray layers) return merged.ToJsonString();
        foreach (var layer in layers)
        {
            if (layer is not JsonObject l || l["content"] is not JsonObject content) continue;
            // a kind that is not a string is not one the engine applies (and must not throw: fix round 1, minor 5)
            if (l["kind"] is not JsonValue kind || !kind.TryGetValue<string>(out var k) || k is not ("SITE" or "PROFILE" or "LOOP")) continue;
            foreach (var (key, value) in content)
            {
                if (value is null || (value is JsonValue v && v.TryGetValue<string>(out var s) && s == ResetToInherited)) continue;
                merged.Remove(key);
                merged[key] = value.DeepClone();
            }
        }
        return merged.ToJsonString();
    }

    private const string ResetToInherited = "RESET_TO_INHERITED";

    /// <summary>Targets as runs of consecutive marks, per loop and window kind (shortest kind first).</summary>
    public static IReadOnlyList<BackfillTargetRange> Ranges(IEnumerable<BackfillTarget> targets)
    {
        var ranges = new List<BackfillTargetRange>();
        foreach (var g in targets.GroupBy(t => (t.LoopId, t.WindowKind))
                     .OrderBy(g => g.Key.LoopId, StringComparer.Ordinal)
                     .ThenBy(g => BackfillRecalcOptions.KindMinutes(g.Key.WindowKind)).ThenBy(g => g.Key.WindowKind, StringComparer.Ordinal))
        {
            long from = 0, to = 0;
            var open = false;
            foreach (var end in g.Select(t => t.WindowEndMs).Distinct().OrderBy(e => e))
            {
                if (open && end == to + MarkMs) { to = end; continue; }
                if (open) ranges.Add(new BackfillTargetRange(g.Key.LoopId, g.Key.WindowKind, from, to));
                (from, to, open) = (end, end, true);
            }
            if (open) ranges.Add(new BackfillTargetRange(g.Key.LoopId, g.Key.WindowKind, from, to));
        }
        return ranges;
    }

    /// <summary>
    /// The plant days holding a recalculated window end in [first, last]: PlantClock.DayOf (CHG-106 day start), and for a
    /// window ending exactly at a day end also that day (PlantClock.DayEndingAt) - a stored KPI day D is classified as of
    /// DayEnd(D) with window_end &lt;= as-of, so the 06:00 window decides the day before the one DayOf names (fix round 1).
    /// </summary>
    public static IReadOnlyList<DateOnly> PlantDays(IEnumerable<long> windowEndsMs, PlantClock clock, long firstMarkMs, long lastMarkMs)
    {
        var days = new SortedSet<DateOnly>();
        foreach (var end in windowEndsMs.Where(e => e >= firstMarkMs && e <= lastMarkMs).Distinct())
        {
            var instant = DateTimeOffset.FromUnixTimeMilliseconds(end);
            days.Add(clock.DayOf(instant));
            if (clock.DayEndingAt(instant) is { } closed) days.Add(closed);
        }
        return days.ToList();
    }

    /// <summary>A segment's planned target window ends as runs of consecutive marks (null targets = every mark), the days
    /// its run invalidates whatever rows end up stored. Written on the run at submission.</summary>
    public static IReadOnlyList<BackfillEndRange> TargetEnds(BackfillRecalcSegment segment)
    {
        if (segment.Targets is null) return new[] { new BackfillEndRange(segment.FirstMarkMs, segment.LastMarkMs) };
        var ends = new SortedSet<long>();
        foreach (var r in segment.Targets)
            for (var m = r.FromMs; m <= r.ToMs; m += MarkMs) ends.Add(m);
        var ranges = new List<BackfillEndRange>();
        foreach (var end in ends)
        {
            if (ranges.Count > 0 && ranges[^1].ToMs + MarkMs == end) ranges[^1] = ranges[^1] with { ToMs = end };
            else ranges.Add(new BackfillEndRange(end, end));
        }
        return ranges;
    }

    /// <summary>Every 15-min mark of the ranges.</summary>
    public static IEnumerable<long> Expand(IEnumerable<BackfillEndRange> ranges)
    {
        foreach (var r in ranges)
            for (var m = r.FromMs; m <= r.ToMs; m += MarkMs) yield return m;
    }
}
