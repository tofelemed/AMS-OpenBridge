/**
 * CHG-201 (owner-approved mockup, 15 Nov 2026): the Loop detail page's Ready for analysis and Linked loops cards.
 * Ready for analysis: the checklist from the one shared rule (readinessRules, the list column's too), ✓ in the neutral tone and !
 * in amber (owner Q3: no green for a normal state); the count's pill at the head's end. Linked loops: each link said from this
 * loop's side, the other loop a link to its page (the list's address kept).
 * CHG-451 (owner review 21 Dec 2026): a missing item's "... in Edit loop" sentence became a link that opens Edit loop on the tab
 * that fixes it; the sentence itself is the item's hover text. An empty Linked loops card says "None" or "Stand-alone".
 */
import React from 'react';
import { Link } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';
import { peerApplicabilityOf } from '../../optionalInputs';
import { relationWord } from '../loopWords';
import type { LoopReadiness, ReadinessKey } from '../readinessRules';
import { readinessPill } from '../readinessRules';
import { WordPill } from '../WordPill';
import type { LoopEditorTab } from '../wizard/editorTabs';
import { Section } from './Section';

/** Where each missing item is fixed: the Edit loop tab and the link's words. The plant model item is fixed by Resend. */
const FIX: Partial<Record<ReadinessKey, [LoopEditorTab, string]>> = {
  signals: ['signals', 'Connect'],
  ranges: ['signals', 'Set ranges'],
  vp: ['signals', 'Connect'],
  links: ['signals', 'Set interacting loops'],
  monitoring: ['classification', 'Turn on'],
  loopType: ['identity', 'Choose type'],
};

export const ReadySection: React.FC<{ readiness: LoopReadiness; onFix?: (tab: LoopEditorTab) => void }> = ({ readiness, onFix }) => (
  <Section title="Ready for analysis" end={<WordPill word={readinessPill(readiness.missing)} />}>
    <ul className="cpm-reg-checklist">
      {readiness.items.map(item => {
        const fix = !item.ok && onFix ? FIX[item.key] : undefined;
        return (
          <li key={item.key} className="cpm-reg-checklist__item" title={item.why}>
            <span className={`cpm-reg-checklist__mark cpm-reg-checklist__mark--${item.ok ? 'ok' : 'warn'}`} aria-hidden>{item.ok ? '✓' : '!'}</span>
            <span>
              <span className="ui-sr">{item.ok ? 'Done: ' : 'To set: '}</span>
              {item.title}
              {fix && <button type="button" className="lt-link cpm-reg-checklist__fix" onClick={() => onFix!(fix[0])}>{fix[1]}</button>}
            </span>
          </li>
        );
      })}
    </ul>
  </Section>
);

export const LinksSection: React.FC<{ loop: CpmLoop; hrefFor: (loopId: string) => string }> = ({ loop, hrefFor }) => {
  const standAlone = peerApplicabilityOf(loop) !== 'EXPECTED';
  return (
    <Section title="Linked loops">
      {loop.links.length > 0 ? (
        <ul className="cpm-reg-links">
          {loop.links.map(l => (
            <li key={`${l.relType}-${l.toLoopId}`} className="cpm-reg-links__row">
              {relationWord(l.relType)} <Link className="cpm-link" to={hrefFor(l.toLoopId)}>{l.toLoopId}</Link>
            </li>
          ))}
        </ul>
      ) : (
        <p className="cpm-reg-empty">{standAlone ? 'Stand-alone' : 'None'}</p>
      )}
    </Section>
  );
};
