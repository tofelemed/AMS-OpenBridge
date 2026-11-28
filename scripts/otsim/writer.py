"""CHG-230 - IoTDB REST insertTablet writer for the synthetic OT seeder (LAB ONLY, never shipped).

One tablet = one device + one measurement (non-aligned: PV, SP, OP and MODE have different timestamps), column-major
values as the REST v2 /insertTablet endpoint wants them. Tablets are posted by a small thread pool (HTTP releases the
GIL) while the main thread keeps simulating. Dry run prints a sample and posts nothing.
"""
from __future__ import annotations

import time
from concurrent.futures import ThreadPoolExecutor

from plant_layout import check_prefix

NS = 1_000_000


class TabletWriter:
    def __init__(self, transport, execute: bool, ns: bool = False, tablet_rows: int = 20000, threads: int = 4,
                 out=print, sample_rows: int = 3):
        self.transport, self.execute, self.ns, self.rows, self.out = transport, execute, ns, tablet_rows, out
        self.sample_rows = sample_rows
        self.pool = ThreadPoolExecutor(threads) if execute and threads > 1 else None
        self.pending: list = []
        self.points = self.tablets = 0
        self.t0 = time.time()
        self.shown: set = set()

    def _post(self, payload: dict) -> None:
        self.transport("insertTablet", payload)

    def write(self, device: str, measurement: str, ts: list[int], vals: list[float]) -> int:
        """Send one series chunk-wise; returns the number of points handled. Refuses a device outside the safe roots."""
        if not check_prefix(device):
            raise ValueError(f"refusing to write outside root.traverse.ua / root.otsim: {device}")
        n = len(ts)
        for i in range(0, n, self.rows):
            t = [x * NS for x in ts[i:i + self.rows]] if self.ns else ts[i:i + self.rows]
            v = vals[i:i + self.rows]
            payload = {"timestamps": t, "measurements": [measurement], "data_types": ["DOUBLE"], "values": [v],
                       "is_aligned": False, "device": device}
            self.tablets += 1
            if not self.execute:
                self._sample(device, measurement, t, v)
            elif self.pool:
                self.pending.append(self.pool.submit(self._post, payload))
                self._drain(32)
            else:
                self._post(payload)
        self.points += n
        return n

    def _sample(self, device, measurement, t, v) -> None:
        if (device, measurement) in self.shown or len(self.shown) >= self.sample_rows * 40:
            return
        self.shown.add((device, measurement))
        first = ", ".join(f"({a},{b})" for a, b in list(zip(t, v))[:self.sample_rows])
        self.out(f"[dry-run] insertTablet {device}.{measurement} DOUBLE rows={len(t)} first: {first}")

    def _drain(self, keep: int = 0) -> None:
        while len(self.pending) > keep:
            self.pending.pop(0).result()          # re-raises a failed post

    def rate(self) -> float:
        return self.points / max(time.time() - self.t0, 1e-9)

    def close(self) -> None:
        self._drain(0)
        if self.pool:
            self.pool.shutdown()
