"""CHG-237 (task 6.1i) - drill D10's monitor: one sample a minute into a CSV, the running maxima for the row, the early
projection every 5 minutes and the live-job restart watch (LAB ONLY, never shipped). The harness cancels nothing.
"""
from __future__ import annotations

import csv
import os

import d10_lab as dl
import d10_math as dm
from ctx import iso

FIELDS = ["at", "state", "read", "published", "parts", "parts_finished", "running_part", "part_of", "heap_used_gb", "heap_max_gb",
          "gc_ms", *[f"mem_{c}_gb" for c in dl.CONTAINERS], "iotdb_old_gen_gb", "disk_free_gb", "live_job_events"]
PART_FIELDS = ["segment", "chunk", "loops", "max_loops_per_job", "marks", "created", "finished", "minutes", "state", "error"]


def fmt(v) -> str:
    return "" if v is None else (f"{v:.3f}" if isinstance(v, float) else str(v))


class Monitor:
    def __init__(self, ctx, bid: str, csv_path: str, metrics_url: str, timeout_min: float):
        self.ctx, self.bid, self.csv_path, self.metrics_url, self.timeout_min = ctx, bid, csv_path, metrics_url, timeout_min
        self.parts_path = csv_path[:-4] + "-parts.csv" if csv_path.endswith(".csv") else csv_path + "-parts.csv"
        self.baseline = dl.live_baseline(ctx.lab)
        self.events: list = []
        self.max = {k: None for k in ("heap_used_gb", "heap_max_gb", "old_gen_gb", "gc_ms", *dl.CONTAINERS)}   # None = never read
        self.disk_min: dict = {}
        self.disk_before = ctx.lab.disk_free_gb()
        self.samples = 0
        self.started_ms = ctx.lab.now_ms()
        self._last_projection = 0
        if not ctx.lab.dry:
            os.makedirs(os.path.dirname(os.path.abspath(csv_path)), exist_ok=True)
            with open(csv_path, "w", newline="", encoding="utf-8") as f:
                csv.writer(f).writerow(FIELDS)

    def sample(self, run: dict, parts: list) -> dict:
        lab = self.ctx.lab
        tm, mem, old = dl.taskmanager(lab), dl.docker_stats(lab), dl.old_gen_gb(lab, self.metrics_url)
        disk = lab.disk_free_gb()
        found = dm.restart_events(self.baseline, lab.flink_jobs()) if self.baseline else []
        new = [e for e in found if e not in self.events]
        self.events += new
        running = next((p for p in parts if p["minutes"] is None), None)
        row = {"at": iso(lab.now_ms()), "state": run.get("state"), "read": run.get("readCount"),
               "published": run.get("publishedCount"), "parts": len(parts),
               "parts_finished": sum(1 for p in parts if p["minutes"] is not None),
               "running_part": f"{running['segment']}/{running['chunk']}" if running else "",
               "part_of": "/".join(str(x) for x in dm.part_number(dm.recalc_active(
                   lab.health("cplm-api"), self.bid)) if x is not None), **tm,
               **{f"mem_{c}_gb": mem.get(c) for c in dl.CONTAINERS}, "iotdb_old_gen_gb": old,
               "disk_free_gb": " ".join(f"{d}={g:.1f}" for d, g in disk.items()), "live_job_events": "; ".join(new)}
        for key, val in (("heap_used_gb", tm.get("heap_used_gb")), ("heap_max_gb", tm.get("heap_max_gb")),
                         ("old_gen_gb", old), ("gc_ms", tm.get("gc_ms"))):
            if val is not None:
                self.max[key] = val if self.max[key] is None else max(self.max[key], val)
        for c in dl.CONTAINERS:
            if mem.get(c) is not None:
                self.max[c] = mem[c] if self.max[c] is None else max(self.max[c], mem[c])
        for d, g in disk.items():
            self.disk_min[d] = min(self.disk_min.get(d, g), g)
        self.samples += 1
        if not lab.dry:
            with open(self.csv_path, "a", newline="", encoding="utf-8") as f:
                csv.writer(f).writerow([fmt(row.get(k)) for k in FIELDS])
            with open(self.parts_path, "w", newline="", encoding="utf-8") as f:
                w = csv.writer(f)
                w.writerow(PART_FIELDS)
                for p in sorted(parts, key=lambda p: (p["segment"], p["chunk"])):
                    w.writerow([p["segment"], p["chunk"], p["loops"], p["max_loops_per_job"] or "", p["marks"], iso(p["created"]),
                                iso(p["finished"]) if p["finished"] else "", fmt(p["minutes"]), p["state"], p["error"]])
        return row

    def project(self, parts: list, now_ms: int, force: bool = False) -> dict | None:
        """Prints the projection of the running part every 5 minutes (the first call prints at once)."""
        if not force and now_ms - self._last_projection < 5 * dm.MIN:
            return None
        part = next((p for p in sorted(parts, key=lambda p: (p["segment"], p["chunk"])) if p["minutes"] is None), None)
        if part is None:
            return None
        self._last_projection = now_ms
        source, sink = dl.job_records(self.ctx.lab, part["job"])
        proj = dm.projection(sink, source, part["expected_rows"], (now_ms - part["created"]) / dm.MIN, self.timeout_min)
        self.ctx.log(dm.projection_line(part, proj, self.timeout_min))
        self.ctx.log(dm.elapsed_line(part, proj["elapsed_min"], self.timeout_min))
        return proj

    def summary(self) -> str:
        m = self.max

        def g(v, nd=2):
            return "unknown" if v is None else f"{v:.{nd}f}"
        mems = ", ".join(f"{c.replace('ams-', '').replace('traverse-', '')} {g(m[c])}" for c in dl.CONTAINERS)
        disk = ", ".join(f"{d} {self.disk_before.get(d, 0):.1f} -> min {g(x, 1)}" for d, x in sorted(self.disk_min.items()))
        gc = "unknown" if m["gc_ms"] is None else f"{m['gc_ms'] / 1000:.0f} s"
        return (f"max TaskManager heap {g(m['heap_used_gb'])} of {g(m['heap_max_gb'])} GB, GC {gc}; "
                f"max IoTDB old gen {g(m['old_gen_gb'])} GB; max container memory GB: {mems}; disk free GB (before -> "
                f"lowest): {disk}; {self.samples} samples in {self.csv_path}")
