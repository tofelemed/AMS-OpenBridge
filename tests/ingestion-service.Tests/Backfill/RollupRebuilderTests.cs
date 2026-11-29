using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Traverse.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5b - the 1-minute rollup rebuild over a loaded range (fake HTTP, no network).</summary>
public class RollupRebuilderTests
{
    private const long Min = 60_000;
    private const long From = 1_764_230_400_000 + 17_000;   // 08:00:17 - not on a minute
    private const long To = 1_764_234_000_000 + 41_000;     // 09:00:41

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<string> Sqls = new();
        public readonly List<string> Paths = new();
        public readonly List<int?> RowLimits = new();
        public string Reply = "{\"code\":200,\"message\":\"success\"}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            Sqls.Add(body.GetProperty("sql").GetString()!);
            RowLimits.Add(body.TryGetProperty("row_limit", out var rl) ? rl.GetInt32() : null);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    private static RollupRebuilder Make(FakeHandler h, bool enabled) => new(
        new IotDbRestQueryClient(new HttpClient(h), new IotDbEndpoint("http://our-iotdb:8181", "u", "p")),
        "root.hdpev2.cpm", "root.hdpe.kpi", enabled);

    [Fact]
    public async Task Rebuild_sql_uses_explicit_range_and_1m_groups()
    {
        var h = new FakeHandler();
        await Make(h, true).RebuildAsync("FIC-101", From, To, CancellationToken.None);

        h.Paths.Should().Equal("/rest/v2/query");   // IoTDB 1.3.2 answers 301 to a SELECT ... INTO on /nonQuery
        h.RowLimits.Should().ContainSingle().Which.Should().BeInRange(9, 100);   // one count row per written column
        var sql = h.Sqls.Should().ContainSingle().Subject;
        var fromWhole = From - From % Min;
        var toWhole = To % Min == 0 ? To : To - To % Min + Min;
        sql.Should().Contain($"GROUP BY ([{fromWhole}, {toWhole}), 1m)");
        sql.Should().Contain("INTO root.hdpe.kpi.m1.FIC_101(pv_min, pv_max, op_min, op_max, pv_avg, op_avg, sp_avg, vp_avg)");
        sql.Should().Contain("FROM root.hdpev2.cpm.FIC_101");
        sql.Should().Contain("min_value(pv), max_value(pv), min_value(op), max_value(op), avg(pv), avg(op), avg(sp), avg(vp)");
        sql.Should().NotContain("ALIGN BY DEVICE");
    }

    [Fact]
    public async Task A_301_answer_is_a_failure_and_the_safe_wrapper_lets_the_run_continue()
    {
        var h = new FakeHandler { Reply = "{\"code\":301,\"message\":\"EXECUTE_STATEMENT_ERROR\"}" };
        var rebuilder = Make(h, true);
        var act = () => rebuilder.RebuildAsync("FIC101", From, To, CancellationToken.None);
        (await act.Should().ThrowAsync<IotDbException>()).Which.Message.Should().Contain("301");
        var failures = 0;
        await new SafeRollupRebuilder(rebuilder, NullLogger.Instance, () => failures++).RebuildAsync("FIC101", From, To, CancellationToken.None);
        failures.Should().Be(1);
    }

    [Fact]
    public async Task A_200_answer_with_the_written_counts_is_a_success()
    {
        var h = new FakeHandler { Reply = "{\"column_names\":[\"source column name\",\"target timeseries\",\"written\"],\"timestamps\":[],\"values\":[[\"a\"],[\"b\"],[60]]}" };
        var failures = 0;
        await new SafeRollupRebuilder(Make(h, true), NullLogger.Instance, () => failures++).RebuildAsync("FIC101", From, To, CancellationToken.None);
        failures.Should().Be(0);
        h.Sqls.Should().ContainSingle();
    }

    [Fact]
    public async Task Range_already_on_minutes_is_not_widened()
    {
        var h = new FakeHandler();
        var from = From - From % Min;
        await Make(h, true).RebuildAsync("FIC101", from, from + 5 * Min, CancellationToken.None);
        h.Sqls.Single().Should().Contain($"GROUP BY ([{from}, {from + 5 * Min}), 1m)");
    }

    [Fact]
    public async Task Rebuild_is_skipped_when_Rollup1m_is_false()
    {
        var h = new FakeHandler();
        await Make(h, false).RebuildAsync("FIC101", From, To, CancellationToken.None);
        h.Sqls.Should().BeEmpty();
    }

    [Fact]
    public async Task Rebuild_is_skipped_on_layout_v1_even_when_Rollup1m_is_true()
    {
        var h = new FakeHandler();
        var r = new RollupRebuilder(
            new IotDbRestQueryClient(new HttpClient(h), new IotDbEndpoint("http://our-iotdb:8181", "u", "p")),
            "root.hdpev2.cpm", "root.hdpe.kpi", true, "v1");
        await r.RebuildAsync("FIC101", From, To, CancellationToken.None);
        h.Sqls.Should().BeEmpty();
    }

    private sealed class CountingLog : ILogger
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f) =>
            Lines.Add(f(state, ex));
    }

    [Fact]
    public async Task The_skip_is_logged_once()
    {
        var log = new CountingLog();
        var r = new RollupRebuilder(
            new IotDbRestQueryClient(new HttpClient(new FakeHandler()), new IotDbEndpoint("http://x", "u", "p")),
            "root.hdpev2.cpm", "root.hdpe.kpi", true, "v1", log);
        for (var i = 0; i < 3; i++) await r.RebuildAsync("FIC101", From, To, CancellationToken.None);
        log.Lines.Should().ContainSingle().Which.Should().Contain("IotDbLayout=v1");
    }

    [Fact]
    public void Layout_is_read_from_config_and_defaults_to_v1()
    {
        RollupRebuilder.LayoutIn(new ConfigurationBuilder().Build()).Should().Be("v1");
        var v2 = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Backfill:IotDbLayout"] = " v2 " }).Build();
        RollupRebuilder.LayoutIn(v2).Should().Be("v2");
    }

    private sealed class ThrowingRebuilder : IRollupRebuilder
    {
        public Exception Error = new IotDbException("IoTDB HTTP 500: path root.hdpe.kpi.m1 does not exist");
        public Task RebuildAsync(string loopId, long fromMs, long toMs, CancellationToken ct) => throw Error;
    }

    [Fact]
    public async Task A_rebuild_failure_is_logged_counted_and_does_not_throw()
    {
        var log = new CountingLog();
        var failures = 0;
        var safe = new SafeRollupRebuilder(new ThrowingRebuilder(), log, () => failures++);
        await safe.RebuildAsync("FIC101", From, To, CancellationToken.None);
        failures.Should().Be(1);
        log.Lines.Should().ContainSingle().Which.Should().Contain("FIC101").And.Contain(From.ToString());
    }

    [Fact]
    public async Task Cancellation_still_propagates_through_the_safe_wrapper()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var safe = new SafeRollupRebuilder(new ThrowingRebuilder { Error = new OperationCanceledException(cts.Token) },
            NullLogger.Instance, () => { });
        var act = () => safe.RebuildAsync("FIC101", From, To, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Config_defaults_to_disabled_and_reads_the_keys()
    {
        var empty = new ConfigurationBuilder().Build();
        RollupRebuilder.EnabledIn(empty).Should().BeFalse();
        var on = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Backfill:Rollup1m"] = "true" }).Build();
        RollupRebuilder.EnabledIn(on).Should().BeTrue();
    }

    [Fact]
    public void A_kpi_database_that_is_not_a_path_is_refused()
    {
        var act = () => new RollupRebuilder(
            new IotDbRestQueryClient(new HttpClient(new FakeHandler()), new IotDbEndpoint("http://x", "u", "p")),
            "root.a.cpm", "root.x; drop", true);
        act.Should().Throw<ArgumentException>();
    }
}

/// <summary>CHG-228 Task 1.5b - the real DI: the runner gets the real rebuilder, the consumer is hosted, and a bad
/// Backfill:KpiDb fails only the rebuild (the host still builds).</summary>
public class BackfillRollupWiringTests
{
    private static ServiceProvider Build(string kpiDb)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "", ["IotDb:LoopRootPrefix"] = "root.hdpev2.cpm",
            ["Backfill:Rollup1m"] = "true", ["Backfill:IotDbLayout"] = "v2", ["Backfill:KpiDb"] = kpiDb,
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton(NpgsqlDataSource.Create("Host=nowhere;Database=none"));
        services.AddSingleton<DataSourceRepository>();
        services.AddSingleton(new CredentialCipher(new string('k', 32)));
        services.AddSingleton<IAuditEmitter>(new FakeAudit());
        services.AddSingleton(sp => new CplmRegistryClient(new HttpClient(), config));
        services.AddBackfillPublisher();
        services.AddBackfillRuns();
        services.AddBackfillRollupAndRunEvents();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    [Fact]
    public void Runner_gets_the_real_rebuilder_and_the_consumer_is_hosted()
    {
        using var sp = Build("root.hdpe.kpi");
        sp.GetRequiredService<IRollupRebuilder>().Should().NotBeOfType<NoOpRollupRebuilder>();
        sp.GetServices<IHostedService>().OfType<BackfillRunner>().Should().ContainSingle();
        sp.GetServices<IHostedService>().OfType<BackfillRunEventConsumer>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_bad_kpi_database_never_fails_the_host_or_the_run()
    {
        using var sp = Build("root.x; drop");
        var rebuilder = sp.GetRequiredService<IRollupRebuilder>();
        var act = () => rebuilder.RebuildAsync("FIC101", 0, 60_000, CancellationToken.None);
        await act.Should().NotThrowAsync();   // logged and counted by SafeRollupRebuilder
    }
}
