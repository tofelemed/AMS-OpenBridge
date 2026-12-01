// ISA-18.2 shelve expiry — moved out of Program.cs (Plan 10 B1, verbatim).
//
// DOM-02 history: this service was implemented but never registered, so the shelving
// timeout never ran — a shelved alarm stayed shelved forever. The real expiry logic is
// the alarms.expire_shelved_alarms() SQL function (database/scripts/36_alarm_shelving.sql);
// this worker just invokes it once a minute.
using AMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AMS.Api.BackgroundServices;

public class ShelveExpiryService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<ShelveExpiryService> _logger;

    public ShelveExpiryService(IServiceProvider sp, ILogger<ShelveExpiryService> logger)
    { _sp = sp; _logger = logger; }

    /// <summary>CHG-250 (v2.10.2): a database without the alarm-shelving function (42883 undefined function, 3F000 missing
    /// schema) or without the right to run it (42501) is a setup state, not a passing fault: retrying every minute only wrote an
    /// EF Core error line per minute at Marun (alarm module unused). Such a failure waits an hour and is logged once.</summary>
    public static readonly TimeSpan Normal = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SetupBackoff = TimeSpan.FromHours(1);

    public static bool IsSetupState(Exception ex) =>
        ex is PostgresException { SqlState: "42883" or "3F000" or "42501" }
        || ex.InnerException is PostgresException { SqlState: "42883" or "3F000" or "42501" };

    public static TimeSpan NextDelay(Exception? lastError) =>
        lastError is not null && IsSetupState(lastError) ? SetupBackoff : Normal;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var setupLogged = false;
        while (!ct.IsCancellationRequested)
        {
            Exception? error = null;
            try
            {
                using var scope = _sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AmsDbContext>();
                // Call alarms.expire_shelved_alarms() stored procedure
                await db.Database.ExecuteSqlRawAsync("SELECT alarms.expire_shelved_alarms()", ct);
                setupLogged = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                error = ex;
                if (!IsSetupState(ex))
                    _logger.LogWarning(ex, "Failed to execute shelve expiry.");
                else if (!setupLogged)
                {
                    setupLogged = true;
                    _logger.LogWarning("Shelve expiry: the alarm-shelving function is missing or not allowed ({State}); retrying hourly.",
                        (ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState);
                }
            }
            try
            {
                await Task.Delay(NextDelay(error), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
