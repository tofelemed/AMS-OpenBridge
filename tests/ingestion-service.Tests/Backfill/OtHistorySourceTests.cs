using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.2 — OT IoTDB layout, REST client and history reader (fake HttpMessageHandler, no network).</summary>
public class OtHistorySourceTests
{
    private const string Template = "root.ot.{site}.{area}.{unit}.{loop}.{param}";
    private const string Empty = "{\"timestamps\":[]}";
    private const string PvDev = "root.ot.marun.hdpe.u1.FIC101.PV";
    private const string SpDev = "root.ot.marun.hdpe.u1.FIC101.SP";
    private static readonly RegistryLoop Loop = new("FIC101", "uuid-1", "marun", "hdpe", "u1", "FLOW", true);
    private static readonly IotDbEndpoint Endpoint = new("http://ot-iotdb:18080", "reader", "secret");

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<string> Sqls = new();
        public readonly List<string> Paths = new();
        public string? Auth;
        public Func<string, string> Reply = _ => Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Auth = request.Headers.Authorization?.ToString();
            var body = await request.Content!.ReadAsStringAsync(ct);
            var sql = JsonDocument.Parse(body).RootElement.GetProperty("sql").GetString()!;
            Sqls.Add(sql);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Reply(sql), Encoding.UTF8, "application/json"),
            };
        }
    }

    private static string Rows(string device, long[] ts, double[] values, string?[]? quality = null)
    {
        var expr = new List<string> { $"\"{device}.value\"" };
        var cols = new List<string>
        {
            "[" + string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]",
        };
        if (quality is not null)
        {
            expr.Add($"\"{device}.quality\"");
            cols.Add("[" + string.Join(',', quality.Select(q => q is null ? "null" : $"\"{q}\"")) + "]");
        }
        return $"{{\"expressions\":[{string.Join(',', expr)}],\"timestamps\":[{string.Join(',', ts)}],\"values\":[{string.Join(',', cols)}]}}";
    }

    private static OtHistorySource Source(FakeHandler h, string precision = "ms", int pageRows = 10000)
    {
        var layout = new OtIotDbLayout(Template, precision);
        var client = new IotDbRestQueryClient(new HttpClient(h), Endpoint);
        return new OtHistorySource(client, layout, "value", "quality", pageRows);
    }

    private static async Task<List<OtParameterPoint>> Drain(IAsyncEnumerable<OtParameterPoint> e)
    {
        var l = new List<OtParameterPoint>();
        await foreach (var p in e) l.Add(p);
        return l;
    }

    [Fact]
    public async Task ReadAsync_pages_by_time_not_offset()
    {
        var h = new FakeHandler();
        var calls = 0;
        h.Reply = sql =>
        {
            if (!sql.Contains(PvDev + ",") && !sql.Contains(PvDev + " ")) return Empty;
            calls++;
            return calls == 1
                ? Rows(PvDev, new long[] { 1000, 2000 }, new[] { 1.0, 2.0 })
                : Rows(PvDev, new long[] { 3000 }, new[] { 3.0 });
        };
        var pts = await Drain(Source(h, pageRows: 2).ReadAsync(Loop, 0, 10_000, CancellationToken.None));

        var pvSqls = h.Sqls.Where(s => s.Contains(PvDev)).ToList();
        pvSqls.Should().HaveCount(2);
        pvSqls[1].Should().Contain("time > 2000").And.Contain("LIMIT 2");
        pvSqls[1].ToUpperInvariant().Should().NotContain("OFFSET");
        pts.Where(p => p.Parameter == "PV").Select(p => p.TsMs).Should().Equal(1000, 2000, 3000);
    }

    [Fact]
    public async Task ReadSeedAsync_returns_each_parameters_last_point_before_from_whatever_its_age()
    {
        var h = new FakeHandler();
        h.Reply = sql =>
            sql.Contains(SpDev) ? Rows(SpDev, new long[] { 100 }, new[] { 50.0 }, new string?[] { "GOOD" })
            : sql.Contains(PvDev) ? Rows(PvDev, new long[] { 900 }, new[] { 5.0 })
            : Empty;
        var seeds = await Drain(Source(h).ReadSeedAsync(Loop, 1_000_000, CancellationToken.None));

        seeds.Select(p => (p.Parameter, p.TsMs)).Should().Equal(("SP", 100), ("PV", 900));
        h.Sqls.Should().HaveCount(5);
        h.Sqls.Should().OnlyContain(s => s.Contains("time < 1000000") && s.Contains("ORDER BY time DESC LIMIT 10")
            && s.Contains("time >= "));   // 1.2d: the lookback floor
    }

    [Fact]
    public async Task ReadSeedAsync_skips_a_non_finite_last_row()
    {
        var h = new FakeHandler();
        h.Reply = sql => sql.Contains(SpDev)
            ? "{\"expressions\":[\"" + SpDev + ".value\"],\"timestamps\":[900,500],\"values\":[[\"NaN\",42.0]]}"
            : Empty;
        var seeds = await Drain(Source(h).ReadSeedAsync(Loop, 1_000, CancellationToken.None));
        var seed = seeds.Should().ContainSingle().Subject;
        (seed.Parameter, seed.TsMs, seed.NumericValue).Should().Be(("SP", 500L, (double?)42.0));
        h.Sqls.Should().OnlyContain(s => s.Contains("LIMIT 10"));
    }

    [Fact]
    public async Task ReadAsync_converts_ns_precision_to_ms()
    {
        var h = new FakeHandler();
        h.Reply = sql => sql.Contains(PvDev)
            ? Rows(PvDev, new[] { 1_756_600_000_000_000_000L }, new[] { 4.5 }, new string?[] { "GOOD" })
            : Empty;
        var pts = await Drain(Source(h, "ns").ReadAsync(Loop, 1_756_599_000_000, 1_756_601_000_000, CancellationToken.None));

        pts.Should().ContainSingle();
        pts[0].TsMs.Should().Be(1_756_600_000_000);
        pts[0].NumericValue.Should().Be(4.5);
        pts[0].Quality.Should().Be("GOOD");
        h.Sqls[0].Should().Contain("1756599000000000000").And.Contain("1756601000000000000");
        OtIotDbLayout.ToEpochMs(1_756_600_000_000_000_000L, "ns").Should().Be(1_756_600_000_000);
    }

    [Fact]
    public async Task ReadAsync_merges_parameters_in_ascending_time()
    {
        var h = new FakeHandler();
        h.Reply = sql =>
            sql.Contains(PvDev) ? Rows(PvDev, new long[] { 1000, 3000 }, new[] { 1.0, 3.0 })
            : sql.Contains(SpDev) ? Rows(SpDev, new long[] { 2000, 4000 }, new[] { 20.0, 40.0 })
            : Empty;
        var pts = await Drain(Source(h).ReadAsync(Loop, 0, 10_000, CancellationToken.None));

        pts.Select(p => p.TsMs).Should().Equal(1000, 2000, 3000, 4000);
        pts.Select(p => p.Parameter).Should().Equal("PV", "SP", "PV", "SP");
    }

    [Fact]
    public void Validation_trims_the_stored_iotdb_settings()
    {
        var cfg = new IotDbHistoryConfig { RestUrl = " http://h:1 ", PathTemplate = "  " + Template + "	", ValueMeasurement = " value " };
        DataSourceValidation.ValidateCreate(new CreateDataSourceRequest
        {
            SourceType = "IOTDB", ProfileType = "IOTDB_LOOP_HISTORY", Name = "OT historian",
            ConnectionUrl = "http://h:1", Username = "reader", Password = "x",
            ProfileConfig = new ProfileConfig { IotdbHistory = cfg },
        }).Should().BeNull();
        cfg.PathTemplate.Should().Be(Template);
        cfg.RestUrl.Should().Be("http://h:1");
        cfg.ValueMeasurement.Should().Be("value");
    }

    [Fact]
    public void Layout_builds_series_from_registry_fields()
    {
        var layout = new OtIotDbLayout(Template, "ms");
        layout.SeriesFor(Loop, "PV").Should().Be(PvDev);
        layout.SeriesFor(Loop with { LoopId = "FIC-101" }, "SP").Should().Be("root.ot.marun.hdpe.u1.`FIC-101`.SP");
        OtIotDbLayout.ToEpochMs(1_700_000_000_123_456L, "us").Should().Be(1_700_000_000_123);
        OtIotDbLayout.ToEpochMs(1_700_000_000_123L, "ms").Should().Be(1_700_000_000_123);
        var missing = () => layout.SeriesFor(Loop with { Area = null }, "PV");
        missing.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Validation_accepts_IOTDB_and_requires_rest_url_and_path_template()
    {
        static CreateDataSourceRequest Req(IotDbHistoryConfig? cfg) => new()
        {
            SourceType = "IOTDB", ProfileType = "IOTDB_LOOP_HISTORY", Name = "OT historian",
            ConnectionUrl = "http://ot-iotdb:18080", Username = "reader", Password = "x",
            ProfileConfig = new ProfileConfig { IotdbHistory = cfg },
        };
        var ok = new IotDbHistoryConfig { RestUrl = "http://ot-iotdb:18080", PathTemplate = Template };
        DataSourceValidation.ValidateCreate(Req(ok)).Should().BeNull();
        DataSourceValidation.ValidateCreate(Req(null))!.Value.Field.Should().Be("profileConfig");
        DataSourceValidation.ValidateCreate(Req(new IotDbHistoryConfig { PathTemplate = Template }))!.Value.Field
            .Should().Be("iotdb_history.rest_url");
        DataSourceValidation.ValidateCreate(Req(new IotDbHistoryConfig { RestUrl = "http://h:1" }))!.Value.Field
            .Should().Be("iotdb_history.path_template");
        DataSourceValidation.ValidateCreate(Req(new IotDbHistoryConfig
            { RestUrl = "http://h:1", PathTemplate = Template, TimestampPrecision = "s" }))!.Value.Field
            .Should().Be("iotdb_history.timestamp_precision");
        ProfileRegistry.Exists("IOTDB_LOOP_HISTORY").Should().BeTrue();
    }

    [Fact]
    public async Task CountPerHour_counts_PV_only_and_client_sends_basic_auth()
    {
        // CHG-236 controller ruling (corrects the Task 1.2 minimum rule): PV is the periodic signal; SP, OP and MODE are
        // held values the OT side may store only on change, so they never limit the count.
        var h = new FakeHandler();
        h.Reply = sql =>
        {
            var c = sql.Contains(".PV") ? 700 : sql.Contains(".SP") ? 3 : 720;
            return $"{{\"expressions\":[\"count(x.value)\"],\"timestamps\":[3600000,7200000],\"values\":[[{c},{c}]]}}";
        };
        var counts = await Source(h).CountPerHourAsync(Loop, 3_600_000, 10_800_000, CancellationToken.None);
        counts.Should().Equal(new HourCount(3_600_000, 700), new HourCount(7_200_000, 700));
        h.Sqls.Should().ContainSingle().Which.Should().Contain(".PV");
        h.Sqls.Should().OnlyContain(s => s.Contains("GROUP BY ([3600000, 10800000), 1h)"));
        h.Paths.Should().OnlyContain(p => p == "/rest/v2/query");
        h.Auth.Should().Be("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("reader:secret")));
    }

    [Fact]
    public void Layout_substitutes_in_one_pass_so_a_loop_id_holding_a_token_is_not_re_expanded()
    {
        var layout = new OtIotDbLayout(Template, "ms");
        var path = layout.SeriesFor(Loop with { LoopId = "{param}" }, "PV");
        path.Should().Be("root.ot.marun.hdpe.u1.`{param}`.PV");
    }

    [Theory]
    [InlineData("ot.{site}.{loop}.{param}")]                       // not root.
    [InlineData("root.{site}.{loop}.{param} WHERE 1=1")]           // space / keywords
    [InlineData("root.{site}.{loop};DELETE.{param}")]              // statement break
    [InlineData("root.{site}.{bogus}.{loop}.{param}")]             // unknown placeholder
    [InlineData("root.`x`.{loop}.{param}")]                        // back-quote
    [InlineData("root.{site}.{unit}")]                             // no {loop}/{param}
    public void Template_with_unsafe_shape_is_rejected_at_save_and_read_time(string template)
    {
        OtIotDbLayout.ValidateTemplate(template).Should().NotBeNull();
        var ctor = () => new OtIotDbLayout(template, "ms");
        ctor.Should().Throw<ArgumentException>();
        var cfg = new IotDbHistoryConfig { RestUrl = "http://h:1", PathTemplate = template };
        DataSourceValidation.ValidateCreate(new CreateDataSourceRequest
        {
            SourceType = "IOTDB", ProfileType = "IOTDB_LOOP_HISTORY", Name = "n", Username = "u", Password = "p",
            ProfileConfig = new ProfileConfig { IotdbHistory = cfg },
        })!.Value.Field.Should().Be("iotdb_history.path_template");
    }

    [Theory]
    [InlineData("value) FROM root.x; DELETE", true)]
    [InlineData("*", true)]
    [InlineData("va lue", true)]
    [InlineData("value", false)]
    public void Measurement_names_must_be_plain_identifiers(string name, bool bad)
    {
        var req = new CreateDataSourceRequest
        {
            SourceType = "IOTDB", ProfileType = "IOTDB_LOOP_HISTORY", Name = "n", Username = "u", Password = "p",
            ProfileConfig = new ProfileConfig
            {
                IotdbHistory = new IotDbHistoryConfig { RestUrl = "http://h:1", PathTemplate = Template, ValueMeasurement = name },
            },
        };
        (DataSourceValidation.ValidateCreate(req) is not null).Should().Be(bad);
        req.ProfileConfig!.IotdbHistory!.ValueMeasurement = "value";
        req.ProfileConfig.IotdbHistory.QualityMeasurement = name;
        (DataSourceValidation.ValidateCreate(req) is not null).Should().Be(bad);

        var layout = new OtIotDbLayout(Template, "ms");
        var client = new IotDbRestQueryClient(new HttpClient(new FakeHandler()), Endpoint);
        var asValue = () => new OtHistorySource(client, layout, name, "quality");
        var asQuality = () => new OtHistorySource(client, layout, "value", name);
        if (bad) { asValue.Should().Throw<ArgumentException>(); asQuality.Should().Throw<ArgumentException>(); }
        else { asValue.Should().NotThrow(); }
    }

    [Fact]
    public async Task Absent_quality_is_null_and_a_missing_series_is_empty()
    {
        var h = new FakeHandler();
        h.Reply = sql => sql.Contains(PvDev)
            ? Rows(PvDev, new long[] { 1000 }, new[] { 1.0 })
            : "{\"code\":300,\"message\":\"Path [" + SpDev + "] does not exist\"}";
        var layout = new OtIotDbLayout(Template, "ms");
        var src = new OtHistorySource(new IotDbRestQueryClient(new HttpClient(h), Endpoint), layout, "value", "");
        var pts = await Drain(src.ReadAsync(Loop, 0, 10_000, CancellationToken.None));
        pts.Should().ContainSingle().Which.Quality.Should().BeNull();
    }

    [Fact]
    public void Update_of_an_IOTDB_source_validates_on_the_merged_state_and_keeps_iotdb_history()
    {
        // PUT sends a sparse request; the stored row supplies the rest. No broker URL, no topics: still valid.
        var stored = new ProfileConfig
        {
            IotdbHistory = new IotDbHistoryConfig { RestUrl = "http://ot:18080", PathTemplate = Template },
        };
        DataSourceValidation.ValidateMerged("OT historian", "reader", "http://ot:18080", 30, false,
            "IOTDB_LOOP_HISTORY", ProfileConfig.FromJson(stored.ToJson())).Should().BeNull();
        var bad = new ProfileConfig { IotdbHistory = new IotDbHistoryConfig { RestUrl = "http://ot:18080", PathTemplate = "x" } };
        DataSourceValidation.ValidateMerged("OT historian", "reader", "http://ot:18080", 30, false,
            "IOTDB_LOOP_HISTORY", bad)!.Value.Field.Should().Be("iotdb_history.path_template");

        // iotdb_history survives the JSON column round trip; the DTO exposes only HasPassword.
        var json = new ProfileConfig { IotdbHistory = new IotDbHistoryConfig { RestUrl = "http://ot2:18080", PathTemplate = Template, PageRows = 500 } }.ToJson();
        var row = new DataSourceRow
        {
            SourceType = "IOTDB", ProfileType = "IOTDB_LOOP_HISTORY", Name = "n", ConnectionUrl = "http://ot2:18080",
            Username = "reader", PasswordEncrypted = "cipher", ProfileConfig = json,
        };
        var dto = DataSourceDto.From(row);
        dto.HasPassword.Should().BeTrue();
        dto.ProfileConfig.IotdbHistory!.RestUrl.Should().Be("http://ot2:18080");
        dto.ProfileConfig.IotdbHistory.PageRows.Should().Be(500);
    }

    [Fact]
    public async Task FirstLast_gives_the_earliest_and_latest_time_of_PV_SP_OP_in_ms() // CHG-228 Task 1.5 preview
    {
        var h = new FakeHandler();
        h.Reply = sql =>
        {
            var asc = sql.EndsWith("ASC LIMIT 1", StringComparison.Ordinal);
            if (sql.Contains(PvDev + " ")) return Rows(PvDev, new[] { asc ? 2_000_000_000L : 9_000_000_000L }, new[] { 1.0 });
            if (sql.Contains(SpDev + " ")) return Rows(SpDev, new[] { asc ? 1_000_000_000L : 5_000_000_000L }, new[] { 1.0 });
            return "{\"code\":508,\"message\":\"Path does not exist\"}"; // OP never written
        };

        var range = await Source(h, "ns").FirstLastAsync(Loop, 1_000, 10_000, default);

        range.Should().Be(new OtDataRange(1_000, 9_000));
        h.Sqls.Should().Contain($"SELECT value FROM {PvDev} WHERE time >= 1000000000 AND time < 10000000000 ORDER BY time ASC LIMIT 1");
        h.Sqls.Should().Contain($"SELECT value FROM {PvDev} WHERE time >= 1000000000 AND time < 10000000000 ORDER BY time DESC LIMIT 1");
    }

    [Fact]
    public async Task FirstLast_is_empty_when_the_range_holds_nothing()
    {
        (await Source(new FakeHandler()).FirstLastAsync(Loop, 1_000, 10_000, default)).Should().Be(new OtDataRange(null, null));
    }
}
