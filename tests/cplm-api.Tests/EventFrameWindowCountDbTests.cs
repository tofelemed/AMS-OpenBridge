// CHG-456 - the window count of an episode through the live service and a real table, on a throwaway PLAIN database built from the
// fresh-install script: the service adds counted_until itself at start-up (a live plant runs no script for it), an episode stored
// before the column counts on, and the statements of an older cplm-api still work beside it.
using System.Reflection;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Infrastructure;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class WindowCountCplmDb : PlainCplmDb
{
    public WindowCountCplmDb() : base("cplm_window_count_test") { }
}

[Trait("Category", "Integration")]
public sealed class EventFrameWindowCountDbTests : IClassFixture<WindowCountCplmDb>
{
    private readonly WindowCountCplmDb _fx;
    private readonly CplmOptions _options = new();
    private readonly CplmEventFrameService _service;
    private static readonly DateTime T0 = new(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
    private long _offset;

    public EventFrameWindowCountDbTests(WindowCountCplmDb fx)
    {
        _fx = fx;
        _service = new CplmEventFrameService(NullLogger<CplmEventFrameService>.Instance, ConsumerRig.Kafka, Options.Create(_options),
            new ConsumerHeartbeat(), ConsumerRig.Guard(new ConsumerHeartbeat()), new ConfigurationBuilder().Build(), new EpisodeWriteGate(), fx.Db);
    }

    private static long Ms(double hours) => new DateTimeOffset(T0.AddHours(hours)).ToUnixTimeMilliseconds();

    /// <summary>One 12 h result every 15 minutes for the hours (from, to], as the engine publishes them.</summary>
    private async Task Results(string loop, string diagnosis, double from, double to)
    {
        for (var h = from + 0.25; h <= to; h += 0.25)
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["loop_id"] = loop, ["window_kind"] = "12h", ["diagnosis"] = diagnosis, ["confidence"] = 0.8, ["severity"] = "HIGH",
                ["windowStartMs"] = Ms(h - 12), ["windowEndMs"] = Ms(h), ["qualified_support_ms"] = 12L * 3600 * 1000,
                ["recovery_support_s"] = 3600, ["result_revision"] = 1, ["purpose"] = "LIVE", ["calculation_source"] = "flink",
            });
            await _service.HandleAsync(ConsumerRig.Record(_options.GateResultsTopic, 0, _offset++, json), CancellationToken.None);
        }
    }

    private async Task<(int Count, DateTime? CountedUntil, DateTime? SupportUntil)> Frame(string loop)
    {
        await using var conn = await _fx.Db.OpenConnectionAsync();
        return await conn.QuerySingleAsync<(int, DateTime?, DateTime?)>(
            "SELECT window_count, counted_until, support_until FROM analytics.cplm_event_frames WHERE loop_id = @loop", new { loop });
    }

    [Fact]
    public async Task The_service_adds_the_column_and_counts_disjoint_windows_across_its_own_reads_and_writes()
    {
        await using (var conn = await _fx.Db.OpenConnectionAsync())
        {
            (await conn.ExecuteScalarAsync<int>("""
                SELECT count(*)::int FROM information_schema.columns
                WHERE table_schema = 'analytics' AND table_name = 'cplm_event_frames' AND column_name = 'counted_until'
                """)).Should().Be(1, "the fresh install has it");
            // a plant database of before, with an episode that has been open since long
            await conn.ExecuteAsync("ALTER TABLE analytics.cplm_event_frames DROP COLUMN counted_until");
            await conn.ExecuteAsync("""
                INSERT INTO analytics.cplm_event_frames (loop_id, window_kind, family, opened_at, peak_diagnosis, peak_confidence, window_count, support_until)
                VALUES ('WC_OLD', '12h', 'OSCILLATION', @opened, 'SUSPECTED_OSCILLATION', 0.8, 1, @until)
                """, new { opened = T0.AddDays(-3), until = T0 });
        }
        await EnsureSchema();
        await EnsureSchema();

        await Results("WC_NEW", "SUSPECTED_OSCILLATION", -0.25, 11.75);
        (await Frame("WC_NEW")).Should().Be((1, T0, T0.AddHours(11.75)));
        await Results("WC_NEW", "SUSPECTED_OSCILLATION", 11.75, 24.5);
        (await Frame("WC_NEW")).Should().Be((3, T0.AddHours(24), T0.AddHours(24.5)));

        await Results("WC_OLD", "SUSPECTED_OSCILLATION", 0, 0.25);
        (await Frame("WC_OLD")).Should().Be((1, T0, T0.AddHours(0.25)));
        await Results("WC_OLD", "SUSPECTED_OSCILLATION", 0.25, 12);
        (await Frame("WC_OLD")).Should().Be((2, T0.AddHours(12), T0.AddHours(12)));

        // after a rollback the older cplm-api moves support_until and leaves the column: the next count follows from it
        await using (var conn = await _fx.Db.OpenConnectionAsync())
            await conn.ExecuteAsync("UPDATE analytics.cplm_event_frames SET support_until = @u WHERE loop_id = 'WC_OLD'", new { u = T0.AddHours(40) });
        await Results("WC_OLD", "SUSPECTED_OSCILLATION", 40, 40.25);
        (await Frame("WC_OLD")).Should().Be((3, T0.AddHours(40.25), T0.AddHours(40.25)));
    }

    /// <summary>The start-up DDL the consumer runs before it subscribes (once per process: the guard is reset for the second run).</summary>
    private async Task EnsureSchema()
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        typeof(CplmEventFrameService).GetField("_schemaEnsured", Private)!.SetValue(null, 0);
        await (Task)typeof(CplmEventFrameService).GetMethod("EnsureSchemaAsync", Private)!.Invoke(_service, new object[] { CancellationToken.None })!;
    }
}
