using System.Runtime.CompilerServices;
using Traverse.IngestionService.Backfill;

namespace Traverse.Tests.IngestionService;

/// <summary>CHG-228 1.2d: older tests read fixtures stamped 0..1e12 through default clients; the process-wide lookback is
/// widened here (110 years) so they keep exercising paging and parsing. IotDbTimeGuardTests build their own 400-day guard.</summary>
internal static class IotDbGuardTestSetup
{
    [ModuleInitializer]
    internal static void Widen() => IotDbTimeGuard.DefaultMaxLookbackDays = 40_000;
}
