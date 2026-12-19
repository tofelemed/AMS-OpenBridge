/**
 * CHG-316 (loop types Phase 6A, owner-approved samples docs/theme/redesign/samples/loop-types-*.html): the small parts the
 * structure and instrument screens share.
 * - LtPill: the app's pill (cpm-pill) with an info tone for "New" and "Suggested", besides warn and muted.
 * - Ne107State: the NE107 code chip with its word (code + word, never the chip alone), OK a plain check (owner Q9: not green),
 *   "Not checked" for a device that never reported, and the "No comm" mark beside the last real state.
 * - SubPage (CHG-329, owner change of 18 Dec to decision 10: no side drawers): a structure's or a device's own page under the
 *   Loop Registry, built like a loop's page: "‹ Structures" / "‹ Instruments" back to the list at its address, the eyebrow,
 *   the title and its line, the pills, the actions at the head's end, then the cards (detail/Section).
 * - CHG-439 (loop types R02, workstream C H10): the state chip's tooltip is the device's exact diagnostic ("code (category):
 *   text") while the state is not OK.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import { ObiConnectionOff } from '@oicl/openbridge-webcomponents-react/icons/icon-connection-off';
import type { InstrumentHealth } from '../../../../api/cpm/instruments';
import { NE107_WORD } from '../instruments/deviceWords';
import { diagnosticText } from '../instruments/freshness';
import { fmtWhen } from './ltTime';
import './looptypes.css';

export type LtTone = 'warn' | 'muted' | 'info' | 'plain';

export const LtPill: React.FC<{ tone?: LtTone; glyph?: string; title?: string; children: React.ReactNode }> = ({ tone = 'plain', glyph, title, children }) => (
  <span className={tone === 'plain' ? 'cpm-pill' : `cpm-pill cpm-pill--${tone}`} title={title}>
    {glyph && <span className="cpm-pill__glyph" aria-hidden>{glyph}</span>}
    {children}
  </span>
);

/** One NE107 state: "F Failure", "✓ OK", or "○ Not checked". */
export const Ne107Chip: React.FC<{ state: string | null | undefined; title?: string | null }> = ({ state, title }) => {
  if (!state) return <LtPill tone="muted" glyph="○">Not checked</LtPill>;
  if (state === 'OK') return <span className="lt-ne"><span className="lt-chip lt-chip--ok" aria-hidden>✓</span>OK</span>;
  const word = NE107_WORD[state as keyof typeof NE107_WORD] ?? state;
  // CHG-439: the exact diagnostic in the tooltip
  return <span className="lt-ne" title={title ?? undefined}><span className={`lt-chip lt-chip--${state.toLowerCase()}`} aria-hidden>{state}</span>{word}</span>;
};

/** "No comm": no message since a time; the last real state stays beside it. */
export const NoCommMark: React.FC<{ since?: string | null }> = ({ since }) => (
  <span className="lt-nocomm" title={`No message from the device since ${fmtWhen(since)}. Its last real state is kept.`}>
    <span className="lt-icon" aria-hidden><ObiConnectionOff /></span>No comm
  </span>
);

/** A device's state as the list shows it: the chip, the No comm mark, and "from file" until the first live message. */
export const DeviceState: React.FC<{ health: InstrumentHealth | null | undefined; showSource?: boolean }> = ({ health, showSource = true }) => (
  <span className="lt-state">
    <Ne107Chip state={health?.state ?? null} title={diagnosticText(health)} />
    {health?.noComm && <NoCommMark since={health.noCommSince} />}
    {showSource && health?.state && health.stateSource === 'IMPORT' && (
      <span className="lt-from" title="Taken from the device list file. No live message yet.">from file</span>
    )}
  </span>
);

export const SubPage: React.FC<{
  backHref: string;
  backLabel: string;
  title: string;
  lead?: string;
  pills?: React.ReactNode;
  actions?: React.ReactNode;
  children: React.ReactNode;
}> = ({ backHref, backLabel, title, lead, pills, actions, children }) => (
  <div className="cpm-screen cpm-registry cpm-reg-detail-page">
    <div className="cpm-reg-detail-head">
      <Link className="cpm-reg-back" to={backHref}><span aria-hidden>{'‹ '}</span>{backLabel}</Link>
      <header className="cpm-workspace-header">
        <div className="cpm-reg-detail-head__id">
          <span className="cpm-eyebrow">Set up · Loop Registry</span>
          <h1 className="cpm-title">{title}</h1>
          {lead && <p className="cpm-reg-detail-head__lead">{lead}</p>}
          {pills && <div className="cpm-reg-detail-head__pills">{pills}</div>}
        </div>
        {actions && <div className="cpm-workspace-header__actions cpm-reg-detail-head__actions">{actions}</div>}
      </header>
    </div>
    <div className="cpm-reg-detail">{children}</div>
  </div>
);

/** A label / value row (the registry page's rows). */
export const Kv: React.FC<{ label: string; children: React.ReactNode }> = ({ label, children }) => (
  <div className="cpm-reg-kv"><span className="cpm-reg-kv__label">{label}</span><span className="cpm-reg-kv__value">{children}</span></div>
);
