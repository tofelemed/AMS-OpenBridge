/**
 * CHG-451 (owner review 21 Dec 2026): the tabs of Add / Edit loop, shared with the loop page, whose card Edit buttons, readiness
 * fixes and ?edit=<tab> open the dialog on one of them.
 */
export const LOOP_EDITOR_TAB_LIST = [
  { value: 'identity', label: 'Identity' },
  { value: 'classification', label: 'Classification' },
  { value: 'structure', label: 'Structure' },
  { value: 'signals', label: 'Signals' },
  { value: 'review', label: 'Review' },
] as const;

export type LoopEditorTab = (typeof LOOP_EDITOR_TAB_LIST)[number]['value'];

export const LOOP_EDITOR_TABS: readonly LoopEditorTab[] = LOOP_EDITOR_TAB_LIST.map(t => t.value);

/** A tab name from an address, or null. */
export const asEditorTab = (v: string | null | undefined): LoopEditorTab | null =>
  (LOOP_EDITOR_TABS as readonly string[]).includes(v ?? '') ? (v as LoopEditorTab) : null;
