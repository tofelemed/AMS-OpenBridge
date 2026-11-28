"""CHG-237 (task 6.1c) - one results row per drill in docs/next-release/data-gap-backfill-test-results.md (LAB ONLY)."""
from __future__ import annotations

import os

import checks as ck

HEADER_LINE = "| Drill | Start (UTC) | End (UTC) | Result | Evidence | Failure detail |"
RULE_LINE = "|---|---|---|---|---|---|"


def cell(text: str, limit: int = 1500) -> str:
    t = " ".join(str(text or "").split()).replace("|", "\\|")
    return t if len(t) <= limit else t[:limit - 3] + "..."


def row(result, iso, dry: bool = False) -> str:
    verdict, detail = ck.verdict(result.checks, result.error, getattr(result, "info", False))
    if dry:
        verdict, detail = "DRY RUN", "nothing was checked"
    evidence = "; ".join(result.evidence + [f"{c.name}: {c.evidence}" for c in result.checks if c.evidence])
    return (f"| {result.drill} | {iso(result.start_ms)} | {iso(result.end_ms)} | {verdict} | {cell(evidence)} | "
            f"{cell(detail)} |")


def append(path: str, line: str) -> None:
    """Appends below the table; writes the table header first when the file has none."""
    text = open(path, encoding="utf-8").read() if os.path.exists(path) else ""
    with open(path, "a", encoding="utf-8", newline="\n") as f:
        if HEADER_LINE not in text:
            f.write(("\n" if text and not text.endswith("\n") else "") + HEADER_LINE + "\n" + RULE_LINE + "\n")
        elif not text.endswith("\n"):
            f.write("\n")
        f.write(line + "\n")
