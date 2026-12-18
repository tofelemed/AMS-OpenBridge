using System.Text.RegularExpressions;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>A checked link request: what will be stored.</summary>
public sealed record LinkPlan(string SignalRole, string TagKey, string Kind, DateTime ValidFrom);

/// <summary>
/// CHG-282 (H1.3): the pure rules for a loop signal → device link. One link = one loop signal + one device + the period it
/// was installed. A signal has at most one PRIMARY and one VALVE_POSITIONER device at a time: a new one ends the old one at
/// the new start (a replacement keeps the history right). REDUNDANT, COMPENSATION and DEPENDENCY devices can be several, but
/// never the same device twice on one signal at one time. A decommissioned device cannot be linked. Links are never deleted:
/// ending one sets valid_to.
/// </summary>
public static class InstrumentLinkRules
{
    public static readonly string[] StandardRoles = { "PV", "SP", "OP", "VP" };
    private static readonly Regex RolePattern = new("^[A-Z][A-Z0-9_]{0,23}$", RegexOptions.Compiled);
    public static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(5);

    /// <summary>Role and kind as stored. The kind defaults to VALVE_POSITIONER for VP and PRIMARY otherwise.</summary>
    public static LinkPlan Check(CreateLinkRequest? req, InstrumentRecord? device, DateTime now)
    {
        if (req is null) throw new InstrumentValidationException("Send the signal, the device tag and the link kind.");
        var role = (req.SignalRole ?? "").Trim().ToUpperInvariant();
        if (!RolePattern.IsMatch(role))
            throw new InstrumentValidationException("Choose the loop signal (PV, SP, OP, VP or another signal name).");
        var kind = string.IsNullOrWhiteSpace(req.Kind)
            ? (role == "VP" ? LinkKinds.ValvePositioner : LinkKinds.Primary)
            : req.Kind.Trim().ToUpperInvariant().Replace(' ', '_');
        if (!LinkKinds.All.Contains(kind))
            throw new InstrumentValidationException("The link kind must be primary, valve positioner, redundant, compensation or dependency.");
        if (kind == LinkKinds.ValvePositioner && role is not ("VP" or "OP"))
            throw new InstrumentValidationException("A valve positioner is linked to the valve position (VP) or the output (OP).");
        if (string.IsNullOrWhiteSpace(req.TagName)) throw new InstrumentValidationException("Choose a device.");
        if (device is null) throw new InstrumentNotFoundException($"Device '{req.TagName.Trim()}' is not in the instrument list.");
        if (device.IsDecommissioned)
            throw new InstrumentConflictException($"{device.TagName} is decommissioned and cannot be linked.");
        var from = Utc(req.ValidFrom ?? now);
        if (from > now + FutureSlack) throw new InstrumentValidationException("Valid from cannot be in the future.");
        return new LinkPlan(role, device.TagKey, kind, from);
    }

    /// <summary>
    /// Which link (if any) the new one ends, given every link of the same loop and signal. Throws a plain conflict when the
    /// new link would overlap history it cannot cut.
    /// </summary>
    public static InstrumentLinkView? Replaces(LinkPlan plan, IEnumerable<InstrumentLinkView> signalLinks)
    {
        InstrumentLinkView? ended = null;
        foreach (var l in signalLinks.Where(l => l.SignalRole == plan.SignalRole))
        {
            var overlaps = l.ValidTo is null || l.ValidTo > plan.ValidFrom;
            if (!overlaps) continue;
            if (l.TagKey == plan.TagKey)
                throw new InstrumentConflictException(l.ValidFrom <= plan.ValidFrom
                    ? $"{plan.TagKey} is already linked to {plan.SignalRole}."
                    : $"{plan.TagKey} is linked to {plan.SignalRole} from {l.ValidFrom:yyyy-MM-dd HH:mm} UTC; choose a later start.");
            if (!LinkKinds.IsSingle(plan.Kind) || l.LinkKind != plan.Kind) continue;
            if (l.ValidTo is not null || l.ValidFrom >= plan.ValidFrom)
                throw new InstrumentConflictException(
                    $"{plan.SignalRole} already has a {Word(plan.Kind)} device ({l.TagKey}) from {l.ValidFrom:yyyy-MM-dd HH:mm} UTC; a replacement must start later.");
            ended = l;
        }
        return ended;
    }

    /// <summary>The end time of a link (default now); it must be after its start and the link must still be open.</summary>
    public static DateTime CheckEnd(InstrumentLinkView link, DateTime? validTo, DateTime now)
    {
        if (link.ValidTo is not null && link.ValidTo <= now)
            throw new InstrumentConflictException("This link has already ended.");
        var to = Utc(validTo ?? now);
        if (to <= link.ValidFrom) throw new InstrumentValidationException("The end must be after the start of the link.");
        if (to > now + FutureSlack) throw new InstrumentValidationException("The end cannot be in the future.");
        return to;
    }

    public static string Word(string kind) => kind.ToLowerInvariant().Replace('_', ' ');

    private static DateTime Utc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };
}
