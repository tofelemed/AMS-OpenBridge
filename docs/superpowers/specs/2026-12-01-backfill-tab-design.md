# Backfill tab: step-by-step backfill in Administration (design)

Status: APPROVED by the owner (1 Dec 2026, with the sample `docs/theme/redesign/samples/backfill-tab-proposal.html`). Ships in v2.10.2 (bundle not built yet).
Owner request, 1 Dec 2026: "proper UI for backfill: step by step: first date and time, next what's missing and the details, at the
end success / failure"; "backfill should have its own tab in Administration instead of the Data sources page"; "for gaps on
Pipeline Health a simple change"; "too much extra text in the Add data source dialog: remove it".

## Intent

Backfill is a plant-history task, not a property of one data source. Today it hides behind a button on a data source's detail and
does everything in one crowded dialog. The owner wants one place for it, where an engineer sees what will be loaded before
starting and gets a clear result at the end.

## Goals

- Administration › **Backfill** tab: Range → What's missing → Result, one step at a time.
- Pipeline Health gap list: after Retry, the row shows the run's progress and its result.
- Add data source: remove the explanatory paragraphs, keep the fields.

Non-goals: no backend change, no new backfill function, no run history page, no change to other Administration tabs.
Anti-goals: a long page of text; a flow that starts loading before the user saw what will load; two different step styles in
Administration.

## Approaches (owner picked A, 1 Dec)

- **A, picked:** the steps live on the tab page (tabs Range · What's missing · Result with Next / Back), like Add data source.
- B: the tab holds a "New backfill" button that opens the steps in a dialog. One more click; the page stays nearly empty.
- C: the three steps stacked on one page. Not step by step.

## Design

**Tab.** Label "Backfill", path `/admin/backfill`, after Tag aliases (before the Audit log link). Shown with `ingestion.manage`
(the permission the Backfill button has today). Added to the CPA slice's admin tabs. The Backfill button on the data source detail
is removed (the function moves; nothing else on that page changes).

**Step pattern.** The same `Tabs` and button order as Add data source (CHG-172, owner-approved): "Next: What's missing →",
"← Back"; a tab with a problem keeps the user on it and says why. No "Step n of 3" text.

**1 · Range.** Source: the plant history source is chosen automatically when there is one (Marun has one); a select appears only
when there are several; with none, one line: "Add a plant history source in Data sources." From / To in plant time with the zone
in the label (as now). Loops: the "All loops" tick box or typed loop ids (as now). "Next: What's missing →" runs the Check.

**2 · What's missing.** Totals first, one line: loops checked · hours · slots missing · samples on the plant history. Then the
per-loop table (as now: loop, missing, available, hours with gaps; hour details in the row hint). Loops that cannot be loaded
("Unknown loop", "Not checked in time") are listed once under the table. "Start" is off when nothing can be loaded. "← Back"
keeps the inputs. Changing anything on Range clears this step.

**3 · Result.** While running: the state in plain words (Waiting, Loading, Checking, Recalculating) with the counts so far, and
Cancel while loading. At the end, one result line: "Done: 548 samples loaded, 98 results recalculated, 3 days updated" or
"Failed: <server reason>", plus the Done note when the server gives one. "New backfill" returns to Range with the inputs cleared.
Opening the tab while the user's own run is moving lands on Result for that run (today's resume rule).

**Pipeline Health gaps (simple change).** Retry stays a direct action in the row. After Retry the row follows its run: "Loading"
with the samples loaded so far, then the gap's new state (Recalculated / Not on the OT side), or "Failed: <reason>" in the row's
message line. Dismiss unchanged.

**Add data source: text removed.**
- the profile description under the profile select, and the "profile → topic → module" line;
- the "Determined by profile selection" hint on Transport type;
- the paragraph about the certificate path on the server (the field label stays);
- the closing "1. Click Test … 2. Every OT tag …" block;
- the explanations under Session Expiry and Clean session (owner, 1 Dec, with the approval).
Kept: every field and label, the short "?" hints, error messages, and the red warning shown when certificate checking is turned
off (a safety warning, my call).

## Constraints

OpenBridge only (per-path React wrappers, tokens, no raw hex / px); the app's current sizes; plain, short text, each fact once;
day and night themes; 1440 / 1000 / 768 / 390 px; code files ≤ 500 lines; vitest on the changed files only; one browser round at
the end on the changed pages.

## Left to the builder

The split into components (reuse `backfillApi`, `useBackfillRun`, `BackfillPreviewTable`, the resume and stale-answer rules from
CHG-246 / I-2), the routing and guard wiring, and the tests.
