using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Backfill;

/// <summary>An opened OT historian data source: its reader, its path layout and the joiner settings to replay with.</summary>
public sealed record BackfillSource(Guid DataSourceId, IOtHistorySource History, OtIotDbLayout Layout, LoopIngestSettings Settings);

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

    public BackfillSourceFactory(DataSourceRepository repo, CredentialCipher cipher, IHttpClientFactory http,
        OtDeviceDirectory devices)
    {
        _repo = repo;
        _cipher = cipher;
        _http = http;
        _devices = devices;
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
        var client = new IotDbRestQueryClient(http, new IotDbEndpoint(restUrl, row.Username, password)).WithTimePrecision(h.TimestampPrecision ?? "ms");
        return Assemble(row.ConfigId, h, client, SettingsFor(profile, await _repo.ListAsync(activeOnly: true)), _devices,
            OtDeviceDirectory.ScopeOf(row.ConfigId, restUrl, row.Username, password));
    }

    /// <summary>The reader, layout and replay settings of one IOTDB source. Task 1.2b: a pattern without {param} reads the
    /// measurements param_roles names; a ** pattern's devices are cached per data source (keyed by its id, address and a
    /// credential hash, so an edit lists again). CHG-228 final review C1 (ruling a): a source without a quality series
    /// stamps its quality_when_absent on every point; for GOOD the replay decodes under STRING_ENUM, whose token "GOOD"
    /// is, so the tuple, the historian and Flink see GOOD whatever protocol the live source declares.</summary>
    public static BackfillSource Assemble(Guid id, IotDbHistoryConfig h, IotDbRestQueryClient client,
        LoopIngestSettings settings, OtDeviceDirectory devices, string deviceScope)
    {
        var layout = new OtIotDbLayout(h.PathTemplate!, h.TimestampPrecision ?? "ms");
        var noQualitySeries = layout.ParameterIsMeasurement || string.IsNullOrWhiteSpace(h.QualityMeasurement);
        var assumed = noQualitySeries ? AbsentQuality.Normalize(h.QualityWhenAbsent) ?? AbsentQuality.Good : null;
        var history = new OtHistorySource(client, layout, h.ValueMeasurement ?? "value", h.QualityMeasurement,
            h.PageRows ?? IotDbRestQueryClient.DefaultPageRows, settings.ParamRoles, devices, deviceScope, assumed);
        if (assumed == AbsentQuality.Good) settings = settings with { QualityProtocol = QualityProtocol.STRING_ENUM };
        return new BackfillSource(id, history, layout, settings);
    }

    /// <summary>The joiner settings a backfill replays with, so a sample is the one live would have built: the history
    /// source's own loop_ingest if it has one, else the oldest active live loop source's (its grid, roles, mode
    /// vocabulary and quality protocol), else the defaults.</summary>
    public static LoopIngestSettings SettingsFor(ProfileConfig source, IEnumerable<DataSourceRow> activeSources)
    {
        if (source.LoopIngest is { } own) return own.Resolve();
        var live = activeSources
            .Where(r => r.IsActive && r.ProfileType == LoopSourceConflicts.LoopProfile)
            .OrderBy(r => r.CreatedAt)
            .Select(r => ProfileConfig.FromJson(r.ProfileConfig).LoopIngest)
            .FirstOrDefault(li => li is not null);
        return (live ?? new LoopIngestConfig()).Resolve();
    }
}
