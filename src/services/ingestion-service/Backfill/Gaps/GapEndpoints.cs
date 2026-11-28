using System.Security.Claims;
using Traverse.Auth;

namespace Traverse.IngestionService.Backfill.Gaps;

/// <summary>
/// CHG-236 Task 5.4: the data-gap list of Pipeline Health. GET /gaps (ingestion.view); POST /gaps/{id}/retry and
/// /gaps/{id}/dismiss (ingestion.manage). Rides the gateway route /api/ingestion/*; JSON is camelCase.
/// </summary>
public static class GapEndpoints
{
    public static void MapGapEndpoints(this WebApplication app)
    {
        app.MapGet("/gaps", (string? state, string? from, GapApi api, CancellationToken ct) =>
            api.ListAsync(state, from, ct)).RequireAuthorization(Perms.IngestionView);

        app.MapPost("/gaps/{id:guid}/retry", (Guid id, ClaimsPrincipal user, GapApi api, CancellationToken ct) =>
            api.RetryAsync(id, BackfillEndpoints.UserName(user), ct)).RequireAuthorization(Perms.IngestionManage);

        app.MapPost("/gaps/{id:guid}/dismiss", (Guid id, ClaimsPrincipal user, GapApi api, CancellationToken ct) =>
            api.DismissAsync(id, BackfillEndpoints.UserName(user), ct)).RequireAuthorization(Perms.IngestionManage);
    }
}

/// <summary>A gap on the wire (camelCase). loopId null means the whole source.</summary>
public sealed record GapDto(
    Guid GapId, Guid DataSourceId, string? LoopId, string StartUtc, string? EndUtc, string State, string Origin,
    string? Reason, Guid? BackfillId)
{
    public static GapDto From(DataGap g) => new(g.GapId, g.DataSourceId, g.LoopId, BackfillTime.Iso(g.StartMs),
        g.EndMs is { } end ? BackfillTime.Iso(end) : null, g.State, g.Origin, g.Reason, g.BackfillId);
}
