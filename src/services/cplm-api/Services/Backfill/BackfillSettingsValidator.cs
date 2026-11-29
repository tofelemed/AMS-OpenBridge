using Microsoft.Extensions.Options;

namespace Traverse.CplmApi.Services.Backfill;

/// <summary>
/// CHG-239 (6.2f): the three speed settings of the backfill recalculation are checked at start, so a typo in the plant's .env
/// stops cplm-api with the setting's name instead of starting a job nobody planned (parallelism 40, 0-hour chunks).
/// A value that is not a whole number fails when the configuration binds, and that message names the setting too.
/// </summary>
public sealed class BackfillSettingsValidator : IValidateOptions<CplmRecomputeOptions>, IValidateOptions<BackfillRecalcOptions>
{
    public const int MaxParallelism = 8, MaxMarkHours = 168, MaxLoops = 500, MaxSeriesCache = 32;

    public ValidateOptionsResult Validate(string? name, CplmRecomputeOptions o) =>
        o.BackfillParallelism is >= 1 and <= MaxParallelism ? ValidateOptionsResult.Success
        : ValidateOptionsResult.Fail($"CplmRecompute:BackfillParallelism is {o.BackfillParallelism}; it must be 1 to {MaxParallelism}.");

    public ValidateOptionsResult Validate(string? name, BackfillRecalcOptions o)
    {
        var errors = new List<string>();
        if (o.MaxMarkHoursPerJob is < 1 or > MaxMarkHours)
            errors.Add($"Cplm:Backfill:MaxMarkHoursPerJob is {o.MaxMarkHoursPerJob}; it must be a whole number of hours, 1 to {MaxMarkHours}.");
        if (o.MaxLoopsPerJob is < 0 or > MaxLoops)
            errors.Add($"Cplm:Backfill:MaxLoopsPerJob is {o.MaxLoopsPerJob}; it must be 0 (no limit) or 1 to {MaxLoops}.");
        if (o.SeriesCache is < 0 or > MaxSeriesCache)
            errors.Add($"Cplm:Backfill:SeriesCache is {o.SeriesCache}; it must be 0 (off) to {MaxSeriesCache}.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
