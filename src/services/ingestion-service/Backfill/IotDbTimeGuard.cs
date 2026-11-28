using System.Text.RegularExpressions;

namespace Traverse.IngestionService.Backfill;

/// <summary>
/// CHG-228 Task 1.2d round 3: a client-side range guard. IoTDB 1.3 plans a time range by walking its 7-day partition
/// slots, so a bound such as 0 or long.MaxValue/2 means billions of slots and ran the lab DataNode out of heap; the OT
/// IoTDB is another product's production historian. Every statement that carries a time condition must bound BOTH ends
/// with literal numbers, each inside [now - <see cref="MaxLookbackDays"/>, now + 1 day]; anything else throws before it
/// is sent. Fail closed (fix round 1): any whitespace is accepted; <c>time &gt;= a</c>, <c>time &lt; b</c>, <c>time = a</c>,
/// <c>time BETWEEN a AND b</c> and <c>GROUP BY ([a,b), 1h)</c> (also <c>[a,b]</c>) are understood; a time predicate or
/// GROUP BY range in any other form (now(), an expression, IN, !=, ...) is refused, never passed through.
/// </summary>
public sealed class IotDbTimeGuard
{
    public const int StandardLookbackDays = 400;

    /// <summary>Process-wide default (400 days); Program sets it from <c>IotDb:MaxLookbackDays</c>.</summary>
    public static int DefaultMaxLookbackDays { get; set; } = StandardLookbackDays;

    private static readonly TimeSpan Slack = TimeSpan.FromHours(1);   // a floor computed a moment ago still passes
    private const string Num = @"(-?[0-9]+)(?![A-Za-z0-9_.(])(?!\s*[-+*/%])";
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Anything that looks like a time predicate: the word time (not part of a longer name) followed by a comparison.
    private static readonly Regex Predicate = new(
        @"(?<![A-Za-z0-9_.`])time(?![A-Za-z0-9_`])\s*(>=|<=|<>|!=|>|<|=|between(?![A-Za-z0-9_])|in(?=[\s(]))", O);
    private static readonly Regex Simple = new(@"^(>=|>|<=|<|=)\s*" + Num, O);
    private static readonly Regex Between = new(@"^between\s+" + Num + @"\s+and\s+" + Num, O);
    private static readonly Regex GroupAny = new(@"GROUP\s+BY\s*\(", O);
    private static readonly Regex GroupClosed = new(@"^GROUP\s+BY\s*\(\s*\[\s*" + Num + @"\s*,\s*" + Num + @"\s*[\)\]]", O);
    private static readonly Regex NowCall = new(@"(?<![A-Za-z0-9_])now\s*\(", O);

    private readonly TimeProvider _time;
    private readonly long _perMs;

    public int MaxLookbackDays { get; }

    /// <param name="precision">The server's timestamp unit: ms (default), us or ns.</param>
    public IotDbTimeGuard(TimeProvider? time = null, int? maxLookbackDays = null, string? precision = "ms")
    {
        _time = time ?? TimeProvider.System;
        MaxLookbackDays = maxLookbackDays is > 0 ? maxLookbackDays.Value : DefaultMaxLookbackDays;
        _perMs = precision switch { "us" => 1_000, "ns" => 1_000_000, _ => 1 };
    }

    public IotDbTimeGuard WithPrecision(string? precision) => new(_time, MaxLookbackDays, precision);

    /// <summary>The oldest permitted time in the server's unit: the lower bound for "from the start" reads (seed reads).</summary>
    public long FloorRaw => _time.GetUtcNow().AddDays(-MaxLookbackDays).ToUnixTimeMilliseconds() * _perMs;

    /// <summary>Throws ArgumentOutOfRangeException unless every time bound of the statement is a literal inside the
    /// window and both ends are bounded. A statement with no time condition (SHOW ...) passes.</summary>
    public void Check(string sql)
    {
        var now = _time.GetUtcNow();
        var lo = now.AddDays(-MaxLookbackDays) - Slack;
        var hi = now.AddDays(1) + Slack;
        bool lower = false, upper = false, any = false;

        if (NowCall.IsMatch(sql)) throw Refuse(sql, "now() cannot be bounded");
        foreach (Match p in Predicate.Matches(sql))
        {
            any = true;
            var rest = sql[p.Groups[1].Index..];
            if (Between.Match(rest) is { Success: true } b)
            {
                lower = upper = true;
                Within(b.Groups[1].Value, lo, hi, sql);
                Within(b.Groups[2].Value, lo, hi, sql);
            }
            else if (Simple.Match(rest) is { Success: true } s)
            {
                var op = s.Groups[1].Value;
                if (op[0] == '>' || op == "=") lower = true;
                if (op[0] == '<' || op == "=") upper = true;
                Within(s.Groups[2].Value, lo, hi, sql);
            }
            else throw Refuse(sql, "a time condition that is not a literal bound");
        }
        if (GroupAny.Match(sql) is { Success: true } g)
        {
            any = true;
            if (GroupClosed.Match(sql[g.Index..]) is not { Success: true } gc)
                throw Refuse(sql, "a GROUP BY range that is not two literal numbers");
            lower = upper = true;
            Within(gc.Groups[1].Value, lo, hi, sql);
            Within(gc.Groups[2].Value, lo, hi, sql);
        }
        if (any && !(lower && upper)) throw Refuse(sql, "an open time range (one bound only)");
    }

    private static ArgumentOutOfRangeException Refuse(string sql, string why) =>
        new(nameof(sql), $"{why} is refused: " + Short(sql));

    private void Within(string raw, DateTimeOffset lo, DateTimeOffset hi, string sql)
    {
        var ms = long.TryParse(raw, out var v) ? v / _perMs : long.MinValue;
        if (ms < lo.ToUnixTimeMilliseconds() || ms > hi.ToUnixTimeMilliseconds())
            throw new ArgumentOutOfRangeException(nameof(sql),
                $"time bound {raw} is outside now-{MaxLookbackDays} d .. now+1 d (IotDb:MaxLookbackDays): " + Short(sql));
    }

    private static string Short(string s) => s.Length <= 200 ? s : s[..200] + "...";
}
