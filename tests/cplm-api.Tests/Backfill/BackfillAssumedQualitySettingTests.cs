// CHG-242 (v2.10.2, owner decision Q2): Cplm:Backfill:AssumedQualityMayReplace - default true; false restores ruling (b)
// (a recalculated result on assumed historian quality never replaces a stored one). Bound like every Cplm:Backfill setting
// (an unreadable value stops cplm-api with the setting's name), handed by the result consumer to its gate writer, and the
// per-run tally of kept rows the backfill monitor turns into the DONE note.
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillAssumedQualitySettingTests
{
    private const string Key = "Cplm:Backfill:AssumedQualityMayReplace";

    /// <summary>The options as Program.cs registers them: bound from the section, checked by the settings validator.</summary>
    private static BackfillRecalcOptions Resolve(string? value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(value is null
            ? new Dictionary<string, string?>() : new Dictionary<string, string?> { [Key] = value }).Build();
        var services = new ServiceCollection();
        services.Configure<BackfillRecalcOptions>(config.GetSection(BackfillRecalcOptions.SectionName));
        services.AddSingleton<IValidateOptions<BackfillRecalcOptions>, BackfillSettingsValidator>();
        using var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IOptions<BackfillRecalcOptions>>().Value;
    }

    [Theory]
    [InlineData(null, true)]       // not set: the owner's decision
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void Setting_binds_from_Cplm_Backfill_with_default_on(string? value, bool expected)
        => Resolve(value).AssumedQualityMayReplace.Should().Be(expected);

    [Fact]
    public void Unreadable_value_fails_naming_the_setting()
    {
        var act = () => Resolve("maybe");
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{Key}*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Result_consumer_hands_the_setting_to_its_gate_writer(bool on)
        => WriterOf(Options.Create(new BackfillRecalcOptions { AssumedQualityMayReplace = on })).AssumedQualityMayReplace.Should().Be(on);

    [Fact]
    public void Result_consumer_without_the_backfill_options_uses_the_default()
        => WriterOf(null).AssumedQualityMayReplace.Should().BeTrue();

    [Fact]
    public void Gate_writer_alone_keeps_ruling_b()
        => new BackfillGateWriter(NullLogger.Instance, new BackfillGateStats()).AssumedQualityMayReplace.Should().BeFalse(
            "only the setting turns the replacement on");

    private static BackfillGateWriter WriterOf(IOptions<BackfillRecalcOptions>? backfill)
    {
        using var db = NpgsqlDataSource.Create(ConsumerRig.UnreachableDb);
        using var consumer = new CplmResultConsumerService(NullLogger<CplmResultConsumerService>.Instance, ConsumerRig.Kafka,
            Options.Create(new CplmOptions()), Options.Create(new FeaturePartitionOptions()), new ConsumerHeartbeat(),
            ConsumerRig.Guard(new ConsumerHeartbeat()), new BackfillGateStats(), new GateResultsPositions(), db, backfillOptions: backfill);
        return (BackfillGateWriter)typeof(CplmResultConsumerService)
            .GetField("_backfill", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(consumer)!;
    }

    [Fact]
    public void Kept_rows_are_tallied_per_run_until_the_backfill_forgets_them()
    {
        var stats = new BackfillGateStats();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), other = Guid.NewGuid();
        stats.On(BackfillGateAction.KeptAssumedQuality, a);
        stats.On(BackfillGateAction.KeptAssumedQuality, a);
        stats.On(BackfillGateAction.KeptAssumedQuality, b);
        stats.On(BackfillGateAction.KeptAssumedQuality, other);
        stats.On(BackfillGateAction.KeptAssumedQuality, null);      // no run: the total only
        stats.On(BackfillGateAction.Replace, a);

        stats.KeptAssumedQualityOf(new[] { a, b }).Should().Be(3, "a backfill's parts are summed");
        stats.KeptAssumedQuality.Should().Be(5);

        stats.ForgetRuns(new[] { a, b });
        stats.KeptAssumedQualityOf(new[] { a, b }).Should().Be(0);
        stats.KeptAssumedQualityOf(new[] { other }).Should().Be(1, "another backfill's tally stays");
        stats.KeptAssumedQuality.Should().Be(5, "the /health total never goes down");
    }
}
