// CHG-455: the classified loops of one scope, for the reads that show them (fleet/kpis, its lists and trend, and the review
// list): the present, any past instant, and the picture the performance figures come from (FleetKpiPicture). One read and one
// classification per scope behind the fleet cache; both controllers build the same keys, so they share it.
using Npgsql;
using Traverse.CplmApi.Data;

namespace Traverse.CplmApi.Services.Kpi;

public sealed class FleetKpiReader(NpgsqlDataSource db, FleetReadCache cache, TimeSpan ttl)
{
    /// <summary>Past instants change little, so they are cached longer than the present.</summary>
    private static readonly TimeSpan PastTtl = TimeSpan.FromMinutes(10);

    public sealed record Snapshot(IReadOnlyList<KpiLoop> Loops, DateTimeOffset ComputedAt);

    /// <summary>The present classification.</summary>
    public Task<(Snapshot Value, bool Hit)> NowAsync(KpiThresholds t, string? site, string? area, string? unit, CancellationToken ct) =>
        // the key carries t (its WindowKind included): the 12 h and 24 h pictures are cached apart
        cache.GetOrCreateAsync<Snapshot>($"kpis|{site}|{area}|{unit}|{t}", ttl, async token =>
        {
            var now = DateTimeOffset.UtcNow;
            return new Snapshot(await FleetKpiSnapshot.ClassifyAsync(db, t, site, area, unit, now, token), now);
        }, ct);

    /// <summary>The classification as of an exact instant (a trend day, the last picture), from the rows that existed then. The
    /// key is the instant itself, so a trend point and its drill-down share one snapshot.</summary>
    public Task<(Snapshot Value, bool Hit)> AtAsync(KpiThresholds t, string? site, string? area, string? unit, DateTimeOffset asOf, CancellationToken ct)
    {
        var at = asOf.ToUniversalTime();
        return cache.GetOrCreateAsync<Snapshot>($"kpis-at|{site}|{area}|{unit}|{t}|{at:O}", PastTtl, async token =>
            new Snapshot(await FleetKpiSnapshot.ClassifyAsync(db, t, site, area, unit, at, token), at), ct);
    }

    /// <summary>What the screens show now: the present, and the picture the performance figures come from.</summary>
    public async Task<(FleetKpiView View, bool Hit)> ViewAsync(KpiThresholds t, string? site, string? area, string? unit, CancellationToken ct)
    {
        var (now, hit) = await NowAsync(t, site, area, unit, ct);
        var choice = FleetKpiPicture.Choose(now.Loops, t, now.ComputedAt);
        if (!choice.LastPicture) return (new FleetKpiView(now.Loops, now.Loops, choice, now.ComputedAt), hit);
        var (then, thenHit) = await AtAsync(t, site, area, unit, choice.PictureAt!.Value, ct);
        return (new FleetKpiView(now.Loops, then.Loops, choice, now.ComputedAt), hit && thenHit);
    }
}

/// <summary>The loops as they stand now and as the performance figures show them (the same list unless a last picture is shown).</summary>
public sealed record FleetKpiView(IReadOnlyList<KpiLoop> Now, IReadOnlyList<KpiLoop> Shown, FleetKpiPicture.Choice Picture, DateTimeOffset ComputedAt)
{
    /// <summary>The loops a key counts and lists: count = list, because both come from here.</summary>
    public IReadOnlyList<KpiLoop> For(string key) => FleetKpiPicture.AlwaysNow(key) ? Now : Shown;

    public bool IsLast(string key) => Picture.LastPicture && !FleetKpiPicture.AlwaysNow(key);

    /// <summary>The figures of the cards, each from the loops its list shows.</summary>
    public IReadOnlyList<KpiFigure> Figures(KpiThresholds t)
    {
        var shown = FleetKpiClassifier.Figures(Shown, t);
        if (!Picture.LastPicture) return shown;
        var now = FleetKpiClassifier.Figures(Now, t).Where(f => FleetKpiPicture.AlwaysNow(f.Key)).ToDictionary(f => f.Key);
        return shown.Select(f => now.GetValueOrDefault(f.Key, f)).ToList();
    }

    /// <summary>Today's trend point: the cards, and the detected lists (CHG-456) from the same picture.</summary>
    public IEnumerable<KpiFigure> TrendFigures(KpiThresholds t) => Figures(t).Concat(FleetKpiDetected.Figures(Shown, t));

    /// <summary>A loop's age is always its true age, also in a list taken from a last picture.</summary>
    public KpiLoop Aged(KpiLoop l) => l.Row.WindowEnd is { } end ? l with { AgeSeconds = (ComputedAt - end).TotalSeconds } : l;
}
