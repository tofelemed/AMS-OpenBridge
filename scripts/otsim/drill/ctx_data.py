"""CHG-237 (task 6.1c) - the drills' reads (LAB ONLY): recalculation rows, historian counts and the common checks.

Tables (read-only, traverse_cplm): analytics.cplm_gate_results (30_/53_: purpose, source, analysis_run_id),
analytics.analysis_run (53_/72_; queue markers carry manifest recalc_queue = true and segment -1,
cplm-api BackfillRecalcQueue.Manifest - never counted as submissions), analytics.cplm_gate_result_revision (72_).
IoTDB: our historian {LOOP_ROOT_PREFIX}.{SafeNode(loop)}.pv (ingestion HistorianPresence.cs); the OT test DB
root.otsim.cpa.<Unit>.<Loop>.PV.
"""
from __future__ import annotations

import datetime as dt
import json

import checks as ck
import checks_fast as cf
from plant_layout import safe_node

LIVE_TOPIC = "traverse.cpa.loop.samples.v1"                 # ingestion Kafka:LoopSamplesTopic
HOUR, MINUTE = 3_600_000, 60_000
EPOCH = "floor(extract(epoch from {c}) * 1000)::bigint"


def iso(ms: int) -> str:
    return dt.datetime.fromtimestamp(ms / 1000, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def sql_list(items) -> str:
    return ",".join("'" + str(x).replace("'", "''") + "'" for x in items) or "''"


class Reads:
    """Mixed into Ctx: needs self.lab, self.cfg, self.loops, self.marks, self.log."""

    # ---- recalculation -----------------------------------------------------------------------------------------
    def analysis_runs(self, bid: str) -> list:
        """(analysis_run_id, state, manifest) of a backfill's recalculation submissions, queue markers excluded."""
        if not bid:
            return []
        rows = self.lab.sql("traverse_cplm", f"""
            SELECT analysis_run_id, state, manifest::text FROM analytics.analysis_run
            WHERE purpose = 'BACKFILL' AND manifest->>'backfill_id' = {sql_list([bid])}
              AND manifest->>'recalc_queue' IS DISTINCT FROM 'true'""")
        return [(r[0], r[1], json.loads(r[2] or "{}")) for r in rows]

    @staticmethod
    def last_mark(subs: list) -> int:
        return max([int(s[2].get("last_mark_ms") or 0) for s in subs] or [0])

    def stamped_rows(self, ids, loops) -> dict:
        """{(loop, kind, end_ms): diagnosis} of LIVE rows carrying one of the run ids (inserted or replaced by it)."""
        if not ids:
            return {}
        rows = self.lab.sql("traverse_cplm", f"""
            SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, diagnosis FROM analytics.cplm_gate_results
            WHERE purpose = 'LIVE' AND source = 'flink' AND analysis_run_id IN ({sql_list(ids)})
              AND loop_id IN ({sql_list(loops)})""")
        return {(r[0], r[1], int(r[2])): r[3] for r in rows}

    def revisions(self, ids) -> list:
        if not ids:
            return []
        rows = self.lab.sql("traverse_cplm", f"""
            SELECT loop_id, window_kind, {EPOCH.format(c='window_end')}, old_diagnosis
            FROM analytics.cplm_gate_result_revision WHERE analysis_run_id IN ({sql_list(ids)})""")
        return [(r[0], r[1], int(r[2]), r[3]) for r in rows]

    def windows_over(self, loops, g0: int, g1: int, until_ms: int) -> list:
        """Newest LIVE fused row of EVERY window that covers [g0, g1) and ends by until_ms:
        (loop, kind, end_ms, diagnosis, analysis_run_id or None)."""
        out = []
        for kind in ck.FUSED_KINDS:
            hi = min(g1 + ck.window_ms(kind), until_ms)
            rows = self.lab.sql("traverse_cplm", f"""
                SELECT DISTINCT ON (loop_id, window_kind, window_end) loop_id, window_kind,
                       {EPOCH.format(c='window_end')}, diagnosis, COALESCE(analysis_run_id::text, '')
                FROM analytics.cplm_gate_results
                WHERE purpose = 'LIVE' AND source = 'flink' AND loop_id IN ({sql_list(loops)}) AND window_kind = '{kind}'
                  AND window_end > to_timestamp({g0} / 1000.0) AND window_end < to_timestamp({hi} / 1000.0)
                ORDER BY loop_id, window_kind, window_end, created_at DESC""")
            out += [(r[0], r[1], int(r[2]), r[3], r[4] or None) for r in rows]
        return out

    def recalc_check(self, bid: str, loops, name: str = "recalculated") -> tuple:
        subs = self.analysis_runs(bid)
        ids = [s[0] for s in subs]
        stamped, revs = self.stamped_rows(ids, loops), self.revisions(ids)
        return ck.recalculated(subs, len(stamped), len(revs), name), subs, ids, stamped, revs

    # ---- historian counts ----------------------------------------------------------------------------------------
    def _counts(self, sql: str, missing_ok: bool) -> dict:
        try:
            data = self.lab.iotdb(sql)
        except Exception as e:                                # noqa: BLE001
            if missing_ok and "not exist" in str(e).lower():
                return {}                                     # our historian: a loop never written holds no point
            raise
        ts, vals = data.get("timestamps") or [], (data.get("values") or [[]])
        col = vals[0] if vals else []
        return {int(t): int(col[i] or 0) for i, t in enumerate(ts) if i < len(col)}

    def ot_device(self, loop: str) -> str:
        """The loop's OT device; not found is an ERROR (fix round C2), never a guessed path."""
        if self._ot_devices is None:
            data = self.lab.iotdb(f"SHOW DEVICES {self.cfg.ot_prefix}.**")
            names = data.get("column_names") or []
            col = (data.get("values") or [[]])[names.index("Device")] if "Device" in names else []
            self._ot_devices = {}
            for d in col:
                self._ot_devices.setdefault(d.rsplit(".", 1)[-1], []).append(d)
        found = self._ot_devices.get(safe_node(loop), [])
        if self.lab.dry:
            return found[0] if found else f"{self.cfg.ot_prefix}.<unit>.{safe_node(loop)}"
        if len(found) != 1:
            raise RuntimeError(f"OT device of {loop} {'not found' if not found else 'found twice'} under {self.cfg.ot_prefix}")
        return found[0]

    def hour_check(self, loop: str, from_ms: int, to_ms: int, name: str | None = None, ot_holes=()) -> ck.Check:
        """Our historian per hour against the OT PV count; hours fully inside an intended OT hole must hold nothing."""
        return self.bucket_check(loop, from_ms, to_ms, HOUR, name or f"{loop} historian per hour vs OT", ot_holes)

    def minute_check(self, loop: str, from_ms: int, to_ms: int, name: str | None = None, ot_holes=(),
                     min_hole_buckets: int = 0, end_info: bool = False) -> ck.Check:
        """Per minute over a short cut (fast fix F3/F4): each minute must hold exactly the points the joiner makes from the
        OT samples stored for it (checks_fast.grid_join, on the loop's own grid); one point either way only on the two
        edge minutes. INFO only (not judged): with end_info the partial minute holding to_ms (D3: later samples went
        live, N1); a minute that starts within 1 s after from_ms (the last live point may land there, N4)."""
        f, t = from_ms - from_ms % MINUTE, to_ms - to_ms % MINUTE + (MINUTE if to_ms % MINUTE else 0)
        info = set()
        if end_info and to_ms % MINUTE:
            info.add(to_ms - to_ms % MINUTE)
        nxt = f + MINUTE
        if from_ms % MINUTE and nxt - from_ms <= 1000 and nxt < t:
            info.add(nxt)
        ours = self._counts(f"SELECT count(pv) FROM {self.cfg.loop_prefix}.{safe_node(loop)} GROUP BY ([{f}, {t}), 1m)",
                            missing_ok=True)
        data = self.lab.iotdb(f"SELECT PV FROM {self.ot_device(loop)} WHERE time >= {f - MINUTE} AND time < {t}")
        ot_ts = sorted(int(x) for x in data.get("timestamps") or [])
        buckets = list(range(f, t, MINUTE))
        empty = {b for b in buckets if any(a <= b and b + MINUTE <= e for a, e in ot_holes)}
        edges = {from_ms - from_ms % MINUTE, (to_ms - 1) - (to_ms - 1) % MINUTE}
        return cf.minute_counts(ours, ot_ts, buckets, edges - info, empty, min_hole_buckets, self.grid_seconds(loop),
                                name or f"{loop} historian per minute vs OT", info)

    def minute_counts_of(self, loop: str, f: int, t: int) -> tuple:
        """(our count per minute, OT PV timestamps) of [f, t), minute aligned."""
        ours = self._counts(f"SELECT count(pv) FROM {self.cfg.loop_prefix}.{safe_node(loop)} GROUP BY ([{f}, {t}), 1m)",
                            missing_ok=True)
        data = self.lab.iotdb(f"SELECT PV FROM {self.ot_device(loop)} WHERE time >= {f} AND time < {t}")
        return ours, sorted(int(x) for x in data.get("timestamps") or [])

    def grid_seconds(self, loop: str) -> int:
        """N3: the loop's join grid, read from the data-source configs and ingestion.loop_state (read-only)."""
        if getattr(self, "_grids", None) is None:
            _, sources = self.lab.api("GET", "/api/ingestion/data-sources", dry_value=[])
            rows = self.lab.sql("traverse_ingestion", "SELECT loop_id, config_id::text FROM ingestion.loop_state "
                                f"WHERE loop_id IN ({sql_list(self.loops)})") if self.loops else []
            self._grids = {lp: cf.loop_grid_seconds(lp, [tuple(r) for r in rows], sources or [], self.ds_id)
                           for lp in self.loops}
        return self._grids.get(loop) or 5

    def bucket_check(self, loop, from_ms, to_ms, bucket_ms, name, ot_holes=()) -> ck.Check:
        unit = "1h" if bucket_ms == HOUR else "1m"
        g = f"GROUP BY ([{from_ms}, {to_ms}), {unit})"
        ours = self._counts(f"SELECT count(pv) FROM {self.cfg.loop_prefix}.{safe_node(loop)} {g}", missing_ok=True)
        ot = self._counts(f"SELECT count(PV) FROM {self.ot_device(loop)} {g}", missing_ok=False)
        buckets = list(range(from_ms, to_ms, bucket_ms))
        empty = {b for b in buckets if any(a <= b and b + bucket_ms <= e for a, e in ot_holes)}
        return ck.bucket_counts(ours, ot, buckets, bucket_ms, expect_ot_empty=empty, name=name)

    def ours_between(self, loop: str, from_ms: int, to_ms: int) -> int:
        data = self.lab.iotdb(f"SELECT count(pv) FROM {self.cfg.loop_prefix}.{safe_node(loop)} "
                              f"WHERE time >= {from_ms} AND time < {to_ms}")
        vals = data.get("values") or [[0]]
        return int((vals[0] or [0])[0] or 0) if vals else 0

    # ---- the common checks ---------------------------------------------------------------------------------------
    def snapshot(self) -> dict:
        return {"jobs": self.lab.flink_job_states(ck.WATCHED_JOBS), "cplm": self.lab.health("cplm-api"),
                "ing": self.lab.health("ingestion-service"), "twin": self.twin_status(), "at": self.lab.now_ms()}

    def common_checks(self, before: dict, allow_flink_restart: bool = False) -> list:
        since, now = before["at"], self.lab.now_ms()
        topic = getattr(self.cfg, "live_topic", None) or LIVE_TOPIC
        probe = self.lab.kafka_read(topic, since, now, self.cfg.probe_records)   # everything from the drill start
        tb, ta = before.get("twin") or {}, self.twin_status()
        twin_bad = [w for w, bad in (("not running", not ta.get("running")), ("MQTT down", not ta.get("mqtt_connected")),
                                     (f"OT write failures +{(ta.get('ot_failures') or 0) - (tb.get('ot_failures') or 0)}",
                                      (ta.get("ot_failures") or 0) > (tb.get("ot_failures") or 0)),
                                     (f"OT points dropped {ta.get('ot_dropped')}", (ta.get("ot_dropped") or 0) > (tb.get("ot_dropped") or 0)),
                                     (f"OT backlog {ta.get('ot_backlog')}", (ta.get("ot_backlog") or 0) > 10)) if bad]
        self.flink_final = self.lab.flink_job_states(ck.WATCHED_JOBS)
        out = [ck.no_historical(probe),
               ck.flink_unaffected(before["jobs"], self.flink_final, since, allow_flink_restart),
               ck.no_second_live_row([tuple(r) for r in self.lab.sql("traverse_cplm", f"""
                   SELECT loop_id, window_kind, window_end, count(*) FROM analytics.cplm_gate_results
                   WHERE purpose = 'LIVE' AND source = 'flink' AND loop_id IN ({sql_list(self.loops)})
                     AND window_end >= to_timestamp({since - 2 * 86_400_000} / 1000.0)
                   GROUP BY 1, 2, 3 HAVING count(*) > 1""")]),
               ck.health_counters(before["cplm"], self.lab.health("cplm-api"), before["ing"],
                                  self.lab.health("ingestion-service")),
               ck.Check("twin OT and live output healthy", not twin_bad,
                        f"OT points {ta.get('ot_points')}, failures {ta.get('ot_failures')}, sent {ta.get('sent')}",
                        "; ".join(twin_bad) + (f" ({ta.get('ot_last_error')})" if ta.get("ot_last_error") else "")),
               ck.disk_free(self.lab.disk_free_gb(), self.cfg.min_free_gb)]
        if self.lab.dry:                                   # nothing was read: a dry run proves nothing
            out = [ck.Check(c.name, True, "dry run") for c in out]
        return out
