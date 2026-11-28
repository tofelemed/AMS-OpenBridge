"""CHG-237 (task 6.1c) - OT twin controls (LAB ONLY, never shipped).

The control file: the `cut` / `restore` / `ot-hole` / `stop` subcommands write it, the running twin reads it every
second and reports what it applied in the status file. Both files are JSON, written atomically (temp file + replace),
in a state directory OUTSIDE the repository (default %TEMP%/otsim-twin, or OTSIM_TWIN_DIR), so a lab run never leaves
files in the working tree.

The live router is pure logic (unit-tested with fakes): which messages go to MQTT now, which wait in the buffer
(a cut with --buffer, like a gateway's store-and-forward), and the flush on restore - oldest first, original times kept,
at most flush_rate messages per second.

Replay modes on restore (the brief: "flush the buffered messages first"):
- first:      the restored loops stay paused until their buffer is empty; new samples queue behind it, so every loop's
              messages reach the broker in time order (the literal reading of the brief; the default);
- concurrent: live output resumes at once and the buffer flushes behind it. No buffered value of a signal is sent
              before that signal's fresh live value (the restore snapshot carries every signal), so ingestion's live
              door (LateSampleGuard) sees each old message as older than the value it holds: past
              past_skew_max_seconds it is routed to the backfill path. Drill D3 (S16) uses it; D3b observes 'first'.
Flushed messages are always published with retain=false.
"""
from __future__ import annotations

import json
import os
import tempfile
import time
from collections import deque

CONTROL, STATUS, STOP_FILE = "control.json", "status.json", "stop"
HISTORY = "control-history.jsonl"     # every applied cut / restore / ot-hole / republish / start, one JSON line each
REPLAY_MODES = ("first", "concurrent")
DEFAULT_FLUSH_RATE = 500
STALE_S = 10                       # a status older than this means the twin is not running


def default_state_dir() -> str:
    return os.environ.get("OTSIM_TWIN_DIR") or os.path.join(tempfile.gettempdir(), "otsim-twin")


def empty_control() -> dict:
    return {"seq": 0, "cut": None, "ot_hole": [], "restore": 0, "flush_rate": DEFAULT_FLUSH_RATE,
            "replay": "first", "republish": 0, "stop": False}


def read_json(path: str, default=None):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def write_json(path: str, data) -> None:
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path) or ".", suffix=".tmp")
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=1)
    for attempt in range(20):                      # Windows: a reader may hold the file for a moment
        try:
            os.replace(tmp, path)
            return
        except PermissionError:
            time.sleep(0.05 * (attempt + 1))
    os.replace(tmp, path)


def read_history(path: str) -> list | None:
    """The twin's control history (fast fix F2: D8 checks --clean-since against it); None when it cannot be read."""
    try:
        with open(path, encoding="utf-8") as f:
            return [json.loads(line) for line in f if line.strip()]
    except (OSError, ValueError):
        return None


def parse_loops(text: str):
    """'all' -> 'all'; 'A, B' -> ['A', 'B']."""
    if (text or "").strip().lower() == "all":
        return "all"
    loops = [x.strip() for x in (text or "").split(",") if x.strip()]
    if not loops:
        raise ValueError("--loops needs 'all' or a comma list of loop ids")
    return loops


def command(ctl: dict, name: str, loops=None, buffer: bool = False, on: bool = True,
            flush_rate: int = DEFAULT_FLUSH_RATE, replay: str = "first", now_ms: int = 0) -> dict:
    """The control after one subcommand. A cut replaces the cut in force; ot-hole adds or removes loops."""
    c = dict(empty_control(), **(ctl or {}))
    if name == "cut":
        c["cut"] = {"loops": loops, "buffer": bool(buffer), "at_ms": now_ms}
    elif name == "restore":
        if replay not in REPLAY_MODES:
            raise ValueError(f"--replay must be one of {', '.join(REPLAY_MODES)}")
        if flush_rate <= 0:
            raise ValueError("--flush-rate must be greater than 0")
        c.update(cut=None, restore=c["restore"] + 1, flush_rate=int(flush_rate), replay=replay)
    elif name == "ot-hole":
        hole = set(c.get("ot_hole") or [])
        if loops == "all":
            hole = {"all"} if on else set()
        elif on:
            hole |= set(loops)
        else:
            hole -= set(loops)
        c["ot_hole"] = sorted(hole)
    elif name == "republish":
        c["republish"] = c.get("republish", 0) + 1         # an integrity publish of every loop's current values
    elif name == "stop":
        c["stop"] = True
    else:
        raise ValueError(f"unknown command {name}")
    c["seq"] = c["seq"] + 1
    return c


def in_set(loops, loop: str) -> bool:
    return loops == "all" or (loops is not None and loop in loops)


def in_hole(hole, loop: str) -> bool:
    return "all" in (hole or ()) or loop in (hole or ())


class LiveRouter:
    """Decides what reaches MQTT. Messages are (t_ms, loop_id, param, value) tuples in time order."""

    def __init__(self, max_buffer: int = 5_000_000):
        self.cut_loops = None              # None | "all" | frozenset
        self.buffering = False
        self.buffer: deque = deque()
        self.max_buffer = max_buffer
        self.flushing = False
        self.flush_loops = None
        self.flush_rate = DEFAULT_FLUSH_RATE
        self.replay = "first"
        self.dropped = self.overflow = self.flushed = 0
        self._credit = 0.0
        self.fresh: set = set()            # (loop, param) sent live since the last restore

    def is_cut(self, loop: str) -> bool:
        return in_set(self.cut_loops, loop)

    def cut(self, loops, buffer: bool) -> None:
        self.cut_loops = "all" if loops == "all" else frozenset(loops)
        self.buffering = bool(buffer)

    def restore(self, flush_rate: int = DEFAULT_FLUSH_RATE, replay: str = "first"):
        """Lifts the cut; returns the loops that were cut (None when there was no cut)."""
        restored = self.cut_loops
        self.cut_loops, self.buffering = None, False
        if self.buffer:
            self.flushing, self.flush_rate, self.replay = True, flush_rate, replay
            self.flush_loops = restored if restored is not None else "all"
            self._credit = 0.0
            self.fresh = set()
        return restored

    def _keep(self, m) -> None:
        if len(self.buffer) >= self.max_buffer:
            self.buffer.popleft()
            self.overflow += 1
        self.buffer.append(m)

    def _may_flush(self, m) -> bool:
        """A buffered message may go now: its loop is not cut again, and in concurrent replay its signal already sent a
        fresh live value since the restore (so ingestion holds that newer value first - task 6.1c fix round, I1)."""
        return not self.is_cut(m[1]) and (self.replay != "concurrent" or (m[1], m[2]) in self.fresh)

    def _batch(self, n: int) -> list:
        batch = []
        while self.buffer and len(batch) < n and self._may_flush(self.buffer[0]):
            batch.append(self.buffer.popleft())
        if len(batch) < n and self.buffer:                 # a held head: take the rest in order, keep the held ones
            kept: deque = deque()
            while self.buffer:
                m = self.buffer.popleft()
                (batch if len(batch) < n and self._may_flush(m) else kept).append(m)
            self.buffer = kept
        return batch

    def route(self, msgs, elapsed_s: float = 1.0) -> list:
        """[(message, flushed)]: flushed = it comes from the buffer (the twin publishes those with retain=false)."""
        live = []
        waits = self.flushing and self.replay == "first"
        for m in msgs:
            loop = m[1]
            if self.is_cut(loop):
                if self.buffering:
                    self._keep(m)
                else:
                    self.dropped += 1
            elif waits and in_set(self.flush_loops, loop):
                self._keep(m)                             # behind the buffer: time order per loop is kept
            else:
                live.append(m)
        if not self.flushing:
            return [(m, False) for m in live]
        self.fresh.update((m[1], m[2]) for m in live)
        self._credit = min(self._credit + self.flush_rate * max(elapsed_s, 0.0), 2.0 * self.flush_rate)
        batch = self._batch(min(int(self._credit), len(self.buffer)))
        self._credit -= len(batch)
        self.flushed += len(batch)
        if not self.buffer:
            self.flushing, self.flush_loops, self._credit = False, None, 0.0
        flushed, fresh = [(m, True) for m in batch], [(m, False) for m in live]
        return flushed + fresh if self.replay == "first" else fresh + flushed

    def state(self) -> dict:
        cut = None if self.cut_loops is None else ("all" if self.cut_loops == "all" else sorted(self.cut_loops))
        return {"cut": cut, "buffering": self.buffering, "buffered": len(self.buffer), "flushing": self.flushing,
                "replay": self.replay if self.flushing else None, "dropped": self.dropped, "flushed": self.flushed,
                "buffer_overflow": self.overflow}


def twin_running(status: dict | None, now_s: float | None = None) -> bool:
    if not status or status.get("state") != "running":
        return False
    return (now_s if now_s is not None else time.time()) - status.get("tick_ms", 0) / 1000.0 <= STALE_S
