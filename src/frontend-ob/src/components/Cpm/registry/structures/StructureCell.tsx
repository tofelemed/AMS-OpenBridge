/**
 * CHG-317 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-registry-list.html): the Loop
 * Registry list's Structure column. Each membership on its own line ("Cascade · master", "! To confirm" while a second person
 * still has to confirm it), the partner as a link to its loop ("with TIC10102"); a loop in no structure reads "Single loop"
 * (owner Q2). The kinds are explained once, behind the ? in the column head (and in a card's own label at a narrow width).
 */
import React from 'react';
import { Link } from 'react-router-dom';
import { Toggletip } from '../../../../ui/Toggletip';
import { LtPill } from '../looptypes/LtParts';
import { kindWord, roleInLine, type Membership } from './structureWords';

export const STRUCTURE_HELP = [
  'Single loop: works on its own.',
  'Cascade: a master loop sets the set point of a slave loop.',
  'Ratio: a loop keeps its flow in a set ratio to another flow.',
  'Split range: one controller output moves two valves, one after the other.',
  'Override: two controllers share one valve; the lower or higher output wins.',
  'Feedforward: a measured disturbance adjusts the output before the loop sees an error.',
  '! To confirm: a second person still has to confirm it.',
];

/** "Structure" with its ?: the column head, and (below 820 px) a card's own label. */
export const StructureLabel: React.FC<{ className: string }> = ({ className }) => (
  <span className={className}>
    Structure
    <Toggletip variant="how-to" label="Structure">{STRUCTURE_HELP.map(t => <p key={t}>{t}</p>)}</Toggletip>
  </span>
);

export const StructureCell: React.FC<{ memberships: Membership[] | undefined; hrefFor: (loopId: string) => string }> = ({ memberships, hrefFor }) => {
  if (!memberships?.length) return <span className="lt-muted">Single loop</span>;
  return (
    <span className="lt-structure">
      {memberships.map(m => (
        <React.Fragment key={m.structureId}>
          <span className="lt-line">
            {kindWord(m.kind)} · {roleInLine(m.kind, m.role)}
            {m.waiting && <LtPill tone="warn" glyph="!" title="Waiting for a second person to confirm">To confirm</LtPill>}
          </span>
          {m.partners.length > 0 && (
            <span className="lt-sub">
              with{' '}
              {m.partners.map((p, i) => (
                <React.Fragment key={p}>
                  {i > 0 && ', '}
                  <Link to={hrefFor(p)} className="lt-link" title={`Open ${p}`} onClick={e => e.stopPropagation()}>{p}</Link>
                </React.Fragment>
              ))}
            </span>
          )}
        </React.Fragment>
      ))}
    </span>
  );
};

export default StructureCell;
