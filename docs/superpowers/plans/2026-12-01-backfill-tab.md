# Backfill tab Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Administration › Backfill tab with the steps Range → What's missing → Result; gap rows follow their Retry run; Add data source loses its explanatory paragraphs.

**Architecture:** Frontend only, plus two additive fields on the ingestion run list. The tab reuses `backfillApi`, `useBackfillRun`, `BackfillPreviewTable` and the CHG-246 rules (plant-time range, All loops, typed "all" refused, stale answers dropped, own-run resume). The step pattern is the owner-approved Add data source one (`ui/Tabs`, "Next: … →", "← Back"). The old `BackfillPanel` dialog and its Data sources button are removed.

**Tech Stack:** React 18 + TS + Vite, OpenBridge React wrappers, react-query, vitest; .NET 8 ingestion-service (xUnit).

**Spec:** `docs/superpowers/specs/2026-12-01-backfill-tab-design.md` (approved 1 Dec, sample `docs/theme/redesign/samples/backfill-tab-proposal.html`). CHG-251 (frontend) and CHG-252 (ingestion run list fields).

## Global Constraints

- OpenBridge only: per-path React wrappers (`ObcButton`, `ObcCheckboxItem`, …), tokens, no raw hex / px; resolve props from `custom-elements.json`.
- The app's current sizes; no new visual style; match the sample's layout and texts.
- Plain short text, each fact once, no backend terms. Exact texts: tab "Backfill"; step tabs "Range", "What's missing", "Result"; buttons "Cancel", "Next: What's missing →", "← Back", "Start", "Cancel" (run), "New backfill"; "All loops"; no-source line "Add a plant history source in Data sources."; not-loaded line "Not loaded: <LOOP> — <reason>"; result lines "Done: <n> samples loaded, <n> results recalculated, <n> days updated" and "Failed: <server text>".
- Tab path `/admin/backfill`, after Tag aliases, permission `ingestion.manage`, in the CPA slice.
- Code files ≤ 500 lines; vitest only on the changed / new test files; `tsc --noEmit -p .` and eslint `--max-warnings 0` on changed files; dotnet tests filtered by class.

## Review Focus

1. Opening the tab while the user's own run is moving: lands on Result for that run (Task 2 test).
2. Changing From / To / loops after the Check: What's missing is cleared and Start is off until a new Check (Task 2 test).
3. No plant-history source: only the no-source line, no steps; several sources: a select appears (Task 2 tests).
4. A run that ends FAILED or CANCELLED: Result shows "Failed: <text>" / the cancelled state, "New backfill" is enabled (Task 2 test).
5. A gap Retry refused with a 409 text, or a Retry run that fails: the row shows the server text / "Failed: <text>" (Task 3 test).

---

### Task 1: Run list loop counts (ingestion)

**Files:** Modify the run list / run detail DTO and mapping in `src/services/ingestion-service/Backfill/` (where `dataSourceId` / `gapIds` were added for review M-7); Test: a new class in `tests/ingestion-service.Tests/Backfill/`.

**Interfaces — Produces:** run JSON fields `loopsTotal: int` (number of loop ids on the run) and `loopsDone: int` (loops whose cursor reached the run's end, or all of them once the run is past LOADING). Additive; nothing else changes.

- [ ] Step 1: test `Run_list_carries_loop_counts`: a run with 3 loops whose cursor has 1 loop at `to_ms` → `loopsTotal 3, loopsDone 1`; a DONE run → `3, 3`; camelCase keys.
- [ ] Step 2: run it, expect FAIL.
- [ ] Step 3: add the two fields (read the cursor semantics in the runner first; state the rule in a comment).
- [ ] Step 4: `dotnet test tests/ingestion-service.Tests --filter "FullyQualifiedName~<new class>|FullyQualifiedName~BackfillReviewFollowUpTests"` → PASS.

### Task 2: Backfill tab (frontend)

**Files:**
- Create: `src/frontend-ob/src/components/Administration/backfill/BackfillTab.tsx` (page, step state), `RangeStep.tsx`, `MissingStep.tsx`, `ResultStep.tsx`, `useBackfillFlow.ts` (inputs, Check with request key, start, resume), `BackfillTab.test.tsx`.
- Modify: `adminTabs.ts` (tab after Tag aliases), `../../productSlice.ts` (`SLICE_ADMIN_TABS`), `Administration.tsx` (route `backfill`, guarded by `ingestion.manage`), `DataSourceDetail.tsx` (remove the Backfill button and the panel), `Administration.landing.test.tsx`, `BackfillPreviewTable.tsx` only if the totals line needs it.
- Delete: `BackfillPanel.tsx` and `BackfillPanel.test.tsx` once every behaviour their tests pinned is pinned again in `BackfillTab.test.tsx` (list the moved cases in the report).

**Interfaces — Consumes:** `backfillApi` (`previewBackfill`, `startBackfill`, `getBackfill`, `cancelBackfill`, `listBackfills`, `ownActiveRun`, `errorText`, `doneNote`, `STATE_WORDS`, `isActiveState`, `isCancellableState`), `useBackfillRun`, `useBackfillRuns`, `listDataSources` (plant-history sources = `sourceType === 'IOTDB'` and active), `zoneInputToIso` / `siteZone` / `zoneTag`, Task 1's `loopsTotal` / `loopsDone` (show "N of M loops" only when both are present).

- [ ] Step 1: write `BackfillTab.test.tsx`:
  - the step tabs and buttons with the exact texts;
  - one source shown as text;
  - two sources give a select;
  - none gives the no-source line;
  - "Next: What's missing →" calls `previewBackfill` with the plant-time range (Tehran 21:30 → 18:00Z) and `allLoops: true` when ticked;
  - the totals line "58 loops · 19 hours · 95,612 slots missing · 2,661,840 samples on the plant history" from a fixture;
  - "Not loaded: PIC51208 — no data on the plant history";
  - Start is off when nothing can be loaded;
  - Review Focus 1, 2, 3 and 4;
  - the Result lines "Loading · 41 of 58 loops · 67,540 samples loaded", "Done: 95,612 samples loaded, 1,312 results recalculated, 2 days updated" and "Failed: The history did not answer in time";
  - "New backfill" returns to Range with empty inputs.
  - Plus the CHG-246 behaviours moved from `BackfillPanel.test.tsx`: typed "all" refused, stale Check answer dropped, server refusal texts, resume only of MANUAL runs of this source with no gapIds by this user.
- [ ] Step 2: `npx vitest run src/components/Administration/backfill/BackfillTab.test.tsx` → FAIL.
- [ ] Step 3: build the tab; route, tab entry and slice; landing test (the tab shows with `ingestion.manage`, hidden without).
- [ ] Step 4: vitest on the new / changed test files → PASS; tsc 0; eslint 0.

### Task 3: Gap rows follow their Retry run (frontend)

**Files:** Modify `src/frontend-ob/src/components/Cpm/pipeline/GapList.tsx` (and a small hook file if it grows past about 150 lines), `GapList.test.tsx`.

- [ ] Step 1: tests:
  - after Retry (`retryGap` → `{backfillId}`) the row's state cell shows "Loading · 548 samples loaded" from `getBackfill`, polled at `POLL_MS`;
  - when the run is DONE the list refreshes and the row shows its new state (Recalculated);
  - FAILED → the row's message line "Failed: The history did not answer in time";
  - Retry / Dismiss are disabled while that row's run moves;
  - Review Focus 5.
- [ ] Step 2: vitest → FAIL. Step 3: implement. Step 4: vitest → PASS; tsc; eslint.

### Task 4: Add data source text removed (frontend)

**Files:** Modify `src/frontend-ob/src/components/Administration/wizard/WizardBasics.tsx`, `wizard/WizardAdvanced.tsx`; tests in `DataSourceWizard.test.tsx`.

- [ ] Step 1: tests that these texts are absent:
  - the profile description;
  - the "profile → topic → module" line;
  - "Determined by profile selection";
  - the certificate-path paragraph;
  - the "1. Click Test" / "2. Every OT tag" block;
  - the Session Expiry and Clean session explanations.
  And that every field label and the red "Do not verify" warning are still there.
- [ ] Step 2: vitest → FAIL. Step 3: remove the texts (keep fields, labels, "?" hints, errors). Step 4: vitest → PASS; tsc; eslint.

### Task 5: Records and browser round (controller)

- [ ] `changes_tracker.md` v2.10.2: CHG-251 (frontend) and CHG-252 (ingestion run list fields); runbook D5 browser check updated to the Backfill tab.
- [ ] One browser round on the lab (Vite 5174, lab superadmin): Backfill tab steps, gap list, Add data source; 1440 / 1000 / 768 px.
- [ ] Commit per task (local only).
