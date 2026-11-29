using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Health;
using Xunit;

namespace Traverse.Tests.IngestionService.Health;

/// <summary>CHG-228 / CHG-236 Task 6.1e: the backfill, lateRouting and gaps parts of /health. In-process values come from
/// the live objects; the one database read is cached 15 s, timed out, and its failure leaves the other parts.</summary>
public class IngestionHealthReportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class FakeLive : IHealthLive
    {
        public ActiveRunInfo? Active = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "LOADING", "MANUAL",
            "2026-11-27T00:00:00.000Z", "2026-11-28T00:00:00.000Z", 3, 100, 90, 10, "2026-11-28T09:55:00.000Z");
        public bool Throw;
        public IReadOnlyList<Traverse.IngestionService.Backfill.Gaps.SourceWideStatus>? SourceWide;
        public ActiveRunInfo? ActiveRun() => Throw ? throw new InvalidOperationException("boom") : Active;
        public RetryCounters OtRetries() => new(4, 1);
        public LateRoutingLive Late() => new(true, 1, T0.AddMinutes(-5), 42, 20_000,
            new Dictionary<string, double> { ["routed"] = 40, ["too_old"] = 2, ["buffer_full"] = 0 });
        public GapsLive Gaps() => new(true, false, T0.AddMinutes(-3), null, T0.AddHours(-9), "3 gap row(s) recorded", SourceWide);
    }

    private sealed class FakeDb : IHealthDbReader
    {
        public int Reads;
        public Func<CancellationToken, Task<HealthDbRead>>? Behaviour;
        public Task<HealthDbRead> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Behaviour?.Invoke(ct) ?? Task.FromResult(new HealthDbRead(2,
                new LastRunInfo(Guid.Parse("22222222-2222-2222-2222-222222222222"), "FAILED", "Kafka is not reachable", T0.AddHours(-1)),
                new Dictionary<string, int> { ["OPEN"] = 5, ["WAITING"] = 2, ["NOT_ON_OT"] = 1 }));
        }
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = T0;
        public readonly FakeDb Db;
        public readonly IngestionHealthReport Report;

        public Rig(FakeLive? live = null, FakeDb? db = null, TimeSpan? timeout = null)
        {
            Db = db ?? new FakeDb();
            Report = new IngestionHealthReport(live ?? new FakeLive(), Db, () => Now, timeout ?? TimeSpan.FromSeconds(2));
        }

        public void Advance(TimeSpan d) => Now += d;
    }

    private static JsonElement Json(IngestionHealthParts parts) =>
        JsonSerializer.SerializeToElement(new { backfill = parts.Backfill, lateRouting = parts.LateRouting, gaps = parts.Gaps }, Web);

    [Fact]
    public async Task Builds_the_three_parts_with_the_agreed_fields()
    {
        var j = Json(await new Rig().Report.BuildAsync(default));

        var b = j.GetProperty("backfill");
        var run = b.GetProperty("activeRun");
        run.GetProperty("state").GetString().Should().Be("LOADING");
        run.GetProperty("trigger").GetString().Should().Be("MANUAL");
        run.GetProperty("loopCount").GetInt32().Should().Be(3);
        run.GetProperty("readCount").GetInt64().Should().Be(100);
        run.GetProperty("publishedCount").GetInt64().Should().Be(90);
        run.GetProperty("skippedCount").GetInt64().Should().Be(10);
        run.GetProperty("startedAt").GetString().Should().NotBeNull();
        b.GetProperty("queuedRuns").GetInt32().Should().Be(2);
        b.GetProperty("lastFinishedRun").GetProperty("state").GetString().Should().Be("FAILED");
        b.GetProperty("lastFinishedRun").GetProperty("error").GetString().Should().Be("Kafka is not reachable");
        b.GetProperty("otReaderRetries").GetProperty("retries").GetInt64().Should().Be(4);
        b.GetProperty("otReaderRetries").GetProperty("exhausted").GetInt64().Should().Be(1);
        b.TryGetProperty("error", out _).Should().BeFalse();

        var l = j.GetProperty("lateRouting");
        l.GetProperty("enabled").GetBoolean().Should().BeTrue();
        l.GetProperty("openRuns").GetInt32().Should().Be(1);
        l.GetProperty("oldestOpenedAt").GetString().Should().NotBeNull();
        l.GetProperty("bufferedSamples").GetInt64().Should().Be(42);
        l.GetProperty("outcomes").GetProperty("routed").GetDouble().Should().Be(40);
        l.GetProperty("maxBufferedPerLoop").GetInt32().Should().Be(20_000);

        var g = j.GetProperty("gaps");
        g.GetProperty("detectorEnabled").GetBoolean().Should().BeTrue();
        g.GetProperty("autoBackfillEnabled").GetBoolean().Should().BeFalse();
        g.GetProperty("byState").GetProperty("OPEN").GetInt32().Should().Be(5);
        g.GetProperty("byState").GetProperty("NOT_ON_OT").GetInt32().Should().Be(1);
        g.GetProperty("schedulerLastPassAt").GetString().Should().NotBeNull();
        g.GetProperty("reconcilerLastResult").GetString().Should().Be("3 gap row(s) recorded");
    }

    [Fact]
    public async Task No_active_run_is_null_and_a_never_finished_history_is_null()
    {
        var db = new FakeDb { Behaviour = _ => Task.FromResult(new HealthDbRead(0, null, new Dictionary<string, int>())) };
        var rig = new Rig(new FakeLive { Active = null }, db);

        var b = Json(await rig.Report.BuildAsync(default)).GetProperty("backfill");

        b.GetProperty("activeRun").ValueKind.Should().Be(JsonValueKind.Null);
        b.GetProperty("lastFinishedRun").ValueKind.Should().Be(JsonValueKind.Null);
        b.GetProperty("queuedRuns").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_failing_query_keeps_the_in_process_parts_and_says_why_without_leaking_the_message()
    {
        var db = new FakeDb { Behaviour = _ => throw new InvalidOperationException("Host=db;Password=hunter2") };

        var j = Json(await new Rig(db: db).Report.BuildAsync(default));

        j.GetProperty("backfill").GetProperty("activeRun").GetProperty("state").GetString().Should().Be("LOADING");
        j.GetProperty("backfill").GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        j.GetProperty("backfill").TryGetProperty("queuedRuns", out _).Should().BeFalse();
        j.GetProperty("gaps").GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        j.GetProperty("gaps").GetProperty("schedulerLastPassAt").GetString().Should().NotBeNull();
        j.GetProperty("lateRouting").GetProperty("bufferedSamples").GetInt64().Should().Be(42);
        j.ToString().Should().NotContain("hunter2").And.NotContain("Password");
    }

    [Fact]
    public async Task A_slow_query_times_out_and_the_answer_still_comes()
    {
        var db = new FakeDb { Behaviour = async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; } };
        var rig = new Rig(db: db, timeout: TimeSpan.FromMilliseconds(50));

        var task = rig.Report.BuildAsync(default);
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));

        done.Should().BeSameAs(task);
        Json(await task).GetProperty("gaps").GetProperty("error").GetString().Should().Contain("timed out");
    }

    [Fact]
    public async Task The_query_is_cached_for_fifteen_seconds_failures_included()
    {
        var rig = new Rig();

        await rig.Report.BuildAsync(default);
        rig.Advance(TimeSpan.FromSeconds(14));
        await rig.Report.BuildAsync(default);
        rig.Db.Reads.Should().Be(1);

        rig.Advance(TimeSpan.FromSeconds(2));
        await rig.Report.BuildAsync(default);
        rig.Db.Reads.Should().Be(2);

        rig.Db.Behaviour = _ => throw new InvalidOperationException("down");
        rig.Advance(TimeSpan.FromSeconds(16));
        await rig.Report.BuildAsync(default);
        await rig.Report.BuildAsync(default);
        rig.Db.Reads.Should().Be(3, "a failed read is also kept for 15 s so a dead database is not hammered");
    }

    [Fact]
    public async Task A_broken_in_process_source_never_fails_the_health_answer()
    {
        var j = Json(await new Rig(new FakeLive { Throw = true }).Report.BuildAsync(default));

        j.GetProperty("backfill").GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        j.GetProperty("gaps").GetProperty("detectorEnabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Gaps_part_lists_the_open_source_wide_gap_of_each_source()
    {
        var live = new FakeLive
        {
            SourceWide = new[] { new Traverse.IngestionService.Backfill.Gaps.SourceWideStatus("plant-a", T0.AddHours(-3), 10, 3, 9,
                T0.AddMinutes(-10), 20) },
        };
        var j = Json(await new Rig(live).Report.BuildAsync(default));

        var e = j.GetProperty("gaps").GetProperty("sourceWide").EnumerateArray().Single();
        e.GetProperty("source").GetString().Should().Be("plant-a");
        e.GetProperty("members").GetInt32().Should().Be(10);
        e.GetProperty("recovered").GetInt32().Should().Be(3);
        e.GetProperty("needed").GetInt32().Should().Be(9);
        e.GetProperty("minutesUntilStall").GetDouble().Should().Be(20);
        e.TryGetProperty("start", out _).Should().BeTrue();
        e.TryGetProperty("lastRecoveryAt", out _).Should().BeTrue();

        (await new Rig().Report.BuildAsync(default)).Gaps.Should().BeAssignableTo<IDictionary<string, object?>>()
            .Which["sourceWide"].Should().BeAssignableTo<System.Collections.IEnumerable>().Which.Cast<object>().Should().BeEmpty();
    }
}
