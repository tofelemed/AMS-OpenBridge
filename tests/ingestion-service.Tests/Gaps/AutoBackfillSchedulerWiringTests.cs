using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Traverse.Tests.IngestionService.Backfill;
using Xunit;

namespace Traverse.Tests.IngestionService.Gaps;

/// <summary>CHG-236 Task 5.2: the real DI (nothing connects: NpgsqlDataSource.Create opens no connection), the Gaps:*
/// settings and the notifier (a warning log line and ingestion_gap_notifications_total{reason}: notification-service has
/// no inbound path at the plant, see the task report).</summary>
public class AutoBackfillSchedulerWiringTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        settings["Kafka:BootstrapServers"] = "";
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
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
        services.AddDataGapAutomation();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    [Fact]
    public void Defaults_switch_the_automatic_backfill_off_and_the_scheduler_is_hosted()
    {
        using var sp = Build(new());

        sp.GetRequiredService<AutoBackfillOptions>().Should().Be(new AutoBackfillOptions(
            AutoEnabled: false, CheckEveryMinutes: 15, AutoMaxAgeHours: 72, BackfillOpenGaps: false, OtSourceId: null,
            StartShare: 0.95, MaxAutoAttempts: 3, SourceWideSampleLoops: 10));
        sp.GetServices<IHostedService>().OfType<AutoBackfillScheduler>().Should().ContainSingle();
        sp.GetRequiredService<IGapNotifier>().Should().BeOfType<LogGapNotifier>();
        sp.GetRequiredService<IOtSourceCatalog>().Should().BeOfType<RepositoryOtSourceCatalog>();
        sp.GetRequiredService<GapDetectorFactory>().Should().NotBeNull("Task 5.1's wiring comes with it");
    }

    [Fact]
    public void Settings_override_the_defaults_and_out_of_range_values_fall_back()
    {
        var ot = Guid.NewGuid();
        using (var sp = Build(new()
               {
                   ["Gaps:AutoEnabled"] = "true", ["Gaps:CheckEveryMinutes"] = "5", ["Gaps:AutoMaxAgeHours"] = "48",
                   ["Gaps:BackfillOpenGaps"] = "TRUE", ["Gaps:OtSourceId"] = ot.ToString(), ["Gaps:AutoStartShare"] = "0.9",
                   ["Gaps:MaxAutoAttempts"] = "5", ["Gaps:SourceWideSampleLoops"] = "20",
               }))
            sp.GetRequiredService<AutoBackfillOptions>().Should().Be(new AutoBackfillOptions(true, 5, 48, true, ot, 0.9, 5, 20));

        using (var sp = Build(new()
               {
                   ["Gaps:AutoEnabled"] = "yes", ["Gaps:CheckEveryMinutes"] = "0", ["Gaps:AutoMaxAgeHours"] = "-1",
                   ["Gaps:OtSourceId"] = "not-a-guid", ["Gaps:AutoStartShare"] = "1.5", ["Gaps:MaxAutoAttempts"] = "0",
                   ["Gaps:SourceWideSampleLoops"] = "-3",
               }))
            sp.GetRequiredService<AutoBackfillOptions>().Should().Be(new AutoBackfillOptions());
    }

    [Fact]
    public async Task The_notifier_counts_by_reason_and_logs_one_warning_per_gap()
    {
        var loggers = new CapturingLoggerFactory();
        var notifier = new LogGapNotifier(loggers.CreateLogger<LogGapNotifier>());
        var before = LogGapNotifier.Count(GapNotices.NotOnOt);
        var gap = new DataGap
        {
            GapId = Guid.NewGuid(), DataSourceId = GapRig.Source, LoopId = "FIC101", StartMs = 1_764_230_400_000,
            EndMs = 1_764_234_000_000, State = GapStates.NotOnOt, Reason = GapReasons.NotOnOt,
        };

        await notifier.NotifyAsync(gap, GapNotices.NotOnOt, default);

        LogGapNotifier.Count(GapNotices.NotOnOt).Should().Be(before + 1);
        loggers.At(LogLevel.Warning, "FIC101").Should().ContainSingle().Which.Should()
            .Contain(GapNotices.NotOnOt).And.Contain(gap.GapId.ToString()).And.Contain("2025-11-27T08:00:00");
    }
}
