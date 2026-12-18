// v2.5 Task 1H.3 (spec v6 §4.2; NR-041) — effective-dated primary device bindings: history resolves the device installed at
// that time. CHG-305 (loop types H2): the old write path (and its lab-DB tests) is retired; links are written in
// cpm.instrument_link (InstrumentStoreDbTests) and projected by InstrumentBindingPublisher (BindingProjectionTests).
using FluentAssertions;
using Traverse.CplmApi.Services;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class BindingResolutionTests
{
    private static InstrumentBinding B(string role, string device, DateTime from, DateTime? to) =>
        new(Guid.NewGuid(), "FIC101", role, device, null, "instr-prm-1", from, to, "eng", from, null);

    [Fact]
    public void Nr041_history_resolves_the_device_installed_at_that_time_and_never_substitutes_the_replacement()
    {
        var cutover = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc);
        var history = new[]
        {
            B("PV", "TT-OLD", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), cutover),
            B("PV", "TT-NEW", cutover, null),
            B("VP", "ZT-1", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null),
        };
        BindingResolution.AsOf(history, "PV", cutover.AddMinutes(-1))!.DeviceId.Should().Be("TT-OLD");
        BindingResolution.AsOf(history, "PV", cutover)!.DeviceId.Should().Be("TT-NEW", "[from, to) is half-open");
        BindingResolution.AsOf(history, "PV", cutover.AddDays(3))!.DeviceId.Should().Be("TT-NEW");
        BindingResolution.AsOf(history, "PV", new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc)).Should().BeNull("before any binding = NOT_CONFIGURED");
        BindingResolution.AsOf(history, "SP", cutover).Should().BeNull();
        BindingResolution.AsOf(history, "vp", cutover)!.DeviceId.Should().Be("ZT-1");
    }
}
