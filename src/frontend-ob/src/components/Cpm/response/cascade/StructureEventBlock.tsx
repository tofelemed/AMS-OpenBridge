/**
 * CHG-389 (loop types Phase 6B round 2b): the structure facts of one System Response event of a ratio, split range, override
 * or feedforward member, under its result on the Response tab (the sibling of CascadeEventBlock). Only such an event carries
 * them (the `structure` stamp the engine stores on the event's result, Flink response/cascade/TypeStamp); any other event shows
 * nothing. One short block: the kind and this loop's role, the model and input, then per kind - the valve side the event was
 * on (each side has its own model), the selected share and the selector, whether the feedforward moved - and the mode at the
 * start and at the end. A missing signal is said in words. Why an event was not modelled is the event's own reason (above).
 */
import React from 'react';
import type { CpmResponseStructure } from '../../../../api/cpm/looptypes';
import { RESPONSE_WORD, pct, wordOf } from '../../looptypes/cascadeWords';
import { SELECTOR_WORD, structureReasonWord } from '../../looptypes/structureTypeWords';
import { kindWord, roleShort } from '../../registry/structures/structureWords';
import { plainNumber } from '../../evidence/format';
import { cascadeCodeWord, modeText } from './cascadeResponseWords';
import '../../registry/looptypes/looptypes.css';
import './responseCascade.css';

/** The `structure` stamp of an event's stored result, or null (no Phase 5 structure, an older engine, a malformed value). */
export function eventStructureOf(result: Record<string, unknown> | undefined | null): CpmResponseStructure | null {
  const s = result?.structure;
  return s && typeof s === 'object' && !Array.isArray(s) ? (s as CpmResponseStructure) : null;
}

export interface StructureEventFact { label: string; value: string; title?: string }

/** The facts of one stamp, in order; a fact the engine did not send is left out. Pure, for the tests. */
export function structureEventFacts(s: CpmResponseStructure): StructureEventFact[] {
  const out: StructureEventFact[] = [];
  const add = (label: string, value: string | null | undefined, title?: string) => { if (value) out.push({ label, value, title }); };
  // a ratio loop's inner model: its set point comes from the ratio, not from a cascade master
  const ratio = s.kind === 'RATIO';
  const modelWord = s.model ? (ratio && s.model === 'INNER' ? 'Inner model' : wordOf(RESPONSE_WORD, s.model)) : null;
  const refWord = s.reference ? (ratio && s.reference === 'REMOTE' ? 'Set point from the ratio' : wordOf(RESPONSE_WORD, s.reference)) : null;
  const model = [modelWord, refWord].filter(Boolean).join(' · ');
  add('Model', model || null);
  add('Input', s.input ? cascadeCodeWord(s.input) ?? wordOf(RESPONSE_WORD, s.input) : null);
  if (s.kind === 'SPLIT_RANGE') {
    const p = s.split_points;
    const points = p && [p.a_closed_at, p.a_open_at, p.b_closed_at, p.b_open_at].every(v => typeof v === 'number')
      ? `Valve A ${plainNumber(p.a_closed_at!)}–${plainNumber(p.a_open_at!)} % · valve B ${plainNumber(p.b_closed_at!)}–${plainNumber(p.b_open_at!)} %`
      : undefined;
    add('Valve side', s.side === 'A' || s.side === 'B' ? `Valve ${s.side}` : s.reason ? null : 'Across the split point',
      ['Each valve side has its own model.', points ? `Split points: ${points}.` : null].filter(Boolean).join(' '));
  }
  if (s.kind === 'OVERRIDE') {
    add('Selected', typeof s.selected_share === 'number' ? `${pct(s.selected_share)} of the event` : null,
      'A competing controller is modelled only while the selector takes its output.');
    add('Selector takes', s.selector ? SELECTOR_WORD[s.selector.toUpperCase()] ?? s.selector : null);
  }
  if (s.kind === 'FEEDFORWARD' && typeof s.ff_moved === 'boolean') {
    const range = typeof s.ff_range_pp === 'number' ? ` (${plainNumber(s.ff_range_pp, 2)} pp)` : '';
    add('Feedforward', s.ff_moved ? `Moved${range}` : `Steady${range}`,
      typeof s.ff_band_pp === 'number' ? `An event is modelled only when the feedforward part moves less than ${plainNumber(s.ff_band_pp, 2)} pp.` : undefined);
  }
  add('Signals', structureReasonWord(s.reason));
  add('Mode', s.own_mode_at_start || s.own_mode_at_end ? `${modeText(s.own_mode_at_start)} → ${modeText(s.own_mode_at_end)}` : null,
    'This loop’s mode at the start and at the end of the event.');
  return out;
}

export const StructureEventBlock: React.FC<{ result: Record<string, unknown> | undefined }> = ({ result }) => {
  const s = eventStructureOf(result);
  if (!s || !s.kind) return null;
  const facts = structureEventFacts(s);
  return (
    <section className="cpm-surface rc-event" role="region" aria-label={kindWord(s.kind)}>
      <div className="rc-event__head">
        <span className="cpm-eyebrow">{kindWord(s.kind)}</span>
        {s.role && <span className="rc-event__model">{roleShort(s.kind, s.role)}</span>}
      </div>
      {facts.length > 0 && (
        <dl className="rc-event__facts">
          {facts.map(f => <div key={f.label} className="rc-event__fact"><dt>{f.label}</dt><dd title={f.title}>{f.value}</dd></div>)}
        </dl>
      )}
    </section>
  );
};

export default StructureEventBlock;
