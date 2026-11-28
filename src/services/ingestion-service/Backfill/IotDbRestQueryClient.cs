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
    public IotDbException(string message, Exception? inner = null) : base(message, inner) { }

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

    public IotDbRestQueryClient(HttpClient http, IotDbEndpoint endpoint)
    {
        _http = http;
        _endpoint = endpoint;
        _auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{endpoint.User}:{endpoint.Password}"));
    }

    public async Task<IotDbRows> QueryAsync(string sql, CancellationToken ct) =>
        Parse(await PostAsync("query", sql, ct));

    /// <summary>As <see cref="QueryAsync(string, CancellationToken)"/>; <paramref name="keepValueText"/> also fills
    /// <see cref="IotDbRows.Texts"/> (the OT history reader asks for it, other callers do not pay for it).</summary>
    public async Task<IotDbRows> QueryAsync(string sql, bool keepValueText, CancellationToken ct) =>
        Parse(await PostAsync("query", sql, ct), keepValueText);

    /// <summary>CHG-228 Task 1.2b: one text column of a SHOW answer, e.g. the Device column of SHOW DEVICES.</summary>
    public async Task<IReadOnlyList<string>> ColumnAsync(string sql, string column, CancellationToken ct) =>
        ParseColumn(await PostAsync("query", sql, ct), column);

    /// <summary>A SHOW answer carries <c>column_names</c> and column-major <c>values</c> and no timestamps
    /// (historian-bff's IoTDbWarmupService reads the same shape). The column is found by name, else the first.</summary>
    public static IReadOnlyList<string> ParseColumn(string json, string column)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("code", out _))
        {
            var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var c) ? c.ToString() : "?";
            throw new IotDbException($"IoTDB {code}: {(root.ValueKind == JsonValueKind.Object ? Message(root) : null) ?? Trim(json)}");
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

    public async Task NonQueryAsync(string sql, CancellationToken ct)
    {
        var json = await PostAsync("nonQuery", sql, ct);
        ThrowIfError(json);
    }

    private async Task<string> PostAsync(string verb, string sql, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint.RestUrl.TrimEnd('/')}/rest/v2/{verb}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { sql }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _auth);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode && !LooksLikeIotDbError(body))
                throw new IotDbException($"IoTDB HTTP {(int)res.StatusCode}: {Trim(body)}");
            return body;
        }
        catch (HttpRequestException ex)
        {
            throw new IotDbException("IoTDB unreachable: " + ex.Message, ex);
        }
    }

    private static bool LooksLikeIotDbError(string body) => body.Contains("\"code\"", StringComparison.Ordinal);

    private static void ThrowIfError(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        // A successful nonQuery answers {"code":200,"message":"SUCCESS_STATUS"}.
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 200)
            throw new IotDbException($"IoTDB {code}: {Message(root) ?? Trim(json)}");
    }

    public static IotDbRows Parse(string json, bool keepValueText = false)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new IotDbException("unparseable IoTDB reply: " + Trim(json)); }
        if (root.ValueKind != JsonValueKind.Object) throw new IotDbException("unexpected IoTDB reply: " + Trim(json));

        if (!root.TryGetProperty("timestamps", out var ts) || root.TryGetProperty("code", out _))
        {
            var code = root.TryGetProperty("code", out var c) ? c.ToString() : "?";
            throw new IotDbException($"IoTDB {code}: {Message(root) ?? Trim(json)}");
        }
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

    private static string? Message(JsonElement root) =>
        root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300] + "...";
}
