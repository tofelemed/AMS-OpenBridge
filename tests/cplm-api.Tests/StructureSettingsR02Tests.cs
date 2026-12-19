// SME review R02 workstream B (loop types Phase 5 structure settings): the new ratio keys (bias, basis, conversion, densities,
// set point limits, reverse flow) and split range keys (valve availability, valve position branch, a list of valves). Each is
// checked in plain words on save, stored with its words upper case, and only valid values reach readiness and the engine
// (a broken pair or a broken list is left out whole). The contract's settings block lists the same keys in the same order.
// Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class StructureSettingsR02Tests
{
    private static (string Stored, List<string> Problems) Check(string kind, string json)
    {
        var problems = new List<string>();
        var stored = StructureSettings.Check(kind, JsonDocument.Parse(json).RootElement, problems);
        return (stored, problems);
    }

    private static List<string> Problems(string kind, string json) => Check(kind, json).Problems;

    // ── the contract ──

    [Fact]
    public void The_known_keys_are_the_contracts_settings_in_order()
    {
        StructureSettings.KnownKeys["RATIO"].Should().Equal("ratio", "ratioLowWildFlow", "ratioBias", "ratioBasis", "ratioConversion",
            "wildDensity", "controlledDensity", "ratioSpLow", "ratioSpHigh", "reverseFlow");
        StructureSettings.KnownKeys["SPLIT_RANGE"].Should().Equal("aClosedAt", "aOpenAt", "bClosedAt", "bOpenAt", "splitDeadBand",
            "aAvailable", "bAvailable", "vpBranch", "branches");
        var settings = JsonDocument.Parse(RoleDefaults.RawJson).RootElement.GetProperty("settings");
        foreach (var kind in new[] { "RATIO", "SPLIT_RANGE", "OVERRIDE", "FEEDFORWARD", "CASCADE" })
            settings.GetProperty(kind).EnumerateObject().Select(p => p.Name).Should().Equal(StructureSettings.KnownKeys[kind], kind);
    }

    [Fact]
    public void The_contract_types_end_with_the_valve_lag_and_selector_chatter_values()
    {
        var types = JsonDocument.Parse(RoleDefaults.RawJson).RootElement.GetProperty("types").EnumerateObject().ToList();
        types.TakeLast(3).Select(t => t.Name).Should().Equal("member_signal_max_age_s", "vp_lag_tolerance_s", "selector_chatter_switches_per_hour");
        var lag = types.Single(t => t.Name == "vp_lag_tolerance_s").Value;
        lag.GetProperty("value").GetDouble().Should().Be(3);
        lag.GetProperty("unit").GetString().Should().Be("s");
        var chatter = types.Single(t => t.Name == "selector_chatter_switches_per_hour").Value;
        chatter.GetProperty("value").GetDouble().Should().Be(6);
        chatter.GetProperty("unit").GetString().Should().Be("per hour");
        chatter.GetProperty("meaning").GetString().Should().Contain("OVERRIDE_SELECTOR_CHATTER");
    }

    // ── ratio ──

    [Fact]
    public void Every_new_ratio_setting_is_known_when_valid()
    {
        var known = StructureSettings.Known("RATIO", """{"ratioBias":0,"ratioBasis":"volume","ratioConversion":0.8,"wildDensity":1000,"""
            + """ "controlledDensity":850.5,"ratioSpLow":-5,"ratioSpHigh":5,"reverseFlow":" Exclude "}""");
        known.Should().Equal(new Dictionary<string, object>
        {
            ["ratioBias"] = 0d, ["ratioBasis"] = "VOLUME", ["ratioConversion"] = 0.8, ["wildDensity"] = 1000d, ["controlledDensity"] = 850.5,
            ["ratioSpLow"] = -5d, ["ratioSpHigh"] = 5d, ["reverseFlow"] = "EXCLUDE",
        });
        StructureSettings.Known("RATIO", """{"ratioBias":-12.5,"ratioBasis":"MOLAR"}""").Should()
            .Equal(new Dictionary<string, object> { ["ratioBias"] = -12.5, ["ratioBasis"] = "MOLAR" });
        Problems("RATIO", """{"ratioBias":-3,"ratioBasis":"Mass","reverseFlow":"allow"}""").Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"ratioBias":"1"}""", "The ratio bias must be a number.")]
    [InlineData("""{"ratioBasis":"WEIGHT"}""", "The ratio basis must be MASS, VOLUME or MOLAR.")]
    [InlineData("""{"ratioBasis":1}""", "The ratio basis must be MASS, VOLUME or MOLAR.")]
    [InlineData("""{"ratioConversion":0}""", "The ratio conversion must be a number above 0.")]
    [InlineData("""{"wildDensity":-1,"controlledDensity":800}""", "The wild flow density must be a number above 0.")]
    [InlineData("""{"wildDensity":1000,"controlledDensity":"x"}""", "The controlled flow density must be a number above 0.")]
    [InlineData("""{"wildDensity":1000}""", "Enter both densities, or neither.")]
    [InlineData("""{"controlledDensity":850}""", "Enter both densities, or neither.")]
    [InlineData("""{"ratioSpLow":true}""", "The ratio set point low limit must be a number.")]
    [InlineData("""{"ratioSpHigh":"80"}""", "The ratio set point high limit must be a number.")]
    [InlineData("""{"ratioSpLow":10,"ratioSpHigh":10}""", "The ratio set point low limit must be below the high limit.")]
    [InlineData("""{"ratioSpLow":20,"ratioSpHigh":10}""", "The ratio set point low limit must be below the high limit.")]
    [InlineData("""{"reverseFlow":"BOTH"}""", "Reverse flow must be EXCLUDE or ALLOW.")]
    public void Wrong_ratio_settings_get_one_plain_sentence(string json, string expected)
    {
        Problems("RATIO", json).Should().Equal(expected);
        StructureSettings.Known("RATIO", json).Should().BeEmpty("an invalid value, a lone density or a broken limit pair is never used");
    }

    [Fact]
    public void A_density_pair_with_one_bad_value_names_only_that_value_and_sends_neither()
    {
        Problems("RATIO", """{"wildDensity":0,"controlledDensity":800}""").Should().Equal("The wild flow density must be a number above 0.");
        StructureSettings.Known("RATIO", """{"wildDensity":0,"controlledDensity":800}""").Should().BeEmpty();
        StructureSettings.Known("RATIO", """{"wildDensity":null,"controlledDensity":null,"ratio":2}""").Keys.Should().Equal("ratio");
    }

    [Fact]
    public void Ratio_words_are_stored_upper_case_and_untouched_text_is_kept_as_sent()
    {
        Check("RATIO", """{"ratioBasis":" mass ","reverseFlow":"allow","x":1}""").Stored
            .Should().Be("""{"ratioBasis":"MASS","reverseFlow":"ALLOW","x":1}""");
        Check("RATIO", """{ "ratioBasis": "MASS", "ratioBias": -1 }""").Stored
            .Should().Be("""{ "ratioBasis": "MASS", "ratioBias": -1 }""", "already upper case: the text is kept as sent");
    }

    // ── split range: availability and the valve position branch ──

    [Fact]
    public void Valve_availability_is_true_or_false()
    {
        StructureSettings.Known("SPLIT_RANGE", """{"aAvailable":false,"bAvailable":true}""").Should()
            .Equal(new Dictionary<string, object> { ["aAvailable"] = false, ["bAvailable"] = true });
        Problems("SPLIT_RANGE", """{"aAvailable":"no","bAvailable":0}""").Should()
            .Equal("Valve A available must be true or false.", "Valve B available must be true or false.");
        StructureSettings.Known("SPLIT_RANGE", """{"aAvailable":"no"}""").Should().BeEmpty();
    }

    [Fact]
    public void The_valve_position_branch_names_valve_a_or_b_without_a_list()
    {
        StructureSettings.Known("SPLIT_RANGE", """{"vpBranch":" b "}""").Should().Equal(new Dictionary<string, object> { ["vpBranch"] = "B" });
        Problems("SPLIT_RANGE", """{"vpBranch":"C"}""").Should().Equal("The valve position branch must be one of the valves: A, B.");
        Problems("SPLIT_RANGE", """{"vpBranch":1}""").Should().Equal("The valve position branch must be one of the valves: A, B.");
        StructureSettings.Known("SPLIT_RANGE", """{"vpBranch":"C"}""").Should().BeEmpty();
        Check("SPLIT_RANGE", """{"vpBranch":"a"}""").Stored.Should().Be("""{"vpBranch":"A"}""");
    }

    [Fact]
    public void With_a_list_the_valve_position_branch_names_one_of_its_valves()
    {
        const string list = """[{"name":"V1","closedAt":0,"openAt":50},{"name":"V2","closedAt":50,"openAt":100}]""";
        StructureSettings.Known("SPLIT_RANGE", $$"""{"branches":{{list}},"vpBranch":"v2"}""")["vpBranch"].Should().Be("V2");
        Problems("SPLIT_RANGE", $$"""{"branches":{{list}},"vpBranch":"A"}""").Should().Equal("The valve position branch must be one of the valves: V1, V2.");
        // a broken list: its own problems are listed, the branch is not used
        var broken = """{"branches":[{"name":"V1","closedAt":0,"openAt":50}],"vpBranch":"V1"}""";
        Problems("SPLIT_RANGE", broken).Should().Equal("The list of valves must have 2 to 8 valves.");
        StructureSettings.Known("SPLIT_RANGE", broken).Should().BeEmpty();
        Problems("SPLIT_RANGE", """{"branches":[],"vpBranch":"too-long-name"}""").Should()
            .Equal("The list of valves must have 2 to 8 valves.", "The valve position branch must name one of the valves.");
    }

    // ── split range: the list of valves ──

    [Fact]
    public void A_valid_list_of_valves_is_known_with_upper_case_names_in_order()
    {
        var known = StructureSettings.Known("SPLIT_RANGE", """{"branches":[{"name":"hot_1","closedAt":0,"openAt":40,"available":false},"""
            + """{"name":"Cold","closedAt":60,"openAt":100.5e-1}],"splitDeadBand":1}""");
        known.Keys.Should().BeEquivalentTo("branches", "splitDeadBand");
        StructureSettings.BranchNames(known).Should().Equal("HOT_1", "COLD");
        var valves = (List<Dictionary<string, object>>)known["branches"];
        valves[0].Should().Equal(new Dictionary<string, object> { ["name"] = "HOT_1", ["closedAt"] = 0d, ["openAt"] = 40d, ["available"] = false });
        valves[1].Keys.Should().Equal("name", "closedAt", "openAt");
        valves[1]["openAt"].Should().Be(10.05);
        StructureSettings.BranchNames(StructureSettings.Known("SPLIT_RANGE", """{"aClosedAt":50}""")).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"branches":{"name":"A"}}""", "The list of valves must have 2 to 8 valves.")]
    [InlineData("""{"branches":[1,2,3,4,5,6,7,8,9]}""", "The list of valves must have 2 to 8 valves.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},7]}""", "Valve 2 in the list must have a name, a closed point and an open point.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"TOOLONG99","closedAt":50,"openAt":100}]}""",
        "Valve 2 in the list needs a name of 1 to 8 letters, digits or _.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"B-2","closedAt":50,"openAt":100}]}""",
        "Valve 2 in the list needs a name of 1 to 8 letters, digits or _.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"a","closedAt":50,"openAt":100}]}""",
        "The valve name A is used more than once.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":-1,"openAt":50},{"name":"B","closedAt":50,"openAt":100}]}""",
        "Valve A closed point must be a number from 0 to 100 (% of the controller output).")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"B","closedAt":50}]}""",
        "Valve B open point must be a number from 0 to 100 (% of the controller output).")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"B","closedAt":50,"openAt":50}]}""",
        "Valve B cannot be closed and fully open at the same output.")]
    [InlineData("""{"branches":[{"name":"A","closedAt":0,"openAt":50,"available":"yes"},{"name":"B","closedAt":50,"openAt":100}]}""",
        "Valve A available must be true or false.")]
    public void A_wrong_list_of_valves_is_refused_and_never_sent_in_part(string json, string expected)
    {
        Problems("SPLIT_RANGE", json).Should().Equal(expected);
        StructureSettings.Known("SPLIT_RANGE", json).Should().NotContainKey("branches");
        StructureSettings.ForEnvelope("SPLIT_RANGE", json).Should().BeNull();
    }

    [Fact]
    public void Points_and_a_list_together_are_refused_and_neither_is_used()
    {
        const string both = """{"aClosedAt":50,"aOpenAt":0,"splitDeadBand":2,"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"B","closedAt":50,"openAt":100}]}""";
        Problems("SPLIT_RANGE", both).Should().Equal("Enter the split as valve A and B points or as a list of valves, not both.");
        StructureSettings.Known("SPLIT_RANGE", both).Should().Equal(new Dictionary<string, object> { ["splitDeadBand"] = 2d });
        Problems("SPLIT_RANGE", """{"bOpenAt":100,"branches":[]}""").Should()
            .Equal("The list of valves must have 2 to 8 valves.", "Enter the split as valve A and B points or as a list of valves, not both.");
    }

    [Fact]
    public void Valve_names_and_the_branch_are_stored_upper_case_and_other_text_is_kept()
    {
        Check("SPLIT_RANGE", """{"branches":[{"name":" a ","closedAt":0,"openAt":50},{"name":"B","closedAt":50,"openAt":100}],"vpBranch":"b"}""")
            .Stored.Should().Be("""{"branches":[{"name":"A","closedAt":0,"openAt":50},{"name":"B","closedAt":50,"openAt":100}],"vpBranch":"B"}""");
        const string asSent = """{ "branches": [ {"name":"A","closedAt":0,"openAt":50}, {"name":"B","closedAt":50,"openAt":100} ] }""";
        Check("SPLIT_RANGE", asSent).Stored.Should().Be(asSent);
        // an invalid list is stored as sent (the save is refused anyway)
        Check("SPLIT_RANGE", """{"branches":[{"name":"a"}]}""").Stored.Should().Be("""{"branches":[{"name":"a"}]}""");
    }

    [Fact]
    public void The_two_valve_split_rules_are_unchanged()
    {
        Problems("SPLIT_RANGE", """{"aClosedAt":50,"aOpenAt":0,"bClosedAt":50,"bOpenAt":100,"splitDeadBand":2}""").Should().BeEmpty();
        StructureSettings.Known("SPLIT_RANGE", """{"aClosedAt":40,"aOpenAt":40,"bClosedAt":50,"bOpenAt":100}""").Keys
            .Should().BeEquivalentTo("bClosedAt", "bOpenAt");
        StructureSettings.ForEnvelope("OVERRIDE", """{"selector":"low"}""")!.Should().Equal(new Dictionary<string, object> { ["selector"] = "LOW" });
    }
}
