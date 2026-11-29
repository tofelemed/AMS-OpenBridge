"""CHG-237 (task 6.1l) - D11's checks of the two product rules of CHG-228 / CHG-233 (LAB ONLY, never shipped).

Rule 1 (ingestion BackfillVerifier.AnnouncedLoopsAsync, 87bc0b96): an AUTO or LATE_LIVE run announces LOADED for the loops that
published at least one sample (plus the loops shared with an overlapping FAILED run that published); the run register keeps the
full list. Rule 2 (cplm-api BackfillRecalcPlanner.Batches, 6.2d): each recalculation (segment, chunk) is cut into loop batches of
at most Cplm:Backfill:MaxLoopsPerJob; each batch is one analysis_run whose manifest `loop_ids` is the batch and `max_loops_per_job`
the limit. The announced loops are not exposed by an API, so they are read from the manifest key `backfill_loop_ids` (cplm-api
copies the LOADED event's loop_ids into every part, BackfillRecalcModels.BackfillRunInfo). Pure: works on data already read.
"""
from __future__ import annotations

import checks as ck


def announced_of(manifests: list) -> tuple:
    """(announced set, problems): the `backfill_loop_ids` of the parts; all parts must name the same loops."""
    sets = [frozenset(m.get("backfill_loop_ids") or []) for m in manifests]
    if not sets:
        return set(), ["no recalculation part was written"]
    if not any(sets):
        return set(), ["no part names the announced loops (manifest backfill_loop_ids)"]
    return set(sets[0]).union(*sets), ([] if len(set(sets)) == 1 else ["the parts name different announced loops"])


def part_limit(manifests: list) -> int:
    """Cplm:Backfill:MaxLoopsPerJob as recorded on the parts (0 = none recorded: older cplm-api or no limit)."""
    return max([int(m.get("max_loops_per_job") or 0) for m in manifests] or [0])


def batch_problems(manifests: list, announced: set, limit: int) -> list:
    """Every part's loops are announced, their union is the announced set, no part is over the limit."""
    parts = [set(m.get("loop_ids") or []) for m in manifests]
    out = [f"part {i}: {len(sorted(p - announced))} loop(s) not announced ({sorted(p - announced)[:3]})"
           for i, p in enumerate(parts) if p - announced]
    union = set().union(*parts) if parts else set()
    if union != announced:
        out.append(f"the parts' union holds {len(union)} loops, announced {len(announced)} "
                   f"(missing {sorted(announced - union)[:3]})")
    if limit:
        out += [f"part {i} holds {len(p)} loops, over max_loops_per_job {limit}" for i, p in enumerate(parts) if len(p) > limit]
    return out


def batches_check(manifests: list, announced: set, limit: int, problems: list) -> ck.Check:
    sizes = sorted((len(m.get("loop_ids") or []) for m in manifests), reverse=True)
    bad = problems + batch_problems(manifests, announced, limit)
    note = "" if limit else " (no max_loops_per_job recorded on the parts: the size limit is not judged)"
    return ck.Check("recalculation parts: loops within announced, union = announced, none over max_loops_per_job", not bad,
                    f"{len(manifests)} part(s), {len(announced)} announced loops, max_loops_per_job {limit or 'none'}, "
                    f"largest part {sizes[0] if sizes else 0} loops{note}", "; ".join(bad[:5]))


def left_out(announced: set, registry) -> list:
    """Announced loops cplm-api cannot plan: LoopsAsync reads cpm.loop_registry, so a loop without a registry row is not
    recalculated (BackfillRecalcStarter.PlanAsync logs it). Not a failure; printed as INFO."""
    return sorted(announced - set(registry))


def gained(before: dict, after: dict, loadable) -> dict:
    """{loop: points the run added} = after - before over the cut range; None when either snapshot could not be read. A loop
    that flowed live through the cut was already held before the run: gained 0, so it is not expected to be announced."""
    return {lp: (None if before.get(lp) is None or after.get(lp) is None else after[lp] - before[lp]) for lp in loadable}


def snapshot_check(done_ms: int | None, run_start_ms: int | None) -> ck.Check | None:
    """None when the 'before' snapshot ended before the run began, else an INCOMPLETE check (it could include loaded points)."""
    if done_ms is None or run_start_ms is None:
        return ck.skipped("announced loops = loops the run added points to",
                          "the before snapshot time or the run's start time is unknown; nothing is judged")
    if done_ms >= run_start_ms:
        return ck.skipped("announced loops = loops the run added points to",
                          f"the before snapshot ended at {done_ms} ms, not before the run started ({run_start_ms} ms): it may hold "
                          "points the run loaded; nothing is judged")
    return None


def announcement_checks(announced: set, loadable, points: dict, members: list) -> list:
    """announced == {loadable loops the run added at least one point to} (points = gained = after - before), both directions,
    ids listed. points = {loop: gained, or None when it could not be read}: any None gives one INCOMPLETE check instead of a verdict.
    Positive control: a loadable loop with no new points exists and is not announced, else INFO."""
    unread = sorted(lp for lp in loadable if points.get(lp) is None)
    if unread:
        return [ck.skipped("announced loops = loadable loops with new points", f"the historian count of {len(unread)} loop(s) "
                           f"could not be read ({unread[:5]}); nothing is judged")]
    loaded = {lp for lp in loadable if points[lp] > 0}
    over, under = sorted(announced - loaded), sorted(loaded - announced)
    out = [ck.Check("announced loops = loadable loops the run added points to", not over and not under,
                    f"{len(announced)} announced, {len(loaded)} of {len(loadable)} loadable loops gained points from the run",
                    "; ".join(([f"over-announced (gained 0): {over[:8]}"] if over else [])
                              + ([f"under-announced (gained points, not announced): {under[:8]}"] if under else [])))]
    miss = sorted(set(members) - announced)
    out.append(ck.Check("every drill loop and extra is announced for recalculation", not miss and bool(members),
                        f"{len(members) - len(miss)} of {len(members)} twin loops announced", f"not announced: {miss[:5]}"))
    empty = sorted(set(loadable) - loaded)
    if not empty:
        out.append(ck.info("loadable loops with no new points are not announced",
                           "every loadable loop holds points in the range, so there is no loop to prove the narrowing with"))
    else:
        wrongly = sorted(set(empty) & announced)
        out.append(ck.Check("loadable loops with no new points are not announced", not wrongly,
                            f"{len(empty)} loadable loops without points in the range, {len(wrongly)} announced",
                            f"announced without points: {wrongly[:8]}"))
    return out


def announced_checks(manifests: list, loadable, points: dict, members: list, registry) -> list:
    announced, problems = announced_of(manifests)
    out_ids = left_out(announced, registry)
    out = [batches_check(manifests, announced - set(out_ids), part_limit(manifests), problems)]
    if out_ids:
        out.append(ck.info("announced loops cplm-api leaves out of the recalculation",
                           f"{len(out_ids)} loop(s) not in cpm.loop_registry: {out_ids[:8]}"))
    return out + announcement_checks(announced, loadable, points, members)
