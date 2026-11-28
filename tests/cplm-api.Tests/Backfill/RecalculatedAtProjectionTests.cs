// CHG-233 (data-gap backfill, Task 3.3 / 3.6 DTO part): a gate result recalculated after a backfill carries
// payload.recalculated_at (stamped by cplm-api when it stored the row). The loop result views read it as
// `recalculatedAt` from gates/latest (Build) and the gate history (Build / Summary); null when the row was never
// recalculated. Pure: the row is an ExpandoObject shaped like Dapper's dynamic row.
using System.Dynamic;
using FluentAssertions;
using Traverse.CplmApi.Data;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class RecalculatedAtProjectionTests
{
    private static dynamic Row(string payload)
    {
        dynamic r = new ExpandoObject();
        r.loop_id = "TIC20803";
        r.window_kind = "12h";
        r.window_start = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        r.window_end = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        r.sample_count = 8640;
        r.diagnosis = "NO_CALL";
        r.severity = "LOW";
        r.confidence = 0.4;
        r.payload = payload;
        r.created_at = new DateTime(2026, 11, 28, 10, 15, 0, DateTimeKind.Utc);
        return r;
    }

    private const string Recalculated = """{"loop_id":"TIC20803","purpose":"BACKFILL","recalculated_at":"2026-11-28T10:15:00.000Z"}""";

    [Fact]
    public void Build_exposes_recalculatedAt_from_the_payload()
    {
        Dictionary<string, object?> m = GateMatrixProjection.Build(Row(Recalculated));
        m.Should().ContainKey("recalculatedAt");
        m["recalculatedAt"].Should().Be(new DateTime(2026, 11, 28, 10, 15, 0, DateTimeKind.Utc));
        ((DateTime)m["recalculatedAt"]!).Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("""{"loop_id":"TIC20803"}""")]
    [InlineData("""{"loop_id":"TIC20803","recalculated_at":null}""")]
    [InlineData("""{"loop_id":"TIC20803","recalculated_at":"not a time"}""")]
    [InlineData("")]
    public void Build_leaves_recalculatedAt_null_when_absent_or_unreadable(string payload)
    {
        Dictionary<string, object?> m = GateMatrixProjection.Build(Row(payload));
        m.Should().ContainKey("recalculatedAt");
        m["recalculatedAt"].Should().BeNull();
    }

    [Fact]
    public void Summary_carries_recalculatedAt_like_the_full_matrix()
    {
        Dictionary<string, object?> s = GateMatrixProjection.Summary(Row(Recalculated));
        s["recalculatedAt"].Should().Be(new DateTime(2026, 11, 28, 10, 15, 0, DateTimeKind.Utc));
        Dictionary<string, object?> plain = GateMatrixProjection.Summary(Row("""{"loop_id":"TIC20803"}"""));
        plain.Should().ContainKey("recalculatedAt");
        plain["recalculatedAt"].Should().BeNull();
    }
}
