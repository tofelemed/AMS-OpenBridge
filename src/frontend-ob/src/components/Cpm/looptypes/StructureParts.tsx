/**
 * CHG-384 / CHG-385 (loop types Phase 6B round 2b): the parts the loop pages share for a ratio, split range, override or
 * feedforward member, beside the cascade parts of LoopTypeParts.
 * - StructureStateChip: the newest result's headline in one word (structureHeadline), the figures in the tooltip; "Not
 *   selected" is muted (never a fault), a stuck valve or a ratio error amber, anything normal neutral.
 * - StructureFigures: the result's figures as the app's key-value rows (structureFigureRows), each fact once.
 * Both draw nothing when the result carries no `structure` object (a cplm-api that does not pass it, an older engine).
 */
import React from 'react';
import type { CpmStructureResult } from '../../../api/cpm/looptypes';
import { KvRow } from '../shared';
import { LtPill } from '../registry/looptypes/LtParts';
import { structureFigureRows } from './structureFigures';
import { structureHeadline } from './structureTypeWords';
import './looptypes6b.css';

export const StructureStateChip: React.FC<{ structure: CpmStructureResult | null | undefined; when?: string | null }> = ({ structure, when }) => {
  const h = structureHeadline(structure);
  if (!h) return null;
  const title = [h.help, when ? `From the newest result (${when}).` : null].filter(Boolean).join(' ');
  return (
    <span data-testid="structure-state">
      <LtPill tone={h.tone === 'plain' ? undefined : h.tone} glyph={h.tone === 'warn' ? '!' : undefined} title={title}>{h.word}</LtPill>
    </span>
  );
};

export const StructureFigures: React.FC<{ structure: CpmStructureResult | null | undefined }> = ({ structure }) => {
  const rows = structureFigureRows(structure);
  if (rows.length === 0) return null;
  return (
    <div className="lt6-figures" data-testid="structure-figures">
      {rows.map(r => (
        <KvRow key={r.key} label={r.label}>
          {r.tone === 'warn' || r.tone === 'muted'
            ? <LtPill tone={r.tone} glyph={r.tone === 'warn' ? '!' : undefined} title={r.title}>{r.value}</LtPill>
            : <span title={r.title}>{r.value}</span>}
        </KvRow>
      ))}
    </div>
  );
};
