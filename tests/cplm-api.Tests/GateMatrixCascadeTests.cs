// CHG-330 (loop types Phase 6B): the gate matrix serves the engine's cascade object and normal mode. A confirmed cascade
// member's row carries both (full object on the matrix, compact copy on the window summary); every other row has neither
// key (CHG-350 parity), so a standalone loop's answer is unchanged.
using System.Dynamic;
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Data;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class GateMatrixCascadeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string CascadePayload = """
    { "gates": { "G0": "PASS", "G7": "NOT_APPLICABLE" }, "normal_mode": "AUT", "normal_mode_pct": 0.82,
      "cascade": { "method_id": "cascade-pair/v1", "structure_id": "s-1", "role": "MASTER", "partner_loop_id": "LT_FIC10102",
        "master_loop_id": "LT_TIC10101", "slave_loop_id": "LT_FIC10102", "dominant_state": "CLOSED",
        "state_shares": { "CLOSED": 0.96, "OPEN": 0.04 }, "speed_ratio": 6.5, "speed_ratio_state": "GOOD",
        "problem_exists": true, "cause": "SLAVE_VALVE", "cause_loop_id": "LT_FIC10102", "affected_loop_id": "LT_TIC10101",
        "counted_on_loop_id": "LT_FIC10102", "own_exclusion": null } }
    """;

    private static dynamic Row(string payload)
    {
        dynamic r = new ExpandoObject();
        r.loop_id = "LT_TIC10101";
        r.window_kind = "12h";
        r.window_start = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        r.window_end = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        r.sample_count = 8640;
        r.diagnosis = "NO_FAULT";
        r.severity = "NONE";
        r.confidence = 0.2;
        r.payload = payload;
        r.created_at = new DateTime(2026, 12, 18, 12, 15, 0, DateTimeKind.Utc);
        return r;
    }

    private static JsonElement Full(string payload) =>
        JsonSerializer.SerializeToElement((Dictionary<string, object?>)GateMatrixProjection.Build(Row(payload)), Web);

    private static JsonElement Summary(string payload) =>
        JsonSerializer.SerializeToElement((Dictionary<string, object?>)GateMatrixProjection.Summary(Row(payload)), Web);

    [Fact]
    public void The_matrix_carries_the_cascade_object_as_stored_and_the_normal_mode()
    {
        var m = Full(CascadePayload);
        var c = m.GetProperty("cascade");
        c.GetProperty("dominant_state").GetString().Should().Be("CLOSED");
        c.GetProperty("speed_ratio").GetDouble().Should().Be(6.5);
        c.GetProperty("state_shares").GetProperty("CLOSED").GetDouble().Should().Be(0.96);
        m.GetProperty("normalMode").GetString().Should().Be("AUT");
        m.GetProperty("metrics").GetProperty("normal_mode_pct").GetDouble().Should().Be(0.82);
    }

    [Fact]
    public void The_summary_carries_a_compact_copy_only()
    {
        var c = Summary(CascadePayload).GetProperty("cascade");
        c.GetProperty("dominant_state").GetString().Should().Be("CLOSED");
        c.GetProperty("closed_share").GetDouble().Should().Be(0.96);
        c.GetProperty("role").GetString().Should().Be("MASTER");
        c.GetProperty("partner_loop_id").GetString().Should().Be("LT_FIC10102");
        c.GetProperty("cause").GetString().Should().Be("SLAVE_VALVE");
        c.GetProperty("counted_on_loop_id").GetString().Should().Be("LT_FIC10102");
        c.GetProperty("problem_exists").GetBoolean().Should().BeTrue();
        c.GetProperty("own_exclusion").ValueKind.Should().Be(JsonValueKind.Null);
        c.TryGetProperty("speed_ratio", out _).Should().BeFalse(because: "the window list stays small");
        c.TryGetProperty("state_shares", out _).Should().BeFalse();
    }

    [Fact]
    public void A_loop_outside_a_cascade_has_no_cascade_or_normal_mode_key()
    {
        const string plain = """{ "gates": { "G0": "PASS" }, "good_error_pct": 0.9 }""";
        Full(plain).TryGetProperty("cascade", out _).Should().BeFalse(because: "CHG-350 parity: a standalone row keeps exactly its keys");
        Full(plain).TryGetProperty("normalMode", out _).Should().BeFalse();
        Summary(plain).TryGetProperty("cascade", out _).Should().BeFalse();
    }

    [Fact]
    public void A_cascade_without_state_shares_has_no_closed_share()
    {
        var c = Summary("""{ "cascade": { "dominant_state": "UNKNOWN" } }""").GetProperty("cascade");
        c.GetProperty("dominant_state").GetString().Should().Be("UNKNOWN");
        c.GetProperty("closed_share").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
