namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-243 (v2.10.2, O-1): a load of an open gap's part (a person's Retry, or the automatic load of an open gap) that
/// published nothing for the gap means the OT side does not hold that part either. Before v2.10.2 the scheduler only
/// moved the open row's start to the run's end, so the retried range vanished from the gap list (only the run row
/// remembered it). Now that range, [old start, run end), is kept as its own CLOSED row in NOT_ON_OT carrying the run id.
/// The open remainder stays OPEN and run-less (final review I1), so a source-wide merge can still delete it.
/// <list type="bullet">
/// <item>Nothing published: the run's published count is 0, or (per-loop gap in a run with other loops) the run has no
/// hour row with samples for the gap's loop (hour rows are written only for loop-hours that published).</item>
/// <item>The row is written right after the start moved: the register is unique on (source, loop, start), so the old start
/// is free only then. A failed write is logged and loses only that record (the behaviour before v2.10.2).</item>
/// <item>No notification: a person asked for the load, and the run row says it loaded nothing.</item>
/// </list>
/// </summary>
public sealed partial class AutoBackfillScheduler
{
    /// <summary>The NOT_ON_OT row for the part of <paramref name="gap"/> that <paramref name="run"/> covered, or null when
    /// the run published samples for the gap (today's behaviour: only the start moves).</summary>
    private async Task<DataGap?> NotOnOtPartAsync(DataGap gap, BackfillRunRow run, CancellationToken ct)
    {
        if (run.PublishedCount > 0)
        {
            if (gap.LoopId is null) return null;   // a whole-source gap: some of its loops were loaded
            var hours = await _runs.ListHoursAsync(run.BackfillId, ct);
            if (hours.Any(h => h.Published > 0 && string.Equals(h.LoopId, gap.LoopId, StringComparison.OrdinalIgnoreCase)))
                return null;
        }
        return new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = gap.DataSourceId, LoopId = gap.LoopId, StartMs = gap.StartMs,
            EndMs = run.ToMs, State = GapStates.NotOnOt, Origin = gap.Origin, Reason = GapReasons.NotOnOt,
            BackfillId = run.BackfillId,
        };
    }

    private async Task RecordNotOnOtAsync(DataGap part, CancellationToken ct)
    {
        try
        {
            await _gaps.OpenAsync(part, ct);
            _log.LogInformation("Data gap ({Loop}): {From:o} to {To:o} is not on the OT side (backfill {Run} loaded nothing); " +
                                "recorded as its own gap, the rest stays open", part.LoopId ?? "all loops",
                DateTimeOffset.FromUnixTimeMilliseconds(part.StartMs), DateTimeOffset.FromUnixTimeMilliseconds(part.EndMs!.Value),
                part.BackfillId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Data gap ({Loop}): the range backfill {Run} found nothing for could not be recorded: {Message}",
                part.LoopId ?? "all loops", part.BackfillId, ex.Message);
        }
    }
}
