using Npgsql;
using Prometheus;
using Traverse.Auth;

// ═══════════════════════════════════════════════════════════════════════════
// cplm-api — Control Loop Performance Monitoring service (extraction Phase 2).
//
// Phase 2 is the skeleton: auth, data source, health, metrics — deployed and
// healthy but serving no domain traffic. The CPLM controllers arrive in
// Phase 3 (reads) and the Kafka result consumers in Phase 4 (hard cutover —
// see docs/cplm-intake/cplm-service-extraction-plan.md before touching them).
// ═══════════════════════════════════════════════════════════════════════════

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ── Database: traverse_cplm (one logical database per service) ─────────────
// Required, no fallback: a silent default pointing anywhere else would write
// to the wrong database without ever logging an error.
var connStr = config.GetConnectionString("CplmDb")
    ?? throw new InvalidOperationException("CplmDb connection string is required (traverse_cplm database)");
var dataSource = new NpgsqlDataSourceBuilder(connStr)
    .EnableDynamicJson()
    .Build();
builder.Services.AddSingleton(dataSource);
// The controllers copied from AMS.Api inject [FromKeyedServices("cplm")]
// (Phase 1 wiring). Register the same source under that key so the files stay
// byte-close to the originals until Phase 6 deletes them there.
builder.Services.AddKeyedSingleton("cplm", dataSource);

// Short-TTL cache for the Flink /jobs/overview read. Readiness, pipeline-status
// and pipeline-metrics each need the same job states, and readiness is called
// PER LOOP — so browsing loops in the Explorer fanned one Flink REST call per
// click on top of the pipeline panel's own poll.
builder.Services.AddMemoryCache();
// CHG-023: the fleet reads (summary/rankings/heatmap) share a short single-flight cache
// so N polling consoles cost one query per key per TTL. Cpm:FleetCacheSeconds (default 15;
// 0 disables) — see Data/FleetReadCache.cs.
builder.Services.AddSingleton<Traverse.CplmApi.Data.FleetReadCache>();

// ── HTTP control plane ─────────────────────────────────────────────────────
// asset-model: peer-link projection at onboarding (service-principal call).
// RES-01: retry + circuit breaker + timeout on every outbound HttpClient in this service.
builder.Services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
// RES-01 / v2.5 (2C.2 lab finding): the defaults wrap EVERY factory client - the named "FlinkJarUpload"
// client's own 5-minute pipeline was still capped by the default 10 s attempt / 30 s total budget (the
// defaults callback carries no client name in .NET 8, so it cannot exempt one). The recompute service
// therefore talks to the JobManager through its own plain HttpClient (CplmRecomputeService.CreateClient).

builder.Services.AddHttpClient("AssetModel", client =>
{
    client.BaseAddress = new Uri(config["Cpm:AssetModelUrl"] ?? "http://asset-model:5000");
    client.Timeout = TimeSpan.FromSeconds(15);
    var serviceKey = config["Auth:ServiceKey"];
    if (!string.IsNullOrEmpty(serviceKey))
        client.DefaultRequestHeaders.Add(TraverseAuthExtensions.ServiceKeyHeader, serviceKey);
});
// Flink REST: A8 recompute submission + pipeline status/metrics proxies.
builder.Services.AddHttpClient("Flink", client =>
{
    client.BaseAddress = new Uri(config["Cpm:FlinkUrl"] ?? "http://flink-jobmanager:8081");
    client.Timeout = TimeSpan.FromSeconds(30);
});
// RES-01: the recompute jar upload (~40 MB to the JobManager) cannot live under the
// default resilience ceiling (30s total) — it gets its own pipeline with a 5-minute
// budget. CircuitBreaker sampling must be ≥ 2× the attempt timeout (library invariant).
builder.Services.AddHttpClient("FlinkJarUpload", client =>
{
    client.BaseAddress = new Uri(
        (config["Flink:JobManagerUrl"] ?? "http://ams-flink-jobmanager:8081").TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromMinutes(6);
}).AddStandardResilienceHandler(o =>
{
    o.AttemptTimeout.Timeout       = TimeSpan.FromMinutes(4);
    o.TotalRequestTimeout.Timeout  = TimeSpan.FromMinutes(5);
    o.Retry.MaxRetryAttempts       = 1;
    o.CircuitBreaker.SamplingDuration = TimeSpan.FromMinutes(8);
});

// JSON options MUST match AMS.Api exactly (camelCase, omit nulls, enums as
// strings) — the Phase 3 exit gate is a byte-identical response diff, and the
// first run failed on exactly this: golden omits null fields, defaults don't.
builder.Services.AddControllers().AddJsonOptions(opt =>
{
    opt.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    opt.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    opt.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

// ── CPLM domain services (Phase 3 read path) ───────────────────────────────
builder.Services.Configure<Traverse.CplmApi.Services.CpmRegistryOptions>(
    config.GetSection(Traverse.CplmApi.Services.CpmRegistryOptions.SectionName));
builder.Services.AddSingleton<Traverse.CplmApi.Services.ICpmLoopRegistryService,
    Traverse.CplmApi.Services.CpmLoopRegistryService>();
builder.Services.Configure<Traverse.CplmApi.Services.CplmRecomputeOptions>(
    config.GetSection(Traverse.CplmApi.Services.CplmRecomputeOptions.SectionName));
builder.Services.AddSingleton<Traverse.CplmApi.Services.ICplmRecomputeService,
    Traverse.CplmApi.Services.CplmRecomputeService>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.ICplmAuditEmitter,
    Traverse.CplmApi.Services.CplmAuditEmitter>();
// CHG-102 Phase 5c: POST /analysis-runs {purpose: EVALUATE} - a request topic read by the always-running on-demand job.
builder.Services.Configure<Traverse.CplmApi.Services.OnDemand.EvaluationOptions>(
    config.GetSection(Traverse.CplmApi.Services.OnDemand.EvaluationOptions.SectionName));
builder.Services.AddSingleton<Traverse.CplmApi.Services.OnDemand.IEvaluationRequestPublisher,
    Traverse.CplmApi.Services.OnDemand.KafkaEvaluationRequestPublisher>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.OnDemand.EvaluationService>();

// ── CPLM write path (Phase 4 — the hard cutover) ───────────────────────────
// Both consumers use the SAME group ids as their AMS.Api originals so committed
// offsets carry over. Two processes in one group would split partitions and
// each persist half the windows with no error anywhere — the flag makes the
// cutover an env flip on each side, ordered: AMS.Api off → zero members
// confirmed → this on. Default OFF: a freshly deployed cplm-api must never
// steal partitions from a still-consuming AMS.Api.
builder.Services.Configure<Traverse.CplmApi.Infrastructure.KafkaOptions>(
    config.GetSection("Kafka"));
builder.Services.Configure<Traverse.CplmApi.Services.IotDbWriteOptions>(
    config.GetSection(Traverse.CplmApi.Services.IotDbWriteOptions.SectionName));
builder.Services.AddHttpClient("IotDbWrite");
builder.Services.AddSingleton<Traverse.CplmApi.Services.IotDbWriteClient>();
// CHG-102 Phase 3: tiered KPI / verdict history reads (Postgres hot window, IoTDB older; 5 s budget per read).
builder.Services.AddHttpClient("IotDbRead");
builder.Services.AddSingleton<Traverse.CplmApi.Services.IIotDbReader, Traverse.CplmApi.Services.IotDbReadClient>();
// CHG-102 Phase 5b-2: archived evidence whose raw-sample columns are historian references - verified at archive time,
// rebuilt and re-verified at read time (every instance serves reads; Cplm:EvidenceArchive binds here for both sides).
builder.Services.Configure<Traverse.CplmApi.Services.EvidenceArchiveOptions>(o =>
{
    config.GetSection(Traverse.CplmApi.Services.EvidenceArchiveOptions.SectionName).Bind(o);
    o.TransientHours = Math.Max(1, config.GetValue("Cplm:EvidenceTransientHours", 6));
});
builder.Services.AddSingleton<Traverse.CplmApi.Services.IIotDbSeriesReader, Traverse.CplmApi.Services.IotDbSeriesReader>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.EvidenceTraceReadStats>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.EvidenceTraceRehydrator>();
builder.Services.AddSingleton<Traverse.CplmApi.Data.KpiHistoryReader>();
// CHG-102: the plant day (Cpm:PlantTimeZone = local | UTC | IR | IANA id | +HH:MM). Resolved here so a bad value fails startup.
builder.Services.AddSingleton(Traverse.CplmApi.Services.Kpi.PlantClock.From(config));
builder.Services.Configure<Traverse.CplmApi.BackgroundServices.CplmOptions>(
    config.GetSection(Traverse.CplmApi.BackgroundServices.CplmOptions.SectionName));
// P3-11: always registered so /health can tell "consumers disabled by config"
// apart from "consumers enabled but silent".
builder.Services.AddSingleton<Traverse.CplmApi.Services.ConsumerHeartbeat>();
// STR-06: detects a second member stealing partitions from the CPLM consumer groups.
builder.Services.AddSingleton(sp => new Traverse.CplmApi.Services.SingleMemberGuard(
    sp.GetRequiredService<ILogger<Traverse.CplmApi.Services.SingleMemberGuard>>(),
    sp.GetRequiredService<Traverse.CplmApi.Services.ConsumerHeartbeat>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Traverse.CplmApi.Infrastructure.KafkaOptions>>()
      .Value.BootstrapServers));
builder.Services.AddSingleton<Traverse.CplmApi.Services.IEvidenceBlobStore, Traverse.CplmApi.Services.PostgresEvidenceBlobStore>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.MethodRunResolver>();          // v2.5 (2C.2): any tier's row or a response event
builder.Services.AddSingleton<Traverse.CplmApi.Services.InvestigationStore>();          // v2.5 (2D.2): pinned evidence references with an explicit outcome
// CHG-032: episode shelving as its own lifecycle (acknowledge / shelve / unshelve + history).
builder.Services.Configure<Traverse.CplmApi.Services.ShelvingOptions>(
    config.GetSection(Traverse.CplmApi.Services.ShelvingOptions.SectionName));
builder.Services.AddSingleton<Traverse.CplmApi.Services.EventActionStore>();
// v2.5 (3B.3): governed configuration - the store, the deployment state machine, the bundle publisher (control plane)
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.ConfigStore>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.IGateConfigPublisher, Traverse.CplmApi.Services.Config.KafkaGateConfigPublisher>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.ConfigDeploymentService>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.ShadowComparison>();
// CHG-108: per-loop settings apart from the plant-wide ones: regions for many loops, re-stack on a new plant-wide base, batches
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.ConfigBatchService>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.RegionBulkService>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.LoopSettingsService>();
// CHG-224: the per-loop reads behind the /configuration/effective entries (retention rows, latest validated dead time, sample interval)
builder.Services.AddSingleton<Traverse.CplmApi.Services.Config.LoopValueReads>();
// v2.5 (1H.3): effective-dated primary Instrumental device bindings per loop signal.
builder.Services.AddSingleton<Traverse.CplmApi.Services.IInstrumentBindingService, Traverse.CplmApi.Services.InstrumentBindingService>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.InstrumentHealthReads>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.InstrumentHealthMirrorWriter>();
builder.Services.AddSingleton<Traverse.CplmApi.Services.ResponseResultStore>();
if (config.GetValue("Cplm:ConsumersEnabled", false))
{
    // CHG-233: recalculated gate results (purpose BACKFILL) stored / skipped / failed, surfaced by /health
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.BackfillGateStats>();
    // CHG-235 (final review, minor 8): the condition / response topic guards' drop counters, surfaced by /health
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.BackfillTopicDrops>();
    // CHG-233 (Task 3.4): the result consumer's last processed gate offset per partition (the backfill monitor waits on it)
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.GateResultsPositions>();
    // CHG-233 (Task 3.5): IoTDB KPI history of a recalculated row, queued by the result consumer once the row is stored and
    // written by this background writer (bounded queue; one instance is the queue, the writer and the hosted loop)
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.BackfillKpiHistory>();
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.IBackfillKpiHistory>(sp => sp.GetRequiredService<Traverse.CplmApi.Services.Backfill.BackfillKpiHistory>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Traverse.CplmApi.Services.Backfill.BackfillKpiHistory>());
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmResultConsumerService>();
    // CHG-102: KPI / verdict history -> IoTDB (own group; LIVE only; offsets only after IoTDB accepted the row).
    builder.Services.AddSingleton<Traverse.CplmApi.BackgroundServices.KpiHistoryStats>();
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.KpiHistoryConsumerService>();
    // CHG-235 (Task 4.1): one episode writer per loop and window kind - the frame service and a backfill's episode rebuild
    builder.Services.AddSingleton(_ => new Traverse.CplmApi.Services.EpisodeWriteGate());
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmEventFrameService>();
    // v2.5 (Task 1D.5): fast-path condition events -> analytics.condition_event (own single-member group).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmConditionConsumerService>();
    // v2.5 (1G.3): evidence manifests + chunks -> analytics.evidence_manifest / evidence_chunk.
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmEvidenceConsumerService>();
    // v2.5 (1G.5): retention by record class (daily; pinned evidence never expires).
    builder.Services.AddHostedService<Traverse.CplmApi.Services.EvidenceRetentionSweeper>();
    // CHG-033: the plant's partitioned result tables - next days created, days past retention_policy dropped
    // (FeaturePartitions; a no-op on the lab's hypertables). Cplm:Partitions:Enabled=false turns the partition work off;
    // CHG-233: the same pass deletes replaced-result revisions older than 90 days, which keeps running either way.
    builder.Services.Configure<Traverse.CplmApi.Services.FeaturePartitionOptions>(
        config.GetSection(Traverse.CplmApi.Services.FeaturePartitionOptions.SectionName));
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.FeaturePartitionMaintenance>();
    // v2.5 (1H.5): the Instrumental health ledger + Flink context mirror (own group, single member).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmInstrumentHealthMirrorService>();
    // v2.5 (2B.2): G12 response results (own group, single member).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmResponseConsumerService>();
    // v2.5 (3B.3 / 3A.2): worker CAPABILITY records and deployment ACKs (own group, single member).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmConfigAckConsumerService>();
    // CHG-102 Phase 6: ended plant days -> analytics.cplm_kpi_daily (3 y of Overview KPIs + their loops; hourly pass).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.FleetKpiDailyJob>();
    // CHG-102 Phase 5b-1: 12 h / 24 h boundary evidence sets packed into analytics.evidence_archive before the TRANSIENT
    // sweep (Cplm:EvidenceArchive:Enabled, default on; retention_policy EVIDENCE_ARCHIVE days + max_bytes).
    // (Cplm:EvidenceArchive options are bound above, for the read side as well - CHG-102 Phase 5b-2)
    builder.Services.AddSingleton<Traverse.CplmApi.Services.EvidenceArchiveStats>();
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.EvidenceArchiveJob>();
    // CHG-102 Phase 5c: the on-demand job's status records -> analytics.analysis_run (own group, single member;
    // Cplm:OnDemand:Enabled=false leaves it idle).
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.EvaluationStatusConsumerService>();
    // CHG-233 (data-gap backfill, Task 3.4): a LOADED backfill starts the bounded recalculation (run events in: own group
    // traverse-cpa-cplm-backfill-runs, single member; RECALCULATING / DONE / FAILED out); the monitor follows the Flink job.
    // Cplm:Backfill:Enabled=false leaves both idle.
    builder.Services.Configure<Traverse.CplmApi.Services.Backfill.BackfillRecalcOptions>(
        config.GetSection(Traverse.CplmApi.Services.Backfill.BackfillRecalcOptions.SectionName));
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.IBackfillRunEventPublisher, Traverse.CplmApi.Services.Backfill.KafkaBackfillRunEventPublisher>();
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.IBackfillRecalcStore, Traverse.CplmApi.Services.Backfill.BackfillRecalcStore>();
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.BackfillRecalcStarter>();
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.IGateResultsEndOffsets, Traverse.CplmApi.Services.Backfill.KafkaGateResultsEndOffsets>();
    // CHG-235 (Task 4.1): after DONE the monitor rebuilds the episodes of the recalculated range (fill-gaps: extend or split)
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.IBackfillEpisodeStore, Traverse.CplmApi.Services.Backfill.BackfillEpisodeStore>();
    builder.Services.AddSingleton<Traverse.CplmApi.Services.Backfill.BackfillEpisodeRebuilder>();
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.BackfillRunEventConsumer>();
    builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.BackfillRecalcMonitor>();
}

// CHG-032: shelves end when their expiry passes (SHELVED -> EXPIRED once a minute), consumers or not.
// Cplm:Shelving:SweepEnabled=false turns it off; the UPDATE ... RETURNING makes a second instance harmless.
builder.Services.AddHostedService<Traverse.CplmApi.BackgroundServices.CplmShelfExpirySweeper>();

// ── Auth (platform RBAC): RS256 JWKS + one policy per permission key ───────
// analytics.view / cpm.manage / system.manage ride Perms.All in the shared
// TraverseAuth module (synced by scripts/sync-auth-module.ps1).
builder.AddTraverseAuth();
// CHG-179: cplm-api's own any-of policies (display.view OR analytics.view for GET /loops/signal-paths). The shared
// module above registers one policy per key and stays byte-identical across services, so they live in Auth/CplmPolicies.cs.
Traverse.CplmApi.Auth.CplmPolicies.Register(builder.Services);

var app = builder.Build();

// ── Phase 3 gate: reads only ───────────────────────────────────────────────
// The mutation endpoints exist in the copied controllers, but until Phase 5
// the frontend still writes through AMS.Api — two live write paths would mean
// two audit trails and two evidence publishers for the same click. 503 (not
// 404/405) so a misrouted caller sees "temporarily not here", which is true.
if (!config.GetValue("Cpm:EnableMutations", false))
{
    app.Use(async (ctx, next) =>
    {
        var m = ctx.Request.Method;
        if (ctx.Request.Path.StartsWithSegments("/api")
            && !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m) && !HttpMethods.IsOptions(m))
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "CPLM mutations are served by AMS.Api until extraction Phase 5",
                enableWith = "Cpm__EnableMutations=true"
            });
            return;
        }
        await next();
    });
}

app.UseTraverseAuth();
app.MapControllers();
app.UseHttpMetrics();
app.MapMetrics();

// ── GET /authcheck — proves the RS256/JWKS + policy chain end to end ───────
// The skeleton has no domain routes yet, and an unmapped route 404s for
// everyone, which proves nothing. This stays useful after Phase 3 as a cheap
// "is auth wired" probe: 401 without a token, 200 with analytics.view.
app.MapGet("/authcheck", (System.Security.Claims.ClaimsPrincipal user) => Results.Json(new
{
    user = user.FindFirst("preferred_username")?.Value,
    permissions = user.FindAll("permission").Count(),
})).RequireAuthorization(Perms.AnalyticsView);

// ── GET /health — liveness + the one dependency that must never be wrong ───
// P3-11: also surfaces both Kafka consumers. A stalled/missing consumer makes
// the status "Degraded" but still HTTP 200 — the container healthcheck must
// not restart-loop the read API because Kafka wobbled; 503 stays DB-only.
var cplmConsumersEnabled = config.GetValue("Cplm:ConsumersEnabled", false);
app.MapGet("/health", async (
    NpgsqlDataSource ds,
    Traverse.CplmApi.Services.ConsumerHeartbeat beats,
    Traverse.CplmApi.Services.SingleMemberGuard guard,
    IServiceProvider sp) =>
{
    try
    {
        await using var conn = await ds.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        // Not SELECT 1: prove we are in the RIGHT database, not just A database.
        cmd.CommandText = "SELECT current_database()";
        var db = (string?)await cmd.ExecuteScalarAsync();
        if (db != "traverse_cplm")
            return Results.Json(new { status = "Unhealthy", error = $"connected to '{db}', expected traverse_cplm" }, statusCode: 503);

        (string State, string? Phase, double? AgeSeconds) ConsumerState(string name)
        {
            if (!cplmConsumersEnabled) return ("DISABLED_BY_CONFIG", null, null);
            var b = beats.Get(name);
            if (b == null) return ("NEVER_STARTED", null, null);
            var age = (DateTimeOffset.UtcNow - b.Value.At).TotalSeconds;
            // Poll cycle is 500 ms; 60 s of silence means the loop is wedged.
            return (age > 60 ? "STALLED" : "RUNNING", b.Value.Phase, Math.Round(age, 1));
        }

        var r = ConsumerState("results");
        var f = ConsumerState("frames");
        var e = ConsumerState("evidence");
        var hl = ConsumerState("health");
        var rs = ConsumerState("response");
        var kh = ConsumerState(Traverse.CplmApi.BackgroundServices.KpiHistoryConsumerService.HeartbeatName);
        var khStats = sp.GetService<Traverse.CplmApi.BackgroundServices.KpiHistoryStats>();
        // v2.5 (1G.3, NR-058): projection lag per consumer (persist time - record timestamp).
        object? LagOf(string name) { var l = beats.Lag(name); return l is null ? null : new { lastMs = l.Value.Last, maxMsThisMinute = l.Value.MaxThisMinute }; }
        // CHG-233: recalculated gate results this process stored, skipped or could not store (failed = lost, repeat the run)
        var bf = sp.GetService<Traverse.CplmApi.Services.Backfill.BackfillGateStats>();
        var bh = sp.GetService<Traverse.CplmApi.Services.Backfill.BackfillKpiHistory>();
        var results = new
        {
            state = r.State, phase = r.Phase, heartbeatAgeSeconds = r.AgeSeconds, projectionLag = LagOf("results"),
            backfill = bf is null ? null : new
            {
                inserted = bf.Inserted, replaced = bf.Replaced, skipped = bf.Skipped, failed = bf.Failed,
                // final review: unchanged (B-I2), kept out on assumed quality (C-I3), dropped without a run id (minor a)
                unchanged = bf.Unchanged, keptAssumedQuality = bf.KeptAssumedQuality, droppedNoRun = bf.DroppedNoRun,
                lastRunId = bf.LastRunId, lastFailureUtc = bf.LastFailureUtc, lastFailure = bf.LastFailure,
                // CHG-233 (Task 3.5): their IoTDB KPI history points (failed = IoTDB keeps the earlier point; not retried)
                historyWritten = bf.HistoryWritten, historyFailed = bf.HistoryFailed, historyQueued = bh?.Queued,
                historyPausedUntil = bh is { } h && h.PausedUntil > DateTimeOffset.UtcNow ? h.PausedUntil : (DateTimeOffset?)null,
                lastHistoryFailureUtc = bf.LastHistoryFailureUtc, lastHistoryFailure = bf.LastHistoryFailure
            }
        };
        var frames = new { state = f.State, phase = f.Phase, heartbeatAgeSeconds = f.AgeSeconds };
        var evidence = new { state = e.State, phase = e.Phase, heartbeatAgeSeconds = e.AgeSeconds, projectionLag = LagOf("evidence") };
        var health = new { state = hl.State, phase = hl.Phase, heartbeatAgeSeconds = hl.AgeSeconds, projectionLag = LagOf("health") };
        var response = new { state = rs.State, phase = rs.Phase, heartbeatAgeSeconds = rs.AgeSeconds, projectionLag = LagOf("response") };
        // CHG-102: KPI history is IoTDB's only long-term copy - surface writes, rejects and outages.
        var kpiHistory = new
        {
            state = kh.State, phase = kh.Phase, heartbeatAgeSeconds = kh.AgeSeconds,
            projectionLag = LagOf(Traverse.CplmApi.BackgroundServices.KpiHistoryConsumerService.HeartbeatName),
            written = khStats?.Written, rejected = khStats?.Rejected, skipped = khStats?.Skipped,
            lastWriteUtc = khStats?.LastWriteUtc, iotdbUnavailableSinceUtc = khStats?.UnavailableSinceUtc
        };
        // CHG-102 Phase 5b-1: the boundary archive - behind / lost-to-sweep are what an operator must see
        var ea = sp.GetService<Traverse.CplmApi.Services.EvidenceArchiveStats>();
        // CHG-102 Phase 5b-2: trace references - archive side (this instance's archiver) and read side (rebuilds served here)
        var tr = sp.GetService<Traverse.CplmApi.Services.EvidenceTraceReadStats>();
        var traceOpts = sp.GetService<Microsoft.Extensions.Options.IOptions<Traverse.CplmApi.Services.EvidenceArchiveOptions>>()?.Value;
        var traces = new
        {
            enabled = traceOpts?.TraceReferencesFor(sp.GetService<Microsoft.Extensions.Options.IOptions<Traverse.CplmApi.Services.IotDbWriteOptions>>()?.Value.IsLayoutV2 ?? false),
            setting = traceOpts?.TraceReferences?.ToString() ?? "auto (on with IotDb:Layout v2)", historianRetentionDays = traceOpts?.HistorianRetentionDays,
            referencedColumns = ea?.Traces.ReferencedColumns, referencedArtifacts = ea?.Traces.ReferencedArtifacts,
            bytesSaved = ea?.Traces.BytesSaved, inlineByReason = ea?.Traces.InlineByReason,
            rebuilt = tr?.Rebuilt, rebuildCacheHits = tr?.CacheHits, rebuildFailuresByReason = tr?.FailuresByReason,
            lastRebuildFailure = tr?.LastFailure
        };
        var evidenceArchive = ea is null ? (object)new { traces } : new
        {
            enabled = ea.Enabled, installed = ea.Installed, lastPassUtc = ea.LastPassUtc, pendingSets = ea.PendingSets, behind = ea.Behind,
            archivedSets = ea.ArchivedSets, archivedArtifacts = ea.ArchivedArtifacts, missingArtifacts = ea.MissingArtifacts,
            lateArtifacts = ea.LateArtifacts, lostToSweep = ea.LostToSweep, packBytes = ea.PackBytes, sourceBytes = ea.SourceBytes,
            archiveBytes = ea.ArchiveBytes, lastError = ea.LastError, traces,
            backfillAdded = ea.BackfillAdded, backfillReplaced = ea.BackfillReplaced   // CHG-233: recalculated sets
        };
        // STR-06: a partition split means another member is persisting half the
        // windows. The heartbeat cannot see this — both members look "RUNNING".
        var degraded = r.State is "STALLED" or "NEVER_STARTED"
                    || f.State is "STALLED" or "NEVER_STARTED"
                    || guard.SplitDetected;
        return Results.Json(new
        {
            status = degraded ? "Degraded" : "Healthy",
            database = db,
            consumers = new
            {
                enabled = cplmConsumersEnabled,
                results,
                frames,
                evidence,
                health,
                response,
                kpiHistory,
                evidenceArchive,
                // CHG-235 (final review, minor 8): misplaced records dropped by the condition / response topic guards
                backfillTopicDrops = sp.GetService<Traverse.CplmApi.Services.Backfill.BackfillTopicDrops>()?.Snapshot(),
                groupSplitDetected = guard.SplitDetected,
                groupSplitDetail = guard.SplitDetail
            }
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "Unhealthy", error = ex.Message }, statusCode: 503);
    }
});

app.Run();
