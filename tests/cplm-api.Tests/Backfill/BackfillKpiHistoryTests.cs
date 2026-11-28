// CHG-233 (data-gap backfill, Task 3.5): KPI history in IoTDB follows the recalculated rows. The KPI history consumer reads
// the gate-results topic before cplm-api has decided whether a recalculated (purpose BACKFILL) row is stored, so it keeps
// refusing them; instead BackfillGateWriter queues the IoTDB point right after it has inserted or replaced the row, and a
// background writer writes it at the window end (the timestamp of the earlier point, which is overwritten). A skipped or
// failed row is never queued. IoTDB never holds the result consumer: the queue is bounded (10,000 points); a point that
// fails its own attempt, or finds the queue full, is counted failed; only 5 consecutive failures pause writing, for 10 s,
// and the points queued meanwhile are written after the pause.
// No database, Kafka or IoTDB: the IoTDB REST endpoint is a recording HTTP handler; the tests drain the queue themselves.
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Traverse.CplmApi.Services;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillKpiHistoryTests
{
    private static readonly long EndMs = DateTimeOffset.Parse("2026-11-20T12:00:00Z").ToUnixTimeMilliseconds();
    private static readonly IotDbWriteOptions V2 = new() { Layout = "v2", RestUrl = "http://iotdb.test:8181", KpiDatabase = "root.hdpe.kpi" };
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static JsonElement Result(string purpose = "BACKFILL", string kind = "12h", long? endMs = null) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["loop_id"] = "FIC-101", ["window_kind"] = kind, ["windowEndMs"] = endMs ?? EndMs, ["sample_count"] = 2880,
        ["diagnosis"] = "NO_CALL", ["severity"] = "LOW", ["confidence"] = 0.9, ["completeness"] = 0.99,
        ["purpose"] = purpose, ["calculation_source"] = "flink", ["bundle_hash"] = "profile:job",
        ["analysis_run_id"] = Guid.NewGuid().ToString(),
    });

    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Sql { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        /// <summary>The next n requests answer 503 whatever Status says.</summary>
        public int FailNext { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sql.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("sql").GetString()!);
            var status = FailNext-- > 0 ? HttpStatusCode.ServiceUnavailable : Status;
            return new HttpResponseMessage(status) { Content = new StringContent("""{"code":200,"message":"SUCCESS_STATUS"}""") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Rig(BackfillKpiHistory History, Recorder Http, BackfillGateStats Stats, Action<TimeSpan> Advance);

    private static Rig Create(int capacity = BackfillKpiHistory.QueueBound)
    {
        var http = new Recorder();
        var client = new IotDbWriteClient(new Factory(http), Options.Create(V2), NullLogger<IotDbWriteClient>.Instance);
        var stats = new BackfillGateStats();
        var now = DateTimeOffset.Parse("2026-11-28T10:00:00Z");
        var history = new BackfillKpiHistory(client, Options.Create(V2), stats, NullLogger<BackfillKpiHistory>.Instance, () => now, capacity);
        return new Rig(history, http, stats, d => now += d);
    }

    private static void Queue(BackfillKpiHistory history, int n)
    {
        for (var i = 0; i < n; i++) history.Enqueue(Result(endMs: EndMs + i * 900_000L), "FIC-101");
    }

    [Fact]
    public async Task Recalculated_result_is_written_at_its_window_end()
    {
        var rig = Create();

        rig.History.Enqueue(Result(), "FIC-101");
        await rig.History.DrainAsync(Ct);

        rig.Http.Sql.Should().ContainSingle().Which.Should().StartWith("insert into root.hdpe.kpi.gate_12h.FIC_101(timestamp,")
            .And.Contain($"values({EndMs},").And.Contain("'NO_CALL'");
        (rig.Stats.HistoryWritten, rig.Stats.HistoryFailed, rig.History.Queued).Should().Be((1L, 0L, 0));
    }

    [Fact]
    public void Live_history_consumer_still_refuses_recalculated_results()
    {
        KpiHistoryMapper.Map(KpiResultKind.Gate, Result(), V2, out var reason).Should().BeNull();
        reason.Should().StartWith("not live");
        KpiHistoryMapper.MapRecalculated(Result("LIVE"), V2, out _).Should().BeNull("this path takes recalculated rows only");
        KpiHistoryMapper.MapRecalculated(Result(), V2, out _)!.TimestampMs.Should().Be(EndMs);
    }

    [Theory]
    [InlineData(BackfillGateAction.Insert, true)]
    [InlineData(BackfillGateAction.Replace, true)]
    [InlineData(BackfillGateAction.Skip, false)]
    [InlineData(BackfillGateAction.Failed, false)]
    public void Only_stored_results_reach_the_history(BackfillGateAction action, bool written) =>
        BackfillGateRule.Stored(action).Should().Be(written);

    [Fact]
    public async Task A_row_the_database_refused_is_not_queued()
    {
        var rig = Create();
        var writer = new BackfillGateWriter(NullLogger.Instance, new BackfillGateStats(), history: rig.History);
        var json = Result().GetRawText();

        // CHG-238: refused for good = a record-level server state (a bare NpgsqlException is the environment: it waits)
        var action = await writer.PersistAsync(_ => throw new PostgresException("insert violates foreign key constraint", "ERROR", "ERROR", "23503"),
            JsonDocument.Parse(json).RootElement, "FIC-101", json, Ct);

        action.Should().Be(BackfillGateAction.Failed);
        rig.History.Queued.Should().Be(0);
        await rig.History.DrainAsync(Ct);
        rig.Http.Sql.Should().BeEmpty();
    }

    [Fact]
    public async Task One_iotdb_failure_costs_only_that_point()
    {
        var rig = Create();
        rig.Http.FailNext = 1;
        Queue(rig.History, 3);

        await rig.History.DrainAsync(Ct);

        rig.Http.Sql.Should().HaveCount(3, "no pause: every point is tried");
        (rig.Stats.HistoryFailed, rig.Stats.HistoryWritten, rig.History.Queued).Should().Be((1L, 2L, 0));
    }

    [Fact]
    public async Task Five_consecutive_failures_pause_ten_seconds_and_the_rest_waits_in_the_queue()
    {
        var rig = Create();
        rig.Http.Status = HttpStatusCode.ServiceUnavailable;
        Queue(rig.History, 7);

        await rig.History.DrainAsync(Ct);
        rig.Http.Sql.Should().HaveCount(BackfillKpiHistory.PauseAfterFailures);
        (rig.Stats.HistoryFailed, rig.History.Queued).Should().Be((5L, 2), "the two points after the fifth failure were never tried");

        await rig.History.DrainAsync(Ct);
        rig.Http.Sql.Should().HaveCount(5, "still paused");

        rig.Http.Status = HttpStatusCode.OK;
        rig.Advance(BackfillKpiHistory.Pause);
        await rig.History.DrainAsync(Ct);
        (rig.Http.Sql.Count, rig.Stats.HistoryWritten, rig.Stats.HistoryFailed, rig.History.Queued).Should().Be((7, 2L, 5L, 0));
    }

    [Fact]
    public async Task A_success_resets_the_failure_count()
    {
        var rig = Create();
        rig.Http.FailNext = 4;
        Queue(rig.History, 5);
        await rig.History.DrainAsync(Ct);                                  // 4 failures, then a success

        rig.Http.FailNext = 4;
        Queue(rig.History, 4);
        await rig.History.DrainAsync(Ct);                                  // 4 more: still never 5 in a row

        (rig.Http.Sql.Count, rig.Stats.HistoryFailed, rig.Stats.HistoryWritten).Should().Be((9, 8L, 1L));
        rig.History.PausedUntil.Should().Be(DateTimeOffset.MinValue, "never 5 consecutive failures");
    }

    [Fact]
    public void Points_beyond_the_queue_bound_are_counted_failed()
    {
        var rig = Create(capacity: 3);

        Queue(rig.History, 5);

        (rig.History.Queued, rig.Stats.HistoryFailed).Should().Be((3, 2L));
        rig.Http.Sql.Should().BeEmpty();
    }

    [Fact]
    public void Points_left_at_shutdown_are_counted_failed()
    {
        var rig = Create();
        Queue(rig.History, 2);

        rig.History.AbandonQueued("stopped").Should().Be(2);
        (rig.History.Queued, rig.Stats.HistoryFailed).Should().Be((0, 2L));
    }

    [Fact]
    public async Task A_window_without_a_history_template_is_left_out()
    {
        var rig = Create();

        rig.History.Enqueue(Result(kind: "4h"), "FIC-101");
        await rig.History.DrainAsync(Ct);

        rig.Http.Sql.Should().BeEmpty("only gate_12h and gate_24h have a template, as for live rows");
        (rig.History.Queued, rig.Stats.HistoryWritten, rig.Stats.HistoryFailed).Should().Be((0, 0L, 0L));
    }
}
