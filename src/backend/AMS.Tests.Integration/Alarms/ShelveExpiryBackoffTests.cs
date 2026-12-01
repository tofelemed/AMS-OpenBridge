using AMS.Api.BackgroundServices;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace AMS.Tests.Integration.Alarms;

/// <summary>
/// CHG-250 (v2.10.2): a database without the alarm-shelving function, schema or right is a setup state. The shelve
/// expiry worker then waits an hour instead of failing every minute (Marun: one EF Core error line per minute).
/// Pure unit tests: no database, no Testcontainers.
/// </summary>
public class ShelveExpiryBackoffTests
{
    private static PostgresException Pg(string sqlState) => new("x", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("42883")] // undefined function
    [InlineData("3F000")] // missing schema
    [InlineData("42501")] // insufficient privilege
    public void Setup_states_wait_an_hour(string sqlState)
    {
        ShelveExpiryService.IsSetupState(Pg(sqlState)).Should().BeTrue();
        ShelveExpiryService.NextDelay(Pg(sqlState)).Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public void A_setup_state_wrapped_by_EF_is_recognised()
    {
        var wrapped = new InvalidOperationException("wrapped", Pg("42883"));
        ShelveExpiryService.NextDelay(wrapped).Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public void Passing_faults_and_success_keep_the_minute()
    {
        ShelveExpiryService.NextDelay(Pg("57P01")).Should().Be(TimeSpan.FromMinutes(1)); // admin shutdown
        ShelveExpiryService.NextDelay(new TimeoutException()).Should().Be(TimeSpan.FromMinutes(1));
        ShelveExpiryService.NextDelay(null).Should().Be(TimeSpan.FromMinutes(1));
    }
}
