using System.Globalization;
using System.Text;
using System.Text.Json;
using Traverse.CplmApi.Services.Backfill;

namespace Traverse.CplmApi.Services;

/// <summary>The three evidence-clock job arguments (plan Task 3.2b): zone id, HH:mm day start, boundary kinds.</summary>
public sealed record BackfillEvidenceClock(string ZoneId, string DayStart, string BoundaryKinds);

/// <summary>
/// CHG-233 (data-gap backfill, Task 3.4) - the bounded recalculation after a backfill, submitted through the core StartAsync
/// path (register the analysis run first, upload the jar once, POST /jars/{id}/run, mark the run) with purpose BACKFILL.
/// The job's arguments are the plan's Task 3.2 table; the run's manifest carries the mode (FILL_GAPS | RECALCULATE_ALL, read
/// by the result consumer) and the backfill it belongs to (read by the monitor).
/// </summary>
public sealed partial class CplmRecomputeService
{
    public const string BackfillEntryClass = "com.ams.flink.cplm.backfill.CplmBackfillRecalcJob";

    /// <summary>One run per backfill segment and chunk (CHG-233 3.4b): a redelivered LOADED event or a replan finds the run
    /// instead of starting another. Only ever looked up whole (AnalysisRunStore.FindByIdempotencyKeyAsync), never parsed.</summary>
    public static string BackfillIdempotencyKey(Guid backfillId, int segment, int chunk) => $"backfill:{backfillId}:{segment}:{chunk}";

    /// <summary>analysis_run.loop_id of a backfill run (it covers several loops; the manifest lists them).</summary>
    public static string BackfillRunLoopId(Guid backfillId) => $"backfill:{backfillId}";

    /// <summary>The segment a BACKFILL run evaluates (threaded through the core StartAsync like ShadowBundle).</summary>
    private sealed record BackfillSubmission(BackfillRecalcPlan Plan, BackfillRecalcSegment Segment, int Parallelism);

    public async Task<IReadOnlyList<CplmRecomputeHandle>> StartBackfillRecalcAsync(BackfillRecalcPlan plan, CancellationToken ct)
    {
        var handles = new List<CplmRecomputeHandle>();
        var parallelism = Math.Max(1, _options.BackfillParallelism);
        foreach (var segment in plan.Segments.Where(s => s.HasWork).OrderBy(s => s.Index).ThenBy(s => s.Chunk))
        {
            // the historian range the job reads (the chunk's own warm-up included) is the run's requested range
            var support = new ReplaySupport("iotdb", segment.ReadFromMs, segment.LastMarkMs, null, null);
            handles.Add(await StartAsync(BackfillRunLoopId(plan.Info.BackfillId), false, false, 0L, BackfillGateRule.Purpose, "backfill",
                BackfillIdempotencyKey(plan.Info.BackfillId, segment.Index, segment.Chunk), support, null, ct, null,
                new BackfillSubmission(plan, segment, parallelism)));
        }
        return handles;
    }

    /// <summary>
    /// The job's program arguments (plan Task 3.2): --analysis-run-id, --loops-b64, --read-from-ms, --first-mark-ms,
    /// --last-mark-ms, --targets-b64 (left out = every mark), --bundle-hash / --bundle-properties-b64 (left out = no bundle
    /// governs: the class pack does), --parallelism; plus --brokers (the job publishes its rows and reads the peer links).
    /// CHG-239 (6.2i): <c>--gap-from-ms</c> / <c>--gap-to-ms</c> = the run's loaded range (both or neither).
    /// <c>--loops-b64</c> = base64 UTF-8 JSON <c>[{loop_id, site, loop_type, iotdb_device, asset_uuid}]</c> (asset_uuid null when
    /// the registry has none); <c>--targets-b64</c> = base64
    /// UTF-8 JSON <c>[{loop_id, window_kind, from_ms, to_ms}]</c>, every 15-min mark from from_ms to to_ms inclusive.
    /// Final-review C-I2 (contract ruling c): <c>--fuse-window-kinds</c> = the plan's kinds (Cplm:Backfill:WindowKinds; null =
    /// 12h,24h), always sent, so a run with every mark targeted (no --targets-b64) calculates exactly the planned kinds.
    /// </summary>
    internal static string BackfillArgs(BackfillRecalcSegment segment, Guid analysisRunId, string brokers, string? historianPrefix, int parallelism,
        BackfillEvidenceClock evidence, IReadOnlyList<string>? fuseWindowKinds = null, bool evidenceEnabled = true, int seriesCache = 4,
        long? gapFromMs = null, long? gapToMs = null, Structures.StructureTimelineInputs? structures = null)
    {
        var args = new List<string>
        {
            "--analysis-run-id", analysisRunId.ToString(),
            "--loops-b64", B64(JsonSerializer.Serialize(segment.Loops.Select(l => new
            {
                loop_id = l.LoopId, site = l.Site, loop_type = l.LoopType,
                iotdb_device = CplmRecomputeOptions.HistorianDevice(historianPrefix, l.LoopId),
                // the registry's asset: recalculated rows carry the live rows' asset_uuid
                asset_uuid = l.AssetUuid?.ToString(),
            }))),
            "--read-from-ms", Num(segment.ReadFromMs),
            "--first-mark-ms", Num(segment.FirstMarkMs),
            "--last-mark-ms", Num(segment.LastMarkMs),
        };
        if (segment.Targets is not null)
            args.AddRange(new[] { "--targets-b64", B64(JsonSerializer.Serialize(segment.Targets.Select(t => new
            {
                loop_id = t.LoopId, window_kind = t.WindowKind, from_ms = t.FromMs, to_ms = t.ToMs,
            }))) });
        if (segment.BundleHash is { } hash && segment.BundlePropertiesJson is { } properties)
            args.AddRange(new[] { "--bundle-hash", hash, "--bundle-properties-b64", B64(properties) });
        // CHG-233 (3.4c): the live Long / Fusion jobs' evidence clock; without these the job emits no boundary evidence
        args.AddRange(new[] { "--plant-time-zone", evidence.ZoneId, "--plant-day-start", evidence.DayStart,
            "--evidence-boundary-kinds", evidence.BoundaryKinds });
        // CHG-239: Cplm:Backfill:EvidenceEnabled=false. The plant clock above stays: the job reads it into the EvidencePolicy
        // only (RecalcPlan; mode NONE emits nothing), so leaving it in changes nothing else.
        if (!evidenceEnabled) args.AddRange(new[] { "--evidence-emit", "none" });
        args.AddRange(new[] { "--fuse-window-kinds", string.Join(',', fuseWindowKinds is { Count: > 0 } k ? k : BackfillRecalcPlanner.DefaultWindowKinds) });
        args.AddRange(new[] { "--series-cache", seriesCache.ToString(CultureInfo.InvariantCulture) });   // CHG-239 (3.6): decoded series kept per subtask
        // CHG-239 (6.2i): the run's loaded range; the job replays System Response only around it. A part planned before this
        // change has none recorded and sends none (the job then replays everything, as before).
        if (gapFromMs is { } gf && gapToMs is { } gt) args.AddRange(new[] { "--gap-from-ms", Num(gf), "--gap-to-ms", Num(gt) });
        args.AddRange(new[] { "--parallelism", parallelism.ToString(CultureInfo.InvariantCulture), "--brokers", brokers });
        // CHG-345: the cascade members' structure over the part's range and the partners to read; left out for standalone loops
        args.AddRange(StructureArgs(structures));
        return string.Join(' ', args);
    }

    /// <summary>
    /// CHG-233 (3.4c): the evidence clock the live jobs run on, read the way they get it. Zone = the resolved IANA id of
    /// Cpm:PlantTimeZone (<see cref="Kpi.PlantClock.ZoneId"/>: "local" is the host zone's id, IR is Asia/Tehran; never an offset
    /// except for a setting that IS a fixed offset), day start = Cpm:PlantDayStart, kinds = Cplm:Backfill:EvidenceBoundaryKinds
    /// (live: CPLM_EVIDENCE_BOUNDARY_KINDS, default 12h,24h; empty = "none", as the live submitter passes it).
    /// </summary>
    internal static BackfillEvidenceClock EvidenceClock(IConfiguration config)
    {
        var clock = Kpi.PlantClock.From(config);
        var kinds = config["Cplm:Backfill:EvidenceBoundaryKinds"];
        return new BackfillEvidenceClock(clock.ZoneId, clock.DayStartTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            kinds is null ? "12h,24h" : string.IsNullOrWhiteSpace(kinds) ? "none" : string.Join(',', kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
    }

    /// <summary>The BACKFILL run's manifest entries (merged with idempotency_key and source by AnalysisRunStore).</summary>
    internal static IReadOnlyDictionary<string, object?> BackfillManifest(BackfillRecalcPlan plan, BackfillRecalcSegment segment) =>
        new Dictionary<string, object?>
        {
            [BackfillManifestKeys.Mode] = BackfillGateRule.NormalizeMode(plan.Info.Mode),
            [BackfillManifestKeys.BackfillId] = plan.Info.BackfillId.ToString(),
            [BackfillManifestKeys.Segment] = segment.Index,
            [BackfillManifestKeys.Chunk] = segment.Chunk,
            [BackfillManifestKeys.MaxLoopsPerJob] = plan.MaxLoopsPerJob,
            [BackfillManifestKeys.EvidenceEnabled] = plan.EvidenceEnabled,
            [BackfillManifestKeys.PeerBatches] = plan.BatchesBySegment,
            [BackfillManifestKeys.GapFromMs] = plan.GapFromMs,
            [BackfillManifestKeys.GapToMs] = plan.GapToMs,
            [BackfillManifestKeys.BackfillLoopIds] = plan.Info.LoopIds,
            [BackfillManifestKeys.FromMs] = plan.Info.FromMs,
            [BackfillManifestKeys.ToMs] = plan.Info.ToMs,
            [BackfillManifestKeys.Published] = plan.Info.Published,
            [BackfillManifestKeys.PlanAtMs] = plan.Info.PlanAtMs,
            [BackfillManifestKeys.FirstMarkMs] = plan.FirstMarkMs,
            [BackfillManifestKeys.LastMarkMs] = plan.LastMarkMs,
            // this submission's own marks and warm-up (the chunk's, 3.4b); informative only, nothing reads them back
            ["segment_first_mark_ms"] = segment.FirstMarkMs,
            ["segment_last_mark_ms"] = segment.LastMarkMs,
            ["read_from_ms"] = segment.ReadFromMs,
            ["loop_ids"] = segment.Loops.Select(l => l.LoopId).ToList(),
            ["bundle_hash"] = segment.BundleHash,
            ["targets"] = segment.Targets is null ? "every mark" : segment.TargetCount.ToString(CultureInfo.InvariantCulture),
            [BackfillManifestKeys.TargetEnds] = BackfillRecalcPlanner.TargetEnds(segment).Select(r => new[] { r.FromMs, r.ToMs }).ToList(),
        };

    private static string B64(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    private static string Num(long v) => v.ToString(CultureInfo.InvariantCulture);
}
