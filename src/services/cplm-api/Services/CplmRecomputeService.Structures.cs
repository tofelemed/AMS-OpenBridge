// Loop types Phase 4 (CHG-345): a bounded job gets the structure each loop had over its range (Services/Structures/
// StructureTimeline) and the partners it must read as context, only when a run loop was a cascade member then. A run of
// standalone loops reads one query, gets nothing, and its arguments stay byte-identical.
using System.Text;
using Traverse.CplmApi.Services.Structures;

namespace Traverse.CplmApi.Services;

public sealed partial class CplmRecomputeService
{
    /// <summary>The backfill job's System Response warm-up before read-from (RecalcPlan --response-warmup-ms default = the live
    /// Response job's longest capture, ResponseJobConfig.maxCaptureS = 4 h; cplm-api sends no override). The structure range of a
    /// backfill part starts there, so the response replay's samples have their structure too.</summary>
    public const long ResponseWarmupMs = 4 * 3_600_000L;

    /// <summary>The structure range of a backfill part: [read-from - response warm-up, last mark).</summary>
    internal static (long FromMs, long ToMs) BackfillStructureRange(Backfill.BackfillRecalcSegment segment) =>
        (segment.ReadFromMs - ResponseWarmupMs, segment.LastMarkMs);

    /// <summary>The run's structure inputs (none for a Kafka-sourced replay: it has no range to reconstruct).</summary>
    private async Task<StructureTimelineInputs> StructureInputsAsync(string loopId, ReplaySupport support, BackfillSubmission? backfill,
        CancellationToken ct)
    {
        if (backfill is not null)
        {
            var (from, to) = BackfillStructureRange(backfill.Segment);
            return await StructureTimelineReader.ReadAsync(_dataSource, backfill.Segment.Loops.Select(l => l.LoopId).ToList(), from, to, Device, ct);
        }
        var historian = string.Equals(support.Source, "iotdb", StringComparison.OrdinalIgnoreCase);
        return historian && support.ToMs > support.FromMs
            ? await StructureTimelineReader.ReadAsync(_dataSource, new[] { loopId }, support.FromMs, support.ToMs, Device, ct)
            : StructureTimelineInputs.None;
    }

    private string Device(string loopId) => CplmRecomputeOptions.HistorianDevice(_historianPrefix, loopId);

    /// <summary>
    /// CHG-345: <c>--structures-b64</c> = base64 UTF-8 JSON <c>[{loop_id, from_ms, to_ms, structure}]</c> (to_ms null = to the end
    /// of the run; structure = the exact cplm.loop.structure string of that period) and, when a partner is not a run loop,
    /// <c>--context-loops-b64</c> = base64 UTF-8 JSON <c>[{loop_id, site, loop_type, iotdb_device, grid_seconds, asset_uuid}]</c>.
    /// Nothing (an empty list) when no run loop was a cascade member in the range.
    /// </summary>
    internal static IReadOnlyList<string> StructureArgs(StructureTimelineInputs? inputs)
    {
        if (inputs is null || inputs.IsEmpty) return Array.Empty<string>();
        var args = new List<string> { "--structures-b64", Base64(StructureTimeline.SegmentsJson(inputs.Segments)) };
        if (inputs.ContextLoops.Count > 0)
            args.AddRange(new[] { "--context-loops-b64", Base64(StructureTimeline.ContextLoopsJson(inputs.ContextLoops)) });
        return args;
    }

    private static string Base64(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
}
