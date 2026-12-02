using System.Globalization;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>CHG-236 Task 5.4: the handlers behind <see cref="GapEndpoints"/>, testable without a host.</summary>
public sealed class GapApi
{
    public const int ListLimit = 500;
    /// <summary>CHG-251 review I-1: Retry of a gap that is still LOADING (409).</summary>
    public const string BeingLoaded = "This gap is being loaded";
    private static readonly string[] AllStates =
    {
        GapStates.Open, GapStates.Closed, GapStates.Waiting, GapStates.Loading, GapStates.Recalculated,
        GapStates.NotOnOt, GapStates.TooOld, GapStates.Dismissed,
    };

    private readonly IDataGapStore _gaps;
    private readonly IBackfillRunStore _runs;
    private readonly IBackfillRegistry _registry;
    private readonly IOtSourceCatalog _catalog;
    private readonly ILoopFeedState _feeds;
    private readonly IBackfillRunClock _clock;
    private readonly BackfillOptions _backfill;
    private readonly AutoBackfillOptions _auto;
    private readonly IAuditEmitter _audit;

    public GapApi(IDataGapStore gaps, IBackfillRunStore runs, IBackfillRegistry registry, IOtSourceCatalog catalog,
        ILoopFeedState feeds, IBackfillRunClock clock, BackfillOptions backfill, AutoBackfillOptions auto,
        IAuditEmitter audit)
    {
        _gaps = gaps;
        _runs = runs;
        _registry = registry;
        _catalog = catalog;
        _feeds = feeds;
        _clock = clock;
        _backfill = backfill;
        _auto = auto;
        _audit = audit;
    }

    /// <summary>Newest first, at most 500. <paramref name="state"/>: one or more states, comma-separated;
    /// <paramref name="from"/>: an ISO time (gaps still open or ended at or after it).</summary>
    public async Task<IResult> ListAsync(string? state, string? from, CancellationToken ct)
    {
        var states = (state ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToUpperInvariant()).Distinct().ToList();
        if (states.FirstOrDefault(s => !AllStates.Contains(s)) is { } unknown)
            return Results.BadRequest(new { error = $"Unknown state '{unknown}'; use one of {string.Join(", ", AllStates)}", field = "state" });
        long? fromMs = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                return Results.BadRequest(new { error = "From is not a valid time", field = "from" });
            fromMs = parsed.ToUnixTimeMilliseconds();
        }
        return Results.Ok((await _gaps.ListAsync(states, fromMs, ListLimit, ct)).Select(GapDto.From).ToList());
    }

    /// <summary>Starts a MANUAL run for the gap's scope and puts a closed gap to LOADING with the run's id (an open gap
    /// stays OPEN, final review I1). A person decided,
    /// so the automatic age and attempt limits do not apply; the run still keeps within the span and age limits of every
    /// backfill (400 with a plain reason). 409 while any run is active (the manual rule), and for a gap still LOADING
    /// (CHG-251 review I-1: it stays LOADING until the scheduler's next check after its run ended, so a second Retry in
    /// that time would start a duplicate run over the same range).</summary>
    public async Task<IResult> RetryAsync(Guid gapId, string user, CancellationToken ct)
    {
        if (await _gaps.GetAsync(gapId, ct) is not { } gap) return Results.NotFound();
        if (gap.State is GapStates.Recalculated or GapStates.Dismissed)
            return Results.BadRequest(new
            {
                error = gap.State == GapStates.Recalculated ? "This gap is already recalculated" : "This gap was dismissed",
            });
        if (gap.State == GapStates.Loading) return Results.Conflict(new { error = BeingLoaded });
        var (otSource, noSource) = await OtSourceAsync(ct);
        if (otSource is null) return Results.BadRequest(new { error = noSource });

        IReadOnlyList<RegistryLoop> registry;
        try { registry = await _registry.LoopsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Json(new { error = "The loop list is not available right now" }, statusCode: 502);
        }
        // CHG-253: a whole-source gap loads the loops delivering when it started, as the scheduler does.
        IReadOnlySet<string> delivering = gap.LoopId is null
            ? await WholeSourceLoops.OfAsync(gap, _feeds, _gaps, ct) : new HashSet<string>();
        var open = gap.EndMs is null;
        // An earlier load of the open gap already covered its start (the scheduler moves the row there at its next check).
        if (open && await _runs.LatestForGapAsync(gap.GapId, ct) is
                { State: BackfillStates.Loaded or BackfillStates.Recalculating or BackfillStates.Done } last
            && last.ToMs > gap.StartMs)
            gap = gap with { StartMs = last.ToMs };
        var now = _clock.UtcNow;
        var scope = AutoBackfillRules.ScopeOf(gap, registry, delivering, now.ToUnixTimeMilliseconds());
        if (Reject(scope, now) is { } why) return Results.BadRequest(new { error = why });

        var started = await _runs.TryStartAsync(new NewBackfillRun(otSource.Value, scope.LoopIds, scope.FromMs, scope.ToMs,
            BackfillTriggers.Manual, user, new[] { gap.GapId }, _backfill.RecalcMode), ct);
        if (started.Decision == StartDecision.Conflict) return Results.Conflict(new { error = BackfillApi.RunningMessage });

        var id = started.BackfillId!.Value;
        // Final review I1: an open gap stays OPEN and run-less. The run loads [start, now - 10 min) and carries the gap id;
        // once it has loaded, the scheduler moves the gap's start to the run's end (as for its own open-gap loads), so the
        // rest is still a gap. It is never marked RECALCULATED for a range that was not loaded.
        // A closed gap: compare-and-set on the state read; when the gap moved on meanwhile (scheduler, a second person),
        // stop the run so none stays unlinked.
        if (!open && !await _gaps.UpdateAsync(gap with { State = GapStates.Loading, BackfillId = id, Reason = null, NextCheckAt = null },
            gap.State, ct))
        {
            await _runs.TryCancelAsync(id, ct);
            return Results.Conflict(new { error = "This gap changed while the backfill was starting; nothing was loaded. Check its state and try again" });
        }
        _audit.Emit("ingestion.gap.retried", user, gap.GapId.ToString(), new { backfillId = id, loops = scope.LoopIds.Count });
        return Results.Accepted($"/backfills/{id}", new { backfillId = id });
    }

    /// <summary>DISMISSED with the person's name. A gap already recalculated or dismissed is left as it is (204).</summary>
    public async Task<IResult> DismissAsync(Guid gapId, string user, CancellationToken ct)
    {
        if (await _gaps.GetAsync(gapId, ct) is not { } gap) return Results.NotFound();
        if (gap.State is GapStates.Recalculated or GapStates.Dismissed) return Results.NoContent();
        if (!await _gaps.UpdateAsync(gap with { State = GapStates.Dismissed, Reason = "dismissed by " + user }, gap.State, ct))
            return Results.Conflict(new { error = "This gap changed just now; check its state and try again" });
        _audit.Emit("ingestion.gap.dismissed", user, gapId.ToString());
        return Results.NoContent();
    }

    private string? Reject(GapScope scope, DateTimeOffset now)
    {
        if (scope.LoopIds.Count == 0) return "There are no loops to load for this gap";
        if (scope.ToMs <= scope.FromMs) return "This gap is too recent to load yet; try again in a few minutes";
        if (scope.ToMs - scope.FromMs > TimeSpan.FromDays(_backfill.MaxSpanDays).TotalMilliseconds)
            return $"The gap is longer than {_backfill.MaxSpanDays} days: use Backfill with a shorter range";
        if (scope.FromMs < (now - TimeSpan.FromDays(_backfill.MaxAgeDays)).ToUnixTimeMilliseconds())
            return $"The gap is older than {_backfill.MaxAgeDays} days and can no longer be loaded";
        return null;
    }

    /// <summary>The single active OT IoTDB source; with several, Gaps:OtSourceId (as the scheduler).</summary>
    private async Task<(Guid? Id, string? Reason)> OtSourceAsync(CancellationToken ct)
    {
        var active = await _catalog.ActiveOtSourcesAsync(ct);
        if (_auto.OtSourceId is { } chosen && active.Contains(chosen)) return (chosen, null);
        if (active.Count == 1) return (active[0], null);
        return (null, active.Count == 0
            ? "No plant history data source is set up"
            : "Several plant history data sources are active; choose one in the settings");
    }
}
