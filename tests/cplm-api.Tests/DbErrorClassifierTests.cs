// CHG-238: the one place that decides whether an error is transient (the consumer seeks back and waits for the database)
// or permanent (the record is skipped, counted and logged). Controller ruling (fix round 1, review I-2): permanent is ONLY
// SQLSTATE class 22 (data exception), class 23 (integrity constraint), 54000, and record parse / validation errors raised
// before any database call. Everything else - the environment (credentials, schema not migrated yet, grants, a read-only
// node, a restore) included - waits and retries. No database.
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class DbErrorClassifierTests
{
    private static PostgresException Pg(string sqlState, string text = "server said no") => new(text, "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("08006")]   // connection_failure
    [InlineData("08001")]   // sqlclient_unable_to_establish_sqlconnection
    [InlineData("57P01")]   // admin_shutdown
    [InlineData("57P02")]   // crash_shutdown
    [InlineData("57P03")]   // cannot_connect_now (starting up)
    [InlineData("57014")]   // query_canceled (statement timeout)
    [InlineData("53300")]   // too_many_connections
    [InlineData("53100")]   // disk_full
    [InlineData("53200")]   // out_of_memory
    [InlineData("40001")]   // serialization_failure
    [InlineData("40P01")]   // deadlock_detected
    [InlineData("55P03")]   // lock_not_available
    public void Server_states_that_pass_are_transient(string sqlState) =>
        DbErrorClassifier.IsTransient(Pg(sqlState)).Should().BeTrue();

    [Theory]
    [InlineData("28P01")]   // invalid_password: rotated, or a mismatched .env after a redeploy
    [InlineData("28000")]   // invalid_authorization_specification: pg_hba changed
    [InlineData("42P01")]   // undefined_table: the service started before its schema script
    [InlineData("42703")]   // undefined_column: same
    [InlineData("42883")]   // undefined_function: same
    [InlineData("3D000")]   // invalid_catalog_name: the database is being restored
    [InlineData("42501")]   // insufficient_privilege: a grant missing after a migration
    [InlineData("25006")]   // read_only_sql_transaction: a read-only node after a failover
    [InlineData("XX001")]   // data_corrupted
    [InlineData("55000")]   // object_not_in_prerequisite_state
    [InlineData("08P01")]   // protocol_violation
    public void Errors_from_the_environment_wait_and_retry(string sqlState) =>
        DbErrorClassifier.IsTransient(Pg(sqlState)).Should().BeTrue("the same statement fails for every record until it is fixed");

    [Theory]
    [InlineData("23505")]   // unique_violation
    [InlineData("23503")]   // foreign_key_violation: the referenced row will not appear
    [InlineData("23502")]   // not_null_violation
    [InlineData("23514")]   // check_violation
    [InlineData("22P02")]   // invalid_text_representation
    [InlineData("22003")]   // numeric_value_out_of_range
    [InlineData("22001")]   // string_data_right_truncation
    [InlineData("54000")]   // program_limit_exceeded (e.g. an index row too large)
    public void Server_states_about_the_record_are_permanent(string sqlState) =>
        DbErrorClassifier.IsTransient(Pg(sqlState)).Should().BeFalse();

    [Fact]
    public void Connection_refused_lost_or_timed_out_is_transient()
    {
        DbErrorClassifier.IsTransient(new NpgsqlException("Failed to connect to 127.0.0.1:5432",
            new SocketException((int)SocketError.ConnectionRefused))).Should().BeTrue();
        DbErrorClassifier.IsTransient(new NpgsqlException("Exception while reading from stream",
            new IOException("connection reset by peer"))).Should().BeTrue();
        DbErrorClassifier.IsTransient(new NpgsqlException("The operation has timed out", new TimeoutException())).Should().BeTrue();
        DbErrorClassifier.IsTransient(new TimeoutException("pool exhausted")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new IOException("broken pipe")).Should().BeTrue();
    }

    [Fact]
    public void A_wrapped_database_error_is_judged_by_its_cause()
    {
        DbErrorClassifier.IsTransient(new InvalidOperationException("apply failed", Pg("57P01"))).Should().BeTrue();
        DbErrorClassifier.IsTransient(new InvalidOperationException("apply failed", Pg("23505"))).Should().BeFalse();
        DbErrorClassifier.IsTransient(new InvalidCastException("mapping failed", new NpgsqlException("stream"))).Should()
            .BeTrue("a record-level type with a database cause is not a record error");
    }

    [Fact]
    public void A_record_rejected_by_the_parse_step_is_permanent_whatever_its_cause()
    {
        // N-1: only a failure raised by the parse / validation step, before any database call, marks the record bad
        DbErrorClassifier.IsTransient(new RecordRejectedException("bad payload", new JsonException("bad payload"))).Should().BeFalse();
        DbErrorClassifier.IsTransient(new RecordRejectedException("not base64", new FormatException())).Should().BeFalse();
        DbErrorClassifier.IsTransient(new RecordRejectedException("no job_name", new KeyNotFoundException("job_name"))).Should().BeFalse();
        DbErrorClassifier.IsTransient(new RecordRejectedException("no evidence_id")).Should().BeFalse();
        DbErrorClassifier.IsTransient(new InvalidOperationException("consumer step", new RecordRejectedException("x"))).Should().BeFalse();
    }

    [Fact]
    public void Parse_helper_marks_what_the_step_throws_and_passes_the_result_through()
    {
        RecordRejectedException.Parse(() => 42).Should().Be(42);
        var act = () => RecordRejectedException.Parse<int>(() => throw new KeyNotFoundException("job_name"));
        var rejected = act.Should().Throw<RecordRejectedException>().Which;
        rejected.InnerException.Should().BeOfType<KeyNotFoundException>();
        DbErrorClassifier.IsTransient(rejected).Should().BeFalse();
        var cancelled = () => RecordRejectedException.Parse<int>(() => throw new OperationCanceledException());
        cancelled.Should().Throw<OperationCanceledException>("a stop is not a bad record");
    }

    [Fact]
    public void A_parse_type_error_raised_during_or_after_a_database_call_waits()
    {
        // a column-type migration: Dapper maps the row and fails with a DataException over an InvalidCastException
        DbErrorClassifier.IsTransient(new System.Data.DataException("Error parsing column 3 (n=NULL)", new InvalidCastException())).Should().BeTrue();
        // JSON read back from the database, missing a key the code expects
        DbErrorClassifier.IsTransient(new KeyNotFoundException("job_name")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new JsonException("bad payload")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new FormatException("not base64")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new InvalidCastException()).Should().BeTrue();
        DbErrorClassifier.IsTransient(new ArgumentException("manifest")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new InvalidOperationException("wrong kind")).Should().BeTrue();
    }

    [Fact]
    public void A_database_error_of_the_record_stays_permanent_even_inside_a_rejected_record()
    {
        DbErrorClassifier.IsTransient(new InvalidOperationException("apply failed", Pg("23505"))).Should().BeFalse();
        DbErrorClassifier.IsTransient(new System.Data.DataException("mapping", Pg("22P02"))).Should().BeFalse();
        // a server state of the environment decides first, even under a rejected-record wrapper
        DbErrorClassifier.IsTransient(new RecordRejectedException("x", Pg("57P01"))).Should().BeTrue();
    }

    [Fact]
    public void Anything_else_waits_rather_than_drops_the_record()
    {
        DbErrorClassifier.IsTransient(new NpgsqlException("Received unexpected backend message")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new InvalidOperationException("Connection is not open")).Should().BeTrue();
        DbErrorClassifier.IsTransient(new NotSupportedException()).Should().BeTrue();
    }

    [Fact]
    public void Describe_names_the_error_without_secrets()
    {
        var text = DbErrorClassifier.Describe(new NpgsqlException("Failed to connect: Host=db;Password=hunter2;Username=ams",
            new SocketException((int)SocketError.ConnectionRefused)));
        text.Should().StartWith("NpgsqlException: Failed to connect").And.NotContain("hunter2");
        text.Should().Contain("Password=***");

        DbErrorClassifier.Describe(Pg("23503", "insert violates foreign key constraint")).Should()
            .Be("PostgresException: 23503 insert violates foreign key constraint");
        DbErrorClassifier.Describe(new Exception(new string('x', 1000))).Length.Should().BeLessThanOrEqualTo(301);
    }
}
