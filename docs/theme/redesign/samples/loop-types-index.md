# Loop types: UI samples for approval (Phase 6A)

Samples only: nothing in `src/` has changed. Plan: [loop-types-implementation-plan.md](../../../next-release/loop-types-implementation-plan.md) section 5.1.
Each file opens on its own in a browser. The dashed bar at the top is not part of the page. Use it to switch between Day and Night, the
four widths (1440 / 1000 / 768 / 390), the signed-in role and the sample states. "Outline" marks what each page gains. You can also
open a state directly, for example `?theme=night&w=390&role=eng&state=…`.

| Sample | What it shows |
|---|---|
| [loop-types-registry-list.html](loop-types-registry-list.html) | The Loops list as it is today, plus a **Structure** column with its ? help, a partner link ("with TIC10102"), a "To confirm" mark, a **Loop structure** dropdown with counts, and the new tab strip (Loops · Structures · Instruments). |
| [loop-types-loop-form.html](loop-types-loop-form.html) | The Edit loop dialog with a new **Structure** tab (normal mode, this loop's structures, add a cascade, valid from) and an **Instrument** field under PV, valve position, or output when no valve position is fitted. Suggested device first, Confirm, Installed from, linked devices with state, Change / End link. Engineer sees "Sent for confirmation" and Administrator sees "Saved". |
| [loop-types-instruments.html](loop-types-instruments.html) | The **Instruments** tab: three to-do counts you can click (loops without a device, never reported, tags not in the list), the device list with filters and NE107 state (code and word, "No comm", "Not checked", "from file"), the device drawer (state, last fault, links, state history), and **Import device list** (File → Review with clickable counts → Apply). |
| [loop-types-structures.html](loop-types-structures.html) | The **Structures** tab: a waiting notice, the list with status (Confirmed / Waiting for confirmation / Ended / Rejected), and the drawer with Confirm / Reject for a second person, End structure, history, Add structure and Import CSV. It can be shown signed in as the proposer, a second engineer or an administrator. |

Data: Marun tags (TIC10101 → TIC10102 with its twin valves TV10102-A/B, TIC20601 → LIC20601, the hydrogen feeds FIC10405 / FIC10406 in
cascade mode with no master, PT60278 Rosemount 2088). The counts come from the device export (538 devices, 130 with a state, 408 not
checked). The unit names 2002 and 3001 and the people's names are made up for the samples.

## Questions for the owner

1. **Names.** The list already has a "Type" column (Flow, Temperature). The new one is called **Structure**, and the form tab is called
   **Structure** too. The Classification tab already has a "Control structure" field. Should the new tab replace that field, or should both stay?
2. A single loop shows **"Single loop"** in the Structure column. Would you rather leave the cell blank?
3. **Loop structure** is a second dropdown beside today's one, because the two cannot be combined. Is that OK?
4. In the loop form, Structure is its **own tab**, between Classification and Signals. Is that OK?
5. Who may link devices and import the device list: only administrators (as built), or engineers too? Today an engineer sees the field
   disabled with the reason.
6. Can an engineer **end** a confirmed structure directly, or does ending also need a second person?
7. On Instruments, area and unit come from the **plant selector at the top**, as on every other page, so the page has no separate
   area or unit dropdown. Is that OK?
8. On Instruments, the three to-do counts are shown as tiles. The state counts (Failure 6, Function check 4 …) are only in the State
   dropdown. Should each state also get a tile?
9. "OK" is shown as a plain check, not in green (your rule: no green for a normal state). Is that OK?
10. A device and a structure open in a **side drawer** over the list, not on their own page like a loop. Is that OK?

## Not shown, and why

- Fields that only ratio, split range, override and feedforward need (scale, bias, split points) come in Phase 5. In this version those
  kinds can be proposed but not confirmed, and the samples show that with the reason beside Confirm.
- Identity, Classification, Ranges, Optional inputs, the readiness after saving and How to read do not change, so they appear only as
  placeholder lines.
- The structure CSV import shows only its review step, because it follows the same steps as the device import.
- Loop pages other than the registry (plan 5.2: loop header badge, Overview, Explorer and the rest) are a later sample batch.
- Icons are drawn as text characters. The build uses OpenBridge icons: `obi-connection-off` (No comm), `obi-file-upload-google` /
  `obi-file-download-google` (import / export), `obi-link-remove` (End link), `obi-history-google`, `obi-help` (?),
  `obi-chevron-right-google`, `obi-search`, `obi-close-google`, `obi-calendar-google`.
