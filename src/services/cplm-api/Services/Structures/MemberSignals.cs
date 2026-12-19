// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): the extra signals a Phase 5 structure needs,
// declared per loop in the Loop Registry (cpm.loop_tag_map) under these roles. Canonical tuple roles on the data source are
// the lower-case names (wild_flow, ratio_sp, vp_b, sel, ff, ff_on); the plant maps its DCS leaves to them at go-live (no DCS
// tag name is written anywhere in code). They are OPTIONAL registry roles and are never projected as UNS signal assets (the
// loop historian device stores PV / SP / OP / VP / MODE only), so a loop without them behaves exactly as before.
// CHG-358: GET /api/v1/cpm/structures/member-signals serves the contract's member_signals and settings blocks.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Traverse.CplmApi.Services.Structures;

public static class MemberSignals
{
    public const string WildFlow = "WILD_FLOW", RatioSp = "RATIO_SP", VpB = "VP_B", Sel = "SEL", Ff = "FF", FfOn = "FF_ON";

    /// <summary>The registry roles (contract member_signals[*].registry_role), in contract order.</summary>
    public static readonly string[] RegistryRoles = { WildFlow, RatioSp, VpB, Sel, Ff, FfOn };

    /// <summary>
    /// Self-healing DDL (run by the registry's start-up schema): a database built by database/scripts/32 has a CHECK on
    /// cpm.loop_tag_map.signal_role listing the nine Phase 1 roles, which would refuse the member signals. When such a CHECK
    /// is there (and does not list WILD_FLOW yet) it is replaced by one listing every registry role; a database without a
    /// CHECK is left as it is. A missing privilege is reported as a notice, never fails the start-up (the release migration
    /// does the same change as the owner).
    /// </summary>
    public static string TagMapRoleDdl(IEnumerable<string> allRoles) => $$"""
        DO $$
        DECLARE c record;
        BEGIN
          IF EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conrelid = 'cpm.loop_tag_map'::regclass AND con.contype = 'c'
                       AND pg_get_constraintdef(con.oid) LIKE '%signal_role%' AND pg_get_constraintdef(con.oid) NOT LIKE '%WILD_FLOW%') THEN
            FOR c IN SELECT con.conname FROM pg_constraint con WHERE con.conrelid = 'cpm.loop_tag_map'::regclass AND con.contype = 'c'
                       AND pg_get_constraintdef(con.oid) LIKE '%signal_role%' LOOP
              EXECUTE format('ALTER TABLE cpm.loop_tag_map DROP CONSTRAINT %I', c.conname);
            END LOOP;
            ALTER TABLE cpm.loop_tag_map ADD CONSTRAINT loop_tag_map_signal_role_check
              CHECK (signal_role IN ({{string.Join(", ", allRoles.Select(r => $"'{r}'"))}}));
          END IF;
        EXCEPTION WHEN insufficient_privilege THEN
          RAISE NOTICE 'cpm.loop_tag_map signal_role check not widened (no privilege): run the release migration';
        END
        $$;
        """;

    /// <summary>
    /// The contract's member_signals and settings blocks for the screen:
    /// {"signals":[{"role","registryRole","kinds","carriedBy","unit","required","meaning"}],"settings":{"KIND":{"key":"meaning"}}}.
    /// </summary>
    public static string ViewJson() => ViewJson(RoleDefaults.RawJson);

    public static string ViewJson(string contractJson)
    {
        using var doc = JsonDocument.Parse(contractJson);
        var root = doc.RootElement;
        var signals = new JsonArray();
        if (root.TryGetProperty("member_signals", out var ms) && ms.ValueKind == JsonValueKind.Object)
            foreach (var s in ms.EnumerateObject())
            {
                var v = s.Value;
                var kinds = new JsonArray();
                if (v.TryGetProperty("kinds", out var k) && k.ValueKind == JsonValueKind.Array)
                    foreach (var kind in k.EnumerateArray()) kinds.Add(kind.GetString());
                signals.Add(new JsonObject
                {
                    ["role"] = s.Name,
                    ["registryRole"] = Str(v, "registry_role"),
                    ["kinds"] = kinds,
                    ["carriedBy"] = Str(v, "carried_by"),
                    ["unit"] = Str(v, "unit"),
                    ["required"] = Str(v, "required"),
                    ["meaning"] = Str(v, "meaning"),
                });
            }
        var settings = new JsonObject();
        if (root.TryGetProperty("settings", out var st) && st.ValueKind == JsonValueKind.Object)
            foreach (var kind in st.EnumerateObject())
            {
                var keys = new JsonObject();
                if (kind.Value.ValueKind == JsonValueKind.Object)
                    foreach (var key in kind.Value.EnumerateObject()) keys[key.Name] = key.Value.GetString();
                settings[kind.Name] = keys;
            }
        return new JsonObject { ["signals"] = signals, ["settings"] = settings }.ToJsonString();
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
