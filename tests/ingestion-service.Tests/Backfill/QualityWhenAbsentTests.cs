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

/// <summary>
/// CHG-228 final review C1 (controller ruling a): an OT IoTDB source without a quality series (the plant layout) gives its
/// backfilled samples iotdb_history.quality_when_absent, GOOD by default or UNKNOWN, through the decode path live uses, so
/// the tuple, the historian and Flink all see it. Late MQTT messages keep their own quality. Fake HTTP only.
/// </summary>
public class QualityWhenAbsentTests
{
    private const string PlantTemplate = "root.traverse.ua.cpa.**.{loop}";
    private const string Dev = "root.traverse.ua.cpa.U100_PowderProduction.FIC10401";
    private const long T0 = 1_795_845_600_000;   // 28 Nov 2026 06:00 UTC, on the 5 s grid
    private static readonly RegistryLoop Loop = new("FIC10401", "uuid-FIC10401", "marun", "hdpe", "u1", "FLOW", true);

    /// <summary>The plant OT IoTDB: PV, SP, OP and MODE as DOUBLE measurements of the loop's device, no quality.</summary>
    private sealed class PlantOt : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!;
            var json = sql.StartsWith("SHOW DEVICES", StringComparison.Ordinal)
                ? "{\"column_names\":[\"Device\"],\"values\":[[\"" + Dev + "\"]]}"
                : sql.Contains("ORDER BY time ASC", StringComparison.Ordinal)
                    ? "{\"expressions\":[\"" + Dev + ".PV\",\"" + Dev + ".SP\",\"" + Dev + ".OP\",\"" + Dev + ".MODE\"]," +
                      $"\"timestamps\":[{T0 + 1000},{T0 + 6000},{T0 + 11000}]," +
                      "\"values\":[[40.5,41.0,41.25],[50.0,null,null],[30.25,31.0,null],[1.0,null,null]]}"
                    : "{\"timestamps\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static IotDbHistoryConfig Plant(string? qualityWhenAbsent = null) => new()
    {
        RestUrl = "http://ot-iotdb:18080", PathTemplate = PlantTemplate, ValueMeasurement = "", QualityMeasurement = "",
        QualityWhenAbsent = qualityWhenAbsent,
    };

    private static LoopIngestSettings Live(string protocol = "STRING_ENUM") =>
        new LoopIngestConfig { ModeValueMap = new() { ["1"] = "AUT" }, QualityProtocol = protocol }.Resolve();

    /// <summary>The production assembly of the source (BackfillSourceFactory.Assemble), then seeds, reads and the join.</summary>
    private static async Task<(BackfillSource Source, List<LoopTuple> Tuples)> BackfillAsync(IotDbHistoryConfig h,
        LoopIngestSettings live)
    {
        var client = new IotDbRestQueryClient(new HttpClient(new PlantOt()), new IotDbEndpoint("http://ot-iotdb:18080", "reader", "x"));
        var source = BackfillSourceFactory.Assemble(Bf.SourceId, h, client, live, new OtDeviceDirectory(), "plant-ot");
        var points = new List<OtParameterPoint>();
        await foreach (var p in source.History.ReadSeedAsync(Loop, T0, default)) points.Add(p);
        await foreach (var p in source.History.ReadAsync(Loop, T0, T0 + 20_000, default)) points.Add(p);
        return (source, BackfillJoiner.Join(Loop, "", points, T0, T0 + 15_000, source.Settings, "bf-1").ToList());
    }

    [Theory]
    [InlineData("STRING_ENUM")]
    [InlineData("OPC_UA")]   // the assumed token is STRING_ENUM's, whatever protocol the live source declares
    public async Task Plant_layout_without_a_quality_series_gives_GOOD_tuples_by_default(string liveProtocol)
    {
        var live = Live(liveProtocol);

        var (source, tuples) = await BackfillAsync(Plant(), live);

        tuples.Should().HaveCount(3).And.OnlyContain(t => t.Quality == "GOOD");
        tuples.Should().OnlyContain(t => new[] { "pv", "sp", "op", "mode" }.All(r => t.Roles![r].Quality == "GOOD"));
        JsonDocument.Parse(tuples[0].ToJson()).RootElement.GetProperty("quality").GetString()
            .Should().Be("GOOD", "the historian stores the tuple's quality and Flink reads it");
        source.Settings.BindingRevision.Should().Be(live.BindingRevision, "the tag-to-role binding is the live one");
    }

    [Fact]
    public async Task Configured_UNKNOWN_gives_UNKNOWN_tuples()
    {
        var (_, tuples) = await BackfillAsync(Plant(" unknown "), Live());

        tuples.Should().HaveCount(3).And.OnlyContain(t => t.Quality == "UNKNOWN");
        tuples[0].Roles!["pv"].QualityNative.Should().BeEmpty("no token, exactly as a live message without quality");
    }

    [Fact]
    public void A_source_that_stores_quality_keeps_its_own_column()
    {
        var h = new IotDbHistoryConfig
        {
            RestUrl = "http://ot-iotdb:18080", PathTemplate = Bf.Template, QualityMeasurement = "quality", QualityWhenAbsent = "GOOD",
        };
        var client = new IotDbRestQueryClient(new HttpClient(new PlantOt()), new IotDbEndpoint("http://ot-iotdb:18080", "r", "x"));

        var source = BackfillSourceFactory.Assemble(Bf.SourceId, h, client, Live("OPC_UA"), new OtDeviceDirectory(), "s");

        source.Settings.QualityProtocol.Should().Be(QualityProtocol.OPC_UA, "nothing is assumed: the live protocol decodes it");
    }

    [Theory]
    [InlineData(null, "GOOD")]
    [InlineData("", "GOOD")]
    [InlineData(" unknown ", "UNKNOWN")]
    [InlineData("Good", "GOOD")]
    public void Validation_stores_the_setting_of_a_source_without_a_quality_series(string? given, string stored)
    {
        var request = Create(Plant(given));

        DataSourceValidation.ValidateCreate(request).Should().BeNull();
        request.ProfileConfig!.IotdbHistory!.QualityWhenAbsent.Should().Be(stored);
    }

    [Fact]
    public void Validation_refuses_other_values_and_drops_the_setting_when_the_source_stores_quality()
    {
        DataSourceValidation.ValidateCreate(Create(Plant("BAD")))
            .Should().Be(("quality_when_absent must be GOOD or UNKNOWN", "iotdb_history.quality_when_absent"));

        var series = Create(new IotDbHistoryConfig
        {
            RestUrl = "http://ot-iotdb:18080", PathTemplate = Bf.Template, QualityMeasurement = "quality", QualityWhenAbsent = "UNKNOWN",
        });
        DataSourceValidation.ValidateCreate(series).Should().BeNull();
        series.ProfileConfig!.IotdbHistory!.QualityWhenAbsent.Should().BeNull("the source stores its own quality");
    }

    [Fact]
    public void An_update_without_the_setting_keeps_the_stored_one()
    {
        var update = Plant();
        update.KeepQualityWhenAbsent(Plant("UNKNOWN"));
        update.QualityWhenAbsent.Should().Be("UNKNOWN");

        var changed = Plant("GOOD");
        changed.KeepQualityWhenAbsent(Plant("UNKNOWN"));
        changed.QualityWhenAbsent.Should().Be("GOOD");
    }

    [Fact]
    public async Task Late_routed_MQTT_messages_keep_their_own_quality_as_live()
    {
        var rig = new LateRig();
        rig.SeedRow(LateRig.T - LateRig.Min);
        var router = rig.Router();
        var points = LateRig.Burst(LateRig.T, LateRig.T + 2 * LateRig.Min)
            .Select(p => p.Parameter switch { "PV" => p with { Quality = "BAD" }, "OP" => p with { Quality = null }, _ => p })
            .ToList();
        LateRig.Offer(router, points);

        await rig.At(router, TimeSpan.Zero);
        await rig.At(router, TimeSpan.FromSeconds(60));

        rig.Publisher.Delivered.Should().NotBeEmpty().And.OnlyContain(t => t.Quality == "BAD");
        rig.Publisher.Delivered.Should().OnlyContain(t =>
            t.Roles!["pv"].Quality == "BAD" && t.Roles["op"].Quality == "UNKNOWN" && t.Roles["sp"].Quality == "GOOD");
    }

    private static CreateDataSourceRequest Create(IotDbHistoryConfig h) => new()
    {
        SourceType = "IOTDB", ProfileType = DataSourceValidation.IotDbProfile, Name = "plant OT", Username = "reader",
        Password = "x", ProfileConfig = new ProfileConfig { IotdbHistory = h },
    };
}
