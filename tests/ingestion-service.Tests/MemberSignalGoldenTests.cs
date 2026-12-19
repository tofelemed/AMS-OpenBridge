// CHG-356 (loop types Phase 5): the regression guard for member signals. A tuple that carries
// no member signal (wild_flow, ratio_sp, vp_b, sel, ff, ff_on) must be byte-for-byte the
// document the pre-Phase-5 build wrote. The golden strings below were captured from that build
// (this test passed on it unchanged) and must never be edited to make a change pass.
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService;

public class MemberSignalGoldenTests
{
    private static readonly RegistryLoop Loop = new("FIC10302", "aaaa-bbbb", "hdpe",
        "section_100", "u1001_polymerization_reactor_1", "FIC", true);
    private static readonly LoopIngestSettings Cfg = new LoopIngestConfig().Resolve() with { BindingRevision = 42 };
    private const long T0 = 1_756_600_000_000;

    private static OtLoopPayload P(long ts, double value, string? unit = null, string? raw = null) =>
        new(value, raw, unit, "GOOD", ts, null, 0, null, null, null, null, null, null, null);

    private static void Feed(LoopJoiner j, string role, bool member, double value, long ts, string? unit = null) =>
        j.Accept(Loop, "FCS0101", new MappedParameter(role, member, value, null), P(ts, value, unit), Cfg, ts);

    private static LoopTuple OneTuple(bool withVp)
    {
        var j = new LoopJoiner();
        if (withVp) Feed(j, "vp", true, 41.8, T0 - 90_000);
        Feed(j, "pv", true, 101.2, T0, "t/h");
        Feed(j, "sp", true, 100.0, T0 - 2_000);
        Feed(j, "op", true, 42.1, T0 - 1_000);
        j.Accept(Loop, "FCS0101", new MappedParameter("mode", true, 1, "AUT"), P(T0 - 3_000, 1, raw: "1"), Cfg, T0 - 3_000);
        Feed(j, "p", false, 1.5, T0 - 10_000);
        Feed(j, "gw", false, 0.8, T0 - 20_000);
        return Assert.Single(j.Tick(T0 + 5_000, Cfg));
    }

    private const string Prefix =
        "{\"loop_id\":\"FIC10302\",\"event_ts_ms\":1756600000000,\"ingest_ts_ms\":1756600005000," +
        "\"pv\":101.2,\"sp\":100,\"op\":42.1,";
    private const string Identity =
        "\"mode\":\"AUT\",\"quality\":\"GOOD\",\"loop_type\":\"FIC\",\"site\":\"hdpe\",\"area\":\"section_100\"," +
        "\"unit\":\"u1001_polymerization_reactor_1\",\"asset_uuid\":\"aaaa-bbbb\",\"source_fcs\":\"FCS0101\"," +
        "\"p\":1.5,\"gw\":0.8,\"schema_version\":\"1.1\",\"binding_revision\":42,\"grid_seconds\":5,\"roles\":{";
    private const string RolesPvSpOp =
        "\"pv\":{\"value\":101.2,\"sample_ts_ms\":1756600000000,\"verified_ts_ms\":1756600000000,\"quality_native\":\"GOOD\"," +
        "\"quality_protocol\":\"STRING_ENUM\",\"quality\":\"GOOD\",\"unit\":\"t/h\",\"held\":false,\"age_ms\":0}," +
        "\"sp\":{\"value\":100,\"sample_ts_ms\":1756599998000,\"verified_ts_ms\":1756599998000,\"quality_native\":\"GOOD\"," +
        "\"quality_protocol\":\"STRING_ENUM\",\"quality\":\"GOOD\",\"held\":false,\"age_ms\":2000}," +
        "\"op\":{\"value\":42.1,\"sample_ts_ms\":1756599999000,\"verified_ts_ms\":1756599999000,\"quality_native\":\"GOOD\"," +
        "\"quality_protocol\":\"STRING_ENUM\",\"quality\":\"GOOD\",\"held\":false,\"age_ms\":1000},";
    private const string RoleMode =
        "\"mode\":{\"value\":\"AUT\",\"mode_native\":\"1\",\"sample_ts_ms\":1756599997000,\"verified_ts_ms\":1756599997000," +
        "\"quality_native\":\"GOOD\",\"quality_protocol\":\"STRING_ENUM\",\"quality\":\"GOOD\",\"held\":false,\"age_ms\":3000}}}";

    [Fact]
    public void Tuple_without_member_signals_is_byte_identical_to_the_pre_phase5_output()
    {
        var expected = Prefix + "\"vp\":41.8," + Identity + RolesPvSpOp +
            "\"vp\":{\"value\":41.8,\"sample_ts_ms\":1756599910000,\"verified_ts_ms\":1756599910000,\"quality_native\":\"GOOD\"," +
            "\"quality_protocol\":\"STRING_ENUM\",\"quality\":\"GOOD\",\"held\":false,\"age_ms\":90000}," + RoleMode;
        Assert.Equal(expected, OneTuple(withVp: true).ToJson());
    }

    [Fact]
    public void Tuple_without_vp_or_member_signals_is_byte_identical_to_the_pre_phase5_output()
    {
        var expected = Prefix + Identity + RolesPvSpOp + "\"vp\":null," + RoleMode;
        Assert.Equal(expected, OneTuple(withVp: false).ToJson());
    }
}
