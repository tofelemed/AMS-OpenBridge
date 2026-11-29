"""CHG-237 (task 6.1c) - the drill profiles (LAB ONLY, never shipped).

`full`: the plant timings and the drill doc's long cuts (about 8 h of drills). `fast`: lab-only timing overrides
(scripts/otsim/drill-fast.override.yml) and short cuts, about 3.5 h. The harness reads, per key, the value the running
container has (`docker exec <container> printenv <ENV>`, one variable at a time: the environment holds secrets) and
prints it; every results row records the profile and those values.

Each key below: (config key, container, plant default, fast value, what it makes a drill wait for). Code constants that
no setting changes - the floor of every fast drill - are in CONSTANTS.
"""
from __future__ import annotations

ING, CPLM = "traverse-ingestion-service", "traverse-cplm-api"
TIMING = (
    ("Gaps:AutoEnabled", ING, "true", "true", "automatic gap backfill (on at the plant since owner decision A14)"),
    ("Gaps:OpenAfterMinutes", ING, "10", "2", "silence before a gap opens (GapWiring.cs)"),
    ("Gaps:CheckEveryMinutes", ING, "15", "1", "scheduler pass: OT readiness = 95 % or unchanged over two checks"),
    ("Gaps:AutoStartShare", ING, "0.95", "0.95", "unchanged"),
    ("Gaps:BackfillOpenGaps", ING, "false", "false", "stays false: no automatic load while a cut is on"),
    ("LateRouting:QuietMinutes", ING, "10", "2", "late run LOADED after this many quiet minutes"),
    ("LateRouting:FlushSeconds", ING, "60", "10", "late samples joined and published every ..."),
    ("Backfill:VerifyPollSeconds", ING, "10", "5", "VERIFYING re-reads the historian every ..."),
    ("Backfill:MaxSamplesPerSecond", ING, "5000", "50", "slower loads, so D6 can restart ingestion mid-LOADING"),
    ("Cplm:Backfill:PollSeconds", CPLM, "30", "10", "the recalculation monitor reads Flink every ..."),
    ("Cpm:KpiDaily:IntervalMinutes", CPLM, "60", "5", "KPI daily pass (5 is its minimum)"),
    ("Cpm:KpiDaily:SettleMinutes", CPLM, "60", "2", "a re-stored KPI day waits this long"),
)
CONSTANTS = (
    "Backfill MinEndAge 10 min (BackfillRequest.cs): a run's range must end 10 min ago - manual starts AND the automatic "
    "start of a closed gap (AutoBackfillScheduler.cs) - so every drill waits 10 min after its restore",
    "AutoBackfillScheduler first check 1 min after an ingestion start",
    "cplm-api BackfillRecalcPlanner.LiveGraceMs 30 min: a missing mark newer than that is left to the live job",
    "the gate marks every 15 min (Flink Fusion job)",
)
# Drill timings per profile (minutes).
CUTS = {
    "full": {"d2": 90, "d3": 60, "d4": 150, "d4_hole": 90, "d5": 90, "d7_precut": 10},
    "fast": {"d2": 80, "d3": 10, "d4": 20, "d4_hole": 10, "d5": 10, "d7_precut": 10},
}
ORDER = {
    "full": ["D0", "D1", "D2", "D3", "D3b", "D4", "D5", "D6", "D7", "D8", "D9"],
    "fast": ["D2+", "D3", "D3b", "D4", "D5", "D11", "D8"],
}
D8_CLEAN_HOURS = 12                     # the drill doc: after 12 h of clean live twin
D8_EXTRA_MIN = 75                       # + one hour of marks and the 10-min end age, so the range is not empty


def env_name(key: str) -> str:
    return key.replace(":", "__")


UNKNOWN = "UNKNOWN"


def active(read_env) -> dict:
    """{key: value the running service uses}. read_env(container, env) -> value, "" (not set: the plant default) or
    None (could not be read: UNKNOWN, never the plant default)."""
    out = {}
    for key, container, default, _fast, _why in TIMING:
        v = read_env(container, env_name(key))
        out[key] = UNKNOWN if v is None else (v.strip() or default)
    return out


def number(values: dict, key: str) -> float:
    """A timing value for the harness's own waits; UNKNOWN falls back to the plant default (the longer wait)."""
    try:
        return float(values.get(key))
    except (TypeError, ValueError):
        return float(next(d for k, _c, d, _f, _w in TIMING if k == key))


def detect(values: dict) -> str:
    """'unknown' when a value could not be read, 'fast' when every key but the auto switch has its fast value, 'full' when
    every key but the auto switch has its plant default, else 'mixed'. The auto switch is on at the plant (decision A14) and
    in the fast profile, so it tells the two apart nothing (task 6.1i)."""
    if UNKNOWN in values.values():
        return "unknown"
    if all(values.get(k) == fast for k, _c, _d, fast, _w in TIMING if k != "Gaps:AutoEnabled"):
        return "fast"
    if all(values.get(k) == d for k, _c, d, _f, _w in TIMING if k != "Gaps:AutoEnabled"):
        return "full"
    return "mixed"


def summary(values: dict) -> str:
    short = {"Gaps:AutoEnabled": "auto", "Gaps:OpenAfterMinutes": "gapOpen", "Gaps:CheckEveryMinutes": "check",
             "LateRouting:QuietMinutes": "lateQuiet", "LateRouting:FlushSeconds": "lateFlush",
             "Backfill:VerifyPollSeconds": "verifyPoll", "Backfill:MaxSamplesPerSecond": "rate",
             "Cplm:Backfill:PollSeconds": "recalcPoll", "Cpm:KpiDaily:IntervalMinutes": "kpiPass",
             "Cpm:KpiDaily:SettleMinutes": "kpiSettle", "Gaps:AutoStartShare": "share",
             "Gaps:BackfillOpenGaps": "openGaps"}
    return " ".join(f"{short[k]}={values.get(k)}" for k, *_ in TIMING)


def table(values: dict) -> str:
    rows = [f"  {k:32} default {d:6} fast {f:6} active {values.get(k)}" for k, _c, d, f, _w in TIMING]
    return "\n".join(rows)


def d8_earliest(clean_since_ms: int) -> int:
    return clean_since_ms + D8_CLEAN_HOURS * 3_600_000 + D8_EXTRA_MIN * 60_000
