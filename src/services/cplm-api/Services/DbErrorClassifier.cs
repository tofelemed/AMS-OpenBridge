using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-238 - the one decision every cplm-api Postgres consumer makes when a record fails: TRANSIENT (wait for the database:
/// seek back, back off, retry the same record until it is stored) or PERMANENT (the record itself cannot be stored: skip it,
/// count it, log it, move on).
///
/// Controller ruling (fix round 1, review I-2): PERMANENT is only what the record causes -
/// <list type="bullet">
/// <item>a server state of class 22 (data exception), class 23 (integrity constraint, including a missing referenced row) or
/// 54000 (program limit, e.g. an index row too large);</item>
/// <item>a record parse / validation error raised before any database call: JsonException, FormatException,
/// KeyNotFoundException, InvalidCastException, ArgumentException, or an InvalidOperationException thrown by System.Text.Json
/// (a JSON value of the wrong kind) - unless the error has a database cause or was thrown inside Npgsql.</item>
/// </list>
/// EVERYTHING ELSE waits and retries: the connection (refused, lost, timed out), the server's own states (shutdown, starting
/// up, too many connections, disk full, timeouts, deadlocks) and the environment - credentials (28xxx), a schema not migrated
/// yet (42P01, 42703, 42883), a database being restored (3D000), a missing grant (42501), a read-only node after a failover
/// (25006), corruption (XX0xx). Those fail every record the same way: skipping would drop them all, while waiting shows on
/// /health (WAITING_FOR_DATABASE, a stall warning) and recovers by itself once the cause is fixed.
/// The trade-off (owner's choice): a statement broken on one path stalls that consumer's other records too until it is fixed.
/// </summary>
public static class DbErrorClassifier
{
    private static readonly Assembly NpgsqlAssembly = typeof(NpgsqlConnection).Assembly;
    private static readonly Assembly JsonAssembly = typeof(JsonElement).Assembly;
    private static readonly Regex Secret = new(@"(?i)\b(password|pwd)\s*=\s*[^;\s)]*", RegexOptions.Compiled);
    private const int MaxDescription = 300;

    public static bool IsTransient(Exception ex) => !IsPermanent(ex);

    /// <summary>True only for an error the record itself causes (see the class summary).</summary>
    public static bool IsPermanent(Exception ex)
    {
        // a database cause anywhere in the chain decides
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is PostgresException pg) return RecordState(pg.SqlState);
            if (e is NpgsqlException or TimeoutException or SocketException or IOException) return false;
        }
        for (var e = ex; e is not null; e = e.InnerException)
            if (IsRecordError(e)) return true;
        return false;
    }

    private static bool RecordState(string sqlState) =>
        sqlState.StartsWith("22", StringComparison.Ordinal) || sqlState.StartsWith("23", StringComparison.Ordinal) || sqlState == "54000";

    private static bool IsRecordError(Exception e)
    {
        if (ThrownBy(e, NpgsqlAssembly)) return false;   // e.g. a value the driver could not write: the code or schema, not the record
        return e is JsonException or FormatException or KeyNotFoundException or InvalidCastException or ArgumentException
               || (e is InvalidOperationException && ThrownBy(e, JsonAssembly));
    }

    private static bool ThrownBy(Exception e, Assembly assembly) => e.TargetSite?.Module.Assembly == assembly;

    /// <summary>One line for /health and the log: the error type, the server state or the message (plus the innermost cause),
    /// passwords masked, at most 300 characters.</summary>
    public static string Describe(Exception ex)
    {
        var text = ex is PostgresException pg ? $"{pg.SqlState} {pg.MessageText}" : ex.Message;
        if (ex is not PostgresException && ex.GetBaseException() is { } root && !ReferenceEquals(root, ex)
            && !string.IsNullOrWhiteSpace(root.Message) && !text.Contains(root.Message, StringComparison.Ordinal))
            text += " (" + root.Message + ")";
        text = $"{ex.GetType().Name}: {Secret.Replace(text, "$1=***")}";
        return text.Length <= MaxDescription ? text : text[..MaxDescription] + "…";
    }
}
