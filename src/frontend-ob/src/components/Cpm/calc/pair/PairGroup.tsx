/**
 * CHG-337 (loop types Phase 6B round 1): the pair measures of a cascade member as one more group of the Calculations list,
 * under the 19 calculations: "Pair with <partner>", then one row per measure in the list's own row (name and what the number
 * is, the value, the result in words). A row only selects, as the other rows do: its inputs and limits are in the right column.
 * Shown only when the window's result carries the cascade (a confirmed cascade member); nothing for any other loop.
 */
import React from 'react';
import type { CpmCascade } from '../../../../api/cpm/looptypes';
import { Toggletip } from '../../../../ui/Toggletip';
import { LtPill } from '../../registry/looptypes/LtParts';
import { pairViews, type PairMeasureId } from './pairMeasures';
import './calcPair.css';

export const PairGroup: React.FC<{
  cascade: CpmCascade;
  /** The measures the page's filters let through, in order. */
  shown: PairMeasureId[];
  selectedId: string | undefined;
  onSelect: (id: PairMeasureId) => void;
}> = ({ cascade, shown, selectedId, onSelect }) => {
  if (shown.length === 0) return null;
  const partner = cascade.partner_loop_id ?? null;
  const title = partner ? `Pair with ${partner}` : 'Pair measures';
  const views = pairViews(cascade).filter(v => shown.includes(v.id));
  return (
    <div className="calc-pair">
      <div className="calc-pair__head">
        <span className="calc-pair__title">{title}</span>
        <Toggletip variant="how-to" label={title}>
          <p>Measured on both loops’ data over the same window. Both loops show the same values.</p>
        </Toggletip>
      </div>
      <div role="list" aria-label={title}>
        {views.map(v => {
          const selected = v.id === selectedId;
          const pick = () => onSelect(v.id);
          return (
            <div key={v.id} role="listitem">
              <div className={`cpm-event-row cpm-event-row--dense cpm-calc-list__row${selected ? ' cpm-event-row--selected' : ''}`}
                role="button" tabIndex={0} aria-current={selected ? 'true' : undefined}
                onClick={pick}
                onKeyDown={e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick(); } }}>
                <span>
                  <span className="cpm-event-row__title">{v.name}</span>
                  <div className="cpm-event-row__sub">{v.sub}</div>
                </span>
                <span>{v.value ?? <span className="cpm-metric-na">—</span>}</span>
                <span><LtPill tone={v.result.tone} glyph={v.result.tone === 'warn' ? '!' : undefined} title={v.result.help /* CHG-430 */}>{v.result.word}</LtPill></span>
              </div>
            </div>
          );
        })}
      </div>
    </div>
  );
};

export default PairGroup;
