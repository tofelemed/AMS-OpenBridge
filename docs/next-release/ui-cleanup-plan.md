# Loop types UI cleanup - plan (owner review 21 Dec 2026)

Goal: clean, organised screens with a clear journey. Remove repeated text, help text and "?" icons, and columns the detail
page already shows. Smaller buttons. One obvious place to edit a loop and to map an instrument. Nothing that works is lost.
Audits (screenshots + file:line): scratchpad `ui-audit/registry`, `ui-audit/structures`, `ui-audit/instruments`.

**Owner decisions 21 Dec:** instrument mapping only on the loop page (device boxes leave Edit loop); structure Change / End /
Confirm only on the structure page; smaller inputs in all dialogs app-wide; build all phases, one review at the end.

## Rules for every phase
- "?" stays only where a formula is explained: signal ranges, ratio (SP = ratio x wild flow + bias), split points, cascade bias,
  and health "Watch only vs Use in results". All other "?" go, including every dialog.
- No text under input fields; disabled-button reasons move from a text line to the button's hover text (shared `ReasonedButton`).
- No repeated words: labels say "Master", "Slave", "PV", not "Master loop", "Process value of the loop".
- A cell shows its key value only; the rest is on hover or the detail page.
- Tests: only the changed files' tests; one browser round at the end on the changed pages.

## Phase 0 - global
| Change | Where |
|---|---|
| Buttons smaller app-wide: 32 px high, 12 px side padding (the compact size that already exists), primary and secondary | `styles/button-standard.css`, `.ui-btn` in `ui/components.css` (383 buttons; Designer canvas excluded as today) |
| Inputs in every dialog: 32 px high, no full-width stretch | the shared form grid / `editorParts` (owner 21 Dec: all dialogs app-wide, Administration included) |
| Disabled-button reason as hover text, not a line under the button | `ReasonedButton` |

## Phase 1 - Loop Registry page
| Change |
|---|
| Remove "How to read" (and its file) |
| The three tabs (Loops / Structures / Instruments) move to the header's top right; each tab's buttons (Bulk import, Add loop, Import...) go to the end of its filter row |
| Table: Loop (tag only, description on hover) - Type - Structure - Ready for analysis - open. Removed: Plant unit, Valve position, the "?" column heads |
| Structure cell: the kind plus a "To confirm" pill only (no 7-line "?") |

## Phase 2 - Loop detail page (the main journey)
| Change |
|---|
| Header: loop tag + one line; "Level controller · FCS0101" shown once, not four times; one readiness pill, one monitoring state |
| **Signals card with a Device column**: each signal row shows its linked device or the suggested one. Admin: "Link device" / "Change" / "End link" on the row, opening a small centred dialog (Save / Cancel). This becomes the only place to map an instrument |
| **Structure card**: the loop's real structures (linked to the structure page), "+ Add structure", Normal mode required, Loop class. Replaces the old "Control structure" classification line |
| Each card gets a small "Edit" that opens Edit loop on that card's tab |
| Same DCS tag wording on the page and in the dialog; the "...in Edit loop" sentences in Ready for analysis become links |

## Phase 3 - Add / Edit loop dialog
| Change |
|---|
| In Edit, every tab is clickable (no Next-Next to reach Structure); "Update loop" on every tab |
| Remove about 17 "?" (keep Ranges), Copy buttons, "Enter manually" for plant location, notes under inputs, the "Earlier setting" line |
| Labels without "loop"; signal labels PV / SP / OP / Mode / VP |
| **Signals tab as one clean table**: Signal - Path - Range / unit. The device boxes leave the dialog (mapping is on the loop page) |
| Structure tab: the membership table with links + "+ Add structure". Change / End / Confirm / Reject only on the structure page (one click away) |

## Phase 4 - Structures
| Change |
|---|
| List: Name - Type - Status (one pill) - From - open. Removed: Loops (repeats the title), Last change |
| Shorter "waiting for a second person" notice and banner ("Proposed by X") |
| Structure page: "Output sets" column out (shown once in Settings); "Signals and settings" card only when something is missing; History without the duplicate "Proposed" line; readable name under the title; "End structure" -> "End" |
| Dialogs: keep 3 "?" (ratio, split points, cascade bias); remove subtitles that repeat the title, description sentences, "A second person confirms it", the import note; role labels only; dropdowns show the loop tag only; fix "Choose the first loop" wording |

## Phase 5 - Instruments
| Change |
|---|
| KPI tiles rebuilt as the Overview KPI cards (same size, no descriptions, no "!"; the warning edge shows it) |
| Top right: "Health settings" and "Health effects" (secondary) + "Import" (primary). The strip under the tiles goes |
| Table: Device (tag only + Decommissioned pill) - State (no "from file") - Linked loop ("—" if none) - Last report (date; age on hover) - open. Removed: Protocol, Plant unit, Since. CSV export keeps every field |
| "Never reported" tile and "Not checked" filter get distinct names |
| Device page: State / Linked to / State history (only when it has rows). Removed: Instrumental id, Lifecycle, Last change, "from file"; Since + Last report in one row |
| Health settings page: Setting + In use merged, "Show" column out, small flat Change buttons, History last. Effects page unchanged apart from "?" |
| Import dialog: note and "?" removed |

## Order and effort
Phase 0 first (affects all), then 1 -> 5, one agent per phase where files do not overlap (1+5 and 4 in parallel; 2 and 3 share
files, one agent). Tests of changed files only; one browser round at the end; then the frontend image is rebuilt on the lab.
