'use client';

/**
 * CHG-321 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-loop-form.html; owner Q4: its own
 * tab between Classification and Signals): the loop's normal mode, its structures and "+ Add structure", whose fields are saved
 * with the loop (an Administrator's cascade confirmed, an Engineer's sent for confirmation). A loop in cascade mode with no
 * master in the registry says where its set point comes from.
 * CHG-381 (loop types Phase 6B round 2b): a ratio, split range, override or feedforward draft shows whether it can be confirmed.
 * CHG-451 (owner review 21 Dec 2026): each structure links to its own page, where Change, End, Confirm and Reject live (they
 * left this tab, so nothing here saves at once); Normal mode required and Loop class moved to the loop page's Structure card;
 * the "?" icons, the From column and the "Earlier setting" line went.
 */
import React, { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmLoop } from '../../../../api/cpmApi';
import { useCpmLoops } from '../../../../hooks/useCpm';
import { useStructures } from '../../../../hooks/useLoopTypes';
import { registryHref } from '../../cpaHref';
import { LtPill } from '../looptypes/LtParts';
import { StructureFields } from '../structures/StructureFields';
import { emptyDraft, type StructureDraft } from '../structures/structureDraft';
import { ReadinessList } from '../structures/ReadinessList';
import type { useDraftReadinessOf } from '../structures/useDraftReadinessOf';
import { isOpen, kindWord, NORMAL_MODES, roleWord, statusOf, STATUS_WORD } from '../structures/structureWords';
import { Field, Grid, Part } from './editorParts';

const structureHref = (id: string) => `${registryHref()}/structures/${encodeURIComponent(id)}`;

export const StructureTab: React.FC<{
  loopId: string;
  normalMode: string;
  onNormalMode: (v: string) => void;
  draft: StructureDraft | null;
  onDraft: (d: StructureDraft | null) => void;
  canManage: boolean;
  /** CHG-381: the draft's readiness (asked for a registered loop only). */
  readiness?: ReturnType<typeof useDraftReadinessOf>;
}> = ({ loopId, normalMode, onNormalMode, draft, onDraft, canManage, readiness }) => {
  const loopData = useCpmLoops().data;
  const loops = useMemo(() => loopData?.loops ?? [], [loopData]);
  const structures = useStructures();
  const id = loopId.toUpperCase();
  const mine = useMemo(() => (structures.data ?? []).filter(s => isOpen(s) && s.members.some(m => m.loopId.toUpperCase() === id)), [structures.data, id]);
  const hasMaster = mine.some(s => s.kind === 'CASCADE' && s.members.some(m => m.role === 'SLAVE' && m.loopId.toUpperCase() === id));
  const formLoops = useMemo(() => [{ loopId, isActive: true, displayName: '' } as CpmLoop,
    ...loops.filter(l => l.loopId.toUpperCase() !== id)], [loopId, loops, id]);

  return (
    <>
      <div className="lt-normal">
        <Grid>
          <Field id="lt-normal-mode" label="Normal mode">
            <select id="lt-normal-mode" className="cpm-select" value={normalMode} onChange={e => onNormalMode(e.target.value)}>
              {NORMAL_MODES.map(([v, t]) => <option key={v || 'none'} value={v}>{t}</option>)}
            </select>
          </Field>
        </Grid>
        {normalMode === 'CAS' && !hasMaster && !(draft?.kind === 'CASCADE') && (
          <div className="lt-info"><span className="lt-info__mark" aria-hidden>i</span>No master loop in the registry: the set point comes from elsewhere in the control system.</div>
        )}
      </div>
      <Part title="Structures"
        end={!draft && <ObcButton variant="normal" disabled={!canManage || !loopId} onClick={() => onDraft(emptyDraft(loopId))}>+ Add structure</ObcButton>}>
        {structures.isError && <p className="lt-note">The structures could not be read.</p>}
        <table className="lt-mini">
          <thead><tr><th>Structure</th><th>This loop</th><th>With</th><th>Status</th></tr></thead>
          <tbody>
            {mine.length === 0 && <tr><td colSpan={4} className="lt-muted">Single loop</td></tr>}
            {mine.map(s => {
              const me = s.members.find(m => m.loopId.toUpperCase() === id)!;
              const others = s.members.filter(m => m !== me);
              const waiting = statusOf(s) === 'WAIT';
              return (
                <tr key={s.structureId}>
                  <td data-label="Structure"><Link className="lt-link" to={structureHref(s.structureId)}>{kindWord(s.kind)}</Link></td>
                  <td data-label="This loop">{roleWord(s.kind, me.role)}</td>
                  <td data-label="With">{others.length ? others.map(m => m.loopId).join(', ') : '—'}</td>
                  <td data-label="Status">{waiting ? <LtPill tone="warn" glyph="!">{STATUS_WORD.WAIT}</LtPill> : STATUS_WORD[statusOf(s)]}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
        {draft && (
          <div className="lt-box">
            <StructureFields draft={draft} onChange={onDraft} loops={formLoops} fixedLoop={loopId} />
            {readiness && <ReadinessList readiness={readiness.readiness} loading={readiness.loading} error={readiness.error} draftNote />}
            <div className="lt-ilinked__acts lt-part"><ObcButton variant="flat" onClick={() => onDraft(null)}>Remove</ObcButton></div>
          </div>
        )}
      </Part>
    </>
  );
};

export default StructureTab;
