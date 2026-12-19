using Dapper;
using Npgsql;

namespace Traverse.CplmApi.Services.Instruments;

/// <summary>Loop types H1: the shared reads of the catalogue, the links and the states (plant size: hundreds of rows).</summary>
public static class InstrumentReadSql
{
    public const string DeviceColumns = """
        tag_key AS TagKey, tag_name AS TagName, device_id AS DeviceId, device_type_code AS DeviceTypeCode,
        manufacturer_name AS ManufacturerName, model_number AS ModelNumber, protocol AS Protocol, area_id AS AreaId,
        unit_id AS UnitId, lifecycle_status AS LifecycleStatus, imported_health AS ImportedHealth,
        imported_health_at AS ImportedHealthAt
        """;

    public const string LinkColumns = """
        link_id AS LinkId, loop_id AS LoopId, signal_role AS SignalRole, tag_key AS TagKey, link_kind AS LinkKind,
        valid_from AS ValidFrom, valid_to AS ValidTo, origin AS Origin, note AS Note, created_by AS CreatedBy,
        created_at AS CreatedAt, ended_by AS EndedBy, ended_at AS EndedAt
        """;

    public const string OpenLinkFilter = "valid_from <= NOW() AND (valid_to IS NULL OR valid_to > NOW())";

    public static async Task<Dictionary<string, InstrumentRecord>> CatalogueAsync(NpgsqlConnection conn, NpgsqlTransaction? tx = null) =>
        (await conn.QueryAsync<DeviceRow>($"SELECT {DeviceColumns} FROM cpm.instrument", transaction: tx))
            .Select(r => r.ToRecord()).ToDictionary(d => d.TagKey, StringComparer.Ordinal);

    public static async Task<HashSet<string>> InLastImportAsync(NpgsqlConnection conn, NpgsqlTransaction? tx = null) =>
        (await conn.QueryAsync<string>("SELECT tag_key FROM cpm.instrument WHERE in_last_import", transaction: tx))
            .ToHashSet(StringComparer.Ordinal);

    public static async Task<InstrumentRecord?> DeviceAsync(NpgsqlConnection conn, string tagKey, NpgsqlTransaction? tx = null) =>
        (await conn.QueryAsync<DeviceRow>($"SELECT {DeviceColumns} FROM cpm.instrument WHERE tag_key = @tagKey", new { tagKey }, tx))
            .Select(r => r.ToRecord()).FirstOrDefault();

    public static async Task<List<InstrumentLinkView>> OpenLinksAsync(NpgsqlConnection conn, string? loopId = null) =>
        (await conn.QueryAsync<InstrumentLinkView>($"""
            SELECT {LinkColumns} FROM cpm.instrument_link
            WHERE {OpenLinkFilter} AND (@loopId::text IS NULL OR lower(loop_id) = lower(@loopId))
            ORDER BY loop_id, signal_role, valid_from
            """, new { loopId })).ToList();

    public static async Task<Dictionary<string, DeviceState>> StatesAsync(NpgsqlConnection conn)
    {
        var map = new Dictionary<string, DeviceState>(StringComparer.Ordinal);
        foreach (var row in await conn.QueryAsync<StateRow>("""
            SELECT tag_key AS TagKey, state AS State, state_since AS StateSince, state_source AS StateSource,
                   last_real_at AS LastRealAt, no_comm AS NoComm, no_comm_since AS NoCommSince, fault_code AS FaultCode,
                   fault_description AS FaultDescription, fault_cause AS FaultCause, fault_remedy AS FaultRemedy,
                   last_event_id AS LastEventId, relay AS Relay, prm_tag_name AS PrmTagName, prm_device_type AS PrmDeviceType,
                   first_seen_at AS FirstSeenAt, last_received_at AS LastReceivedAt, message_count AS MessageCount
            FROM cpm.instrument_state
            """))
            map[row.TagKey] = new DeviceState(row.State, row.StateSince, row.StateSource, row.LastRealAt, row.NoComm, row.NoCommSince,
                row.FaultCode, row.FaultDescription, row.FaultCause, row.FaultRemedy, row.LastEventId, row.Relay, row.PrmTagName,
                row.PrmDeviceType, row.FirstSeenAt, row.LastReceivedAt, row.MessageCount);
        return map;
    }

    /// <summary>The device state as the API shows it; null = never reported and nothing imported ("not checked").
    /// CHG-412: observation time apart from receipt time, the freshness basis and - with <paramref name="now"/> - the
    /// wall-clock age of the last observation (live screen only).</summary>
    public static InstrumentStateView? View(DeviceState? s, DateTime? now = null)
    {
        if (s is null || (s.State is null && !s.NoComm) && s.FirstSeenAt is null) return null;
        var observed = s.StateSource == PrmStateRule.SourcePrm ? s.LastRealAt : s.StateSince;
        return new InstrumentStateView(s.State, s.StateSince, s.StateSource, s.NoComm, s.NoCommSince, s.FaultCode, s.FaultDescription,
            s.FaultCause, s.FaultRemedy, s.FirstSeenAt, s.LastReceivedAt)
        {
            LastObservedAt = observed,
            FreshnessBasis = s.StateSource switch
            {
                PrmStateRule.SourcePrm => "CHANGE_ONLY",
                PrmStateRule.SourceImport => "IMPORTED",
                _ => null,
            },
            ObservationAgeSeconds = now is { } n && observed is { } o ? Math.Max(0, (n - o).TotalSeconds) : null,
        };
    }

    private sealed class DeviceRow
    {
        public string TagKey { get; set; } = "";
        public string TagName { get; set; } = "";
        public string? DeviceId { get; set; }
        public string? DeviceTypeCode { get; set; }
        public string? ManufacturerName { get; set; }
        public string? ModelNumber { get; set; }
        public string? Protocol { get; set; }
        public string? AreaId { get; set; }
        public string? UnitId { get; set; }
        public string? LifecycleStatus { get; set; }
        public string? ImportedHealth { get; set; }
        public DateTime? ImportedHealthAt { get; set; }

        public InstrumentRecord ToRecord() => new(TagKey, TagName, DeviceId, DeviceTypeCode, ManufacturerName, ModelNumber, Protocol,
            AreaId, UnitId, LifecycleStatus, ImportedHealth, ImportedHealthAt);
    }

    private sealed class StateRow
    {
        public string TagKey { get; set; } = "";
        public string? State { get; set; }
        public DateTime? StateSince { get; set; }
        public string? StateSource { get; set; }
        public DateTime? LastRealAt { get; set; }
        public bool NoComm { get; set; }
        public DateTime? NoCommSince { get; set; }
        public string? FaultCode { get; set; }
        public string? FaultDescription { get; set; }
        public string? FaultCause { get; set; }
        public string? FaultRemedy { get; set; }
        public string? LastEventId { get; set; }
        public string? Relay { get; set; }
        public string? PrmTagName { get; set; }
        public string? PrmDeviceType { get; set; }
        public DateTime? FirstSeenAt { get; set; }
        public DateTime? LastReceivedAt { get; set; }
        public int MessageCount { get; set; }
    }
}
