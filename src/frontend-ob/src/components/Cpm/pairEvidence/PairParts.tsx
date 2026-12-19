/**
 * CHG-335 / CHG-336 (loop types Phase 6B round 1): the small parts the evidence pages share for a loop in a cascade.
 * - QueryGuard: renders its children only where a query client is provided (some page tests mount a panel on its own; the
 *   app always has one), so a loop-type part never breaks a page that has no client.
 * - RoleCheckWords: "Not applicable for this role" (or the mask's words) beside a check's mark, the reason in the tooltip. The
 *   mark itself stays GateBadge / gateMark.
 * - RoleCheckFor: the same, reading the loop's role from the shared structure list itself (for panels that do not have it).
 * - CascadeShares: the cascade state shares of one window - a bar of one run per state and the words under it.
 */
import React, { useContext } from 'react';
import { QueryClientContext } from '@tanstack/react-query';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { roleCheckOf, roleContextOf, shareList, sharesText, type RoleCheck } from './pairWords';
import { pct } from '../looptypes/cascadeWords';
import '../looptypes/looptypes6b.css';
import './pairEvidence.css';

export const QueryGuard: React.FC<{ children: React.ReactNode }> = ({ children }) =>
  useContext(QueryClientContext) ? <>{children}</> : null;

export const RoleCheckWords: React.FC<{ check: RoleCheck | null | undefined }> = ({ check }) =>
  check ? <span className="lt6-na" title={check.help} data-role-check={check.code}>{check.word}</span> : null;

const RoleCheckInner: React.FC<{ loopId: string; gate: string; status: string | null | undefined; reason?: string | null; disqualifiers?: readonly string[] | null }> =
  ({ loopId, gate, status, reason, disqualifiers }) => {
    const ctx = roleContextOf(useLoopMembership(loopId));   // CHG-388: a Phase 5 member's role and kind too
    return <RoleCheckWords check={roleCheckOf(gate, status, { reason, disqualifiers, ...ctx })} />;
  };

/** Mounted only for a NOT_APPLICABLE check, so every other check reads nothing more. */
export const RoleCheckFor: React.FC<{ loopId: string | null | undefined; gate: string; status: string | null | undefined; reason?: string | null; disqualifiers?: readonly string[] | null }> =
  ({ loopId, status, ...rest }) => (loopId && (status ?? '').toUpperCase() === 'NOT_APPLICABLE'
    ? <QueryGuard><RoleCheckInner loopId={loopId} status={status} {...rest} /></QueryGuard> : null);

const SEG_TONE = { plain: 'muted', muted: 'muted', warn: 'warn' } as const;

/** The shares of one window; nothing when the window carries none. */
export const CascadeShares: React.FC<{ shares: Partial<Record<string, number>> | null | undefined; label?: string }> = ({ shares, label = 'Cascade state in this window' }) => {
  const items = shareList(shares);
  if (items.length === 0) return null;
  const total = items.reduce((s, i) => s + i.share, 0) || 1;
  const text = sharesText(items);
  const widths = items.map(i => (i.share / total) * 100);
  const lefts = widths.map((_, k) => widths.slice(0, k).reduce((s, w) => s + w, 0));
  return (
    <div className="pe-shares" data-testid="cascade-shares">
      <div className="lt6-band__track pe-shares__track" role="img" aria-label={`${label}: ${text}`}>
        {items.map((i, k) => (
          <span key={i.state} className={`lt6-band__seg lt6-band__seg--${SEG_TONE[i.tone]}`} style={{ left: `${lefts[k]}%`, width: `${widths[k]}%` }}
            title={`${i.word} ${pct(i.share)}`} />
        ))}
      </div>
      {/* CHG-376: shares of the whole window (unknown time included), so they read apart from the closed-of-known-time words */}
      <span className="pe-shares__words">Of the window: {text}</span>
    </div>
  );
};
