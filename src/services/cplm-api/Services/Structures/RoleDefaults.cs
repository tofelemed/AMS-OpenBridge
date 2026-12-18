// Loop types Phase 2 (CHG-272): the per-role default settings and pair thresholds of contracts/loop-roles/v1.json, served
// read-only at GET /api/v1/cpm/structures/role-defaults so the screen can show them and tell which checks apply to a role.
// The JSON is a byte-identical copy of the contract (Services/Structures/loop-roles.v1.json, embedded; RoleDefaultsTests
// proves the copy matches). The Flink engine reads the same contract (structure/RoleDefaults.java); nothing here changes
// how a loop is judged, and nothing here applies to a loop with no structure.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

/// <summary>One role of the contract: "KIND/ROLE" (for example CASCADE/SLAVE), its default normal mode and its check rules.</summary>
public sealed record RoleDefault(
    string Role,
    string? NormalModeDefault,
    int EnginePhase,
    IReadOnlyDictionary<string, string> Checks,
    string Note);

/// <summary>The embedded loop-roles contract, loaded once.</summary>
public static class RoleDefaults
{
    public const string ResourceName = "Traverse.CplmApi.Services.Structures.loop-roles.v1.json";

    private static readonly Lazy<Contract> Loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The contract file exactly as embedded.</summary>
    public static string RawJson => Loaded.Value.Raw;

    public static int Version => Loaded.Value.Version;

    /// <summary>Pair threshold name -> value (closed_target_share, speed_ratio_good, ...).</summary>
    public static IReadOnlyDictionary<string, double> PairThresholds => Loaded.Value.Pair;

    /// <summary>Check key -> what it covers (MODE, SP_BEHAVIOUR, ... VALVE_SHAPE, RESPONSE, INTERACTION).</summary>
    public static IReadOnlyDictionary<string, string> CheckKeys => Loaded.Value.Checks;

    /// <summary>Rule key -> meaning (AS_TODAY, OFF, WHILE_CLOSED, ...).</summary>
    public static IReadOnlyDictionary<string, string> RuleKeys => Loaded.Value.Rules;

    /// <summary>"KIND/ROLE" -> the role's defaults (keys exactly as in the contract, upper case).</summary>
    public static IReadOnlyDictionary<string, RoleDefault> Roles => Loaded.Value.Roles;

    /// <summary>The role named "KIND/ROLE" (case and surrounding spaces ignored), or null when the contract has no such role.</summary>
    public static RoleDefault? Find(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return null;
        return Roles.TryGetValue(role.Trim().ToUpperInvariant(), out var r) ? r : null;
    }

    /// <summary>The whole contract with "roles" cut down to the one role: same shape, so the screen reads both answers alike.</summary>
    public static string JsonForRole(RoleDefault role)
    {
        var root = JsonNode.Parse(RawJson)!.AsObject();
        var entry = root["roles"]![role.Role]!.DeepClone();
        root["roles"] = new JsonObject { [role.Role] = entry };
        return root.ToJsonString();
    }

    private sealed record Contract(
        string Raw, int Version, IReadOnlyDictionary<string, double> Pair, IReadOnlyDictionary<string, string> Checks,
        IReadOnlyDictionary<string, string> Rules, IReadOnlyDictionary<string, RoleDefault> Roles);

    private static Contract Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} is not embedded (copy contracts/loop-roles/v1.json)");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    private static Contract Parse(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var pair = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var p in root.GetProperty("pair").EnumerateObject())
            pair[p.Name] = p.Value.GetProperty("value").GetDouble();

        var roles = new Dictionary<string, RoleDefault>(StringComparer.Ordinal);
        foreach (var r in root.GetProperty("roles").EnumerateObject())
        {
            var v = r.Value;
            var mode = v.TryGetProperty("normal_mode_default", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            var phase = v.TryGetProperty("engine_phase", out var ph) && ph.ValueKind == JsonValueKind.Number ? ph.GetInt32() : 0;
            var note = v.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            roles[r.Name] = new RoleDefault(r.Name, mode, phase, StringMap(v.GetProperty("checks")), note);
        }

        return new Contract(raw, root.GetProperty("version").GetInt32(), pair,
            StringMap(root.GetProperty("checks")), StringMap(root.GetProperty("rules")), roles);
    }

    private static IReadOnlyDictionary<string, string> StringMap(JsonElement obj)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject()) map[p.Name] = p.Value.GetString() ?? "";
        return map;
    }
}
