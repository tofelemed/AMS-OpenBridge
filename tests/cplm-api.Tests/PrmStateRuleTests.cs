// Loop types H1 (CHG-284): how a PRM row moves a device's state in cplm-api - code 30 keeps the last real state and adds
// "No comm", a real F right after it is never hidden, older rows change nothing, the import seeds a starting state only.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class PrmStateRuleTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc);

    private static PrmRowFacts Real(string state, int hour, string ev = "e") =>
        new("FT10409", ev + hour, false, state, T0.AddHours(hour), T0.AddHours(hour + 1), "50", $"{state} text", "cause", "remedy", "r1", "FT-10409", "Flow");

    private static PrmRowFacts NoComm(int hour) =>
        new("FT10409", "c" + hour, true, null, T0.AddHours(hour), T0.AddHours(hour + 1), "30", "Communication error", null, null, "r1", "FT-10409", "Flow");

    private static DeviceState Run(params PrmRowFacts[] rows) =>
        rows.Aggregate((DeviceState?)null, (s, r) => PrmStateRule.Apply(s, r).Next)!;

    [Fact]
    public void A_real_row_sets_the_state_and_its_start()
    {
        var s = Run(Real("F", 0));
        s.State.Should().Be("F");
        s.StateSince.Should().Be(T0);
        s.StateSource.Should().Be("PRM");
        s.NoComm.Should().BeFalse();
        s.FaultDescription.Should().Be("F text");
        s.MessageCount.Should().Be(1);
        s.FirstSeenAt.Should().Be(T0.AddHours(1));
    }

    [Fact]
    public void Code_30_keeps_the_last_real_state_and_adds_no_comm_never_F()
    {
        var s = Run(Real("OK", 0), NoComm(1));
        s.State.Should().Be("OK");
        s.StateSince.Should().Be(T0);
        s.NoComm.Should().BeTrue();
        s.NoCommSince.Should().Be(T0.AddHours(1));
        s.FaultDescription.Should().Be("OK text", "the real state's text explains the state; no comm is a mark");
    }

    [Fact]
    public void Code_30_on_a_device_never_heard_of_is_no_comm_without_a_state()
    {
        var s = Run(NoComm(1));
        s.State.Should().BeNull();
        s.NoComm.Should().BeTrue();
    }

    [Fact]
    public void A_real_F_right_after_code_30_is_never_hidden_and_clears_the_mark()
    {
        var s = Run(Real("OK", 0), NoComm(2), Real("F", 2, "f"));
        s.State.Should().Be("F");
        s.NoComm.Should().BeFalse();
        s.StateSince.Should().Be(T0.AddHours(2));
    }

    [Fact]
    public void A_real_F_older_than_the_comm_loss_but_newer_than_the_last_state_shows_and_keeps_the_mark()
    {
        var s = Run(Real("OK", 0), NoComm(3), Real("F", 2, "late"));
        s.State.Should().Be("F", "a real F is compared with the last real state only");
        s.NoComm.Should().BeTrue("communication was lost after that F");
    }

    [Fact]
    public void A_row_older_than_the_last_real_state_changes_nothing_but_is_counted()
    {
        var (next, applied) = PrmStateRule.Apply(Run(Real("M", 5)), Real("F", 1, "old"));
        applied.Should().BeFalse();
        next.State.Should().Be("M");
        next.MessageCount.Should().Be(2);
        PrmStateRule.Apply(Run(Real("M", 5)), NoComm(1)).Next.NoComm.Should().BeFalse();
    }

    [Fact]
    public void The_same_state_again_keeps_its_start_time()
    {
        var s = Run(Real("C", 0), Real("C", 3, "again"));
        s.StateSince.Should().Be(T0);
        s.LastRealAt.Should().Be(T0.AddHours(3));
    }

    [Fact]
    public void The_import_seeds_a_starting_state_that_the_first_live_row_replaces()
    {
        var seeded = PrmStateRule.SeedFromImport(null, "M", T0.AddDays(1))!;
        seeded.StateSource.Should().Be("IMPORT");
        seeded.FirstSeenAt.Should().BeNull("an import is not a report");
        var live = PrmStateRule.Apply(seeded, Real("OK", 0)).Next;
        live.State.Should().Be("OK", "the live row replaces the import whatever its time");
        live.StateSource.Should().Be("PRM");
        PrmStateRule.SeedFromImport(live, "F", T0.AddDays(2)).Should().BeNull("a live state is never overwritten by the import");
        PrmStateRule.SeedFromImport(seeded, null, null)!.State.Should().BeNull("a re-import without health clears the import state");
        PrmStateRule.SeedFromImport(seeded, "M", T0.AddDays(1)).Should().BeNull("unchanged: nothing to write");
    }

    [Fact]
    public void Parses_the_adapter_record_and_skips_others()
    {
        const string json = """
            {"gateway":{"received_at":"2026-12-18T07:05:00.000Z","prm":{"relay":"r1","tag_name":"FT-10409","tag_key":"FT-10409",
              "event_id":"6f1c","fault_code":30,"fault_description":"Communication error","ne107_category":"F",
              "ts_start_utc":"2026-12-18T07:00:00.000Z","comm_loss":true,"state":null,"device_type_code":"Flow"}},
             "observation":{"producer_id":"cpa-prm-adapter"}}
            """;
        var f = InstrumentStateSql.ParsePrm(JsonDocument.Parse(json).RootElement, T0)!;
        f.CommLoss.Should().BeTrue();
        f.State.Should().BeNull();
        f.FaultCode.Should().Be("30");
        f.TsUtc.Should().Be(T0);
        InstrumentStateSql.ParsePrm(JsonDocument.Parse("""{"gateway":{},"observation":{}}""").RootElement, T0).Should().BeNull();
        InstrumentStateSql.ParsePrm(JsonDocument.Parse(json.Replace("\"comm_loss\":true", "\"comm_loss\":false")).RootElement, T0)
            .Should().BeNull("a real row needs an NE107 state");
    }
}
