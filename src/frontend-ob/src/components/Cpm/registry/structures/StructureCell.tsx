/**
 * CHG-317 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-registry-list.html): the Loop
 * Registry list's Structure column. A loop in no structure reads "Single loop" (owner Q2).
 * CHG-452 (UI cleanup Phase 4): each membership is its kind only ("Cascade"), with "! To confirm" while a second person still has
 * to confirm it; the role and the partner are on the loop's and the structure's pages. No ? in the column head.
 */
import React from 'react';
import { LtPill } from '../looptypes/LtParts';
import { kindWord, type Membership } from './structureWords';

/** "Structure": the column head, and (below 820 px) a card's own label. */
export const StructureLabel: React.FC<{ className: string }> = ({ className }) => <span className={className}>Structure</span>;

export const StructureCell: React.FC<{
  memberships: Membership[] | undefined;
  /** Kept for the callers; the partner links are no longer shown. */
  hrefFor?: (loopId: string) => string;
}> = ({ memberships }) => {
  if (!memberships?.length) return <span className="lt-muted">Single loop</span>;
  return (
    <span className="lt-structure">
      {memberships.map(m => (
        <span className="lt-line" key={m.structureId}>
          {kindWord(m.kind)}
          {m.waiting && <LtPill tone="warn" glyph="!" title="Waiting for a second person to confirm">To confirm</LtPill>}
        </span>
      ))}
    </span>
  );
};

export default StructureCell;
