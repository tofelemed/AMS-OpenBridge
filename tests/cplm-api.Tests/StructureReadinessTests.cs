// CHG-357 (loop types Phase 5: ratio, split range, override, feedforward): can a structure be confirmed? Per kind: met, each
// missing item, and the member-loop alternatives to a registry signal. A cascade is always ready, with no items. CHG-358: the
// readiness views as the API writes them. Pure, no database.
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructureReadinessTests
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> None = new Dictionary<string, IReadOnlySet<string>>();

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> Declared(params (string Loop, string[] Roles)[] loops) =>
        loops.ToDictionary(l => l.Loop, l => (IReadOnlySet<string>)new HashSet<string>(l.Roles));

    private static ReadinessResult Eval(string kind, (string, string)[] members, string? settings = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? declared = null) =>
        StructureReadiness.Evaluate(kind, members, settings, declared ?? None);

    private static ReadinessItem Item(ReadinessResult r, string key, string? loop = null) =>
        r.Items.Single(i => i.Key == key && (loop is null || i.LoopId == loop));

    [Fact]
    public void A_cascade_is_always_ready_with_no_items()
    {
        var r = Eval("CASCADE", new[] { ("TIC1", "MASTER"), ("FIC1", "SLAVE") });
        r.Ready.Should().BeTrue();
        r.Items.Should().BeEmpty();
        r.MissingText().Should().BeEmpty();
    }

    // ── ratio ──

    [Fact]
    public void A_ratio_with_a_wild_flow_loop_and_the_ratio_setting_is_ready()
    {
        var r = Eval("RATIO", new[] { ("FIC2", "RATIO_SLAVE"), ("FI1", "WILD_FLOW") }, """{"ratio":1.5}""");
        r.Ready.Should().BeTrue();
        r.Items.Select(i => i.Key).Should().Equal("wildFlow", "ratio");
        Item(r, "wildFlow").Should().Be(new ReadinessItem("wildFlow", "Wild flow", "MET", "FI1"));
        Item(r, "ratio").Should().Be(new ReadinessItem("ratio", "Ratio", "MET"));
    }

    [Fact]
    public void A_ratio_slave_may_carry_both_signals_itself()
    {
        var r = Eval("RATIO", new[] { ("FIC2", "RATIO_SLAVE") }, null, Declared(("fic2", new[] { "PV", "WILD_FLOW", "RATIO_SP" })));
        r.Ready.Should().BeTrue();
        Item(r, "wildFlow").Should().Be(new ReadinessItem("wildFlow", "Wild flow", "MET", "FIC2", "WILD_FLOW"));
        Item(r, "ratio").Should().Be(new ReadinessItem("ratio", "Ratio", "MET", "FIC2", "RATIO_SP"));
    }

    [Fact]
    public void A_ratio_without_wild_flow_or_ratio_lists_both_in_plain_words()
    {
        var r = Eval("RATIO", new[] { ("FIC2", "RATIO_SLAVE") }, """{"ratio":0}""");
        r.Ready.Should().BeFalse();
        Item(r, "wildFlow").State.Should().Be("MISSING");
        Item(r, "wildFlow").Signal.Should().Be("WILD_FLOW");
        Item(r, "ratio").State.Should().Be("MISSING", "a ratio of 0 is not a ratio");
        r.MissingText().Should().Be("Add the wild flow loop, or a wild flow signal to FIC2 in the Loop Registry. "
            + "Enter the ratio, or add a ratio set point signal to FIC2 in the Loop Registry.");
    }

    [Fact]
    public void A_wild_flow_signal_on_another_loop_does_not_count()
    {
        var r = Eval("RATIO", new[] { ("FIC2", "RATIO_SLAVE") }, """{"ratio":2}""", Declared(("FIC9", new[] { "WILD_FLOW" })));
        Item(r, "wildFlow").State.Should().Be("MISSING");
    }

    // ── split range ──

    private static readonly string AllPoints = """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100}""";

    // R02 D05 / D06: a valve position is optional context (always MET, Optional = true, never blocks); the controller's own
    // VP counts as a valve's position only when the valve position branch (vpBranch) names that valve.

    private static readonly string PointsVpA = """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100,"vpBranch":"A"}""";

    [Fact]
    public void A_split_range_controller_with_both_valve_positions_and_the_split_points_is_ready()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("TIC10102", "MASTER") }, PointsVpA, Declared(("TIC10102", new[] { "VP", "VP_B" })));
        r.Ready.Should().BeTrue();
        r.Items.Select(i => i.Key).Should().Equal("controller", "splitPoints", "valveA", "valveB");
        Item(r, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "TIC10102", "VP", Optional: true));
        Item(r, "valveB").Should().Be(new ReadinessItem("valveB", "Valve B position", "MET", "TIC10102", "VP_B", Optional: true));
    }

    [Fact]
    public void Valve_loops_stand_in_for_the_valve_position_signals()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER"), ("HV1", "VALVE_A"), ("HV2", "VALVE_B") }, AllPoints);
        r.Ready.Should().BeTrue();
        Item(r, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "HV1", Optional: true));
        Item(r, "valveB").Should().Be(new ReadinessItem("valveB", "Valve B position", "MET", "HV2", Optional: true));
    }

    [Fact]
    public void Without_the_controller_a_split_range_is_never_ready()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("HV1", "VALVE_A"), ("HV2", "VALVE_B") }, AllPoints);
        r.Ready.Should().BeFalse();
        Item(r, "controller").Should().Be(new ReadinessItem("controller", "Split-range controller", "MISSING", Detail: "Add the split-range controller."));
        Item(r, "valveA").State.Should().Be("MET");
    }

    [Fact]
    public void Missing_split_points_are_listed_and_a_missing_valve_position_does_not_block()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, """{"aClosedAt":50,"aOpenAt":0,"vpBranch":"A"}""", Declared(("PIC1", new[] { "VP" })));
        r.Ready.Should().BeFalse();
        Item(r, "splitPoints").Detail.Should().Be("Enter the split points: valve B closed point, valve B open point.");
        Item(r, "valveB").Should().Be(new ReadinessItem("valveB", "Valve B position", "MET", "PIC1", "VP_B",
            "Optional: without it valve B's position checks are not available. Add the valve B loop, or a valve B position signal to PIC1 in the Loop Registry.", true));
        Item(r, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "PIC1", "VP", Optional: true));
        r.MissingText().Should().Be("Enter the split points: valve B closed point, valve B open point.", "only the split points block");
    }

    [Fact]
    public void A_split_with_its_points_and_no_valve_positions_at_all_is_ready()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, AllPoints);
        r.Ready.Should().BeTrue("R02 D05: the split must be confirmable without per-valve position evidence");
        Item(r, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "PIC1", "VP",
            "Optional: without it valve A's position checks are not available. Add the valve A loop, or a valve A position signal to PIC1 in the Loop Registry.", true));
        Item(r, "valveB").Optional.Should().BeTrue();
    }

    [Fact]
    public void The_controllers_own_vp_is_used_only_for_the_valve_the_branch_names()
    {
        var declared = Declared(("PIC1", new[] { "VP" }));
        var unconfirmed = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, AllPoints, declared);
        unconfirmed.Ready.Should().BeTrue();
        Item(unconfirmed, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "PIC1", "VP",
            "Optional: PIC1's own valve position is used once you say which valve it measures (valve position branch).", true));

        var onB = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") },
            """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100,"vpBranch":"b"}""", declared);
        Item(onB, "valveB").Should().Be(new ReadinessItem("valveB", "Valve B position", "MET", "PIC1", "VP", Optional: true));
        Item(onB, "valveA").Detail.Should().StartWith("Optional: without it valve A's position checks are not available.");
    }

    [Fact]
    public void A_list_of_valves_gives_the_split_and_one_position_item_per_valve()
    {
        const string list = """{"branches":[{"name":"a","closedAt":0,"openAt":33},{"name":"B","closedAt":33,"openAt":66},"""
            + """{"name":"C","closedAt":66,"openAt":100,"available":false}],"vpBranch":"C"}""";
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER"), ("HV1", "VALVE_A") }, list, Declared(("PIC1", new[] { "VP", "VP_B" })));
        r.Ready.Should().BeTrue();
        r.Items.Select(i => i.Key).Should().Equal("controller", "splitPoints", "valveA", "valveB", "valveC");
        Item(r, "splitPoints").State.Should().Be("MET");
        Item(r, "valveA").Should().Be(new ReadinessItem("valveA", "Valve A position", "MET", "HV1", Optional: true));
        Item(r, "valveB").Should().Be(new ReadinessItem("valveB", "Valve B position", "MET", "PIC1", "VP_B", Optional: true));
        Item(r, "valveC").Should().Be(new ReadinessItem("valveC", "Valve C position", "MET", "PIC1", "VP", Optional: true));
    }

    [Fact]
    public void A_valve_in_the_list_without_a_position_is_optional_and_an_invalid_list_is_no_split()
    {
        const string list = """{"branches":[{"name":"X1","closedAt":0,"openAt":50},{"name":"X2","closedAt":50,"openAt":100}]}""";
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, list, Declared(("PIC1", new[] { "VP" })));
        r.Ready.Should().BeTrue();
        Item(r, "valveX1").Detail.Should().Be("Optional: PIC1's own valve position is used once you say which valve it measures (valve position branch).");
        Item(r, "valveX2").Should().Be(new ReadinessItem("valveX2", "Valve X2 position", "MET", "PIC1", null,
            "Optional: without it valve X2's position checks are not available.", true));

        var broken = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, """{"branches":[{"name":"X1","closedAt":0,"openAt":50}]}""");
        broken.Ready.Should().BeFalse();
        Item(broken, "splitPoints").State.Should().Be("MISSING");
        broken.Items.Select(i => i.Key).Should().Equal("controller", "splitPoints", "valveA", "valveB");
    }

    [Fact]
    public void An_out_of_range_split_point_does_not_count()
    {
        var r = Eval("SPLIT_RANGE", new[] { ("PIC1", "MASTER") }, """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":140}""",
            Declared(("PIC1", new[] { "VP", "VP_B" })));
        Item(r, "splitPoints").State.Should().Be("MISSING");
    }

    // ── override ──

    [Fact]
    public void Every_override_candidate_needs_its_selected_signal()
    {
        var members = new[] { ("PIC1", "CANDIDATE"), ("FIC1", "CANDIDATE") };
        var r = Eval("OVERRIDE", members, """{"selector":"LOW"}""", Declared(("PIC1", new[] { "SEL" })));
        r.Ready.Should().BeFalse();
        r.Items.Should().HaveCount(2);
        Item(r, "selected", "PIC1").State.Should().Be("MET");
        Item(r, "selected", "FIC1").Should().Be(new ReadinessItem("selected", "Selected signal", "MISSING", "FIC1", "SEL",
            "Add a selected signal to FIC1 in the Loop Registry."));

        Eval("OVERRIDE", members, null, Declared(("PIC1", new[] { "SEL" }), ("FIC1", new[] { "SEL" }))).Ready.Should().BeTrue();
    }

    // ── feedforward ──

    [Fact]
    public void A_feedforward_needs_the_ff_signal_and_on_off_is_optional()
    {
        var members = new[] { ("TIC5", "SLAVE"), ("FI7", "FF_INPUT") };
        var missing = Eval("FEEDFORWARD", members);
        missing.Ready.Should().BeFalse();
        Item(missing, "ffSignal").Should().Be(new ReadinessItem("ffSignal", "Feedforward signal", "MISSING", "TIC5", "FF",
            "Add a feedforward signal to TIC5 in the Loop Registry."));
        Item(missing, "ffOn").Should().Be(new ReadinessItem("ffOn", "Feedforward on / off", "MET", "TIC5", "FF_ON",
            "Optional: without it the feedforward counts as on.", true));
        missing.MissingText().Should().Be("Add a feedforward signal to TIC5 in the Loop Registry.", "the optional item never blocks");

        var ready = Eval("FEEDFORWARD", members, null, Declared(("TIC5", new[] { "FF" })));
        ready.Ready.Should().BeTrue();
        Eval("FEEDFORWARD", members, null, Declared(("TIC5", new[] { "FF", "FF_ON" }))).Items.Last()
            .Should().Be(new ReadinessItem("ffOn", "Feedforward on / off", "MET", "TIC5", "FF_ON", Optional: true));
    }

    // ── the views ──

    private static readonly JsonSerializerOptions Api = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public void The_draft_view_is_kind_ready_items_and_leaves_empty_fields_out()
    {
        var r = Eval("RATIO", new[] { ("FIC2", "RATIO_SLAVE"), ("FI1", "WILD_FLOW") });
        JsonSerializer.Serialize(DraftReadinessView.Of("RATIO", r), Api).Should().Be(
            """{"kind":"RATIO","ready":false,"items":[{"key":"wildFlow","label":"Wild flow","state":"MET","loopId":"FI1"},"""
            + """{"key":"ratio","label":"Ratio","state":"MISSING","loopId":"FIC2","signal":"RATIO_SP","detail":"Enter the ratio, or add a ratio set point signal to FIC2 in the Loop Registry."}]}""");
    }

    [Fact]
    public void The_structure_view_adds_id_and_status()
    {
        var id = Guid.Parse("6f1c2a5e-0000-4000-8000-000000000005");
        var s = new StructureView(id, "CASCADE", "Cascade A / B", "PROPOSED", DateTime.UtcNow, null, JsonDocument.Parse("{}").RootElement, null,
            "eng1", DateTime.UtcNow, null, DateTime.UtcNow, null, null, null, null, Array.Empty<StructureMemberView>());
        JsonSerializer.Serialize(StructureReadinessView.Of(s, Eval("CASCADE", Array.Empty<(string, string)>())), Api).Should().Be(
            """{"structureId":"6f1c2a5e-0000-4000-8000-000000000005","kind":"CASCADE","status":"PROPOSED","ready":true,"items":[]}""");
    }
}
