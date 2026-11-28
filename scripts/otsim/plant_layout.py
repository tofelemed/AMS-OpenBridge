"""CHG-230 - plant layout helpers for the synthetic OT seeder (LAB ONLY, never shipped).

Real plant layout (owner inventory, 28 Nov 2026): root.traverse.ua.cpa.<Unit>.<Loop>.<PARAM>, a few devices directly
under root.traverse.ua.cpa, parameters PV SP OP MODE (+ P I D GW where the plant has them), all DOUBLE, no quality.
"""
from __future__ import annotations

import csv
import hashlib
import re
from dataclasses import dataclass

SAFE_ROOTS = ("root.traverse.ua", "root.otsim")      # the only roots this tool may ever write under
DEFAULT_PREFIX = "root.otsim.cpa"                     # lab default: the test database; plant shape below it
DEFAULT_UNIT = "U000_Unassigned"
# Documented default of the source's mode_value_map (ingestion comment: 1=AUT, 2=MAN, 3=CAS, 4=IMAN). Override with a
# CSV mode_text,code (--mode-map) exported from the lab data source's loop_ingest.mode_value_map.
DEFAULT_MODE_CODES = {"AUT": 1.0, "MAN": 2.0, "CAS": 3.0}
TYPE_BY_PREFIX = (("FIC", "flow"), ("FC", "flow"), ("LIC", "level"), ("LC", "level"), ("PIC", "pressure"),
                  ("PC", "pressure"), ("TIC", "temperature"), ("TC", "temperature"))
TYPE_BY_REGISTRY = {"FIC": "flow", "LIC": "level", "TIC": "temperature", "PIC": "pressure", "PIC_GAS": "pressure",
                    "PIC_VAPOUR": "pressure"}
CLS_BY_TYPE = {"flow": "Flow", "pressure": "Pressure", "level": "Level", "temperature": "Temperature",
               "generic": "Flow"}
BEHAVIOURS = ("healthy", "oscillating", "sluggish", "stiction", "frozen")


@dataclass(frozen=True)
class LoopSpec:
    loop_id: str
    unit: str            # "" = device sits directly under the prefix
    loop_type: str       # flow level pressure temperature generic
    behaviour: str = "healthy"
    fcs: str = ""        # MQTT topic level OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item}
    cls: str = ""        # Flow Pressure Level Temperature (TYPE_CLASS of scripts/sim/loop_step_sim.py)


def safe_node(name: str) -> str:
    """Same rule as IotDbWriteClient.SafeNode: non letter/digit -> '_', digit-first -> '_' prefix."""
    if name is None or not name.strip():
        return "unknown"
    s = "".join(c if c.isalnum() else "_" for c in name)
    return "_" + s if s[0].isdigit() else s


def stable_int(*parts) -> int:
    return int.from_bytes(hashlib.sha256("|".join(str(p) for p in parts).encode()).digest()[:8], "big")


def check_prefix(prefix: str) -> bool:
    """True only for a plain path equal to or below root.traverse.ua / root.otsim (no wildcards, no whitespace: the
    path is used as given, so " root.otsim.cpa" would make a bad device path - review 6.1b minor 4)."""
    p = prefix or ""
    if not p or any(c.isspace() for c in p) or "*" in p or ".." in p or p.endswith("."):
        return False
    return any(p == r or p.startswith(r + ".") for r in SAFE_ROOTS)


def infer_type(loop_id: str, hint: str = "") -> str:
    """Type from the registry's loop_type when it is known, else from the loop id's letter prefix, else generic."""
    t = TYPE_BY_REGISTRY.get((hint or "").strip().upper())
    if t:
        return t
    letters = re.match(r"[A-Za-z]+", loop_id.strip())
    head = letters.group(0).upper() if letters else ""
    for pre, typ in TYPE_BY_PREFIX:
        if head.startswith(pre):
            return typ
    return "generic"


def load_loops(path: str) -> list[tuple[str, str, str, str, str]]:
    """CSV with header loop_id[,fcs][,cls][,unit][,type|loop_type] (any order); without a header the columns are
    loop_id,fcs,cls,unit,type. Returns (loop_id, unit, type, fcs, cls); fcs and cls may be empty."""
    with open(path, newline="", encoding="utf-8-sig") as f:
        rows = [r for r in csv.reader(f) if r and r[0].strip()]
    if not rows:
        return []
    head = [c.strip().lower() for c in rows[0]]
    if "loop_id" in head:
        ix = {k: head.index(k) for k in ("loop_id", "unit", "type", "loop_type", "fcs", "cls") if k in head}
        rows = rows[1:]
    else:
        ix = {"loop_id": 0, "fcs": 1, "cls": 2, "unit": 3, "type": 4}

    def cell(r, k):
        return r[ix[k]].strip() if k in ix and ix[k] < len(r) else ""
    return [(cell(r, "loop_id"), cell(r, "unit"), cell(r, "type") or cell(r, "loop_type"), cell(r, "fcs"),
             cell(r, "cls")) for r in rows]


def assign_behaviours(loop_ids: list[str], seed: int, overrides: dict[str, str] | None = None) -> dict[str, str]:
    """Deterministic mix over the FULL loop list (so a subset run keeps the same behaviour per loop).

    Ranked by hash; counts scale with the fleet: 161 loops -> 1 frozen, 2 stiction, 6 oscillating, 6 sluggish.
    Fewer than 8 loops are all healthy (use overrides to force a behaviour)."""
    n = len(loop_ids)
    order = sorted(loop_ids, key=lambda l: stable_int(seed, "behaviour", l))
    frozen = 1 if n >= 20 else 0
    stiction = 2 if n >= 20 else (1 if n >= 8 else 0)
    osc = sluggish = round(n * 0.04) if n >= 20 else (1 if n >= 8 else 0)
    plan = (["frozen"] * frozen + ["stiction"] * stiction + ["oscillating"] * osc + ["sluggish"] * sluggish)
    out = {l: "healthy" for l in loop_ids}
    for l, b in zip(order, plan):
        out[l] = b
    for l, b in (overrides or {}).items():
        if b not in BEHAVIOURS:
            raise ValueError(f"unknown behaviour '{b}' (one of {', '.join(BEHAVIOURS)})")
        out[l] = b
    return out


def build_specs(rows: list[tuple], seed: int, direct_percent: float = 3.0,
                overrides: dict[str, str] | None = None) -> list[LoopSpec]:
    """Specs for every CSV row. direct_percent of the loops (by hash) get no unit: the device sits under the prefix."""
    beh = assign_behaviours([r[0] for r in rows], seed, overrides)
    specs = []
    for loop, unit, typ, *rest in rows:
        fcs, cls = (rest + ["", ""])[:2]
        direct = (stable_int(seed, "direct", loop) % 10000) < direct_percent * 100
        u = "" if direct else safe_node(unit or DEFAULT_UNIT)
        lt = infer_type(loop, typ)
        specs.append(LoopSpec(loop, u, lt, beh[loop], fcs or loop, cls or CLS_BY_TYPE[lt]))
    return specs


def device_path(prefix: str, spec: LoopSpec) -> str:
    return ".".join(p for p in (prefix, spec.unit, safe_node(spec.loop_id)) if p)


def parse_pairs(text: str) -> dict[str, str]:
    """'A=frozen,B=stiction' -> dict."""
    out = {}
    for item in (text or "").split(","):
        if item.strip():
            k, _, v = item.partition("=")
            out[k.strip()] = v.strip().lower()
    return out
