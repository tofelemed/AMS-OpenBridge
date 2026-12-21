/**
 * CHG-319 (loop types Phase 6A, owner-approved samples loop-types-structures.html "Add structure" and loop-types-loop-form.html
 * "+ Add structure"): the structure's fields, one grid. In the Structures tab every loop is chosen (Master loop · Slave loop);
 * in a loop's form the loop is fixed, its role is chosen ("This loop") and the other fields take the other roles. A cascade
 * master's output follows from the role; a slave's drives a valve or a variable-speed drive.
 * CHG-381 (loop types Phase 6B round 2b): ratio, split range, override and feedforward get their own members (an optional
 * wild flow loop, the controller with optional valve A / B loops, two or more competing loops with "+ Add competing loop", the
 * corrected loop with an optional input loop) and their settings (StructureSettingsFields). Whether it can be confirmed is the
 * readiness line under the fields (DraftReadiness), shown by the dialog and the loop form.
 * CHG-436..438 (loop types R02): the settings block carries the R02 settings, a split range's list of valves, and a cascade's link.
 * CHG-452 (UI cleanup Phase 4): role labels only ("Master", "Competing 3"), "Choose", options show the loop tag only, no ?, no
 * disabled "Output sets" field with its note; "Slave drives"; "+ Add competing"; the date may be named "New start" (dayLabel).
 */
import React, { useId } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { StructureKind } from '../../../../api/cpm/structures';
import { todayInput } from '../looptypes/ltTime';
import { KINDS, KIND_WORD } from './structureWords';
import { membersOf, partnerLabel, ROLES, rolesOf, slotWord, type StructureDraft } from './structureDraft';
import { StructureSettingsFields } from './StructureSettingsFields';

type LoopSlot = 'loopA' | 'loopB' | 'loopC';
const SLOTS: LoopSlot[] = ['loopA', 'loopB', 'loopC'];

export const StructureFields: React.FC<{
  draft: StructureDraft;
  onChange: (d: StructureDraft) => void;
  loops: CpmLoop[];
  /** The loop form's own loop: its field becomes "This loop" (a role choice). */
  fixedLoop?: string;
  /** The date field's label (default "Valid from"; Change of a confirmed structure: "New start"). */
  dayLabel?: string;
}> = ({ draft, onChange, loops, fixedLoop, dayLabel = 'Valid from' }) => {
  const id = useId();
  const set = (p: Partial<StructureDraft>) => onChange({ ...draft, ...p });
  const active = loops.filter(l => l.isActive);
  const roles = rolesOf(draft);
  const [roleA, roleB] = roles;
  const chosen = membersOf(draft).map(m => m.loopId.toUpperCase());
  /** The loops a field may take: active, and not chosen in another field (its own value stays). */
  const options = (own: string) => active.filter(l => l.loopId.toUpperCase() === own.toUpperCase() || !chosen.includes(l.loopId.toUpperCase()));
  const pick = (value: string, onPick: (v: string) => void, label: string, fid: string) => (
    <select id={fid} className="cpm-select" aria-label={label} value={value} onChange={e => onPick(e.target.value)}>
      <option value="">Choose</option>
      {options(value).map(l => <option key={l.loopId} value={l.loopId}>{l.loopId}</option>)}
    </select>
  );
  const kindRoles = ROLES[draft.kind];
  const symmetric = new Set(kindRoles).size === 1;
  const field = (label: string, control: React.ReactNode, key?: string) => (
    <div className="cpm-field cpm-reg-field" key={key ?? label}>
      <span className="ui-field__label lt-fieldlabel">{label}</span>
      {control}
    </div>
  );
  /** The label of the field holding a role slot (the first one in the Structures tab, the others everywhere). */
  const slotLabel = (slot: number) => partnerLabel(draft, slot);
  const extra = draft.extra ?? [];
  const masterForm = !!fixedLoop && draft.kind === 'CASCADE' && roleA === 'MASTER';
  const kindChange = (kind: StructureKind) => set({ kind, side: 0, loopC: '', extra: [], settings: {}, branches: undefined });

  return (
    <>
      <div className="cpm-reg-form-grid">
        {field('Structure', (
          <select id={`${id}-kind`} className="cpm-select" aria-label="Structure" value={draft.kind} onChange={e => kindChange(e.target.value as StructureKind)}>
            {KINDS.map(k => <option key={k} value={k}>{KIND_WORD[k]}</option>)}
          </select>
        ))}
        {fixedLoop
          ? field('This loop', symmetric
            ? <select className="cpm-select" aria-label="This loop" value="0" disabled><option value="0">{slotWord(draft.kind, roleA)}</option></select>
            : (
              <select className="cpm-select" aria-label="This loop" value={draft.side}
                onChange={e => set({ side: Number(e.target.value), loopC: '' })}>
                {kindRoles.map((r, s) => <option key={r} value={s}>{slotWord(draft.kind, r)}</option>)}
              </select>
            ))
          : field(slotLabel(0), pick(draft.loopA, v => set({ loopA: v }), slotLabel(0), `${id}-a`))}
        {roles.slice(1).map((_, i) => {
          const key = SLOTS[i + 1];
          const label = slotLabel(i + 1);
          return field(label, pick(draft[key] ?? '', v => set({ [key]: v } as Partial<StructureDraft>), label, `${id}-${key}`), key);
        })}
        {draft.kind === 'OVERRIDE' && extra.map((x, i) => field(`Competing ${i + 3}`, (
          <span className="lt-xrow">
            {pick(x, v => set({ extra: extra.map((e, j) => (j === i ? v : e)) }), `Competing ${i + 3}`, `${id}-x${i}`)}
            <ObcButton variant="flat" onClick={() => set({ extra: extra.filter((_, j) => j !== i) })}>Remove</ObcButton>
          </span>
        ), `extra-${i}`))}
        {/* a cascade master's own form: its output sets the slave's set point, nothing to choose */}
        {!masterForm && (roleA === 'SLAVE' || roleB === 'SLAVE') && field('Slave drives', (
          <select className="cpm-select" aria-label="Slave drives" value={draft.slaveDrives}
            onChange={e => set({ slaveDrives: e.target.value as StructureDraft['slaveDrives'] })}>
            <option value="VALVE">Control valve</option>
            <option value="VFD">Variable-speed drive</option>
          </select>
        ))}
        {field(dayLabel, (
          <input className="cpm-input" type="date" aria-label={dayLabel} value={draft.day} max={todayInput()} onChange={e => set({ day: e.target.value })} />
        ))}
        {field('Note (optional)', (
          <input className="cpm-input" aria-label="Note" maxLength={500} value={draft.note} onChange={e => set({ note: e.target.value })} />
        ))}
      </div>
      {draft.kind === 'OVERRIDE' && (
        <div className="lt-addrow">
          <ObcButton variant="normal" onClick={() => set({ extra: [...extra, ''] })}>+ Add competing</ObcButton>
        </div>
      )}
      {/* CHG-437: a split range's list of valves beside the settings */}
      <StructureSettingsFields kind={draft.kind} settings={draft.settings ?? {}} branches={draft.branches}
        onChange={(settings, branches) => set({ settings, branches })} />
    </>
  );
};

export default StructureFields;
