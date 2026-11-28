// CHG-233 (Task 6.1f): the recalculation part of cplm-api /health - the active backfill (runs, state, job, part n of m), the
// queued ones, the last finished, the monitor's last pass and error. Fake store, Kafka and Flink; no database.
// Rules: in-process state where it exists, ONE cheap query otherwise (2 s timeout, cached 15 s); a failure drops only the
// query's fields and sets an error holding the type name only; no secrets.
using System.Text.Json;
using FluentAssertions;
using Traverse.CplmApi.Services.Backfill;
using Xunit;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcPlannerTests;
using static Traverse.CplmApi.Tests.Backfill.BackfillRecalcQueueTests;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillRecalcHealthTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-28T14:05:10Z");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static JsonElement Json(object body) =>
        JsonDocument.Parse(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

    private static async Task<JsonElement> Recalc(BackfillRecalcHealth h, bool query = true) =>
        Json(await h.SnapshotAsync(query, Ct));

    private static BackfillRecalcRig HealthRig()
    {
        var rig = BackfillRecalcRig.Create(settings: BackfillRecalcRig.OneJobPerSegment(), withHealth: true);
        rig.Store.Loops.Add(Loop("FIC-101"));
        rig.Flink.JobPrefix = id => id == A ? "A:" : "B:";
        return rig;
    }

    [Fact]
    public async Task Nothing_open_shows_an_idle_recalculation()
    {
        var rig = BackfillRecalcRig.Create(withHealth: true);

        var r = await Recalc(rig.Health!);

        r.GetProperty("active").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("queued").GetProperty("count").GetInt32().Should().Be(0);
        r.GetProperty("queued").GetProperty("oldestBackfillId").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("lastFinished").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("monitor").GetProperty("lastPassUtc").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Active_backfill_shows_runs_job_submission_time_and_part_of_parts_and_the_next_one_queues()
    {
        var rig = HealthRig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        await rig.Consumer.HandleAsync(Loaded(B, "2026-11-28T14:02Z"), Now, Ct);
        await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct);

        var r = await Recalc(rig.Health!);

        var active = r.GetProperty("active");
        active.GetProperty("backfillId").GetGuid().Should().Be(A);
        active.GetProperty("analysisRunIds").GetArrayLength().Should().Be(1);
        active.GetProperty("state").GetString().Should().Be("SUBMITTED");
        active.GetProperty("flinkJobId").GetString().Should().Be("A:job-0");
        active.GetProperty("runState").GetString().Should().Be("SUBMITTED", "analysis_run.state, as the monitor last stored it");
        active.TryGetProperty("flinkJobState", out _).Should().BeFalse("it was never the Flink state");
        active.GetProperty("submittedAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        active.GetProperty("chunk").GetInt32().Should().Be(1);
        active.GetProperty("ofChunks").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        var queued = r.GetProperty("queued");
        queued.GetProperty("count").GetInt32().Should().Be(1);
        queued.GetProperty("oldestBackfillId").GetGuid().Should().Be(B);
        queued.GetProperty("oldestQueuedAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        r.GetProperty("monitor").GetProperty("lastPassUtc").GetDateTimeOffset().Should().Be(Now.AddSeconds(30));
        r.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Last_finished_shows_state_error_or_note_and_counts()
    {
        var rig = HealthRig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        var run = rig.Store.Runs.Single();
        rig.Store.Updated.Add(new UpdatedGateWindow(run.AnalysisRunId, Ms("2026-11-27T11:00Z"), 7));
        rig.Flink.JobStates["A:job-0"] = "FINISHED";
        await rig.Monitor.TickAsync(Now.AddSeconds(60), Ct);

        var r = await Recalc(rig.Health!);

        var last = r.GetProperty("lastFinished");
        last.GetProperty("backfillId").GetGuid().Should().Be(A);
        last.GetProperty("state").GetString().Should().Be("DONE");
        last.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        last.GetProperty("resultsUpdated").GetInt64().Should().Be(7);
        last.GetProperty("daysUpdated").GetInt64().Should().BeGreaterThan(0);
        last.GetProperty("finishedAtUtc").GetDateTimeOffset().Should().Be(Now.AddSeconds(60));
        r.GetProperty("active").ValueKind.Should().Be(JsonValueKind.Null, "the backfill is closed");
    }

    [Fact]
    public async Task A_failed_backfill_shows_its_plain_error()
    {
        var rig = HealthRig();
        await rig.Consumer.HandleAsync(Loaded(A, "2026-11-28T14:00Z"), Now, Ct);
        rig.Flink.JobStates["A:job-0"] = "FAILED";
        await rig.Monitor.TickAsync(Now.AddSeconds(30), Ct);

        var last = (await Recalc(rig.Health!)).GetProperty("lastFinished");

        last.GetProperty("state").GetString().Should().Be("FAILED");
        last.GetProperty("error").GetString().Should().Be("The recalculation did not finish.");
    }

    [Fact]
    public async Task A_store_failure_drops_the_query_fields_names_only_the_error_type_and_is_cached_for_15_seconds()
    {
        var store = new CountingStore(new InvalidOperationException("Host=db;Password=hunter2 refused"));
        var now = Now;
        var h = new BackfillRecalcHealth(store, () => now);
        h.OnFinished(new BackfillRunEvent(A, "DONE", new[] { "X" }, 0, 1, "FILL_GAPS", 0, "cplm-api", Now) { ResultsUpdated = 3, DaysUpdated = 1 });

        var body = await h.SnapshotAsync(true, Ct);
        var r = Json(body);

        r.GetProperty("error").GetString().Should().Be("InvalidOperationException");
        JsonSerializer.Serialize(body).Should().NotContain("hunter2").And.NotContain("refused");
        r.GetProperty("active").ValueKind.Should().Be(JsonValueKind.Null);
        r.GetProperty("queued").ValueKind.Should().Be(JsonValueKind.Null, "the query's fields are dropped, not zeroed");
        r.GetProperty("lastFinished").GetProperty("state").GetString().Should().Be("DONE", "in-process state is kept");

        await h.SnapshotAsync(true, Ct);
        now = Now.AddSeconds(14);
        await h.SnapshotAsync(true, Ct);
        store.Calls.Should().Be(1, "cached for 15 s, failures included");
        now = Now.AddSeconds(16);
        await h.SnapshotAsync(true, Ct);
        store.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_slow_query_gives_up_at_the_timeout()
    {
        var store = new CountingStore(null) { Hang = true };
        var h = new BackfillRecalcHealth(store, queryTimeout: TimeSpan.FromMilliseconds(100));
        BackfillRecalcHealth.QueryTimeout.Should().Be(TimeSpan.FromSeconds(2));

        var r = Json(await h.SnapshotAsync(true, Ct));

        r.GetProperty("error").GetString().Should().Be("TimeoutException");
        store.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Without_the_database_the_query_is_not_run_and_the_error_says_so()
    {
        var store = new CountingStore(null);
        var h = new BackfillRecalcHealth(store);
        h.OnPass(Now);
        h.OnError(new TimeoutException("monitor"));

        var r = await Recalc(h, query: false);

        store.Calls.Should().Be(0);
        r.GetProperty("error").GetString().Should().Be("DatabaseUnavailable");
        var monitor = r.GetProperty("monitor");
        monitor.GetProperty("lastPassUtc").GetDateTimeOffset().Should().Be(Now);
        monitor.GetProperty("lastError").GetString().Should().Be("TimeoutException");
    }

    private sealed class CountingStore : FakeBackfillStore
    {
        private readonly Exception? _failure;
        public CountingStore(Exception? failure) => _failure = failure;
        public int Calls { get; private set; }
        public bool Hang { get; init; }

        public override async Task<IReadOnlyList<BackfillRunRow>> OpenRunsAsync(CancellationToken ct)
        {
            Calls++;
            if (Hang) await Task.Delay(TimeSpan.FromSeconds(30), ct);
            if (_failure is not null) throw _failure;
            return Array.Empty<BackfillRunRow>();
        }
    }
}
