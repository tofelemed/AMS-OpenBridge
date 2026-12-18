/**
 * CHG-319 (loop types Phase 6A, owner-approved samples loop-types-structures.html "Add structure" and loop-types-loop-form.html
 * "+ Add structure"): the structure's fields, one grid. In the Structures tab both loops are chosen (Master loop · Slave loop);
 * in a loop's form the loop is fixed, its role is chosen ("This loop") and the partner is the other role. A cascade master's
 * output follows from the role; a slave's drives a valve or a variable-speed drive. Kinds other than a cascade can be saved
 * now and confirmed in a later version (their member signals come in Phase 5).
 */
import React, { useId } from 'react';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { StructureKind } from '../../../../api/cpm/structures';
import { Toggletip } from '../../../../ui/Toggletip';
import { serviceName } from '../../loopName';
import { todayInput } from '../looptypes/ltTime';
import { KINDS, KIND_WORD, PAIR, roleWord } from './structureWords';
import { partnerLabel, rolesOf, type StructureDraft } from './structureDraft';

const loopLabel = (l: CpmLoop) => [l.loopId, serviceName(l)].filter(Boolean).join(' · ');

export const StructureFields: React.FC<{
  draft: StructureDraft;
  onChange: (d: StructureDraft) => void;
  loops: CpmLoop[];
  /** The loop form's own loop: its field becomes "This loop" (a role choice). */
  fixedLoop?: string;
}> = ({ draft, onChange, loops, fixedLoop }) => {
  const id = useId();
  const set = (p: Partial<StructureDraft>) => onChange({ ...draft, ...p });
  const active = loops.filter(l => l.isActive);
  const [roleA, roleB] = rolesOf(draft);
  const options = (exclude: string) => active.filter(l => l.loopId.toUpperCase() !== exclude.toUpperCase());
  const pick = (value: string, onPick: (v: string) => void, list: CpmLoop[], label: string, fid: string) => (
    <select id={fid} className="cpm-select" aria-label={label} value={value} onChange={e => onPick(e.target.value)}>
      <option value="">Choose a loop</option>
      {list.map(l => <option key={l.loopId} value={l.loopId}>{loopLabel(l)}</option>)}
    </select>
  );
  const symmetric = PAIR[draft.kind][0] === PAIR[draft.kind][1];
  const field = (label: string, control: React.ReactNode, note?: React.ReactNode, help?: React.ReactNode) => (
    <div className="cpm-field cpm-reg-field" key={label}>
      <span className="ui-field__label lt-fieldlabel">{label}{help}</span>
      {control}
      {note}
    </div>
  );
  return (
    <>
      <div className="cpm-reg-form-grid">
        {field('Structure', (
          <select id={`${id}-kind`} className="cpm-select" aria-label="Structure" value={draft.kind}
            onChange={e => set({ kind: e.target.value as StructureKind, side: 0 })}>
            {KINDS.map(k => <option key={k} value={k}>{KIND_WORD[k]}</option>)}
          </select>
        ))}
        {fixedLoop
          ? field('This loop', symmetric
            ? <select className="cpm-select" aria-label="This loop" value="0" disabled><option value="0">{roleWord(draft.kind, roleA)}</option></select>
            : (
              <select className="cpm-select" aria-label="This loop" value={draft.side} onChange={e => set({ side: Number(e.target.value) as 0 | 1 })}>
                {[0, 1].map(s => <option key={s} value={s}>{roleWord(draft.kind, PAIR[draft.kind][s])}</option>)}
              </select>
            ))
          : field(draft.kind === 'CASCADE' ? 'Master loop (outer)' : roleWord(draft.kind, roleA),
            pick(draft.loopA, v => set({ loopA: v }), options(draft.loopB), roleWord(draft.kind, roleA), `${id}-a`))}
        {field(fixedLoop ? partnerLabel(draft) : draft.kind === 'CASCADE' ? 'Slave loop (inner)' : roleWord(draft.kind, roleB),
          pick(draft.loopB, v => set({ loopB: v }), options(draft.loopA), partnerLabel(draft), `${id}-b`))}
        {roleA === 'MASTER' && draft.kind === 'CASCADE' && fixedLoop
          ? field('Output sets', (
            <select className="cpm-select" aria-label="Output sets" disabled value="SP">
              <option value="SP">{draft.loopB ? `Set point of ${draft.loopB}` : 'Set point of the slave loop'}</option>
            </select>
          ), <span className="lt-sub">Follows from the role</span>)
          : (roleA === 'SLAVE' || roleB === 'SLAVE') && field(fixedLoop && roleA === 'SLAVE' ? 'Output sets' : 'Slave output drives', (
            <select className="cpm-select" aria-label="Slave output drives" value={draft.slaveDrives}
              onChange={e => set({ slaveDrives: e.target.value as StructureDraft['slaveDrives'] })}>
              <option value="VALVE">Control valve</option>
              <option value="VFD">Variable-speed drive</option>
            </select>
          ))}
        {field('Valid from', (
          <input className="cpm-input" type="date" aria-label="Valid from" value={draft.day} max={todayInput()} onChange={e => set({ day: e.target.value })} />
        ), undefined, <Toggletip variant="how-to" label="Valid from"><p>The day the plant started to run this way.</p></Toggletip>)}
        {field('Note (optional)', (
          <input className="cpm-input" aria-label="Note" placeholder="Why the change" maxLength={500} value={draft.note} onChange={e => set({ note: e.target.value })} />
        ))}
      </div>
      {draft.kind !== 'CASCADE' && <p className="lt-warnline">It can be saved now and confirmed in a later version.</p>}
    </>
  );
};

export default StructureFields;
