'use client';

/**
 * CHG-321 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-loop-form.html; owner Q4: its own
 * tab between Classification and Signals): the loop's normal mode, its structures (Change and End act at once, as in the
 * Structures tab) and "+ Add structure", whose fields are saved with the loop (an Administrator's cascade confirmed, an
 * Engineer's sent for confirmation). A loop in cascade mode with no master in the registry says where its set point comes from.
 * CHG-323 (owner decision 1): the replaced Classification field "Control structure" shows here read-only when it was set.
 * CHG-381 (loop types Phase 6B round 2b): a ratio, split range, override or feedforward draft shows whether it can be confirmed.
 * CHG-435 (loop types R02, D10): beside the normal mode, when the loop must be in it (Normal mode required), changed at once in
 * its centred dialog like a structure's Change; shown only for a registered loop whose duty could be read (quietly absent else).
 * CHG-428 (loop types R02, SME 13 / 18): beside it, the Loop class (measurement kind, operation class), built the same way.
 */
import React, { useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { useCpmLoops } from '../../../../hooks/useCpm';
import { useStructures } from '../../../../hooks/useLoopTypes';
import { Toggletip } from '../../../../ui/Toggletip';
import { modelWord } from '../loopWords';
import { registryHref } from '../../cpaHref';
import { LtPill } from '../looptypes/LtParts';
import { fmtDay } from '../looptypes/ltTime';
import { StructureFields } from '../structures/StructureFields';
import { StructureFormDialog } from '../structures/StructureFormDialog';
import { StructureReasonDialog } from '../structures/StructureReasonDialog';
import { emptyDraft, type StructureDraft } from '../structures/structureDraft';
import { ReadinessList } from '../structures/ReadinessList';
import type { useDraftReadinessOf } from '../structures/useDraftReadinessOf';
import { isOpen, kindWord, NORMAL_MODES, roleWord, statusOf } from '../structures/structureWords';
import { Field, Grid, Part } from './editorParts';
import { useLoopClass, useRequiredDuty } from '../../../../hooks/useLoopTypeSettings';
import { DUTY_HELP, RequiredDutyDialog } from './RequiredDutyDialog';
import { dutyWord } from './requiredDuty';
import { LoopClassDialog } from './LoopClassDialog';
import { CLASS_HELP, loopClassWord } from './loopClass';

const STRUCTURES_HELP = 'Single loop when it has none. An administrator’s change is used at once. An engineer’s change waits until a second person confirms it.';

export const StructureTab: React.FC<{
  loopId: string;
  normalMode: string;
  onNormalMode: (v: string) => void;
  draft: StructureDraft | null;
  onDraft: (d: StructureDraft | null) => void;
  /** The replaced Classification field's stored value (loop model topology), shown read-only. */
  earlierTopology: string;
  elevated: boolean;
  canManage: boolean;
  /** CHG-381: the draft's readiness (asked for a registered loop only). */
  readiness?: ReturnType<typeof useDraftReadinessOf>;
  /** CHG-435: the loop is in the registry (Edit loop), so its required duty can be read and set. */
  registered?: boolean;
}> = ({ loopId, normalMode, onNormalMode, draft, onDraft, earlierTopology, elevated, canManage, readiness, registered = false }) => {
  const loopData = useCpmLoops().data;
  const loops = useMemo(() => loopData?.loops ?? [], [loopData]);
  const structures = useStructures();
  const [dialog, setDialog] = useState<{ mode: 'change' | 'end'; s: ControlStructure } | null>(null);
  const duty = useRequiredDuty(loopId, registered);
  const [dutyOpen, setDutyOpen] = useState(false);
  const loopClass = useLoopClass(loopId, registered);   // CHG-428
  const [classOpen, setClassOpen] = useState(false);
  const id = loopId.toUpperCase();
  const mine = useMemo(() => (structures.data ?? []).filter(s => isOpen(s) && s.members.some(m => m.loopId.toUpperCase() === id)), [structures.data, id]);
  const hasMaster = mine.some(s => s.kind === 'CASCADE' && s.members.some(m => m.role === 'SLAVE' && m.loopId.toUpperCase() === id));
  const formLoops = useMemo(() => [{ loopId, isActive: true, displayName: '' } as CpmLoop,
    ...loops.filter(l => l.loopId.toUpperCase() !== id)], [loopId, loops, id]);

  return (
    <>
      <div className="lt-normal">
        <Grid>
          <Field id="lt-normal-mode" label="Normal mode" help={<Toggletip variant="how-to" label="Normal mode"><p>The mode this loop is in when the plant runs normally.</p></Toggletip>}>
            <select id="lt-normal-mode" className="cpm-select" value={normalMode} onChange={e => onNormalMode(e.target.value)}>
              {NORMAL_MODES.map(([v, t]) => <option key={v || 'none'} value={v}>{t}</option>)}
            </select>
          </Field>
          {registered && duty.isSuccess && (
            <div className="cpm-field cpm-reg-field">
              <span className="cpm-title-row">
                <span className="ui-field__label">Normal mode required</span>
                <Toggletip variant="how-to" label="Normal mode required"><p>{DUTY_HELP}</p></Toggletip>
              </span>
              <span className="lt-xrow lt-duty">
                <span>{dutyWord(duty.data)}</span>
                <ObcButton variant="normal" disabled={!canManage} onClick={() => setDutyOpen(true)}>Change</ObcButton>
              </span>
            </div>
          )}
          {registered && loopClass.isSuccess && (
            <div className="cpm-field cpm-reg-field">
              <span className="cpm-title-row">
                <span className="ui-field__label">Loop class</span>
                <Toggletip variant="how-to" label="Loop class"><p>{CLASS_HELP}</p></Toggletip>
              </span>
              <span className="lt-xrow lt-duty">
                <span>{loopClassWord(loopClass.data)}</span>
                <ObcButton variant="normal" disabled={!canManage} onClick={() => setClassOpen(true)}>Change</ObcButton>
              </span>
            </div>
          )}
        </Grid>
        {normalMode === 'CAS' && !hasMaster && !(draft?.kind === 'CASCADE') && (
          <div className="lt-info"><span className="lt-info__mark" aria-hidden>i</span>No master loop in the registry: the set point comes from elsewhere in the control system.</div>
        )}
      </div>
      <Part title="Structures" help={<Toggletip variant="how-to" label="Structures"><p>{STRUCTURES_HELP}</p></Toggletip>}
        end={!draft && <ObcButton variant="normal" disabled={!canManage || !loopId} onClick={() => onDraft(emptyDraft(loopId))}>+ Add structure</ObcButton>}>
        {structures.isError && <p className="lt-note">The structures could not be read.</p>}
        <table className="lt-mini">
          <thead><tr><th>Structure</th><th>This loop</th><th>With</th><th>Status</th><th>From</th><th><span className="ui-sr">Actions</span></th></tr></thead>
          <tbody>
            {mine.length === 0 && <tr><td colSpan={6} className="lt-muted">Single loop</td></tr>}
            {mine.map(s => {
              const me = s.members.find(m => m.loopId.toUpperCase() === id)!;
              const with_ = s.members.filter(m => m !== me);
              const waiting = statusOf(s) === 'WAIT';
              return (
                <tr key={s.structureId}>
                  <td>{kindWord(s.kind)}</td>
                  <td>{roleWord(s.kind, me.role)}</td>
                  <td>{with_.length ? with_.map((m, i) => <React.Fragment key={m.loopId}>{i > 0 && ', '}<Link className="lt-link" to={registryHref(m.loopId)}>{m.loopId}</Link></React.Fragment>) : '—'}</td>
                  <td>{waiting ? <LtPill tone="warn" glyph="!">Waiting for confirmation</LtPill> : <LtPill>Confirmed</LtPill>}</td>
                  <td>{fmtDay(s.validFrom)}</td>
                  <td className="lt-mini__act">
                    <span className="lt-mini__acts">
                      <ObcButton variant="normal" disabled={!canManage} onClick={() => setDialog({ mode: 'change', s })}>Change</ObcButton>
                      <ObcButton variant="normal" disabled={!canManage} onClick={() => setDialog({ mode: 'end', s })}>End</ObcButton>
                    </span>
                  </td>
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
        {earlierTopology && (
          <p className="lt-note lt-fieldlabel">
            Earlier setting: {modelWord('topology', earlierTopology)}
            <Toggletip variant="how-to" label="Earlier setting"><p>Set in Classification before structures existed. Kept as it was; the structures above replace it.</p></Toggletip>
          </p>
        )}
      </Part>
      {dialog?.mode === 'change' && (
        <StructureFormDialog loops={loops} elevated={elevated} change={dialog.s} onClose={() => setDialog(null)} onDone={() => setDialog(null)} />
      )}
      {dutyOpen && <RequiredDutyDialog loopId={loopId} duty={duty.data} onClose={() => setDutyOpen(false)} />}
      {classOpen && <LoopClassDialog loopId={loopId} loopClass={loopClass.data} onClose={() => setClassOpen(false)} />}
      {dialog?.mode === 'end' && <StructureReasonDialog structure={dialog.s} mode="end" onClose={() => setDialog(null)} onDone={() => setDialog(null)} />}
    </>
  );
};

export default StructureTab;
