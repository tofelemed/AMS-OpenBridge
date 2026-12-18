/**
 * CHG-337 (loop types Phase 6B round 1): the cascade facts of one System Response event, under its result on the Response tab.
 * Only an event of a cascade member carries them (the `cascade` object the engine stores on the event's result); any other
 * event shows nothing. One short block: which model this is (inner = slave, outer = master) and the partner loop as a link,
 * the input the model was taken against, the cascade state and both modes when the event opened and when it closed, and the
 * share of the event the cascade was closed.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import { responseHref } from '../../cpaHref';
import { CascadeStateChip } from '../../looptypes/LoopTypeParts';
import { RESPONSE_WORD, pct, wordOf } from '../../looptypes/cascadeWords';
import { eventCascadeOf, modeText } from './cascadeResponseWords';
import '../../registry/looptypes/looptypes.css';
import './responseCascade.css';

const Moment: React.FC<{ label: string; state?: string | null; own?: string | null; partner?: string | null }> = ({ label, state, own, partner }) => (
  <div className="rc-event__fact">
    <dt>{label}</dt>
    <dd>
      <CascadeStateChip state={state} />
      <span className="rc-event__modes" title="The two loops’ modes">This loop {modeText(own)} · partner {modeText(partner)}</span>
    </dd>
  </div>
);

export const CascadeEventBlock: React.FC<{ result: Record<string, unknown> | undefined }> = ({ result }) => {
  const c = eventCascadeOf(result);
  if (!c) return null;
  const model = c.model ? wordOf(RESPONSE_WORD, c.model) : 'Cascade';
  const input = [c.input ? wordOf(RESPONSE_WORD, c.input) : null, c.reference ? wordOf(RESPONSE_WORD, c.reference) : null].filter(Boolean).join(' · ');
  return (
    <section className="cpm-surface rc-event" role="region" aria-label="Cascade">
      <div className="rc-event__head">
        <span className="cpm-eyebrow">Cascade</span>
        <span className="rc-event__model">{model}</span>
        {c.partner_loop_id && (
          <span className="rc-event__partner">
            with <Link className="lt-link lt-mono" to={responseHref(c.partner_loop_id)} title={`Open ${c.partner_loop_id} on System Response`}>{c.partner_loop_id}</Link>
          </span>
        )}
      </div>
      <dl className="rc-event__facts">
        {input && <div className="rc-event__fact"><dt>Input</dt><dd>{input}</dd></div>}
        <Moment label="At the start" state={c.state_at_start} own={c.own_mode_at_start} partner={c.partner_mode_at_start} />
        <Moment label="At the end" state={c.state_at_end} own={c.own_mode_at_end} partner={c.partner_mode_at_end} />
        {typeof c.closed_share === 'number' && (
          <div className="rc-event__fact"><dt>Closed</dt><dd title="Share of the event the cascade was closed">{pct(c.closed_share)} of the event</dd></div>
        )}
      </dl>
    </section>
  );
};

export default CascadeEventBlock;
