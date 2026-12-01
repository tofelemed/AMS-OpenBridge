using System.Collections.Concurrent;
using System.Text;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.2b: finds a loop's device on the OT side for a <c>&lt;prefix&gt;.**.{loop}</c> path pattern. The plant's
/// devices are <c>root.traverse.ua.cpa[.&lt;Unit&gt;].&lt;Loop&gt;</c> with unit names unlike ours, so one
/// <c>SHOW DEVICES &lt;prefix&gt;.**</c> lists them all (any depth, including directly under the prefix) and a loop is matched
/// on the device's last node, exactly and case-sensitively, to the registry loop id. The listing is cached per data
/// source and prefix for an hour (one singleton for the service; a reader is built per preview or run), so a preview of
/// 100 loops costs one SHOW DEVICES. A failed listing is not cached, and an EMPTY one (a reader user without schema
/// rights sees no devices) is kept for a minute only, so a right granted later takes effect at once (CHG-228 Task 1.2c).
/// The cache scope includes a hash of the source's user and password, so editing a credential lists again.
/// </summary>
public sealed class OtDeviceDirectory
{
    public const string NotFound = "Not found on the OT side";
    public const string FoundTwice = "Found twice on the OT side";
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(1);
    public static readonly TimeSpan EmptyRefreshEvery = TimeSpan.FromMinutes(1);

    private sealed record Listing(DateTimeOffset LoadedAt, IReadOnlyDictionary<string, IReadOnlyList<string>> ByLoop);

    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Listing> _listings = new(StringComparer.Ordinal);
    /// <summary>CHG-245 (F4): the listing being read right now per key, so concurrent cold callers (a Check, the runner, the
    /// automatic backfill) share one SHOW DEVICES.</summary>
    private readonly ConcurrentDictionary<string, Task<Listing>> _loading = new(StringComparer.Ordinal);

    public OtDeviceDirectory(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>The cache scope of one data source: id, address and a hash of user and password (never the password).</summary>
    public static string ScopeOf(Guid configId, string restUrl, string? user, string? password) =>
        $"{configId}|{restUrl}|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes((user ?? "") + "|" + (password ?? ""))))[..16];

    /// <summary>The devices under <paramref name="prefix"/> whose last node is <paramref name="loopId"/>, as SQL-safe
    /// paths: none (not on the OT side), one, or several (found twice). <paramref name="scope"/> names the data source.</summary>
    public async Task<IReadOnlyList<string>> DevicesOfAsync(string scope, string prefix, string loopId,
        IotDbRestQueryClient client, CancellationToken ct)
    {
        var key = scope + "|" + prefix;
        var now = _clock.GetUtcNow();
        if (!_listings.TryGetValue(key, out var listing) || now - listing.LoadedAt >= (listing.ByLoop.Count == 0 ? EmptyRefreshEvery : RefreshEvery))
            listing = await ListOnceAsync(key, prefix, now, client, ct);
        return listing.ByLoop.TryGetValue(loopId, out var found) ? found : Array.Empty<string>();
    }

    /// <summary>The time one shared SHOW DEVICES may take. It is the listing's own limit, never a caller's.</summary>
    public static readonly TimeSpan ListingTimeout = TimeSpan.FromSeconds(30);

    /// <summary>One SHOW DEVICES per key at a time. Review M-12: the listing runs on its own (no caller's token,
    /// <see cref="ListingTimeout"/> as its statement limit), so one caller's cancel or time-out never reaches the others.
    /// Each caller only stops waiting: on its own token, or after its client's statement timeout (the preview's 10 s),
    /// which it sees as a statement time-out. A failed listing is not kept, so the next call lists again.</summary>
    private async Task<Listing> ListOnceAsync(string key, string prefix, DateTimeOffset now, IotDbRestQueryClient client,
        CancellationToken ct)
    {
        var mine = new TaskCompletionSource<Listing>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = _loading.GetOrAdd(key, mine.Task);
        if (shared == mine.Task) _ = ListAsync(key, prefix, now, client.WithStatementTimeout(ListingTimeout), mine);
        try
        {
            return client.StatementTimeout is { } limit ? await shared.WaitAsync(limit, ct) : await shared.WaitAsync(ct);
        }
        catch (TimeoutException ex) when (client.StatementTimeout is not null)   // this caller's wait, not the listing
        {
            throw IotDbRestQueryClient.StatementTimedOut(client.StatementTimeout!.Value, ex);
        }
    }

    /// <summary>The shared listing itself; it completes <paramref name="done"/> and never throws.</summary>
    private async Task ListAsync(string key, string prefix, DateTimeOffset now, IotDbRestQueryClient client,
        TaskCompletionSource<Listing> done)
    {
        try
        {
            var devices = await client.ColumnAsync($"SHOW DEVICES {prefix}.{OtIotDbLayout.AnyLevels}", "Device", CancellationToken.None);
            var listing = new Listing(now, Index(devices));
            _listings[key] = listing;
            done.SetResult(listing);
        }
        catch (Exception ex)
        {
            done.SetException(ex);
            _ = done.Task.Exception;   // observed: every caller may have stopped waiting
        }
        finally
        {
            _loading.TryRemove(new KeyValuePair<string, Task<Listing>>(key, done.Task));
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Index(IEnumerable<string> devices)
    {
        var byLoop = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            // The answer is spliced back into SQL: re-render every node (back-quoting the unusual) and drop anything
            // that is not a root.* path of non-empty nodes.
            if (Nodes(device) is not { Count: > 1 } nodes || nodes[0] != "root" || nodes.Any(n => n.Length == 0)) continue;
            if (!byLoop.TryGetValue(nodes[^1], out var list)) byLoop[nodes[^1]] = list = new List<string>();
            list.Add(string.Join('.', nodes.Select(OtIotDbLayout.Node)));
        }
        return byLoop.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Distinct().ToList(), StringComparer.Ordinal);
    }

    /// <summary>Splits an IoTDB path into raw node names: a back-quoted node may hold dots, and `` is one back-quote.
    /// Null when a back-quote is not closed or is followed by anything but a dot.</summary>
    internal static List<string>? Nodes(string path)
    {
        var nodes = new List<string>();
        var node = new StringBuilder();
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '.') { nodes.Add(node.ToString()); node.Clear(); continue; }
            if (path[i] != '`' || node.Length > 0) { node.Append(path[i]); continue; }
            for (i++; ; i++)
            {
                if (i >= path.Length) return null;
                if (path[i] != '`') { node.Append(path[i]); continue; }
                if (i + 1 < path.Length && path[i + 1] == '`') { node.Append('`'); i++; continue; }
                break;
            }
            if (i + 1 < path.Length && path[i + 1] != '.') return null;
        }
        nodes.Add(node.ToString());
        return nodes;
    }
}

/// <summary>CHG-228 Task 1.2c: a read found its loop's device missing or doubled (the listing refreshed after the
/// pre-check passed). The runner skips the loop with <see cref="Reason"/> instead of failing the run.</summary>
public sealed class OtDeviceUnresolvedException : InvalidOperationException
{
    public string Reason { get; }
    public OtDeviceUnresolvedException(string loopId, string reason) : base($"{loopId}: {reason}") => Reason = reason;
}
