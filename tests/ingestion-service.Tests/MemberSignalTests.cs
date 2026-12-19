// CHG-356 (loop types Phase 5): member signals (wild_flow, ratio_sp, vp_b, sel, ff, ff_on) through ingestion.
// They have no built-in leaf: the plant maps its DCS leaves through param_roles. Mapped, they ride the tuple as
// top-level numbers (like p/i/d/gw) AND get a roles{} entry with their own quality and age (like VP). They never gate
// emission, never move event_ts_ms and never enter the tuple's quality. The byte-identity guard for tuples without
// member signals is MemberSignalGoldenTests.
using System.Text;
using System.Text.Json;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService;

public class MemberSignalTests
{
    private const long T0 = 1_756_600_000_000;
    private static readonly Dictionary<string, string?> LabMapping = new() { ["VPB"] = "vp_b", ["SEL"] = "sel", ["FF"] = "ff" };
    private static readonly LoopIngestSettings Mapped = new LoopIngestConfig { ParamRoles = LabMapping }.Resolve();
    private static readonly LoopIngestSettings Default = new LoopIngestConfig().Resolve();

    private static RegistryLoop Loop(string tag) => new(tag, null, "hdpe", null, null, tag[3..6], true);

    /// <summary>The lab simulator's envelope (scripts/sim/looptypes/lt_common.py ot_envelope).</summary>
    private static string Envelope(string fcs, string cls, string loop, string item, double value, long tsMs, string quality) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["value"] = value, ["unit"] = "", ["quality"] = quality,
            ["ts"] = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["source"] = "opc_ua", ["seq"] = 0, ["device"] = loop, ["area"] = fcs, ["line"] = cls, ["enterprise"] = "",
            ["site"] = "HDPE", ["process_unit"] = cls, ["equipment"] = loop, ["item"] = item,
        });

    /// <summary>The live subscriber's per-message steps (OtLoopSubscriber): topic, payload, role, joiner.
    /// Returns the dead-letter reason, or null when the message reached the joiner.</summary>
    private static string? Deliver(LoopJoiner j, LoopIngestSettings cfg, string fcs, string cls, string loop,
        string item, double value, long tsMs, string quality = "GOOD")
    {
        var topic = $"OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item}";
        Assert.True(OtTopicParser.TryParse(cfg.TopicTemplate, topic, out var id, out _));
        var body = Encoding.UTF8.GetBytes(Envelope(fcs, cls, loop, item, value, tsMs, quality));
        var payload = OtPayloadParser.Parse(body, tsMs + 1_000, cfg.FutureSkewMaxSeconds, out var reason, out _);
        Assert.NotNull(payload);
        if (!LoopParameterMapper.TryMap(id!.Parameter, payload!, cfg, out var mapped, out reason)) return reason;
        j.Accept(Loop(id.LoopTag), id.Fcs, mapped!, payload!, cfg, tsMs);
        return null;
    }

    private static void Base(LoopJoiner j, LoopIngestSettings cfg, string fcs, string cls, string loop, long ts)
    {
        Assert.Null(Deliver(j, cfg, fcs, cls, loop, "PV", 50, ts));
        Assert.Null(Deliver(j, cfg, fcs, cls, loop, "SP", 50, ts));
        Assert.Null(Deliver(j, cfg, fcs, cls, loop, "OP", 40, ts));
        Assert.Null(Deliver(j, cfg, fcs, cls, loop, "MODE", 1, ts));
    }

    private static JsonElement Doc(LoopTuple t) => JsonDocument.Parse(t.ToJson()).RootElement;

    // (a) The lab leaves reach the tuple once param_roles maps them.
    [Theory]
    [InlineData("FCS0102", "Pressure", "LT_PIC30320", "VPB", "vp_b", 37.5)]
    [InlineData("FCS0101", "Flow", "LT_FIC10601", "SEL", "sel", 1)]
    [InlineData("FCS0101", "Temperature", "LT_TIC10501", "FF", "ff", 12.25)]
    public void Lab_leaf_mapped_by_param_roles_reaches_the_tuple(string fcs, string cls, string loop, string leaf, string role, double value)
    {
        var j = new LoopJoiner();
        Base(j, Mapped, fcs, cls, loop, T0);
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, leaf, value, T0 - 4_000));

        var t = Assert.Single(j.Tick(T0 + 5_000, Mapped));
        Assert.Equal(value, t.Extras[role]);
        var root = Doc(t);
        Assert.Equal(value, root.GetProperty(role).GetDouble());                   // top-level number, as any extra
        var obs = root.GetProperty("roles").GetProperty(role);
        Assert.Equal(value, obs.GetProperty("value").GetDouble());
        Assert.Equal(T0 - 4_000, obs.GetProperty("sample_ts_ms").GetInt64());
        Assert.Equal("GOOD", obs.GetProperty("quality").GetString());
        Assert.Equal("GOOD", obs.GetProperty("quality_native").GetString());
        Assert.Equal(4_000, obs.GetProperty("age_ms").GetInt64());
        Assert.False(obs.GetProperty("held").GetBoolean());
        Assert.Equal(T0, t.EventTsMs);
    }

    // (a) Order: the standard roles first, then member signals in vocabulary order; extras like p stay out of roles{}.
    [Fact]
    public void Member_signals_follow_the_standard_roles_in_vocabulary_order()
    {
        var all = new Dictionary<string, string?>
        { ["FFON"] = "ff_on", ["FF"] = "ff", ["SEL"] = "sel", ["VPB"] = "vp_b", ["RSP"] = "ratio_sp", ["WF"] = "wild_flow" };
        var cfg = new LoopIngestConfig { ParamRoles = all }.Resolve();
        var j = new LoopJoiner();
        Base(j, cfg, "FCS0101", "Flow", "LT_FIC10501", T0);
        foreach (var leaf in new[] { "FFON", "FF", "SEL", "VPB", "RSP", "WF", "P" })
            Assert.Null(Deliver(j, cfg, "FCS0101", "Flow", "LT_FIC10501", leaf, 1, T0 - 1_000));

        var t = Assert.Single(j.Tick(T0 + 5_000, cfg));
        var names = Doc(t).GetProperty("roles").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "pv", "sp", "op", "vp", "mode", "wild_flow", "ratio_sp", "vp_b", "sel", "ff", "ff_on" }, names);
        // The 1.0 prefix (everything before schema_version) is exactly what a roles-less tuple writes.
        Assert.StartsWith((t with { Roles = null }).ToJson().TrimEnd('}'), t.ToJson());
    }

    // (b) Without the mapping the leaves still dead-letter as UNKNOWN_PARAMETER (unchanged).
    [Theory]
    [InlineData("FCS0102", "Pressure", "LT_PIC30320", "VPB")]
    [InlineData("FCS0101", "Flow", "LT_FIC10601", "SEL")]
    [InlineData("FCS0101", "Temperature", "LT_TIC10501", "FF")]
    public void Unmapped_lab_leaf_still_dead_letters_as_unknown_parameter(string fcs, string cls, string loop, string leaf)
    {
        var j = new LoopJoiner();
        Base(j, Default, fcs, cls, loop, T0);
        Assert.Equal(DlqReasons.UnknownParameter, Deliver(j, Default, fcs, cls, loop, leaf, 1, T0));
        var t = Assert.Single(j.Tick(T0 + 5_000, Default));
        Assert.Empty(t.Extras);
        Assert.DoesNotContain(MemberSignals.Roles, r => t.Roles!.ContainsKey(r));
    }

    // (d) A BAD member signal is BAD in its own entry; the tuple's quality (worst of pv/sp/op) is unaffected.
    [Fact]
    public void Bad_member_signal_is_bad_in_its_entry_and_leaves_tuple_quality_alone()
    {
        var j = new LoopJoiner();
        Base(j, Mapped, "FCS0101", "Flow", "LT_FIC10601", T0);
        Assert.Null(Deliver(j, Mapped, "FCS0101", "Flow", "LT_FIC10601", "SEL", 0, T0, quality: "BAD"));

        var t = Assert.Single(j.Tick(T0 + 5_000, Mapped));
        Assert.Equal("GOOD", t.Quality);
        var root = Doc(t);
        Assert.Equal("GOOD", root.GetProperty("quality").GetString());
        Assert.Equal("BAD", root.GetProperty("roles").GetProperty("sel").GetProperty("quality").GetString());
        Assert.Equal("BAD", root.GetProperty("roles").GetProperty("sel").GetProperty("quality_native").GetString());
    }

    // (e) Hold rule: a member signal follows the members' rule (no age-out, carried only on tuples the loop emits);
    // it never keeps a quiet loop alive or moves event time, and a stale one says how stale it is.
    [Fact]
    public void Stale_member_signal_is_never_carried_past_the_members_and_shows_its_age()
    {
        var j = new LoopJoiner();
        const string fcs = "FCS0101", cls = "Temperature", loop = "LT_TIC10501";
        Base(j, Mapped, fcs, cls, loop, T0);
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "FF", 5, T0));
        Assert.Single(j.Tick(T0 + 5_000, Mapped));

        // Only the member signal moves: no tuple, nothing re-stamped (it does not gate or extend emission).
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "FF", 6, T0 + 6_000));
        Assert.Empty(j.Tick(T0 + 10_000, Mapped));

        // An hour later PV moves: the tuple carries FF's last value with its true age (first publication: not held).
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "PV", 51, T0 + 3_600_000));
        var t = Assert.Single(j.Tick(T0 + 3_605_000, Mapped));
        Assert.Equal(T0 + 3_600_000, t.EventTsMs);
        var ff = Doc(t).GetProperty("roles").GetProperty("ff");
        Assert.False(ff.GetProperty("held").GetBoolean());
        Assert.Equal(6, ff.GetProperty("value").GetDouble());
        Assert.Equal(3_594_000, ff.GetProperty("age_ms").GetInt64());

        // PV moves again, FF does not: FF is carried forward, flagged held, and its age keeps growing.
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "PV", 52, T0 + 3_606_000));
        ff = Doc(Assert.Single(j.Tick(T0 + 3_610_000, Mapped))).GetProperty("roles").GetProperty("ff");
        Assert.True(ff.GetProperty("held").GetBoolean());
        Assert.Equal(3_600_000, ff.GetProperty("age_ms").GetInt64());

        // A member-signal sample newer than the tuple time never moves event_ts_ms; its age is 0, not negative.
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "PV", 53, T0 + 3_611_000));
        Assert.Null(Deliver(j, Mapped, fcs, cls, loop, "FF", 7, T0 + 3_612_000));
        var t2 = Assert.Single(j.Tick(T0 + 3_615_000, Mapped));
        Assert.Equal(T0 + 3_611_000, t2.EventTsMs);
        Assert.Equal(0, Doc(t2).GetProperty("roles").GetProperty("ff").GetProperty("age_ms").GetInt64());
    }

    // (f) param_roles may map to all six roles; nothing rejects them, and none is a built-in default.
    [Fact]
    public void Param_roles_validation_accepts_the_six_member_signal_roles()
    {
        var map = MemberSignals.Roles.ToDictionary(r => "LEAF_" + r.ToUpperInvariant(), r => (string?)r);
        var cfg = new ProfileConfig { LoopIngest = new LoopIngestConfig { ParamRoles = map } };
        Assert.Null(DataSourceValidation.ValidateLoopIngest(cfg));
        var effective = LoopIngestConfig.EffectiveParamRoles(map);
        foreach (var role in MemberSignals.Roles) Assert.Contains(role, effective.Values);
        Assert.DoesNotContain(LoopIngestConfig.DefaultParamRoles.Values, MemberSignals.IsMemberSignal);
    }

    // (g) The binding revision hashes param_roles, so adding a member-signal mapping changes it.
    [Fact]
    public void Binding_revision_changes_when_a_member_signal_mapping_is_added()
    {
        Assert.NotEqual(Default.BindingRevision, Mapped.BindingRevision);
        var one = new LoopIngestConfig { ParamRoles = new() { ["VPB"] = "vp_b" } }.Resolve();
        Assert.NotEqual(Default.BindingRevision, one.BindingRevision);
        Assert.NotEqual(one.BindingRevision, Mapped.BindingRevision);
    }

    // The vocabulary is the contract's member_signals, in its order; sel and ff_on are the flags.
    [Fact]
    public void Vocabulary_matches_the_loop_roles_contract()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? file = null;
        for (; dir is not null && file is null; dir = dir.Parent)
        {
            var f = Path.Combine(dir.FullName, "contracts", "loop-roles", "v1.json");
            if (File.Exists(f)) file = f;
        }
        Assert.NotNull(file);
        using var doc = JsonDocument.Parse(File.ReadAllText(file!));
        var names = doc.RootElement.GetProperty("member_signals").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(names, MemberSignals.Roles);
        Assert.Equal(new[] { "sel", "ff_on" }, MemberSignals.Roles.Where(MemberSignals.IsFlag));
    }
}
