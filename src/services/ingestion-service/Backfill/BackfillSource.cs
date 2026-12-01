using Traverse.IngestionService.Backfill.Gaps;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill;

/// <summary>An opened OT historian data source: its reader, its path layout and the joiner settings to replay with.
/// CHG-228 Task 1.2e: <see cref="Settings"/> is the fallback; each loop replays with <see cref="SettingsOf"/>: the fallback
/// on the grid of the live source that feeds it, so a backfilled sample sits on the grid live joins it on.</summary>
public sealed record BackfillSource(Guid DataSourceId, IOtHistorySource History, OtIotDbLayout Layout, LoopIngestSettings Settings)
{
    private readonly LoopSettingsPlan? _loops;

    /// <summary>The per-loop settings (<see cref="BackfillLoopSettings"/>). Unset, every loop replays with
    /// <see cref="Settings"/>.</summary>
    public LoopSettingsPlan Loops
    {
        get => _loops ?? LoopSettingsPlan.Uniform(Settings, BackfillLoopSettings.NoLiveSource);
        init => _loops = value;
    }

    /// <summary>The settings this loop replays with, and why (for the run log).</summary>
    public LoopReplaySettings For(string loopId) => Loops.For(loopId);

    /// <summary>The joiner settings of this loop: the grid of the joiner, the preview, the skip and the readiness counts.</summary>
    public LoopIngestSettings SettingsOf(string loopId) => Loops.For(loopId).Settings;
}

public interface IBackfillSourceFactory
{
    /// <summary>Null when the data source does not exist or is not an IOTDB_LOOP_HISTORY source.</summary>
    Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct);
}

/// <summary>The CPM loop registry (cplm-api), faked in tests.</summary>
public interface IBackfillRegistry
{
    Task<IReadOnlyList<RegistryLoop>> LoopsAsync(CancellationToken ct);
}

public sealed class CplmBackfillRegistry : IBackfillRegistry
{
    private readonly CplmRegistryClient _client;
    public CplmBackfillRegistry(CplmRegistryClient client) => _client = client;
    public Task<IReadOnlyList<RegistryLoop>> LoopsAsync(CancellationToken ct) => _client.FetchLoopsAsync(ct);
}

/// <summary>
/// CHG-228: builds the OT reader of one IOTDB data source per call (the password is decrypted here and never leaves
/// the service), so an edited source takes effect at the next preview or run without a restart.
/// </summary>
public sealed class BackfillSourceFactory : IBackfillSourceFactory
{
    private readonly DataSourceRepository _repo;
    private readonly CredentialCipher _cipher;
    private readonly IHttpClientFactory _http;
    private readonly OtDeviceDirectory _devices;
    private readonly ILoopFeedState _loopState;

    public BackfillSourceFactory(DataSourceRepository repo, CredentialCipher cipher, IHttpClientFactory http,
        OtDeviceDirectory devices, ILoopFeedState loopState)
    {
        _repo = repo;
        _cipher = cipher;
        _http = http;
        _devices = devices;
        _loopState = loopState;
    }

    public async Task<BackfillSource?> OpenAsync(Guid dataSourceId, CancellationToken ct)
    {
        var row = await _repo.GetAsync(dataSourceId);
        if (row is null || row.SourceType != "IOTDB" || row.ProfileType != DataSourceValidation.IotDbProfile) return null;
        var profile = ProfileConfig.FromJson(row.ProfileConfig);
        var h = profile.IotdbHistory;
        if (h is null || string.IsNullOrWhiteSpace(h.PathTemplate)) return null;

        var http = _http.CreateClient("ot-iotdb");
        // A 10 000-row page can take longer than the connection test's timeout.
        http.Timeout = TimeSpan.FromSeconds(Math.Max(60, row.TimeoutSeconds));
        var restUrl = (string.IsNullOrWhiteSpace(h.RestUrl) ? row.ConnectionUrl : h.RestUrl).Trim();
        var password = _cipher.Decrypt(row.PasswordEncrypted);
        var client = new IotDbRestQueryClient(http, new IotDbEndpoint(restUrl, row.Username, password)).WithTimePrecision(h.TimestampPrecision ?? "ms")
            .WithGate(IotDbGates.For(restUrl, IotDbGates.OtMaxInFlight));   // CHG-245 (F2): at most 4 statements in flight
        // Task 1.2e: per loop, the settings of the live source that feeds it (read at every open, as the source is).
        var loops = await BackfillLoopSettings.ResolveAsync(profile, await _repo.ListAsync(activeOnly: true), _loopState, ct);
        return Assemble(row.ConfigId, h, client, loops, _devices,
            OtDeviceDirectory.ScopeOf(row.ConfigId, restUrl, row.Username, password));
    }

    /// <summary>The reader, layout and replay settings of one IOTDB source. Task 1.2b: a pattern without {param} reads the
    /// measurements param_roles names; a ** pattern's devices are cached per data source (keyed by its id, address and a
    /// credential hash, so an edit lists again). CHG-228 final review C1 (ruling a): a source without a quality series
    /// stamps its quality_when_absent on every point; for GOOD the replay decodes under STRING_ENUM, whose token "GOOD"
    /// is, so the tuple, the historian and Flink see GOOD whatever protocol the live source declares. Task 1.2e: that
    /// applies to every loop's settings; the device layout reads the names the fallback's param_roles maps.</summary>
    public static BackfillSource Assemble(Guid id, IotDbHistoryConfig h, IotDbRestQueryClient client,
        LoopSettingsPlan loops, OtDeviceDirectory devices, string deviceScope)
    {
        var layout = new OtIotDbLayout(h.PathTemplate!, h.TimestampPrecision ?? "ms");
        var noQualitySeries = layout.ParameterIsMeasurement || string.IsNullOrWhiteSpace(h.QualityMeasurement);
        var assumed = noQualitySeries ? AbsentQuality.Normalize(h.QualityWhenAbsent) ?? AbsentQuality.Good : null;
        var history = new OtHistorySource(client, layout, h.ValueMeasurement ?? "value", h.QualityMeasurement,
            h.PageRows ?? IotDbRestQueryClient.DefaultPageRows, loops.Fallback.ParamRoles, devices, deviceScope, assumed);
        if (assumed == AbsentQuality.Good) loops = loops.Select(s => s with { QualityProtocol = QualityProtocol.STRING_ENUM });
        return new BackfillSource(id, history, layout, loops.Fallback) { Loops = loops };
    }

    /// <summary>One set of settings for every loop (as before Task 1.2e).</summary>
    public static BackfillSource Assemble(Guid id, IotDbHistoryConfig h, IotDbRestQueryClient client,
        LoopIngestSettings settings, OtDeviceDirectory devices, string deviceScope) =>
        Assemble(id, h, client, LoopSettingsPlan.Uniform(settings, BackfillLoopSettings.NoLiveSource), devices, deviceScope);

    /// <summary>The fallback settings: those of a loop no live source feeds (<see cref="BackfillLoopSettings.Fallback"/>).</summary>
    public static LoopIngestSettings SettingsFor(ProfileConfig source, IEnumerable<DataSourceRow> activeSources) =>
        BackfillLoopSettings.Fallback(source, activeSources).Settings;
}
