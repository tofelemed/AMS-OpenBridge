using System.Net.Sockets;
using System.Text.RegularExpressions;
using Npgsql;

namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-238 - the one decision every cplm-api Postgres consumer makes when a record fails: TRANSIENT (wait for the database:
/// seek back, back off, retry the same record until it is stored) or PERMANENT (the record itself cannot be stored: skip it,
/// count it, log it, move on).
///
/// PERMANENT is only what the record causes -
/// <list type="bullet">
/// <item>a server state of class 22 (data exception), class 23 (integrity constraint, including a missing referenced row) or
/// 54000 (program limit, e.g. an index row too large);</item>
/// <item>N-1: a <see cref="RecordRejectedException"/>, raised by the consumer's record parse / validation step BEFORE any
/// database call - unless a database cause sits in its chain.</item>
/// </list>
/// The exception TYPE no longer decides: a Dapper DataException over an InvalidCastException after a column-type migration, or
/// a KeyNotFoundException on JSON read back from the database, is raised during or after a database call and says nothing about
/// the record. EVERYTHING ELSE waits and retries: the connection (refused, lost, timed out), the server's own states (shutdown,
/// starting up, too many connections, disk full, timeouts, deadlocks) and the environment - credentials (28xxx), a schema not
/// migrated yet (42P01, 42703, 42883), a database being restored (3D000), a missing grant (42501), a read-only node after a
/// failover (25006), corruption (XX0xx). Those fail every record the same way: skipping would drop them all, while waiting shows
/// on /health (WAITING_FOR_DATABASE, a stall warning) and recovers by itself once the cause is fixed.
/// The trade-off (owner's choice): a statement broken on one path stalls that consumer's other records too until it is fixed.
/// </summary>
public static class DbErrorClassifier
{
    private static readonly Regex Secret = new(@"(?i)\b(password|pwd)\s*=\s*[^;\s)]*", RegexOptions.Compiled);
    private const int MaxDescription = 300;

    public static bool IsTransient(Exception ex) => !IsPermanent(ex);

    /// <summary>True only for an error the record itself causes (see the class summary).</summary>
    public static bool IsPermanent(Exception ex)
    {
        var rejected = false;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            // a database cause anywhere in the chain decides
            if (e is PostgresException pg) return RecordState(pg.SqlState);
            if (e is NpgsqlException or TimeoutException or SocketException or IOException) return false;
            rejected |= e is RecordRejectedException;
        }
        return rejected;
    }

    private static bool RecordState(string sqlState) =>
        sqlState.StartsWith("22", StringComparison.Ordinal) || sqlState.StartsWith("23", StringComparison.Ordinal) || sqlState == "54000";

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
