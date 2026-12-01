using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5 - starting, listing and cancelling runs: range rules (400), one run at a time (409),
/// the start rule per trigger and the run JSON contract.</summary>
public class BackfillRunnerStartTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();
    private readonly FakeAudit _audit = new();
    private readonly FakeRunClock _clock = new();

    public BackfillRunnerStartTests() => _registry.Loops.Add(Bf.Loop("FIC101"));

    private BackfillApi Api() => new(_store, _sources, _registry, new BackfillPreviewer(new FakeHistorian()), _clock,
        Bf.Options, _audit);

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode!.Value;
    private static object? Value(IResult r) => ((IValueHttpResult)r).Value;
    private static string Json(object? v) => JsonSerializer.Serialize(v, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private Task<IResult> StartAsync(DateTimeOffset from, DateTimeOffset to) =>
        Api().StartAsync(Bf.Request(from, to, "FIC101"), "alice", default);

    [Fact]
    public async Task Start_returns_202_with_the_backfill_id_and_queues_the_run()
    {
        var r = await StartAsync(Bf.From, Bf.From.AddHours(2));

        Status(r).Should().Be(202);
        var id = JsonDocument.Parse(Json(Value(r))).RootElement.GetProperty("backfillId").GetGuid();
        var row = _store.Rows.Single();
        row.BackfillId.Should().Be(id);
        row.State.Should().Be(BackfillStates.Queued);
        row.Trigger.Should().Be(BackfillTriggers.Manual);
        row.CreatedBy.Should().Be("alice");
        row.LoopIds.Should().Equal("FIC101");
        _audit.Events.Should().Contain("ingestion.backfill.started");
    }

    [Fact]
    public async Task Start_rejects_range_ending_less_than_10_min_ago()
    {
        Status(await StartAsync(Bf.Now.AddHours(-1), Bf.Now.AddMinutes(-9))).Should().Be(400);
        Status(await StartAsync(Bf.Now.AddHours(-1), Bf.Now.AddMinutes(-10))).Should().Be(202);
    }

    [Fact]
    public async Task Start_rejects_span_over_7_days()
    {
        var to = Bf.Now.AddHours(-1);
        Status(await StartAsync(to.AddDays(-7).AddMinutes(-1), to)).Should().Be(400);
        _store.Rows.Should().BeEmpty();
        Status(await StartAsync(to.AddDays(-7), to)).Should().Be(202);
    }

    [Fact]
    public async Task Start_rejects_from_older_than_90_days()
    {
        var from = Bf.Now.AddDays(-90).AddMinutes(-1);
        Status(await StartAsync(from, from.AddHours(1))).Should().Be(400);
        Status(await StartAsync(from.AddMinutes(1), from.AddHours(1))).Should().Be(202);
    }

    [Fact]
    public async Task Start_rejects_an_empty_or_reversed_range_and_no_loops()
    {
        Status(await StartAsync(Bf.From, Bf.From)).Should().Be(400);
        Status(await StartAsync(Bf.From.AddHours(1), Bf.From)).Should().Be(400);
        Status(await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(1)), "alice", default)).Should().Be(400);
        Status(await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "NOPE9"), "alice", default)).Should().Be(400);
        _store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Second_start_while_running_returns_409()
    {
        Status(await StartAsync(Bf.From, Bf.From.AddHours(1))).Should().Be(202);
        foreach (var state in new[] { BackfillStates.Queued, BackfillStates.Loading, BackfillStates.Verifying })
        {
            _store.Rows[0].State = state;
            var r = await StartAsync(Bf.From.AddHours(2), Bf.From.AddHours(3));
            Status(r).Should().Be(409);
            Json(Value(r)).Should().Contain("Another backfill is running");
        }
        _store.Rows.Should().HaveCount(1);

        _store.Rows[0].State = BackfillStates.Loaded; // loading is over: the next one may start
        Status(await StartAsync(Bf.From.AddHours(2), Bf.From.AddHours(3))).Should().Be(202);
    }

    [Theory]
    [InlineData(BackfillTriggers.Manual, 0, StartDecision.Start)]
    [InlineData(BackfillTriggers.Manual, 1, StartDecision.Conflict)]
    [InlineData(BackfillTriggers.Auto, 0, StartDecision.Start)]
    [InlineData(BackfillTriggers.Auto, 2, StartDecision.Queue)]
    [InlineData(BackfillTriggers.LateLive, 0, StartDecision.Start)]
    [InlineData(BackfillTriggers.LateLive, 3, StartDecision.Start)]
    public void Start_rule_manual_conflicts_auto_queues_late_live_is_never_blocked(string trigger, int active, StartDecision expected) =>
        BackfillStartRule.Decide(trigger, active).Should().Be(expected);

    [Fact]
    public void Start_rule_refuses_an_unknown_trigger() =>
        FluentActions.Invoking(() => BackfillStartRule.Decide("WHENEVER", 0)).Should().Throw<ArgumentException>();

    [Fact]
    public async Task Get_and_list_return_the_run_in_the_contract_shape()
    {
        var id = JsonDocument.Parse(Json(Value(await StartAsync(Bf.From, Bf.From.AddHours(2))))).RootElement
            .GetProperty("backfillId").GetGuid();

        var one = JsonDocument.Parse(Json(Value(await Api().GetAsync(id, default)))).RootElement;
        BackfillPreviewTests.Keys(one).Should().Equal("backfillId", "state", "trigger", "fromUtc", "toUtc", "loopIds",
            "readCount", "publishedCount", "skippedCount", "resultsUpdated", "daysUpdated", "error", "createdBy",
            "createdAt", "finishedAt", "mode", "dataSourceId", "gapIds", "loopsTotal", "loopsDone");   // v2.10.2: additive, last
        one.GetProperty("state").GetString().Should().Be("QUEUED");
        one.GetProperty("loopsTotal").GetInt32().Should().Be(1);   // CHG-252
        one.GetProperty("loopsDone").GetInt32().Should().Be(0);
        one.GetProperty("fromUtc").GetString().Should().Be("2026-11-27T08:00:00.000Z");
        one.GetProperty("toUtc").GetString().Should().Be("2026-11-27T10:00:00.000Z");
        one.GetProperty("resultsUpdated").ValueKind.Should().Be(JsonValueKind.Null);
        one.GetProperty("daysUpdated").ValueKind.Should().Be(JsonValueKind.Null);
        one.GetProperty("finishedAt").ValueKind.Should().Be(JsonValueKind.Null);

        var list = JsonDocument.Parse(Json(Value(await Api().ListAsync(default)))).RootElement;
        list.GetArrayLength().Should().Be(1);
        list[0].GetProperty("backfillId").GetGuid().Should().Be(id);
        Status(await Api().GetAsync(Guid.NewGuid(), default)).Should().Be(404);
    }

    [Fact]
    public async Task Cancel_of_an_active_run_cancels_it_and_an_ended_run_cannot_be_cancelled()
    {
        await StartAsync(Bf.From, Bf.From.AddHours(1));
        var id = _store.Rows[0].BackfillId;

        var r = await Api().CancelAsync(id, "alice", default);
        Status(r).Should().Be(200);
        _store.Rows[0].State.Should().Be(BackfillStates.Cancelled);
        _store.Rows[0].FinishedAt.Should().NotBeNull();
        _audit.Events.Should().Contain("ingestion.backfill.cancelled");

        Status(await Api().CancelAsync(id, "alice", default)).Should().Be(400);
        Status(await Api().CancelAsync(Guid.NewGuid(), "alice", default)).Should().Be(404);
    }

    [Fact]
    public async Task Start_stores_the_loops_in_registry_spelling_once_each_in_a_stable_order()
    {
        _registry.Loops.Add(Bf.Loop("AIC7"));
        await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), " fic101", "aic7", "FIC101 ", "nope9"), "alice", default);

        _store.Rows.Single().LoopIds.Should().Equal("AIC7", "FIC101", "nope9");
    }

    [Fact]
    public async Task A_start_typed_in_another_spelling_still_resumes_the_failed_run()
    {
        await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(2), "fic101"), "alice", default);
        var failed = _store.Rows[0];
        failed.State = BackfillStates.Failed;
        failed.Cursor = $"{{\"FIC101\":{Bf.FromMs}}}";

        await Api().StartAsync(Bf.Request(Bf.From, Bf.From.AddHours(2), "FIC101"), "alice", default);

        _store.Rows[1].Cursor.Should().Be(failed.Cursor);
    }
}

/// <summary>CHG-228 Task 1.5 - the real DI: everything resolves, and with Kafka unset the host still starts (the
/// publisher is resolved per run). Nothing connects: NpgsqlDataSource.Create opens no connection.</summary>
public class BackfillRunnerWiringTests
{
    [Fact]
    public void Wiring_resolves_without_building_the_publisher()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "", ["IotDb:LoopRootPrefix"] = "root.hdpev2.cpm",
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

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        sp.GetRequiredService<BackfillApi>().Should().NotBeNull();
        sp.GetServices<IHostedService>().OfType<BackfillRunner>().Should().ContainSingle();
        sp.GetRequiredService<IRollupRebuilder>().Should().BeOfType<NoOpRollupRebuilder>();
        FluentActions.Invoking(() => sp.GetRequiredService<IBackfillPublisher>())
            .Should().Throw<InvalidOperationException>().WithMessage("*Kafka:BootstrapServers*");
    }
}
