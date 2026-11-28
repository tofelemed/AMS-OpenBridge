namespace Traverse.CplmApi.Services;

/// <summary>
/// CHG-238 follow-up N-1 - raised by a consumer's record parse / validation step, BEFORE any database call, when the record
/// itself cannot be used. It is the only non-database error <see cref="DbErrorClassifier"/> treats as permanent (skip, count,
/// log): the same exception types raised during or after a database call (a Dapper DataException over an InvalidCastException
/// after a column-type migration, a KeyNotFoundException on JSON read back from the database) say nothing about the record, so
/// they wait and retry.
/// </summary>
public sealed class RecordRejectedException : Exception
{
    public RecordRejectedException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>Runs a parse / validation step; whatever it throws (except cancellation) is rejected as the record's own fault.
    /// Call it only for work that touches no database.</summary>
    public static T Parse<T>(Func<T> step)
    {
        try { return step(); }
        catch (Exception ex) when (ex is not OperationCanceledException and not RecordRejectedException)
        {
            throw new RecordRejectedException(ex.Message, ex);
        }
    }

    public static void Parse(Action step) => Parse<object?>(() => { step(); return null; });
}
