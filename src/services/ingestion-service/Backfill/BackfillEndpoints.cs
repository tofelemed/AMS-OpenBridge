using System.Security.Claims;
using System.Security.Cryptography;
using Traverse.Auth;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.5: the backfill API (ingestion.manage). The public surface rides the existing gateway route
/// /api/ingestion/* -> this service, so no gateway change is needed. JSON is camelCase (lane contract).
/// </summary>
public static class BackfillEndpoints
{
    public static void MapBackfillEndpoints(this WebApplication app)
    {
        app.MapGapEndpoints(); // CHG-236 Task 5.4

        app.MapPost("/backfills/preview", (BackfillRequest request, BackfillApi api, CancellationToken ct) =>
            api.PreviewAsync(request, ct)).RequireAuthorization(Perms.IngestionManage);

        app.MapPost("/backfills", (BackfillRequest request, ClaimsPrincipal user, BackfillApi api, CancellationToken ct) =>
            api.StartAsync(request, UserName(user), ct)).RequireAuthorization(Perms.IngestionManage);

        app.MapGet("/backfills", (BackfillApi api, CancellationToken ct) =>
            api.ListAsync(ct)).RequireAuthorization(Perms.IngestionManage);

        app.MapGet("/backfills/{id:guid}", (Guid id, BackfillApi api, CancellationToken ct) =>
            api.GetAsync(id, ct)).RequireAuthorization(Perms.IngestionManage);

        app.MapPost("/backfills/{id:guid}/cancel", (Guid id, ClaimsPrincipal user, BackfillApi api, CancellationToken ct) =>
            api.CancelAsync(id, UserName(user), ct)).RequireAuthorization(Perms.IngestionManage);
    }

    internal static string UserName(ClaimsPrincipal user) =>
        user.FindFirst("preferred_username")?.Value
        ?? user.FindFirst(ClaimTypes.Name)?.Value
        ?? user.FindFirst("sub")?.Value
        ?? "unknown";
}

/// <summary>The handlers behind <see cref="BackfillEndpoints"/>, testable without a host.</summary>
public sealed class BackfillApi
{
    public const string RunningMessage = "Another backfill is running";
    private const int ListLimit = 50;

    private readonly IBackfillRunStore _store;
    private readonly IBackfillSourceFactory _sources;
    private readonly IBackfillRegistry _registry;
    private readonly BackfillPreviewer _previewer;
    private readonly IBackfillRunClock _clock;
    private readonly BackfillOptions _options;
    private readonly IAuditEmitter _audit;

    public BackfillApi(IBackfillRunStore store, IBackfillSourceFactory sources, IBackfillRegistry registry,
        BackfillPreviewer previewer, IBackfillRunClock clock, BackfillOptions options, IAuditEmitter audit)
    {
        _store = store;
        _sources = sources;
        _registry = registry;
        _previewer = previewer;
        _clock = clock;
        _options = options;
        _audit = audit;
    }

    public async Task<IResult> PreviewAsync(BackfillRequest request, CancellationToken ct)
    {
        var (bad, source, selection) = await PrepareAsync(request, ct);
        if (bad is not null) return bad;
        try
        {
            return Results.Ok(await _previewer.BuildAsync(source!, selection!, request.FromMs, request.ToMs, ct));
        }
        catch (IotDbException ex)
        {
            return Results.Json(new { error = "The history could not be read: " + ex.Message }, statusCode: 502);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)   // HttpClient timeout, not unwrapped
        {
            return Results.Json(new { error = "The history did not answer in time" }, statusCode: 502);
        }
    }

    public async Task<IResult> StartAsync(BackfillRequest request, string user, CancellationToken ct)
    {
        var (bad, _, selection) = await PrepareAsync(request, ct);
        if (bad is not null) return bad;
        if (selection!.Loadable.Count == 0)
            return Results.BadRequest(new { error = "None of these loops can be loaded", field = "loopIds" });

        // Registry spelling for known loops, so "fic101" and "FIC101" are the same request when a start resumes.
        var loopIds = BackfillRequest.Normalize(
            selection.Loadable.Select(l => l.LoopId).Concat(selection.Skipped.Select(s => s.LoopId)));
        var started = await _store.TryStartAsync(new NewBackfillRun(request.DataSourceId, loopIds,
            request.FromMs, request.ToMs, BackfillTriggers.Manual, user, Mode: _options.RecalcMode), ct);
        if (started.Decision == StartDecision.Conflict)
            return Results.Conflict(new { error = RunningMessage });

        var id = started.BackfillId!.Value;
        _audit.Emit("ingestion.backfill.started", user, id.ToString(), new
        {
            dataSourceId = request.DataSourceId, loops = loopIds.Length,
            fromUtc = BackfillTime.Iso(request.FromMs), toUtc = BackfillTime.Iso(request.ToMs),
        });
        return Results.Accepted($"/backfills/{id}", new { backfillId = id });
    }

    public async Task<IResult> ListAsync(CancellationToken ct) =>
        Results.Ok((await _store.ListAsync(ListLimit, ct)).Select(BackfillRunDto.From).ToList());

    public async Task<IResult> GetAsync(Guid id, CancellationToken ct) =>
        await _store.GetAsync(id, ct) is { } row ? Results.Ok(BackfillRunDto.From(row)) : Results.NotFound();

    /// <summary>Only a run that is still waiting, loading or checking can be stopped; a 400 (not 409) for an ended
    /// one, because the screen reads every 409 as "another backfill is running".</summary>
    public async Task<IResult> CancelAsync(Guid id, string user, CancellationToken ct)
    {
        if (await _store.GetAsync(id, ct) is null) return Results.NotFound();
        if (!await _store.TryCancelAsync(id, ct))
            return Results.BadRequest(new { error = "This backfill has finished loading and can no longer be stopped" });
        _audit.Emit("ingestion.backfill.cancelled", user, id.ToString());
        return Results.Ok(BackfillRunDto.From((await _store.GetAsync(id, ct))!));
    }

    /// <summary>Range rules, the data source and the loop classification: shared by preview and start.</summary>
    private async Task<(IResult? Bad, BackfillSource? Source, LoopSelection? Selection)> PrepareAsync(
        BackfillRequest request, CancellationToken ct)
    {
        if (BackfillRules.Validate(request, _clock.UtcNow, _options) is { } invalid)
            return (Results.BadRequest(new { error = invalid.Error, field = invalid.Field }), null, null);
        BackfillSource? source;
        try { source = await _sources.OpenAsync(request.DataSourceId, ct); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)   // as the /test endpoint
        {
            return (Results.BadRequest(new
            {
                error = "The saved password of this data source cannot be read; enter it again", field = "dataSourceId",
            }), null, null);
        }
        if (source is null)
            return (Results.BadRequest(new { error = "Choose a plant history data source", field = "dataSourceId" }), null, null);
        IReadOnlyList<Pipeline.RegistryLoop> registry;
        try { registry = await _registry.LoopsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (Results.Json(new { error = "The loop list is not available right now" }, statusCode: 502), null, null);
        }
        try { return (null, source, await BackfillPreviewer.ClassifyAsync(request.NormalizedLoopIds(), registry, source, ct)); }
        catch (IotDbException ex)   // Task 1.2b: the OT device lookup of a ** pattern
        {
            return (Results.Json(new { error = "The history could not be read: " + ex.Message }, statusCode: 502), null, null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (Results.Json(new { error = "The history did not answer in time" }, statusCode: 502), null, null);
        }
    }
}
