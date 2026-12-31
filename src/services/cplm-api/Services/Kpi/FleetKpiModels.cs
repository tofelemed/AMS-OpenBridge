// KPI Phase 1 — the shapes behind the Overview KPIs (kpi_calculation_logic/KPI-LOGIC.md). One loop → one KpiLoop; every tile
// count is a count of KpiLoop flags and every drill-down row is the same KpiLoop, so a count always equals its list.
using System.Text.Json.Serialization;

namespace Traverse.CplmApi.Services.Kpi;

/// <summary>The thresholds of KPI-LOGIC.md section 6 (configurable: Cpm:Kpi:*; recorded in prod_decision.md).</summary>
public sealed record KpiThresholds(
    int FreshSeconds = 3600,             // Q1: four missed 15-min evaluations
    double NormalModeMin = 0.95,         // Q4a: > 5 % out of design mode = out of mode (Emerson; Bayer / PlantTriage)
    double SaturationMax = 0.10,         // Q4b: fully open / closed > 10 % of the time (Bayer / PlantTriage)
    double G0CompletenessMin = 0.95,     // engine G0 default coverage minimum (reason text only)
    double G0BadQualityMax = 0.50,       // engine G0 default bad-quality maximum (reason text only)
    string WindowKind = "12h",           // CHG-089: 12 h by default, 24 h on request (?windowKind=) - the two fused windows
    double ManualModeMin = 0.50,         // CHG-089: "in manual mode" = MANUAL ≥ half the window (user decision 2026-10-12)
    double CascadeClosedMin = 0.95)      // CHG-341: SME "95 % target, as for normal mode": closed < 95 % of the known time = open
{
    /// <summary>CHG-089: the fused windows a KPI may be counted on (the engine's fusion.firesOn).</summary>
    public static readonly string[] Windows = { "12h", "24h" };
}

/// <summary>One registry loop with its newest LIVE row (n_*) and its newest real verdict (v_*), as FleetKpiSql reads it;
/// during a refill after a Flink restart (CHG-226) the window values are the last verdict's (f_*).</summary>
public sealed record KpiLoopRow
{
    public string LoopId { get; init; } = "";
    public string? DisplayName { get; init; }
    public string? Site { get; init; }
    public string? Area { get; init; }
    public string? Unit { get; init; }
    public string? LoopType { get; init; }
    public string? Criticality { get; init; }
    public DateTimeOffset? WindowEnd { get; init; }
    public string? Diagnosis { get; init; }
    public double? Confidence { get; init; }
    public double? AutoPct { get; init; }
    public double? ManualPct { get; init; }
    public double? SaturationPct { get; init; }
    public string? LimitSource { get; init; }
    public double? SatLimitDwellS { get; init; }
    public double? Completeness { get; init; }
    public double? BadQualityPct { get; init; }
    public double? SampleCount { get; init; }
    public double? ExpectedSampleCount { get; init; }
    public double? MaxGapS { get; init; }
    public string? Gate0Reason { get; init; }
    public string? PeriodStatus { get; init; }
    public double? ValidatedPeriodS { get; init; }
    public double? AcfRegularity { get; init; }
    public double? EffortRatio { get; init; }
    public double? TravelPerDay { get; init; }
    public double? ReversalsPerHour { get; init; }
    public string? G14State { get; init; }
    /// <summary>CHG-093: G3 (good-error share vs the profile floor: PASS / WARN) and G4 (actuator activity: PASS / WARN / STRONG).</summary>
    public string? G3Status { get; init; }
    public string? G4Status { get; init; }
    public double? GoodErrorPct { get; init; }
    public double? Mae { get; init; }
    /// <summary>pvMax − pvMin from the registry; null when not registered (error then has no comparable basis).</summary>
    public double? PvSpan { get; init; }
    /// <summary>Task 7: a valve loop whose valve position is expected (registry applicability) but has no VP tag mapped. A registry fact, so it holds at any age.</summary>
    public bool VpExpectedUnmapped { get; init; }
    public DateTimeOffset? LastVerdictWindowEnd { get; init; }
    public string? LastVerdictDiagnosis { get; init; }
    /// <summary>CHG-226: true when the window values above are the loop's last real verdict, shown in place of a refill window
    /// after a Flink restart (Data/RefillSql). WindowEnd stays the newest row's (freshness); ResultAt is the verdict's window end.
    /// Stored with every daily row (inputs.lastStored), so a day kept from the last result says so.</summary>
    public bool LastStored { get; init; }
    /// <summary>CHG-226: window end of the result the values come from (= WindowEnd unless LastStored).</summary>
    public DateTimeOffset? ResultAt { get; init; }
    /// <summary>CHG-226: from when the engine's buffer covers again (coverage_from_ms of the newest row) while it refills; else null.</summary>
    public DateTimeOffset? UpdatingSince { get; init; }
    /// <summary>CHG-340: the loop's declared normal mode (AUT / CAS / RCAS / MAN) and the window's share in it (0..1, null = not
    /// measured), only for a loop that declares one. Left out of the stored daily inputs when null, so a standalone loop's
    /// stored row is unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NormalMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? NormalModePct { get; init; }
    /// <summary>CHG-420 (SME review R02 15.2 / D10): the window's normal_mode_detail (declared normal mode only; null otherwise,
    /// key left out of the stored daily inputs).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KpiNormalModeDetail? NormalModeDetail { get; init; }
    /// <summary>CHG-342: the window's cascade object (cascade members only; null = not a cascade member, key left out).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KpiCascade? Cascade { get; init; }
}

/// <summary>CHG-341 / CHG-342: what the KPIs read from a fused verdict's `cascade` object (the engine's pair attribution, verbatim).
/// Shares are fractions 0..1 of the window's samples.</summary>
public sealed record KpiCascade
{
    public string? StructureId { get; init; }
    public string? Role { get; init; }
    public string? PartnerLoopId { get; init; }
    public string? MasterLoopId { get; init; }
    public string? SlaveLoopId { get; init; }
    public string? DominantState { get; init; }
    public double? ClosedShare { get; init; }
    public double? UnknownShare { get; init; }
    public bool? ProblemExists { get; init; }
    public string? Cause { get; init; }
    public string? CauseLoopId { get; init; }
    public string? AffectedLoopId { get; init; }
    public string? CountedOnLoopId { get; init; }
    public string? OwnDiagnosis { get; init; }
    public string? OwnExclusion { get; init; }

    /// <summary>CLOSED / (1 - UNKNOWN): the closed share of the time the state was known; null when nothing was known.</summary>
    [JsonIgnore]
    public double? ClosedOfKnown => ClosedShare is { } c && Known > 0 ? c / Known : null;

    /// <summary>1 - UNKNOWN: the share of the window in which the cascade state was known.</summary>
    [JsonIgnore]
    public double Known => 1.0 - (UnknownShare ?? 0.0);

    /// <summary>1 - CLOSED - UNKNOWN (never below 0); null when CLOSED is unknown.</summary>
    [JsonIgnore]
    public double? OpenShare => ClosedShare is { } c ? Math.Max(0.0, 1.0 - c - (UnknownShare ?? 0.0)) : null;
}

/// <summary>
/// CHG-420 (SME review R02 15.2, E15, D10): the engine's normal_mode_detail, verbatim. Shares are fractions 0..1; null =
/// unavailable (no time under it), never 0 or 100 %. RequiredDuty null = not declared: KnownPct and Residence are information
/// only and no compliance verdict is made.
/// </summary>
public sealed record KpiNormalModeDetail
{
    public string? Basis { get; init; }
    /// <summary>In the normal mode, of the time the mode was known.</summary>
    public double? KnownPct { get; init; }
    /// <summary>Unknown mode, of all the time.</summary>
    public double? UnknownPct { get; init; }
    /// <summary>Each mode word (and UNKNOWN), of all the time.</summary>
    public IReadOnlyDictionary<string, double>? Residence { get; init; }
    /// <summary>ALWAYS / EXCEPT_MODES; null = not declared.</summary>
    public string? RequiredDuty { get; init; }
    /// <summary>Closed (in the normal mode) when required, of the required-and-known time.</summary>
    public double? RequiredPct { get; init; }
    /// <summary>Required time of unknown mode, of all the required time.</summary>
    public double? RequiredUnknownPct { get; init; }

    [JsonIgnore]
    public bool DutyDeclared => !string.IsNullOrWhiteSpace(RequiredDuty);

    public static KpiNormalModeDetail? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            Dictionary<string, double>? residence = null;
            if (e.TryGetProperty("residence", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                residence = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var p in r.EnumerateObject())
                    if (p.Value.ValueKind == System.Text.Json.JsonValueKind.Number && p.Value.TryGetDouble(out var v) && double.IsFinite(v))
                        residence[p.Name] = v;
            }
            return new KpiNormalModeDetail
            {
                Basis = Str(e, "basis"), KnownPct = Num(e, "known_pct"), UnknownPct = Num(e, "unknown_pct"), Residence = residence,
                RequiredDuty = Str(e, "required_duty"), RequiredPct = Num(e, "required_pct"), RequiredUnknownPct = Num(e, "required_unknown_pct"),
            };
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? Str(System.Text.Json.JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String ? p.GetString() : null;

    private static double? Num(System.Text.Json.JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Number && p.TryGetDouble(out var v)
        && double.IsFinite(v) ? v : null;
}

/// <summary>Where a loop stands now — exactly one per monitored loop (they sum to the monitored count).</summary>
public enum KpiState { Assessed, NotAssessable, Stale, NeverEvaluated }

/// <summary>What an assessed verdict says — exactly one per assessed loop.</summary>
/// <remarks>NoFaultLimited: no fault identified, but out of normal mode, at an OP limit, below the good-error floor (G3)
/// or with strong actuator activity (G4) — not "acceptable" (CHG-093).
/// CHG-342: CountedOnPartner = EXCLUDED_COUNTED_ON_PARTNER, the affected loop of a pair problem the engine counted on its
/// partner (one problem per pair): assessed, but never a finding, symptom or acceptable loop.</remarks>
public enum KpiOutcome { None, Acceptable, NoFaultLimited, Finding, SymptomOnly, Unrecognised, CountedOnPartner }

/// <summary>The classification of one loop, with every flag a tile counts.</summary>
public sealed record KpiLoop(
    KpiLoopRow Row,
    KpiState State,
    string? Reason,             // NotAssessable: INCOMPLETE_DATA / BAD_QUALITY / DATA_QUALIFICATION / MANUAL_MODE / … ; Stale: none
    KpiOutcome Outcome,
    string? Band,               // NO_CALL / INSUFFICIENT_EVIDENCE / DETECTED / CLASSIFIED / SUSPECTED / CONFIRMED
    string? Family,             // OSCILLATION / FINAL_ELEMENT_NONLINEARITY / EXCESSIVE_EFFORT
    bool Fresh,
    bool NormalModeMeasured,
    bool InNormalMode,
    bool SaturationMeasured,
    bool Saturated,
    double? AgeSeconds,
    bool ManualModeMeasured = false,   // CHG-089
    bool InManualMode = false,
    // CHG-093 (SME review 2 #12): why a no-fault loop is not performing acceptably — OUT_OF_MODE, SATURATED,
    // G3_BELOW_FLOOR, G3_NOT_EVALUATED, G4_STRONG; empty when acceptable
    IReadOnlyList<string>? LimitedBy = null,
    // CHG-341: the loop's own cascade measurement (fresh, cascade object, some known time) and whether it was open (closed of the
    // known time below CascadeClosedMin); CascadeCounted = this row is its cascade's one representative in the list (FleetKpiCascade)
    bool CascadeMeasured = false,
    bool CascadeOpen = false,
    bool CascadeCounted = false);

/// <summary>A KPI as the Overview shows it: count over a stated denominator, with its rule. Detected (CHG-456): the loops of the
/// card's fault family that are only detected so far, the card's "+N detected" - set on the three finding cards, left out of
/// the JSON everywhere else.</summary>
public sealed record KpiFigure(string Key, string Label, int Count, int Denominator, string DenominatorLabel, string Rule,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Detected = null);
