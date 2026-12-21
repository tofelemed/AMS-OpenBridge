'use client';

/**
 * CHG-451 (owner review 21 Dec 2026): the Loop detail page's Structure card. It replaced the old "Control structure" fact (the
 * loop model's topology) with the loop's real structures: each one's kind links to its structure page (where Change, End,
 * Confirm and Reject live), this loop's role, the partner loops and the status; "Single loop" when there is none. "+ Add
 * structure" opens Edit loop on its Structure tab with a new structure started. Then the normal mode and, for a person who may
 * change loops, Normal mode required and Loop class with their Change dialogs (saved at once, CHG-435 / CHG-428), moved here
 * from Edit loop. A duty or class that cannot be read is quietly left out.
 */
import React, { useMemo, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { useNormalMode, useStructures } from '../../../../hooks/useLoopTypes';
import { useLoopClass, useRequiredDuty } from '../../../../hooks/useLoopTypeSettings';
import { loopPageHref, structurePageHref } from '../registryUrl';
import { isOpen, kindWord, normalModeWord, roleWord, statusOf, STATUS_WORD } from '../structures/structureWords';
import { LtPill } from '../looptypes/LtParts';
import { RequiredDutyDialog } from '../wizard/RequiredDutyDialog';
import { dutyWord } from '../wizard/requiredDuty';
import { LoopClassDialog } from '../wizard/LoopClassDialog';
import { loopClassWord } from '../wizard/loopClass';
import { EditButton, Fact, Section } from './Section';

export const StructureSection: React.FC<{
  loopId: string;
  /** May change loops (and the loop is not retired): Edit, + Add structure and the Change buttons. */
  canEdit: boolean;
  onEdit?: () => void;
  onAddStructure?: () => void;
}> = ({ loopId, canEdit, onEdit, onAddStructure }) => {
  const [params] = useSearchParams();
  const structures = useStructures();
  const normal = useNormalMode(loopId);
  const duty = useRequiredDuty(loopId);
  const loopClass = useLoopClass(loopId);
  const [open, setOpen] = useState<'duty' | 'class' | null>(null);
  const id = loopId.toUpperCase();
  const mine = useMemo(() => (structures.data ?? []).filter(s => isOpen(s) && s.members.some(m => m.loopId.toUpperCase() === id)), [structures.data, id]);

  return (
    <Section title="Structure" end={canEdit && onEdit && <EditButton onClick={onEdit} />}>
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
                <td data-label="Structure"><Link className="lt-link" to={structurePageHref(s.structureId, params)}>{kindWord(s.kind)}</Link></td>
                <td data-label="This loop">{roleWord(s.kind, me.role)}</td>
                <td data-label="With">
                  {others.length ? others.map((m, i) => (
                    <React.Fragment key={m.loopId}>{i > 0 && ', '}<Link className="lt-link" to={loopPageHref(m.loopId, params)}>{m.loopId}</Link></React.Fragment>
                  )) : '—'}
                </td>
                <td data-label="Status">{waiting ? <LtPill tone="warn" glyph="!">{STATUS_WORD.WAIT}</LtPill> : STATUS_WORD[statusOf(s)]}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {canEdit && onAddStructure && (
        <div className="cpm-reg-struct__add"><ObcButton variant="normal" onClick={onAddStructure}>+ Add structure</ObcButton></div>
      )}
      <Fact label="Normal mode">{normal.data ? normalModeWord(normal.data.normalMode) : '—'}</Fact>
      {duty.isSuccess && (
        <Fact label="Normal mode required">
          {dutyWord(duty.data)}
          {canEdit && <span className="cpm-reg-change"><ObcButton variant="flat" onClick={() => setOpen('duty')}>Change</ObcButton></span>}
        </Fact>
      )}
      {loopClass.isSuccess && (
        <Fact label="Loop class">
          {loopClassWord(loopClass.data)}
          {canEdit && <span className="cpm-reg-change"><ObcButton variant="flat" onClick={() => setOpen('class')}>Change</ObcButton></span>}
        </Fact>
      )}
      {open === 'duty' && <RequiredDutyDialog loopId={loopId} duty={duty.data} onClose={() => setOpen(null)} />}
      {open === 'class' && <LoopClassDialog loopId={loopId} loopClass={loopClass.data} onClose={() => setOpen(null)} />}
    </Section>
  );
};

export default StructureSection;
