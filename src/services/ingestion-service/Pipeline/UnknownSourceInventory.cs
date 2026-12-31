using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Traverse.IngestionService.Services;

namespace Traverse.IngestionService.Pipeline;

/// <summary>
/// In-memory aggregation for parked messages — one counter per (config, reason,
/// source), flushed to ingestion.unknown_sources periodically. Never one DB write
/// per message: a firehose of unregistered loops must not melt Postgres. A failed
/// flush puts the counts back, so nothing is lost across retries.
///
/// CHG-454: the message path hands over the raw payload and never reads it. Only the newest payload of each source is
/// turned into JSON, once per flush.
/// </summary>
public sealed partial class UnknownSourceInventory
{
    private sealed record Key(Guid ConfigId, string Reason, string SourceKey);

    private sealed class Pending
    {
        public long Count;
        public string? LastTopic;
        public byte[]? LastPayload;
        public DateTime LastSeen;
    }

    private readonly ConcurrentDictionary<Key, Pending> _pending = new();

    public void Record(Guid configId, string reason, string sourceKey, string topic, byte[] payload)
    {
        if (sourceKey.Length > 256) sourceKey = sourceKey[..256];
        var entry = _pending.GetOrAdd(new Key(configId, reason, sourceKey), _ => new Pending());
        lock (entry)
        {
            entry.Count++;
            entry.LastTopic = topic;
            entry.LastPayload = payload;
            entry.LastSeen = DateTime.UtcNow;
        }
    }

    /// <summary>Returns the accumulated rows and clears the buffer.</summary>
    public IReadOnlyList<UnknownSourceRow> DrainPending()
    {
        var rows = new List<UnknownSourceRow>();
        foreach (var key in _pending.Keys.ToArray())
        {
            if (!_pending.TryRemove(key, out var entry)) continue;
            lock (entry)
            {
                rows.Add(new UnknownSourceRow(key.ConfigId, key.Reason, key.SourceKey,
                    entry.LastSeen, entry.LastSeen, entry.Count, entry.LastTopic, entry.LastPayload is { } p ? ToJson(p) : null));
            }
        }
        return rows;
    }

    /// <summary>The payload as text the JSONB column accepts: itself when it is JSON, else {"raw": "..."}. PostgreSQL also
    /// refuses two things that are valid JSON, an escaped NUL and half a surrogate pair; those are wrapped as well.</summary>
    internal static string ToJson(byte[] payload)
    {
        var text = Encoding.UTF8.GetString(payload);
        try
        {
            using var _ = JsonDocument.Parse(payload);
            if (!RefusedByJsonb().IsMatch(text)) return text;
        }
        catch (JsonException) { /* not JSON */ }
        return JsonSerializer.Serialize(new { raw = text.Replace('\0', '\uFFFD') });
    }

    [GeneratedRegex(@"(?<!\\)(?:\\\\)*\\u(?:0000|[dD][89a-fA-F])")]
    private static partial Regex RefusedByJsonb();

    public async Task FlushAsync(IUnknownSourceStore repo, ILogger logger, CancellationToken ct)
    {
        var rows = DrainPending();
        if (rows.Count == 0) return;
        try
        {
            try { await repo.UpsertBatchAsync(rows, ct); }
            // SQLSTATE class 22 = the database refuses a value (a number too large for JSONB, for example). Trying the same
            // rows again would fail forever, so this flush keeps the counts and leaves the payloads out.
            catch (PostgresException ex) when (ex.SqlState.StartsWith("22", StringComparison.Ordinal))
            {
                logger.LogWarning("unknown_sources: a payload was refused ({Message}); {Count} rows stored without payload",
                    ex.MessageText, rows.Count);
                await repo.UpsertBatchAsync(rows.Select(r => r with { LastPayload = null }).ToList(), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("unknown_sources flush failed ({Count} rows): {Message}", rows.Count, ex.Message);
            foreach (var row in rows) // put the counts back so nothing is lost
            {
                var entry = _pending.GetOrAdd(new Key(row.ConfigId, row.Reason, row.SourceKey), _ => new Pending());
                lock (entry)
                {
                    entry.Count += row.MessageCount;
                    entry.LastTopic ??= row.LastTopic;
                    entry.LastPayload ??= row.LastPayload is { } p ? Encoding.UTF8.GetBytes(p) : null;
                    if (entry.LastSeen < row.LastSeen) entry.LastSeen = row.LastSeen;
                }
            }
        }
    }
}
