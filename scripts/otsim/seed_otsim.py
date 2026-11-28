#!/usr/bin/env python3
"""CHG-230 - OT test database seeder (LAB ONLY, never shipped: the release bundle excludes scripts/otsim/).

Copies a range of our historian (one device per loop: <prefix>.<SafeNode(loop)>, measurements pv sp op vp mode)
into root.otsim in the MQTT-equivalent OT layout, one series per loop and parameter:

    root.otsim.{site}.{loop}.{PV|SP|OP|MODE|VP}   measurements: value, quality ("GOOD")

  --cut-gap FROM TO   delete our historian's points in [FROM, TO) so the OT copy can back-fill them (lab only)
  --fill-percent N    write only N % of the points of the range, to test partial OT data
  --ns                write nanosecond timestamps (the IoTDB must be configured with timestamp_precision=ns)

  --layout plant      write the REAL plant OT layout instead (28 Nov inventory): one device per loop,
                      <plant-prefix>.<Unit>.<Loop>, each parameter a measurement of it (PV SP OP MODE VP, DOUBLE,
                      no quality), epoch ms. <plant-prefix> defaults to root.otsim.cpa (must stay under root.otsim.).
    --unit-map FILE   CSV loop_id,unit (header optional); loops not listed use unit "UNIT"
    --mode-map FILE   CSV mode_text,code; MODE is written as that numeric code. Default DEFAULT_MODE_MAP below is a
                      PLACEHOLDER (AUT=1) until the plant's mode_value_map is known - pass the real one with this flag
    --on-change       write SP, OP and MODE only when the value changes (PV at every source point), like the plant

Dry run is the default: reads are allowed, every write is printed and not sent unless --execute is given.
The password comes from OTSIM_WRITER_PASSWORD, never from argv. Talks REST v2 like migration/iotdb-move-loop-tree.py.
"""
from __future__ import annotations

import argparse
import base64
import datetime as dt
import json
import math
import os
import sys
import time
import urllib.request

import synth_seed

PARAMS = {"pv": "PV", "sp": "SP", "op": "OP", "mode": "MODE", "vp": "VP"}   # our measurement -> OT param
TEXT = {"mode"}
BATCH = 1000                # timestamps per multi-row INSERT
PAGE = 5000                 # rows per source query (paged by time > last_ts)
CHUNK_MS = 3_600_000        # 1 h source chunks, so the REST row limit is never hit
SAFE_ROOT = "root.otsim."   # writes are only allowed under this root
DEFAULT_TEMPLATE = "root.otsim.{site}.{loop}.{param}"
PLANT_PREFIX = "root.otsim.cpa"
DEFAULT_UNIT = "UNIT"
ON_CHANGE = {"sp", "op", "mode"}    # the plant stores these on change only (PV about every 1.5 s)
# PLACEHOLDER until the plant's mode_value_map is known (CHG-230): override with --mode-map. Keys are upper-case.
DEFAULT_MODE_MAP = {"AUT": 1, "AUTO": 1, "MAN": 2, "MANUAL": 2, "CAS": 3, "CASCADE": 3}


class IoTDBError(RuntimeError):
    pass


def safe_node(loop_id: str) -> str:
    """Port of IotDbWriteClient.SafeNode (src/backend/AMS.Api/Services): non letter/digit -> '_', digit-first -> '_' prefix."""
    if loop_id is None or not loop_id.strip():
        return "unknown"
    s = "".join(c if c.isalnum() else "_" for c in loop_id)
    return "_" + s if s[0].isdigit() else s


def series_path(template: str, site: str, loop: str, param: str) -> str:
    return template.format(site=site, loop=loop, param=param)


def load_csv_map(path: str, conv=str) -> dict:
    """Two-column CSV (key,value); a header row is skipped when its second cell does not convert."""
    import csv
    out = {}
    with open(path, newline="", encoding="utf-8") as f:
        for i, row in enumerate(csv.reader(f)):
            if len(row) < 2 or not row[0].strip():
                continue
            try:
                out[row[0].strip()] = conv(row[1].strip())
            except ValueError:
                if i:
                    raise
    return out


def parse_ms(v: str) -> int:
    d = dt.datetime.fromisoformat(v.replace("Z", "+00:00"))
    if d.tzinfo is None:
        d = d.replace(tzinfo=dt.timezone.utc)
    return int(d.timestamp() * 1000)


def iso(ms: int) -> str:
    return dt.datetime.fromtimestamp(ms / 1000, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def rest_transport(rest_url: str, user: str, password: str, retries: int = 3, timeout: float = 300):
    auth = base64.b64encode(f"{user}:{password}".encode()).decode()

    def post(endpoint: str, sql) -> dict:
        """sql is a statement, or a dict sent as the JSON body as is (insertTablet)."""
        body = json.dumps(sql if isinstance(sql, dict) else {"sql": sql}).encode()
        what = f"{endpoint} {sql.get('device')}" if isinstance(sql, dict) else sql
        for attempt in range(retries + 1):
            req = urllib.request.Request(f"{rest_url.rstrip('/')}/rest/v2/{endpoint}", data=body, method="POST",
                                         headers={"Content-Type": "application/json", "Authorization": f"Basic {auth}"})
            try:
                with urllib.request.urlopen(req, timeout=timeout) as r:
                    data = json.loads(r.read())
            except (OSError, ValueError) as e:
                if attempt == retries:
                    raise IoTDBError(f"REST call failed: {e}") from e
                time.sleep(5 * (attempt + 1))
                continue
            if isinstance(data, dict) and data.get("code") not in (None, 200):
                raise IoTDBError(f"IoTDB {data.get('code')}: {data.get('message')} -- {what}")
            return data
        raise AssertionError("unreachable")
    return post


def keep(i: int, percent: float) -> bool:
    """True for ~percent of the indices, spread evenly (floor-step), deterministic."""
    return int((i + 1) * percent / 100) > int(i * percent / 100)


class Seeder:
    def __init__(self, transport, execute: bool, out=print):
        self.transport, self.execute, self.out = transport, execute, out

    def read(self, sql: str) -> dict:
        return self.transport("query", sql)

    def write(self, sql: str) -> None:
        if self.execute:
            self.transport("nonQuery", sql)
        else:
            self.out(f"[dry-run] {sql}")

    def loops(self, prefix: str, spec: str) -> list[str]:
        if spec.strip().lower() != "all":
            return [x.strip() for x in spec.split(",") if x.strip()]
        resp = self.read(f"show devices {prefix}.*")
        names = resp.get("column_names") or []
        col = (resp.get("values") or [[]])[names.index("Device")] if "Device" in names else []
        return sorted(d[len(prefix) + 1:] for d in col if d.startswith(prefix + "."))

    def chunk_points(self, prefix: str, loop: str, a: int, b: int):
        """Yield [(ts_ms, {measurement: value})] pages of one loop in [a, b), time ascending, at most PAGE rows each."""
        cols = ",".join(PARAMS)
        cur = a
        while cur < b:
            resp = self.read(f"select {cols} from {prefix}.{safe_node(loop)} where time >= {cur} and time < {b} limit {PAGE}")
            names = [e.rsplit(".", 1)[-1] for e in resp.get("expressions") or []]
            vals = resp.get("values") or []
            ts = resp.get("timestamps") or []
            if ts:
                yield [(t, {n: vals[j][i] for j, n in enumerate(names)}) for i, t in enumerate(ts)]
            if len(ts) < PAGE:
                return
            cur = ts[-1] + 1          # page by time > last_ts

    def flush(self, rows: dict, final: bool = False) -> int:
        """Send full BATCH-sized statements; with final also the remainder. Key = device, or (device, columns)."""
        n = 0
        for key, vs in rows.items():
            dev, cols = key if isinstance(key, tuple) else (key, "timestamp,value,quality")
            while len(vs) >= BATCH or (final and vs):
                part, vs[:] = vs[:BATCH], vs[BATCH:]
                self.write(f"insert into {dev}({cols}) values{','.join(part)}")
                n += len(part)
        if final:
            rows.clear()
        return n

    def seed(self, a) -> int:
        if getattr(a, "layout", "mqtt") == "plant":
            return self.seed_plant(a)
        a_ms, b_ms = parse_ms(a.from_), parse_ms(a.to)
        mult = 1_000_000 if a.ns else 1
        n = skipped = 0
        for loop in self.loops(a.source_prefix, a.loops):
            idx = 0
            rows: dict[str, list[str]] = {}
            for lo in range(a_ms, b_ms, CHUNK_MS):
                for page in self.chunk_points(a.source_prefix, loop, lo, min(lo + CHUNK_MS, b_ms)):
                    for ts, row in page:
                        idx += 1
                        if not keep(idx - 1, a.fill_percent):
                            continue
                        for meas, param in PARAMS.items():
                            v = row.get(meas)
                            if v is None:
                                continue
                            if meas in TEXT:
                                lit = "'" + str(v).replace("'", "''") + "'"
                            elif math.isfinite(float(v)):
                                lit = repr(float(v))
                            else:
                                skipped += 1
                                continue
                            dev = series_path(a.path_template, a.site, loop, param)
                            rows.setdefault(dev, []).append(f"({ts * mult},{lit},'GOOD')")
                n += self.flush(rows)
            n += self.flush(rows, final=True)
        self.out(f"{'wrote' if self.execute else 'would write'} {n} points, skipped {skipped} non-finite")
        return n

    def seed_plant(self, a) -> int:
        """CHG-230 plant layout: <prefix>.<Unit>.<Loop>(timestamp,PV|SP|OP|MODE|VP), DOUBLE, no quality."""
        a_ms, b_ms = parse_ms(a.from_), parse_ms(a.to)
        mult = 1_000_000 if a.ns else 1
        units = load_csv_map(a.unit_map) if a.unit_map else {}
        mm = load_csv_map(a.mode_map, float) if a.mode_map else DEFAULT_MODE_MAP
        modes = {k.upper(): v for k, v in mm.items()}
        n = skipped = suppressed = 0
        for loop in self.loops(a.source_prefix, a.loops):
            dev = f"{a.plant_prefix}.{safe_node(units.get(loop, DEFAULT_UNIT))}.{safe_node(loop)}"
            idx, last = 0, {}
            rows: dict = {}
            for lo in range(a_ms, b_ms, CHUNK_MS):
                for page in self.chunk_points(a.source_prefix, loop, lo, min(lo + CHUNK_MS, b_ms)):
                    for ts, row in page:
                        idx += 1
                        if not keep(idx - 1, a.fill_percent):
                            continue
                        for meas, param in PARAMS.items():
                            v = row.get(meas)
                            if v is None:
                                continue
                            if meas in TEXT:
                                v = modes.get(str(v).strip().upper())
                                if v is None:
                                    skipped += 1
                                    continue
                            if not math.isfinite(float(v)):
                                skipped += 1
                                continue
                            v = float(v)
                            if a.on_change and meas in ON_CHANGE:
                                if last.get(meas) == v:
                                    suppressed += 1
                                    continue
                                last[meas] = v
                            rows.setdefault((dev, f"timestamp,{param}"), []).append(f"({ts * mult},{v!r})")
                n += self.flush(rows)
            n += self.flush(rows, final=True)
        self.out(f"{'wrote' if self.execute else 'would write'} {n} points, skipped {skipped} "
                 f"non-finite/unmapped, suppressed {suppressed} unchanged")
        return n

    def cut_gap(self, a) -> None:
        g0, g1 = parse_ms(a.cut_gap[0]), parse_ms(a.cut_gap[1])
        for loop in self.loops(a.source_prefix, a.loops):
            self.write(f"delete from {a.source_prefix}.{safe_node(loop)}.* where time >= {g0} and time < {g1}")


def read_password() -> str:
    p = os.environ.get("OTSIM_WRITER_PASSWORD")
    if not p:
        sys.exit("OTSIM_WRITER_PASSWORD is not set")
    return p


def parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--rest-url", default="http://127.0.0.1:8181", help="lab IoTDB REST (ams-iotdb publishes 8181)")
    p.add_argument("--user", default="otsim_writer")
    p.add_argument("--source-prefix", help="loop root, lab root.hdpev2.cpm / plant root.hdpe.cpm")
    p.add_argument("--from", dest="from_", help="ISO UTC start (inclusive)")
    p.add_argument("--to", help="ISO UTC end (exclusive)")
    p.add_argument("--loops", default="all", help="comma list or 'all'")
    p.add_argument("--site", default="site1")
    p.add_argument("--path-template", default=DEFAULT_TEMPLATE)
    p.add_argument("--layout", choices=("mqtt", "plant", "synthetic"), default="mqtt",
                   help="mqtt (default), plant (copy of our historian) or synthetic (simulated, see synth_seed.py)")
    p.add_argument("--plant-prefix", default=PLANT_PREFIX, help="plant layout: device prefix, under root.otsim.")
    p.add_argument("--unit-map", help="plant layout: CSV loop_id,unit")
    p.add_argument("--mode-map", help="plant layout: CSV mode_text,code (default is a placeholder)")
    p.add_argument("--on-change", action="store_true", help="plant layout: SP, OP, MODE only on change")
    p.add_argument("--cut-gap", nargs=2, metavar=("FROM", "TO"))
    p.add_argument("--fill-percent", type=float, default=100.0)
    p.add_argument("--ns", action="store_true")
    synth_seed.add_args(p)
    p.add_argument("--dry-run", action="store_true", help="default; print writes without sending")
    p.add_argument("--execute", action="store_true")
    p.add_argument("--i-am-on-the-lab", action="store_true", help="required with every --execute")
    return p


def main(argv=None, transport=None) -> int:
    a = parser().parse_args(argv)
    execute = a.execute and not a.dry_run
    if execute and not a.i_am_on_the_lab:
        print("--execute needs --i-am-on-the-lab (lab only)", file=sys.stderr)
        return 2
    if a.layout != "synthetic" and not a.source_prefix:
        print("--source-prefix is required for this layout", file=sys.stderr)
        return 2
    if a.layout == "synthetic" and not synth_seed.check_prefix(a.plant_prefix):
        print("--plant-prefix must be at or below root.traverse.ua or root.otsim", file=sys.stderr)
        return 2
    if not a.cut_gap and a.layout == "plant" and not (a.plant_prefix + ".").startswith(SAFE_ROOT):
        print(f"--plant-prefix must start with {SAFE_ROOT}", file=sys.stderr)
        return 2
    if not a.cut_gap and a.layout == "mqtt" and not a.path_template.startswith(SAFE_ROOT):
        print(f"--path-template must start with {SAFE_ROOT}", file=sys.stderr)
        return 2
    if not 0 < a.fill_percent <= 100:
        print("--fill-percent must be in (0, 100]", file=sys.stderr)
        return 2
    if not a.cut_gap and not (a.from_ and a.to):
        print("--from and --to are required", file=sys.stderr)
        return 2
    if transport is None and a.layout == "synthetic" and not execute:
        transport = lambda *_: {"code": 200}      # a synthetic dry run reads and writes nothing  # noqa: E731
    if transport is None:
        transport = rest_transport(a.rest_url, a.user, read_password())
    sd = Seeder(transport, execute)
    try:
        if a.layout == "synthetic":
            synth_seed.run(a, transport)
        elif a.cut_gap:
            sd.cut_gap(a)
        else:
            sd.seed(a)
    except (ValueError, OSError) as e:
        print(f"error: {e}", file=sys.stderr)
        return 2
    except IoTDBError as e:
        print(f"error: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
