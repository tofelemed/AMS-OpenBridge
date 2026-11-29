"""CHG-237 (task 6.1h fix 1) - D1's KPI check on the plant clock (LAB ONLY, never shipped).

cplm-api stores a KPI day only after it ended: the recalculation invalidates the days it touched, and the KPI daily pass
(every Cpm:KpiDaily:IntervalMinutes) re-stores a day once its invalidation is Cpm:KpiDaily:SettleMinutes old. So the
harness (a) judges only the plant days that had ended before the run's DONE time, (b) waits up to settle + interval + 5 min
after DONE, and (c) reports the day still running as INFO ("waits for its normal store"), never FAIL.

The plant day is cplm-api's PlantClock (Services/Kpi/PlantClock.cs): Cpm:PlantTimeZone (local / UTC / IR / an IANA id /
+HH:MM; compose PLANT_TIME_ZONE) and Cpm:PlantDayStart (HH:MM, compose PLANT_DAY_START); a day is named by the date it
starts on. Both are read from the cplm-api container, one variable at a time, like the other service settings.
"""
from __future__ import annotations

import datetime as dt
import re

import checks as ck
import drill_profile as dp

MIN, DAY = 60_000, 86_400_000
EXTRA_MIN = 5                      # the harness's own margin on top of settle + interval


class PlantClock:
    def __init__(self, tz: dt.tzinfo, day_start: dt.timedelta, label: str):
        self.tz, self.day_start, self.label = tz, day_start, label

    def day_of(self, ms: int) -> dt.date:
        local = dt.datetime.fromtimestamp(ms / 1000, self.tz)
        return (local - self.day_start).date()

    def start_ms(self, day: dt.date) -> int:
        """UTC ms of the instant the plant day starts (the local day start time of that date)."""
        local = dt.datetime.combine(day, dt.time(0), tzinfo=self.tz) + self.day_start
        return int(local.timestamp() * 1000)

    def end_ms(self, day: dt.date) -> int:
        return self.start_ms(day + dt.timedelta(days=1))


def _zone(setting: str) -> tuple[dt.tzinfo, str]:
    s = (setting or "").strip()
    if not s or s.lower() == "local":
        return dt.datetime.now().astimezone().tzinfo or dt.timezone.utc, "local (this host)"
    if s.upper() in ("UTC", "Z"):
        return dt.timezone.utc, "UTC"
    if s.upper() in ("IR", "IRAN", "IRST", "ASIA/TEHRAN"):
        return dt.timezone(dt.timedelta(hours=3, minutes=30)), "IR (UTC+03:30)"
    m = re.fullmatch(r"(?:UTC)?([+-])(\d{1,2}):?(\d{2})", s, re.IGNORECASE)
    if m:
        off = dt.timedelta(hours=int(m.group(2)), minutes=int(m.group(3)))
        return dt.timezone(-off if m.group(1) == "-" else off), s
    try:
        from zoneinfo import ZoneInfo
        return ZoneInfo(s), s
    except Exception as e:                                       # noqa: BLE001 - unknown id or no tzdata on this host
        raise ValueError(f"plant time zone {s!r} cannot be resolved here ({type(e).__name__})") from e


def parse_clock(zone_setting: str, day_start: str) -> PlantClock:
    tz, label = _zone(zone_setting)
    m = re.fullmatch(r"(\d{1,2}):(\d{2})", (day_start or "").strip())
    start = dt.timedelta(hours=int(m.group(1)), minutes=int(m.group(2))) if m else dt.timedelta(0)
    return PlantClock(tz, start, f"{label}, day start {int(start.total_seconds()) // 3600:02d}:"
                                 f"{int(start.total_seconds()) // 60 % 60:02d}")


def read_clock(lab) -> PlantClock:
    """The clock cplm-api runs on. "" (variable not set) is the product default (local zone, midnight); None (container or
    docker unreadable) is unknown: ValueError, never a guessed clock."""
    zone = lab.read_env(dp.CPLM, "Cpm__PlantTimeZone")
    start = lab.read_env(dp.CPLM, "Cpm__PlantDayStart")
    if zone is None or start is None:
        raise ValueError("plant clock unknown: Cpm__PlantTimeZone / Cpm__PlantDayStart cannot be read from cplm-api")
    return parse_clock(zone, start)


def try_clock(lab):
    """(clock, None), or (None, an INCOMPLETE check "plant clock unknown") - resolved BEFORE a run starts."""
    try:
        return read_clock(lab), None
    except ValueError as e:
        return None, ck.skipped("plant days of KPIs stored again", f"plant clock unknown: {e}")


def candidate_days(clock: PlantClock, from_ms: int, done_ms: int) -> list:
    """Every plant day from the one holding the range start to the one holding the run's DONE time."""
    d, last, out = clock.day_of(from_ms), clock.day_of(done_ms), []
    while d <= last:
        out.append(d)
        d += dt.timedelta(days=1)
    return out


def wait_minutes(values: dict) -> float:
    """Settle + interval + 5 min, read the way the harness reads every service setting (plant 125, fast 12)."""
    return dp.number(values, "Cpm:KpiDaily:SettleMinutes") + dp.number(values, "Cpm:KpiDaily:IntervalMinutes") + EXTRA_MIN


def kpi_days_restored(stored: dict, pending: set, clock: PlantClock, from_ms: int, done_ms: int, days_updated,
                      name: str = "plant days of KPIs stored again") -> ck.Check:
    """stored = {day text: newest computed_at ms}, pending = invalidated day texts. Each plant day that ended by done_ms
    must be stored at or after done_ms with no invalidation left, and the run must have updated at least that many days
    (positive control). The day still running is INFO."""
    days = candidate_days(clock, from_ms, done_ms)
    ended = [d for d in days if clock.end_ms(d) <= done_ms]
    current = [d for d in days if clock.end_ms(d) > done_ms]
    if not ended:
        return ck.skipped(name, f"no plant day of the range ended before the run was DONE ({clock.label})")
    bad = [f"{d} not stored after DONE" for d in ended if stored.get(str(d), 0) < done_ms]
    bad += [f"{d} still invalid" for d in ended if str(d) in pending]
    if (days_updated or 0) < len(ended):
        bad.append(f"the run updated {days_updated or 0} day(s), fewer than the {len(ended)} ended")
    evidence = (f"{len(ended)} ended plant day(s) {ended[0]}..{ended[-1]} stored again, none invalid; "
                f"run days_updated {days_updated} ({clock.label})")
    if current:
        evidence += (f"; INFO: day {', '.join(str(d) for d in current)} is still running (ends "
                     f"{dt.datetime.fromtimestamp(clock.end_ms(current[-1]) / 1000, dt.timezone.utc):%Y-%m-%d %H:%M} UTC): "
                     "waits for its normal store")
    return ck.Check(name, not bad, evidence, "; ".join(bad))


def read_kpi(ctx, clock: PlantClock, from_ms: int, done_ms: int) -> tuple:
    """({day text: newest computed_at ms}, invalidated day texts) for the candidate days."""
    days = candidate_days(clock, from_ms, done_ms)
    lo, hi = days[0], days[-1]
    rows = ctx.lab.sql("traverse_cplm", f"""
        SELECT day::text, max(floor(extract(epoch from computed_at) * 1000))::bigint FROM analytics.cplm_kpi_daily_run
        WHERE day BETWEEN '{lo}' AND '{hi}' GROUP BY 1""")
    pending = ctx.lab.sql("traverse_cplm", "SELECT plant_day::text FROM analytics.cplm_kpi_day_invalidation")
    return {r[0]: int(r[1]) for r in rows}, {r[0] for r in pending}


def wait_for_kpi(ctx, from_ms: int, done_ms: int, days_updated, clock: PlantClock | None = None) -> ck.Check:
    """Looks every 5 min until the check passes or DONE + settle + interval + 5 min (--kpi-timeout-min overrides)."""
    if clock is None:
        clock, unknown = try_clock(ctx.lab)
        if unknown:
            return unknown
    minutes = getattr(ctx.cfg, "kpi_timeout_min", None) or wait_minutes(getattr(ctx.cfg, "timing", {}) or {})
    deadline = done_ms + int(minutes * MIN)
    ctx.log(f"KPI days: waiting up to {minutes:g} min after DONE (settle + interval + {EXTRA_MIN}); plant clock {clock.label}")
    while True:
        stored, pending = read_kpi(ctx, clock, from_ms, done_ms)
        check = kpi_days_restored(stored, pending, clock, from_ms, done_ms, days_updated)
        if check.ok or ctx.lab.dry or ctx.lab.now_ms() > deadline:
            return check
        ctx.log(f"KPI days: {check.detail}; next look in 5 min")
        ctx.lab.sleep(300)
