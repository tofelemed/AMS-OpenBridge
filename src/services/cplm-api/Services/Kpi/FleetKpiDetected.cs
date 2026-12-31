// CHG-456: the "+N detected" of the three finding cards. A card counts what is suspected or confirmed (score 75 or more); beside it
// stand the loops of the same fault family that are only detected so far (DETECTED / CLASSIFIED: a weaker score, or found in one
// complete window), each with its own list and trend. Read from the classified loops like every other figure, so count = list.
// Read-time only: a stored day keeps each loop's outcome and family, so its detected loops are counted from what is already
// stored, and RuleVersion and the daily table are untouched.
namespace Traverse.CplmApi.Services.Kpi;

public static class FleetKpiDetected
{
    /// <summary>List key, the card it belongs to, fault family, label, what was detected.</summary>
    private static readonly (string Key, string Card, string Family, string Label, string What)[] Lists =
    {
        ("oscillating-detected", "oscillating", "OSCILLATION", "Oscillation detected", "Oscillation"),
        ("valve-detected", "valve", "FINAL_ELEMENT_NONLINEARITY", "Valve problem detected", "Final-element nonlinearity (stiction / backlash)"),
        ("effort-detected", "effort", "EXCESSIVE_EFFORT", "Excessive effort detected", "Excessive actuator effort"),
    };

    /// <summary>The list keys, in the order of the cards.</summary>
    public static readonly string[] Keys = Lists.Select(l => l.Key).ToArray();

    /// <summary>The card whose measure orders and explains a detected list; null for any other key.</summary>
    public static string? CardOf(string key) => Lists.FirstOrDefault(l => l.Key == key).Card;

    public static bool Matches(KpiLoop l, string key) =>
        l.Outcome == KpiOutcome.SymptomOnly && l.Family is { } family && Lists.Any(x => x.Key == key && x.Family == family);

    /// <summary>The "+N detected" of a card; null for a card without one.</summary>
    public static int? CountFor(IReadOnlyList<KpiLoop> loops, string card) =>
        Lists.FirstOrDefault(l => l.Card == card).Key is { } key ? loops.Count(l => Matches(l, key)) : null;

    /// <summary>The figures of the three lists (never cards of their own: GET fleet/kpis does not return them).</summary>
    public static IEnumerable<KpiFigure> Figures(IReadOnlyList<KpiLoop> loops, KpiThresholds t) => Lists.Select(l => new KpiFigure(
        l.Key, l.Label, loops.Count(x => Matches(x, l.Key)), loops.Count(x => x.State == KpiState.Assessed), "assessed loops",
        $"{l.What} detected, not yet suspected (evidence 35 to 74, or found in one complete window so far), " +
        $"newest {t.WindowKind} result ≤ {t.FreshSeconds / 60} min old"));
}
