using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Traverse.IngestionService.Backfill;

/// <summary>An IoTDB REST v2 endpoint (the OT historian or ours — two instances of the same client).</summary>
public sealed record IotDbEndpoint(string RestUrl, string User, string Password);

/// <summary>
/// A query answer. <see cref="Values"/> is row-major: <c>Values[row][column]</c>, aligned with
/// <see cref="Timestamps"/> and <see cref="Columns"/> (the full expression names, e.g. <c>root.a.b.value</c>).
/// </summary>
public sealed record IotDbRows(
    IReadOnlyList<string> Columns, IReadOnlyList<long> Timestamps, IReadOnlyList<IReadOnlyList<object?>> Values)
{
    public static readonly IotDbRows Empty =
        new(Array.Empty<string>(), Array.Empty<long>(), Array.Empty<IReadOnlyList<object?>>());

    /// <summary>CHG-228 Task 1.2b: when asked for, each number or boolean cell's own JSON text (<c>Texts[row][column]</c>,
    /// null for other cells), so a value carries the same raw text the live parser keeps (OtPayloadParser: GetRawText).</summary>
    public IReadOnlyList<IReadOnlyList<string?>>? Texts { get; init; }
}

/// <summary>IoTDB refused the statement or could not be reached.</summary>
public sealed class IotDbException : Exception
{
    public IotDbException(string message, Exception? inner = null, int? code = null) : base(message, inner) { Code = code; }

    /// <summary>The <c>code</c> of a refused statement's body (e.g. 708 = row_limit exceeded); null for a transport error.
    /// 708 and the other 4xx/7xx codes are permanent: only a timeout, a dropped connection or HTTP 5xx is transient.</summary>
    public int? Code { get; }

    /// <summary>CHG-245 (F1): the statement ran past the client's statement timeout (the preview's 10 s).</summary>
    public bool IsStatementTimeout => InnerException is TimeoutException;

    /// <summary>A select over a path IoTDB has never seen is "no rows", not an outage.</summary>
    public bool IsMissingPath =>
        Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
        || (Message.Contains("not exist", StringComparison.OrdinalIgnoreCase)
            && Message.Contains("path", StringComparison.OrdinalIgnoreCase));

    /// <summary>CHG-228 final review I4: worth trying again - IoTDB unreachable (a dropped connection), a timeout (the
    /// HttpClient's or IoTDB's own "query is time out"), or a busy gateway (HTTP 408, 429, 502, 503, 504).</summary>
    public bool IsTransient =>
        InnerException is HttpRequestException or IOException or TimeoutException or OperationCanceledException
        || Message.StartsWith("IoTDB unreachable", StringComparison.Ordinal)
        || Message.Contains("time out", StringComparison.OrdinalIgnoreCase)
        || Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
        || Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
        || BusyHttp.Any(code => Message.StartsWith($"IoTDB HTTP {code}", StringComparison.Ordinal));

    private static readonly int[] BusyHttp = { 408, 429, 502, 503, 504 };
}

/// <summary>
/// CHG-245 (rca-F F2): one in-flight limit per IoTDB endpoint for the whole service, shared by the preview, the runner, the
/// automatic backfill and the daily check, so features running together cannot stack load on the shared VM (the OT IoTDB
/// is another product's production historian). Keyed by REST URL; the first size asked for an endpoint stays.
/// </summary>
public static class IotDbGates
{
    public const int OtMaxInFlight = 4;
    public const int OursMaxInFlight = 8;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    public static SemaphoreSlim For(string restUrl, int maxInFlight) =>
        Gates.GetOrAdd(restUrl.Trim().TrimEnd('/'), _ => new SemaphoreSlim(maxInFlight, maxInFlight));
}

/// <summary>
/// CHG-228 — minimal IoTDB REST v2 client (<c>/rest/v2/query</c>, <c>/rest/v2/nonQuery</c>, basic auth); also reads SHOW
/// answers (<see cref="ColumnAsync"/>).
/// The reply shape (column-oriented <c>expressions[]</c>, <c>timestamps[]</c>, <c>values[col][row]</c>) is the
/// one cplm-api's IotDbReadClient parses; it is flipped to row-major here.
/// </summary>
public sealed class IotDbRestQueryClient
{
    private readonly HttpClient _http;
    private readonly IotDbEndpoint _endpoint;
    private readonly string _auth;

    private readonly IotDbTimeGuard _guard;
    private readonly TimeSpan? _statementTimeout;
    private readonly SemaphoreSlim? _gate;

    public IotDbRestQueryClient(HttpClient http, IotDbEndpoint endpoint, IotDbTimeGuard? guard = null,
        TimeSpan? statementTimeout = null, SemaphoreSlim? gate = null)
    {
        _http = http;
        _endpoint = endpoint;
        _guard = guard ?? new IotDbTimeGuard();
        _statementTimeout = statementTimeout;
        _gate = gate;
        _auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{endpoint.User}:{endpoint.Password}"));
    }

    /// <summary>CHG-245 (F1): the same client with every statement cut off after <paramref name="timeout"/>; it then
    /// throws an <see cref="IotDbException"/> with <see cref="IotDbException.IsStatementTimeout"/>. The preview uses it
    /// (10 s), so one stalled statement cannot use up the proxy's 60 s; the runner keeps the HttpClient's own timeout.</summary>
    public IotDbRestQueryClient WithStatementTimeout(TimeSpan timeout) => new(_http, _endpoint, _guard, timeout, _gate);

    /// <summary>The statement timeout of this client, if any (the device directory bounds a caller's wait with it).</summary>
    public TimeSpan? StatementTimeout => _statementTimeout;

    /// <summary>CHG-245 (F2): the same client sharing the endpoint's in-flight limit (<see cref="IotDbGates"/>). The wait
    /// for a free place does not count towards the statement timeout; the caller's token still bounds it.</summary>
    public IotDbRestQueryClient WithGate(SemaphoreSlim gate) => new(_http, _endpoint, _guard, _statementTimeout, gate);

    /// <summary>Rows per page of every history read (the server's own default, 10000, fails a full page: see
    /// <see cref="DefaultRowLimit"/>).</summary>
    public const int DefaultPageRows = 50000;

    /// <summary>IoTDB 1.3.2 refuses ANY answer with row_limit rows or more (code 708, default 10000), so every request
    /// states one - and REST builds the whole answer on the server heap (the lab DataNode died of OOM on one big page; at
    /// the plant the OT IoTDB is another product's production historian), so the cap is kept small: never above
    /// <see cref="MaxRowLimit"/> (the client throws ArgumentOutOfRangeException).</summary>
    public const int MaxRowLimit = DefaultPageRows + 1;

    /// <summary>row_limit of a SHOW DEVICES listing under a prefix (the answer is a few hundred rows). A bigger
    /// listing fails with 708, loudly; the cap is not raised.</summary>
    public const int ListingRowLimit = 10_001;

    /// <summary>row_limit of a GROUP BY 1h count (one row per hour: about 416 days fit).</summary>
    public const int HourlyRowLimit = 10_001;

    /// <param name="rowLimit">The statement's LIMIT + 1 (IoTDB rejects a result of exactly row_limit rows). Null = taken
    /// from the statement's trailing <c>LIMIT k</c>; a statement with no LIMIT must pass its own, justified, limit.</param>
    public async Task<IotDbRows> QueryAsync(string sql, CancellationToken ct, int? rowLimit = null) =>
        Parse(await PostAsync("query", sql, ct, RowLimitFor(sql, rowLimit)));

    /// <summary>The same client (connection, credentials) judging time bounds in the server's own unit (ms, us or ns).</summary>
    public IotDbRestQueryClient WithTimePrecision(string? precision) =>
        new(_http, _endpoint, _guard.WithPrecision(precision), _statementTimeout, _gate);

    /// <summary>The oldest time a statement may reach back to, in the server's unit (now - MaxLookbackDays).</summary>
    public long LookbackFloorRaw => _guard.FloorRaw;

    internal static int RowLimitFor(string sql, int? rowLimit)
    {
        var limit = rowLimit;
        if (limit is null)
        {
            var m = System.Text.RegularExpressions.Regex.Match(sql, @"(?<![A-Za-z_])LIMIT[ ]+([0-9]+)[ ]*;?[ ]*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success)
                throw new ArgumentException("a query without a LIMIT needs an explicit rowLimit: " + Trim(sql), nameof(rowLimit));
            limit = int.Parse(m.Groups[1].Value) + 1;
        }
        if (limit is < 1 or > MaxRowLimit)
            throw new ArgumentOutOfRangeException(nameof(rowLimit), limit, $"row_limit must be 1..{MaxRowLimit}");
        return limit.Value;
    }

    /// <summary>As <see cref="QueryAsync(string, CancellationToken)"/>; <paramref name="keepValueText"/> also fills
    /// <see cref="IotDbRows.Texts"/> (the OT history reader asks for it, other callers do not pay for it).</summary>
    public async Task<IotDbRows> QueryAsync(string sql, bool keepValueText, CancellationToken ct, int? rowLimit = null) =>
        Parse(await PostAsync("query", sql, ct, RowLimitFor(sql, rowLimit)), keepValueText);

    /// <summary>CHG-228 Task 1.2b: one text column of a SHOW answer, e.g. the Device column of SHOW DEVICES.</summary>
    public async Task<IReadOnlyList<string>> ColumnAsync(string sql, string column, CancellationToken ct, int rowLimit = ListingRowLimit) =>
        ParseColumn(await PostAsync("query", sql, ct, RowLimitFor(sql, rowLimit)), column);

    /// <summary>A SHOW answer carries <c>column_names</c> and column-major <c>values</c> and no timestamps
    /// (historian-bff's IoTDbWarmupService reads the same shape). The column is found by name, else the first.</summary>
    public static IReadOnlyList<string> ParseColumn(string json, string column)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("code", out _))
        {
            var obj = root.ValueKind == JsonValueKind.Object;
            throw new IotDbException($"IoTDB {(obj ? CodeText(root) : "?")}: {(obj ? Message(root) : null) ?? Trim(json)}",
                code: obj ? CodeOf(root) : null);
        }
        var names = new List<string>();
        foreach (var key in new[] { "column_names", "expressions" })
            if (names.Count == 0 && root.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Array)
                names.AddRange(n.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : ""));
        var index = names.FindIndex(n => string.Equals(n, column, StringComparison.OrdinalIgnoreCase));
        if (index < 0 && names.Count > 1) throw new IotDbException($"IoTDB reply has no {column} column: " + Trim(json));
        if (!root.TryGetProperty("values", out var vs) || vs.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        var col = Math.Max(index, 0) < vs.GetArrayLength() ? vs[Math.Max(index, 0)] : default;
        return col.ValueKind != JsonValueKind.Array
            ? Array.Empty<string>()
            : col.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
    }

    /// <summary>row_limit of a SELECT ... INTO: the answer is one row per source/target pair with its written count
    /// (never the data), so 8 columns answer 8 rows; 64 leaves room and stays far below the 708 refusal.</summary>
    public const int IntoRowLimit = 64;

    /// <summary>CHG-228 Task 1.2i: runs a <c>SELECT ... INTO</c>. IoTDB 1.3.2 executes it only on <c>/rest/v2/query</c>
    /// (the statement is a query; /nonQuery answers 301 EXECUTE_STATEMENT_ERROR to every query-type statement). A
    /// success answers the written counts, an error answers <c>{"code":n,...}</c>; any code other than 200 throws.</summary>
    public async Task SelectIntoAsync(string sql, CancellationToken ct)
    {
        var json = await PostAsync("query", sql, ct, IntoRowLimit);
        ThrowIfError(json);
    }

    private async Task<string> PostAsync(string verb, string sql, CancellationToken ct, int? rowLimit = null)
    {
        _guard.Check(sql);   // query or nonQuery: an absurd or open time range never leaves the process
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint.RestUrl.TrimEnd('/')}/rest/v2/{verb}")
        {
            Content = new StringContent(rowLimit is { } n ? JsonSerializer.Serialize(new { sql, row_limit = n }) : JsonSerializer.Serialize(new { sql }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _auth);
        var acquired = false;
        CancellationTokenSource? statement = null;
        try
        {
            // CHG-245 (F2): the endpoint's in-flight limit. Taken inside the try and released only when taken (review
            // M-13): the gate is static per endpoint, so a lost place would be lost for good.
            if (_gate is not null)
            {
                await _gate.WaitAsync(ct);
                acquired = true;
            }
            statement = _statementTimeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
            statement?.CancelAfter(_statementTimeout!.Value);   // started once a place is free
            var token = statement?.Token ?? ct;
            using var res = await _http.SendAsync(req, token);
            var body = await res.Content.ReadAsStringAsync(token);
            if (!res.IsSuccessStatusCode && !LooksLikeIotDbError(body))
                throw new IotDbException($"IoTDB HTTP {(int)res.StatusCode}: {Trim(body)}");
            return body;
        }
        catch (HttpRequestException ex)
        {
            throw new IotDbException("IoTDB unreachable: " + ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (statement is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
        {
            throw StatementTimedOut(_statementTimeout!.Value, ex);
        }
        finally
        {
            statement?.Dispose();
            if (acquired) _gate!.Release();
        }
    }

    /// <summary>A statement past its timeout. The text can reach the screen (a run's note), so it names no backend
    /// (review M-3); <see cref="IotDbException.IsStatementTimeout"/> tells it apart.</summary>
    internal static IotDbException StatementTimedOut(TimeSpan timeout, Exception inner) =>
        new($"The history did not answer within {timeout.TotalSeconds:0.#} s", new TimeoutException(inner.Message, inner));

    private static bool LooksLikeIotDbError(string body) => body.Contains("\"code\"", StringComparison.Ordinal);

    private static void ThrowIfError(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        // A successful SELECT INTO answers its written counts (no code); an error answers {"code":n,...}.
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 200)
            throw new IotDbException($"IoTDB {code}: {Message(root) ?? Trim(json)}", code: CodeOf(root));
    }

    public static IotDbRows Parse(string json, bool keepValueText = false)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        if (root.ValueKind != JsonValueKind.Object) throw new IotDbException("unexpected IoTDB reply: " + Trim(json));

        // Any code other than 200, or a body with no timestamps, is a refusal: never "no data" (708 = row_limit exceeded).
        if (!root.TryGetProperty("timestamps", out var ts) || (CodeOf(root) is { } rc && rc != 200)
            || (root.TryGetProperty("code", out _) && CodeOf(root) is null))
            throw new IotDbException($"IoTDB {CodeText(root)}: {Message(root) ?? Trim(json)}", code: CodeOf(root));
        if (ts.ValueKind != JsonValueKind.Array) return IotDbRows.Empty;

        var names = new List<string>();
        if (root.TryGetProperty("expressions", out var ex) && ex.ValueKind == JsonValueKind.Array)
            names.AddRange(ex.EnumerateArray().Select(e => e.GetString() ?? ""));
        var cols = new List<JsonElement>();
        if (root.TryGetProperty("values", out var vs) && vs.ValueKind == JsonValueKind.Array)
            cols.AddRange(vs.EnumerateArray());

        var stamps = new List<long>(ts.GetArrayLength());
        var rows = new List<IReadOnlyList<object?>>(ts.GetArrayLength());
        var texts = keepValueText ? new List<IReadOnlyList<string?>>(ts.GetArrayLength()) : null;
        var r = 0;
        foreach (var t in ts.EnumerateArray())
        {
            stamps.Add(t.GetInt64());
            var row = new object?[Math.Max(names.Count, cols.Count)];
            var text = keepValueText ? new string?[row.Length] : null;
            for (var ci = 0; ci < cols.Count; ci++)
            {
                var col = cols[ci];
                if (col.ValueKind != JsonValueKind.Array || r >= col.GetArrayLength()) continue;
                row[ci] = Value(col[r]);
                if (text is not null && col[r].ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    text[ci] = col[r].GetRawText();
            }
            rows.Add(row);
            texts?.Add(text!);
            r++;
        }
        return new IotDbRows(names, stamps, rows) { Texts = texts };
    }

    private static object? Value(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
        JsonValueKind.String => v.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static int? CodeOf(JsonElement root) =>
        root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : null;

    private static string CodeText(JsonElement root) => root.TryGetProperty("code", out var c) ? c.ToString() : "?";

    private static string? Message(JsonElement root) =>
        root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300] + "...";
}
