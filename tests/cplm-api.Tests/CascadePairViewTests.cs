// Loop types Phase 3 (CHG-293): GET /api/v1/cpm/structures/{structureId}/response - the limit and the answer's shape (the
// stored records, record names in camelCase, nulls kept). Pure, no database.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Structures;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class CascadePairViewTests
{
    [Theory]
    [InlineData(null, 20)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    [InlineData(200, 200)]
    [InlineData(10_000, 200)]
    public void The_limit_is_held_to_1_to_200(int? asked, int used) => CascadePairView.ClampLimit(asked).Should().Be(used);

    [Theory]
    [InlineData("dead_time_s", "deadTimeS")]
    [InlineData("t0_ms", "t0Ms")]
    [InlineData("t_end_ms", "tEndMs")]
    [InlineData("poor_max", "poorMax")]
    [InlineData("loop_id", "loopId")]
    [InlineData("sourceCommit", "sourceCommit")]
    [InlineData("good", "good")]
    public void Record_names_turn_to_camelCase(string name, string camel) => CascadePairView.Camel(name).Should().Be(camel);

    [Fact]
    public void A_known_structure_without_records_answers_latest_null_and_an_empty_history()
    {
        CascadePairView.ResponseJson(CascadePairRecordTests.Structure, Array.Empty<string>())
            .Should().Be("""{"structureId":"6f1c2a5e-0000-4000-8000-000000000001","latest":null,"history":[]}""");
    }

    [Fact]
    public void Records_answer_newest_first_with_camelCase_fields_and_nulls_kept()
    {
        var newest = CascadePairRecordTests.Record(computedAtMs: 2_000);
        var older = CascadePairRecordTests.Record(pairId: Guid.NewGuid().ToString(), withModels: false,
            speedRatio: JsonDocument.Parse("null").RootElement, state: "NOT_RESOLVABLE", reason: "OUTER_MODEL_MISSING", computedAtMs: 1_000);
        using var doc = JsonDocument.Parse(CascadePairView.ResponseJson(CascadePairRecordTests.Structure, new[] { newest, older }));
        var root = doc.RootElement;

        root.GetProperty("structureId").GetString().Should().Be(CascadePairRecordTests.Structure.ToString());
        var latest = root.GetProperty("latest");
        latest.EnumerateObject().Select(p => p.Name).Should().Equal("pairRecordId", "structureId", "masterLoopId", "slaveLoopId", "speedRatio",
            "speedRatioState", "speedRatioReason", "speedRatioBasis", "ratioLowerBound", "inner", "outer", "thresholds", "computedAtMs", "purpose");
        latest.GetProperty("speedRatio").GetDouble().Should().Be(5.2);
        latest.GetProperty("speedRatioState").GetString().Should().Be("GOOD");
        latest.GetProperty("speedRatioReason").ValueKind.Should().Be(JsonValueKind.Null);
        latest.GetProperty("ratioLowerBound").ValueKind.Should().Be(JsonValueKind.Null);
        latest.GetProperty("masterLoopId").GetString().Should().Be("TIC10403");
        latest.GetProperty("slaveLoopId").GetString().Should().Be("FIC10402");
        latest.GetProperty("computedAtMs").GetInt64().Should().Be(2_000);
        var inner = latest.GetProperty("inner");
        inner.GetProperty("eventId").GetString().Should().Be(CascadePairRecordTests.InnerEvent.ToString());
        inner.GetProperty("deadTimeS").GetDouble().Should().Be(2.0);
        inner.GetProperty("effectiveTimeBasis").GetString().Should().Be("DEAD_TIME_PLUS_LAGS");
        inner.GetProperty("tEndMs").GetInt64().Should().Be(1_734_500_300_000);
        latest.GetProperty("outer").GetProperty("timeConstantS").ValueKind.Should().Be(JsonValueKind.Null, "a null number stays null");
        latest.GetProperty("thresholds").GetProperty("poorMax").GetDouble().Should().Be(3.0);

        var history = root.GetProperty("history").EnumerateArray().ToList();
        history.Should().HaveCount(2);
        history[0].GetProperty("computedAtMs").GetInt64().Should().Be(2_000);
        history[1].GetProperty("speedRatio").ValueKind.Should().Be(JsonValueKind.Null);
        history[1].GetProperty("speedRatioReason").GetString().Should().Be("OUTER_MODEL_MISSING");
        history[1].GetProperty("inner").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
