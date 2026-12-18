// Loop types Phase 1 (docs/next-release/loop-types-phase1-design.md sections 1-2): the control structure contracts.
// A structure ties loops together (a cascade's master and slave, a ratio's wild flow, ...). Only CONFIRMED structures
// whose period covers now reach the engine; Phase 1 changes no judgement, the engine only keeps the value on the sample.
using System.Text.Json;

namespace Traverse.CplmApi.Services.Structures;

public static class StructureKinds
{
    public const string Cascade = "CASCADE";
    public static readonly string[] All = { Cascade, "RATIO", "SPLIT_RANGE", "OVERRIDE", "FEEDFORWARD" };
    /// <summary>Only a cascade can be confirmed in this release step; the others need their member signals (Phase 5).</summary>
    public static bool Confirmable(string kind) => kind == Cascade;
}

public static class StructureStatuses
{
    public const string Proposed = "PROPOSED";
    public const string Confirmed = "CONFIRMED";
    public const string Retired = "RETIRED";
    public static readonly string[] All = { Proposed, Confirmed, Retired };
}

public static class MemberRoles
{
    public const string Master = "MASTER";
    public const string Slave = "SLAVE";
    public static readonly string[] All = { Master, Slave, "RATIO_SLAVE", "WILD_FLOW", "VALVE_A", "VALVE_B", "CANDIDATE", "FF_INPUT" };
}

public static class OutputDrives
{
    public const string SlaveSp = "SLAVE_SP";
    public static readonly string[] All = { "VALVE", "VFD", SlaveSp };
}

public static class NormalModes
{
    public static readonly string[] All = { "AUT", "CAS", "RCAS", "MAN" };
}

public static class StructureActions
{
    public const string Propose = "PROPOSE", Confirm = "CONFIRM", Edit = "EDIT", Retire = "RETIRE", Reject = "REJECT";
}

// ── requests ──────────────────────────────────────────────────────────────────

public sealed record StructureMemberRequest(string? LoopId, string? Role, string? OutputDrives, JsonElement? Parameters);

/// <summary>Create (propose) or edit a structure. An edit replaces the whole proposal.</summary>
public sealed record StructureRequest(string? Kind, string? Name, DateTimeOffset? ValidFrom, JsonElement? Parameters, string? Note,
    IReadOnlyList<StructureMemberRequest>? Members);

public sealed record StructureDecisionRequest(string? Note);

/// <summary>End a structure. No date = now; a date may not lie in the future (the engine is told at the change).</summary>
public sealed record StructureRetireRequest(DateTimeOffset? ValidTo, string? Note);

public sealed record NormalModeRequest(string? NormalMode);

// ── views ─────────────────────────────────────────────────────────────────────

public sealed record StructureMemberView(string LoopId, string Role, string? OutputDrives, JsonElement Parameters);

public sealed record StructureView(
    Guid StructureId, string Kind, string Name, string Status, DateTime ValidFrom, DateTime? ValidTo, JsonElement Parameters, string? Note,
    string CreatedBy, DateTime CreatedAt, string? UpdatedBy, DateTime UpdatedAt, string? ConfirmedBy, DateTime? ConfirmedAt,
    string? RetiredBy, DateTime? RetiredAt, IReadOnlyList<StructureMemberView> Members);

public sealed record StructureHistoryView(long HistoryId, Guid StructureId, string Action, JsonElement? Before, JsonElement? After,
    string Actor, DateTime At, string? Note);

/// <summary>A create / decision answer: the structure, and a plain sentence when the outcome differs from the ask.</summary>
public sealed record StructureResult(StructureView Structure, string? Message = null);

/// <summary>A validated member (loop id as the caller typed it until it is matched to the registry).</summary>
public sealed record StructureMember(string LoopId, string Role, string? OutputDrives, string ParametersJson);

/// <summary>A validated request, ready to store.</summary>
public sealed record ValidStructure(string Kind, string Name, DateTime ValidFrom, string ParametersJson, string? Note, IReadOnlyList<StructureMember> Members);

// ── errors (each message is shown on screen as it is) ────────────────────────

public sealed class StructureValidationException : Exception { public StructureValidationException(string m) : base(m) { } }
public sealed class StructureConflictException : Exception { public StructureConflictException(string m) : base(m) { } }
public sealed class StructureForbiddenException : Exception { public StructureForbiddenException(string m) : base(m) { } }
public sealed class StructureNotFoundException : Exception { public StructureNotFoundException(string m) : base(m) { } }
