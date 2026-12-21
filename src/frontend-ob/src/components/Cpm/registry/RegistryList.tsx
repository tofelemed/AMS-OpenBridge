/**
 * Loop Registry rows. CHG-201 (owner-approved mockup docs/theme/redesign/samples/loop-detail-proposal.html, 15 Nov 2026): one
 * full-width table (ui/DataTable). Loop: the tag, bold, with the description under it without the tag ("Flow controller ·
 * FCS0101") and the Not monitored / Retired pill beside it (CHG-168); Type in a word (CHG-200: "Unknown type"); Plant unit by its
 * asset-model name, never the slug; Valve position (its words behind the ? in the head); Ready for analysis from the one shared
 * rule (readinessRules); a ›. The whole row opens the loop's page by click or Enter; the tag stays a real link (a new tab, Back)
 * without a second tab stop.
 * CHG-203 (task-18 concern 6): below 820 px the head row is hidden and each loop is a card, so the Valve position cell carries
 * its own label with the ? (shown only there, in place of the generated column name); one ? per card, as the brief asked.
 * CHG-317 (loop types, owner-approved sample loop-types-registry-list.html): a Structure column after Type, its kinds behind the
 * ? in the head (and a card's own label at a narrow width), each loop's memberships from one read of every structure.
 * CHG-450 (UI cleanup, owner review 21 Dec): Loop · Type · Structure · Ready for analysis · ›. The loop cell is the tag only (the
 * description on hover); Plant unit and Valve position left (the loop's page shows both; "Degraded" still filters the valve
 * position); no ? in the heads, so no card labels at a narrow width.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import type { CpmLoop } from '../../../api/cpmApi';
import { DataTable, type Column } from '../../../ui/DataTable';
import { TonePill } from '../shared';
import { abnormalPill } from '../registryGap';
import { describeLoop } from './loopFacts';
import { loopTypeWord } from './loopWords';
import { loopReadiness, readinessPill } from './readinessRules';
import { WordPill } from './WordPill';
import { StructureCell } from './structures/StructureCell';
import type { Membership } from './structures/structureWords';

export const RegistryList: React.FC<{
  rows: CpmLoop[];
  hrefFor: (loopId: string) => string;
  onOpen: (loopId: string) => void;
  /** CHG-317: each loop's open structures, keyed by the upper-case loop id; undefined while the read is on its way. */
  structures?: Map<string, Membership[]>;
}> = ({ rows, hrefFor, onOpen, structures }) => {
  const columns: Array<Column<CpmLoop>> = [
    {
      key: 'loop', header: 'Loop',
      cell: loop => {
        const pill = abnormalPill(loop);
        return (
          <span className="cpm-reg-tagline">
            <Link to={hrefFor(loop.loopId)} className="cpm-reg-tag" tabIndex={-1} title={describeLoop(loop) || undefined}
              onClick={e => e.stopPropagation()}>{loop.loopId}</Link>
            {pill && <TonePill tone={pill.tone} glyph={pill.glyph}>{pill.label}</TonePill>}
          </span>
        );
      },
    },
    { key: 'type', header: 'Type', cell: loop => loopTypeWord(loop.loopType) },
    {
      key: 'structure', header: 'Structure',
      cell: loop => (structures ? <StructureCell memberships={structures.get(loop.loopId.toUpperCase())} hrefFor={hrefFor} /> : '—'),
    },
    {
      key: 'ready', header: 'Ready for analysis',
      cell: loop => (loop.isActive ? <WordPill word={readinessPill(loopReadiness(loop).missing)} /> : '—'),
    },
    { key: 'open', header: <span className="ui-sr">Open the loop</span>, cell: () => <span className="cpm-reg-chev" aria-hidden>{'›'}</span> },
  ];
  return (
    <div className="cpm-reg-list">
      <DataTable caption="Loops" columns={columns} rows={rows} rowKey={l => l.loopId} onSelect={l => onOpen(l.loopId)} />
    </div>
  );
};

export default RegistryList;
