using Traverse.IngestionService.Models;

namespace Traverse.IngestionService.Services;

/// <summary>
/// Registered data-source profiles (spec §8.2). One profile per consolidated-app
/// module: the operator picks WHAT a configuration is for, and the profile carries
/// the module's topic defaults + the pipeline destination its data will land on.
/// Phase 1 registers metadata only — the parser + producer that a profile binds
/// arrive with the phase-2 subscriber, so a new payload shape becomes a new profile
/// entry, never a transport change.
/// </summary>
public static class ProfileRegistry
{
    public static readonly ProfileInfo[] All =
    {
        new(
            ProfileType: "MQTT_ALARMS",
            DisplayName: "Alarms & Events",
            Module: "Alarm Management (CAMS)",
            Transport: "MQTT",
            Description: "DCS alarm and event stream from the OT gateway. Each message is one alarm " +
                         "state change (active/cleared/acknowledged). Feeds the ISA-18.2 alarm state " +
                         "machine, the alarm console, and alarm history.",
            Destination: "traverse.alarm.raw-alarms",
            DefaultTopics: new[] { "ot/alarms/#" }),
        new(
            ProfileType: "MQTT_LOOP_SAMPLES",
            DisplayName: "Control-Loop Signals (CPA)",
            Module: "Loop Performance (CPM)",
            Transport: "MQTT",
            Description: "Per-parameter control-loop feed (PV/SP/OP/MODE + tuning params) from the OT " +
                         "gateway; the subscriber joins each loop's parameters onto a per-loop grid " +
                         "tuple for the CPM diagnostics engine — loops must be registered in the CPM " +
                         "Loop Registry first.",
            Destination: "traverse.cpa.loop.samples.v1",
            DefaultTopics: new[] { "OT/+/+/+/+/PIDParams/+" }),
        new(
            ProfileType: "MQTT_TELEMETRY",
            DisplayName: "Process Telemetry",
            Module: "HMI Displays & Historian",
            Transport: "MQTT",
            Description: "Process values (analog/discrete tag updates) for live HMI displays, Redis " +
                         "snapshots, and IoTDB trend history. Tags must be mapped in the UNS asset " +
                         "model (alias mapping) before their data can land.",
            Destination: "traverse.live.metrics",
            DefaultTopics: new[] { "ot/telemetry/#" }),
        new(
            ProfileType: "INSTRUMENTAL_HEALTH",
            DisplayName: "Transmitter Health (Instrumental NE107)",
            Module: "Loop Performance (CPM)",
            Transport: "MQTT",
            Description: "Instrumental's NAMUR NE107 device-state publisher (F/C/S/M flags, native " +
                         "diagnostics, source availability) on traverse/instrumental/v1/{tenant}/{site}/... " +
                         "Strictly validated against the v1 contract, deduplicated, and forwarded verbatim " +
                         "with the gateway's receipt facts; feeds the CPM instrument-health context " +
                         "(G11 lanes, G12 eligibility). Read-only: CPA never acknowledges or commands.",
            Destination: "traverse.cpa.instrument.health.v1",
            DefaultTopics: new[] { "traverse/instrumental/v1/{tenant}/{site}/devices/+/state",
                                   "traverse/instrumental/v1/{tenant}/{site}/devices/+/events",
                                   "traverse/instrumental/v1/{tenant}/{site}/sources/+/availability" }),
        new(
            ProfileType: "IOTDB_LOOP_HISTORY",
            DisplayName: "OT Historian (loop history backfill)",
            Module: "Loop Performance (CPM)",
            Transport: "IoTDB REST",
            Description: "The plant's own IoTDB historian, read over REST to back-fill loop samples " +
                         "missed while the live feed was down. Read-only; never subscribed to.",
            Destination: "traverse.cpa.loop.samples.backfill.v1",
            DefaultTopics: Array.Empty<string>()),
        new ProfileInfo(
            ProfileType: "MQTT_PRM",
            DisplayName: "PRM (MQTT Gateway)",
            Module: "Loop Performance (CPM)",
            Transport: "MQTT",
            // CHG-284 (loop types H1.5): the PRM adapter - the feed Instrumental reads, read-only.
            Description: "PRM patrol results the exporter publishes, one message per device change " +
                         "(NE107 category decided upstream). Time corrected, repeats dropped, " +
                         "communication loss kept apart from failure; feeds the CPM instrument health.",
            Destination: "traverse.cpa.instrument.health.v1",
            DefaultTopics: new[] { "prm/data/+/device_diagnostics" }),
    };

    public static bool Exists(string? profileType) =>
        !string.IsNullOrWhiteSpace(profileType) &&
        All.Any(p => string.Equals(p.ProfileType, profileType, StringComparison.Ordinal));
}
