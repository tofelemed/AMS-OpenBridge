/**
 * CHG-324 (loop types Phase 6A, owner-approved sample loop-types-loop-form.html): what the loop form's Structure tab and its
 * device fields add to Add / Edit loop. The normal mode and a new structure are kept in the form and saved right after the loop
 * (the structure needs the loop registered); devices are linked at once by Confirm and listed in the review. The review rows and
 * the line after saving: an Engineer's cascade "Sent for confirmation", an Administrator's "Saved" and confirmed.
 * CHG-381 (loop types Phase 6B round 2b): any kind; an Administrator's ratio, split range, override or feedforward is confirmed on
 * save only when it is ready (the draft's readiness), otherwise it is saved to wait and the review says so.
 */
import { useEffect, useMemo, useState } from 'react';
import type { NormalMode, StructureResult } from '../../../../api/cpm/structures';
import { useCreateStructure, useNormalMode, useSetNormalMode, useStructures } from '../../../../hooks/useLoopTypes';
import { reasonOf } from '../../ActionReceipt';
import { fmtDay } from '../looptypes/ltTime';
import { draftProblem, membersOf, requestOf, rolesOf, type StructureDraft } from '../structures/structureDraft';
import { useDraftReadinessOf } from '../structures/useDraftReadinessOf';
import { kindWord, membershipsByLoop, normalModeWord, roleInLine } from '../structures/structureWords';
import type { InstrumentRole } from './InstrumentField';

export interface ReviewExtra { key: string; label: string; before: string; after: string; effect: string }

/** "Cascade master of LIC20601" / "Split range controller with PV30320A, PV30320B" / "Ratio ratio loop" (no partner loop). */
export function draftWords(d: StructureDraft): string {
  const [ra] = rolesOf(d);
  const role = roleInLine(d.kind, ra);
  if (d.kind === 'CASCADE') return `Cascade ${role} ${ra === 'MASTER' ? 'of' : 'under'} ${d.loopB || '…'}`;
  const others = membersOf({ ...d, loopA: d.loopA || '…' }).slice(1).map(m => m.loopId);
  return `${kindWord(d.kind)} ${role}${others.length ? ` with ${others.join(', ')}` : ''}`;
}

export function useLoopTypesEdit(editLoopId: string | undefined, elevated: boolean) {
  const stored = useNormalMode(editLoopId);
  const setMode = useSetNormalMode();
  const create = useCreateStructure();
  const structures = useStructures().data;
  const single = useMemo(() => !editLoopId || !membershipsByLoop(structures ?? []).has(editLoopId.toUpperCase()), [structures, editLoopId]);
  const [normalMode, setNormalMode] = useState<string | null>(null);
  const [draft, setDraft] = useState<StructureDraft | null>(null);
  const [linked, setLinked] = useState<Array<{ role: InstrumentRole; tag: string; day: string }>>([]);
  const [after, setAfter] = useState<{ result: StructureResult | null; problems: string[] } | null>(null);
  const storedMode = stored.data?.normalMode ?? '';
  // The stored mode fills the field once it is read, unless the person already chose one.
  useEffect(() => { if (normalMode === null && stored.data) setNormalMode(stored.data.normalMode ?? ''); }, [stored.data, normalMode]);
  const mode = normalMode ?? storedMode;
  const modeChanged = mode !== storedMode;
  // CHG-381 (Phase 5): an Administrator's structure is confirmed on save when it is ready (a cascade always is). Readiness is asked
  // only for a registered loop (a new loop is not in the registry until it is saved).
  const ready = useDraftReadinessOf(draft, !!editLoopId);
  const known = draft?.kind === 'CASCADE' || !!ready.readiness;
  const confirmsAtOnce = elevated && !!draft && (draft.kind === 'CASCADE' || ready.readiness?.ready === true);

  const problem = draft ? draftProblem(draft) : null;

  const reviewRows: ReviewExtra[] = [
    ...(modeChanged ? [{ key: 'normal-mode', label: 'Normal mode', before: normalModeWord(storedMode), after: normalModeWord(mode), effect: '' }] : []),
    ...(draft ? [{
      key: 'structure', label: 'Structure', before: single ? 'Single loop' : 'As before', after: `${draftWords(draft)}, from ${fmtDay(draft.day)}`,
      effect: confirmsAtOnce ? 'Confirmed on save'
        : elevated && !known ? 'Confirmed on save when it is ready'
          : elevated ? 'Saved to wait: not ready to confirm' : 'Waits for a second person to confirm',
    }] : []),
    ...linked.map(l => ({ key: `dev-${l.role}-${l.tag}`, label: `${l.role} instrument`, before: 'None', after: `${l.tag}, from ${fmtDay(l.day)}`, effect: 'Linked' })),
  ];

  /** After the loop is saved: the normal mode, then the new structure. A refusal is reported, the loop stays saved. */
  async function applyAfterSave(loopId: string): Promise<void> {
    const problems: string[] = [];
    let result: StructureResult | null = null;
    if (modeChanged) {
      try { await setMode.mutateAsync({ loopId, normalMode: (mode || null) as NormalMode | null }); } catch (e) { problems.push(`Normal mode not saved: ${reasonOf(e)}`); }
    }
    if (draft) {
      try { result = await create.mutateAsync(requestOf({ ...draft, loopA: loopId })); } catch (e) { problems.push(`Structure not saved: ${reasonOf(e)}`); }
    }
    setAfter({ result, problems });
  }

  return {
    // CHG-381: the draft's readiness rides with the tab (its line under the fields; the same cached answer as the save words)
    tab: { normalMode: mode, onNormalMode: setNormalMode, draft, onDraft: setDraft, readiness: ready },
    problem: problem ? `Structure: ${problem}` : null,
    /** Under Update loop: an Engineer's new structure is not used yet. */
    saveNote: !draft || confirmsAtOnce || (elevated && !known) ? null
      : elevated ? `The ${kindWord(draft.kind).toLowerCase()} waits: not ready to confirm`
        : `The ${kindWord(draft.kind).toLowerCase()} is sent for confirmation`,

    onLinked: (role: InstrumentRole, tag: string, day: string) => setLinked(l => [...l, { role, tag, day }]),
    reviewRows,
    applyAfterSave,
    after,
  };
}
