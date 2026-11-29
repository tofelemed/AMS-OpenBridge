"""CHG-237 (task 6.1h fix 7) - the gap-register precondition of the drills that cut (LAB ONLY, never shipped).

An old OPEN gap in the register changes what a drill proves: a source-wide row of the drill loops' live source stays OPEN
until most of the source's loops flow again (so the new cut merges into it and no clean gap of its own opens), and a
WAITING / LOADING row of a drill loop makes the scheduler start runs the drill did not plan. So before the first cut the
harness reads GET /api/ingestion/gaps (GapDto: gapId, dataSourceId, loopId null = whole source, startUtc, endUtc, state,
origin, reason, backfillId) and /health gaps.sourceWide (Task 1.2f; a missing field means none). Any of these makes the
drill INCOMPLETE ("precondition: ...") with the row ids and the dismiss command. The harness never dismisses a row itself.

Review round 1: /health gaps.sourceWide[].source is the data source NAME (OtLoopSubscriber passes status.Name), so an entry
blocks only when it is of a drill loop's live source (names resolved from GET /data-sources); another source's entry is an
INFO line. A name that cannot be resolved, or that two sources share, and an unreadable register or /health are INCOMPLETE
with the reason: the precondition never reads "clean" from something it could not read.
"""
from __future__ import annotations

import checks as ck
from ctx_data import sql_list

CUTTING = {"D2", "D2+", "D3", "D3B", "D4", "D5", "D6", "D7", "D11"}      # drills that cut the live output
SOURCE_WIDE_SHARE = 0.9                                        # Gaps:SourceWideShare (a cut of this share of the live loops is source-wide)
SENDING_WINDOW_MS = 5 * 60_000                                 # a loop "sends data" when it emitted within the last 5 min
ACTIVE_STATES = ("OPEN", "WAITING", "LOADING")
DISMISS = "POST /api/ingestion/gaps/{id}/dismiss"
NAME = "precondition: gap register is clean for the drill loops"


def live_source_ids(ctx, loops) -> set:
    """The sources the drill loops flow through: the config ids in ingestion.loop_state, else the active MQTT sources."""
    ids = set()
    if loops:
        ids = {r[1] for r in ctx.lab.sql("traverse_ingestion", "SELECT loop_id, config_id::text FROM ingestion.loop_state "
                                         f"WHERE loop_id IN ({sql_list(loops)})")}
    if not ids:
        _, sources = ctx.lab.api("GET", "/api/ingestion/data-sources", dry_value=[])
        ids = {s.get("configId") for s in sources or [] if s.get("profileType") == "MQTT_LOOP_SAMPLES" and s.get("isActive")}
    return ids


def source_names(ctx, ids: set):
    """({config id: name}, problem or None) of the drill loops' live sources, from GET /data-sources (fail closed)."""
    _, sources = ctx.lab.api("GET", "/api/ingestion/data-sources", dry_value=[])
    rows = sources if isinstance(sources, list) else []
    names = {i: next((r.get("name") or "" for r in rows if r.get("configId") == i), "") for i in ids}
    bad = sorted(i for i, n in names.items() if not n)
    if bad:
        return names, f"the name of live source(s) {bad} cannot be resolved"
    dup = sorted(n for n in set(names.values()) if sum(1 for r in rows if r.get("name") == n) > 1)
    if dup:
        return names, f"two data sources share the name(s) {dup}"
    return names, None


def blockers(gaps: list, health: dict | None, loops, sources: set, names=None) -> tuple:
    """([(kind, text)] that block, [INFO lines]) from the register rows and the /health gaps part."""
    out, info, mine = [], [], set((names or {}).values())
    for g in gaps or []:
        state = g.get("state")
        if g.get("loopId") is None and state == "OPEN" and g.get("dataSourceId") in sources:
            out.append((f"OPEN source-wide row {g.get('gapId')}", f"since {g.get('startUtc')}, source {g.get('dataSourceId')}"))
        elif g.get("loopId") in loops and state in ACTIVE_STATES:
            out.append((f"{state} row {g.get('gapId')} of {g.get('loopId')}", f"since {g.get('startUtc')}"))
    for w in ((health or {}).get("gaps") or {}).get("sourceWide") or []:
        text = f"source {w.get('source')}, since {w.get('start')}, {w.get('recovered')}/{w.get('needed')} loops recovered"
        if w.get("source") in mine:
            out.append(("/health gaps.sourceWide", text))
        else:
            info.append(f"INFO: /health gaps.sourceWide entry of another source ({text}) does not concern the drill loops")
    return out, info


def gap_register_check(ctx, loops) -> ck.Check | None:
    """None when the register is clean for the drill loops, else a skipped (INCOMPLETE) check: the rows, or why the
    register, /health or the source names could not be read."""
    status, gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?state={','.join(ACTIVE_STATES)}", dry_value=[])
    if hasattr(ctx.lab, "health_status"):
        h_status, health = ctx.lab.health_status("ingestion-service")
    else:
        health = ctx.lab.health("ingestion-service")
        h_status = 200 if isinstance(health, dict) else None
    if not ctx.lab.dry:
        if status != 200 or not isinstance(gaps, list):
            return ck.skipped(NAME, f"the gap register is not readable (GET /api/ingestion/gaps: {status} "
                                    f"{str(gaps)[:120]}); nothing was started")
        if h_status is None or not 200 <= h_status < 300 or not isinstance(health, dict)                 or not isinstance(health.get("gaps"), dict):
            return ck.skipped(NAME, f"ingestion /health is not readable (status {h_status}, "
                                    f"{'no gaps object' if isinstance(health, dict) else str(health)[:120]}): "
                                    "gaps.sourceWide unknown; nothing was started")
    ids = live_source_ids(ctx, loops)
    names, problem = source_names(ctx, ids)
    if not ids and not problem:
        problem = "live sources of the drill loops unknown (no source resolved from ingestion.loop_state or the active MQTT sources)"
    if problem and not ctx.lab.dry:
        return ck.skipped(NAME, f"{problem}; nothing was started")
    found, info = blockers(gaps if isinstance(gaps, list) else [], health, set(loops), ids, names)
    ctx.notes += info
    if not found:
        return None
    rows = "; ".join(f"{k} ({v})" for k, v in found)
    return ck.skipped(NAME, f"{rows}. Nothing was started. To clear a row after you reviewed it: {DISMISS}")


POP_NAME = "precondition: the planned cut is a per-loop gap, not a source-wide one"
POP_NAME_D11 = "precondition: the planned cut is source-wide (90 % or more of the live loops)"


def cut_share(sending, cut, gapped=()) -> tuple:
    """(share, loops cut, loops counted): GapDetector.MergeWhenMostAreSilent counts every active loop without a split gap, and a
    silent loop holding an ordinary gap counts as active AND gapped. `gapped` = those silent loops: added to both sides."""
    send, gap = set(sending), set(gapped) - set(sending)
    hit = len(set(cut) & send) + len(gap)
    n = len(send) + len(gap)
    return (hit / n if n else 0.0), hit, n


def sending_loops(ctx, loops) -> tuple:
    """The live source's loops that send data and hold no gap of their own: ingestion.loop_state rows of the drill loops'
    sources emitted in the last 5 min (a silent loop holding a split gap never emits), plus the silent loops holding an active gap row (returned apart: the detector counts them on both sides; a SPLIT gap, a
    loop that never came back, would not count, and the API cannot tell: dismiss old rows of dead loops to be exact)."""
    ids = sorted(live_source_ids(ctx, loops))
    now = ctx.lab.now_ms()
    rows = ctx.lab.sql("traverse_ingestion", "SELECT loop_id FROM ingestion.loop_state WHERE config_id::text IN "
                       f"({sql_list(ids)}) AND last_emitted_ts_ms > {now - SENDING_WINDOW_MS}") if ids else []
    _, gaps = ctx.lab.api("GET", f"/api/ingestion/gaps?state={','.join(ACTIVE_STATES)}", dry_value=[])
    held = {g.get("loopId") for g in gaps or [] if g.get("loopId")}
    send = {r[0] for r in rows}
    return sorted(send), sorted(held - send)


def population_check(ctx, key: str, share_limit: float = SOURCE_WIDE_SHARE) -> ck.Check | None:
    """Task 6.1i: a source-wide gap opens when 90 % of the source's loops go silent together, so a per-loop drill needs the
    live source to have enough other loops (the twin's --extra-live-loops). None when the planned cut is what the drill needs,
    else a skipped (INCOMPLETE) check, before any cut. D11 wants the opposite: its cut must reach the share."""
    key = key.upper()
    planned = list(ctx.loops) + (list(ctx.extras) if key == "D11" else [])
    sending, gapped = sending_loops(ctx, ctx.loops)
    if ctx.lab.dry:
        return None
    share, hit, n = cut_share(sending, planned, gapped)
    if not sending:
        return ck.skipped(POP_NAME_D11 if key == "D11" else POP_NAME,
                          "no loop of the live source emitted in the last 5 min (is the twin publishing?); nothing was started")
    if key == "D11":
        if share >= share_limit:
            return None
        return ck.skipped(POP_NAME_D11, f"cutting {hit} of the {n} sending loops is {share:.0%}, under {share_limit:.0%}: no "
                                        "source-wide gap would open. Nothing was started")
    if share < share_limit:
        return None
    return ck.skipped(POP_NAME, f"cutting {hit} of the {n} loops that send data is {share:.0%}, {share_limit:.0%} or more: "
                                "that opens a source-wide gap, not the per-loop gap this drill tests (a plant has about 161 "
                                "loops). Restart the twin with --extra-live-loops (40 extras) first. Nothing was started")
