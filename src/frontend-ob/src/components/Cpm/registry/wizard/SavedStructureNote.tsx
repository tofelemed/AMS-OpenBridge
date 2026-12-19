/**
 * CHG-324 (loop types Phase 6A, owner-approved sample loop-types-loop-form.html): the line above the readiness after saving a
 * loop with a new structure. An Engineer's structure: "! Sent for confirmation" and when it is used; an Administrator's cascade:
 * "Saved" and confirmed. A refusal of the normal mode or the structure is said plainly; the loop itself stays saved.
 */
import React from 'react';
import type { StructureResult } from '../../../../api/cpm/structures';
import { LtPill } from '../looptypes/LtParts';
import { kindWord, structureTitle } from '../structures/structureWords';

export const SavedStructureNote: React.FC<{ after: { result: StructureResult | null; problems: string[] } | null }> = ({ after }) => {
  if (!after) return null;
  const s = after.result?.structure;
  return (
    <>
      {s && (s.status === 'CONFIRMED'
        ? <div className="lt-info"><LtPill>Saved</LtPill><span>The {kindWord(s.kind).toLowerCase()} {structureTitle(s)} is confirmed.</span></div>
        : (
          <div className="lt-info lt-info--warn">
            {/* CHG-381: an Administrator's structure that was not ready is saved to wait (cplm-api: "Saved as proposed: …") */}
            <LtPill tone="warn" glyph="!">{after.result?.message?.startsWith('Saved as proposed') ? 'Saved, waiting' : 'Sent for confirmation'}</LtPill>
            <span>{after.result?.message ?? `The ${kindWord(s.kind).toLowerCase()} ${structureTitle(s)} is used once a second person confirms it in Structures.`}</span>
          </div>
        ))}
      {after.problems.map(p => <p key={p} className="cpm-field__error" role="alert">{p}</p>)}
    </>
  );
};

export default SavedStructureNote;
