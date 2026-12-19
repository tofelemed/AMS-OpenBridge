/**
 * CHG-331 (loop types Phase 6B round 1): the small parts every loop page shares for structured loops.
 * - RoleBadge: "Cascade · master" ("! To confirm" while a second person still has to confirm it).
 * - PartnerLink: the other loop, opening the SAME page for it (the page's own loop switch, so its filters stay).
 * - CascadeStateChip: the cascade state in words, the detail in the tooltip; closed is neutral, other states amber (CHG-376:
 *   a window's closed time through the one rule in cascadeClosure).
 * - DeviceChip: a signal's device - its tag (to the device's page) and its NE107 state (code + word, "No comm", "Not checked").
 * - NotApplicableForRole: the words a check shows when it does not apply to the loop's role.
 * Pills are the app's cpm-pill; NE107 chips are Phase 6A's (registry/looptypes/LtParts); no new colour.
 * CHG-432 (loop types R02 screens): DeviceChip's tooltip carries the device's exact PRM text (code and message) and, where a
 * window's result names them, every active condition worst first and the window's diagnostics. Nothing new is drawn.
 */
import React from 'react';
import { Link, useLocation } from 'react-router-dom';
import type { InstrumentHealth } from '../../../api/cpm/instruments';
import type { SignalDevice } from '../../../hooks/useLoopRelations';
import { DeviceState, LtPill } from '../registry/looptypes/LtParts';
import { kindWord, roleInLine } from '../registry/structures/structureWords';
import { NOT_APPLICABLE_FOR_ROLE, cascadeStateHelp, cascadeStateTone, cascadeStateWord, notApplicableHelp } from './cascadeWords';
import { cascadeClosure, type ClosureInput } from './cascadeClosure';
import { conditionsText } from './r02Words';
import './looptypes6b.css';

export const RoleBadge: React.FC<{ kind: string; role: string; waiting?: boolean }> = ({ kind, role, waiting }) => (
  <span className="lt6-role">
    <LtPill title={`This loop is the ${roleInLine(kind, role)} of a ${kindWord(kind).toLowerCase()}.`}>
      {kindWord(kind)} · {roleInLine(kind, role)}
    </LtPill>
    {waiting && <LtPill tone="warn" glyph="!" title="Waiting for a second person to confirm it. Until then the loop is judged on its own.">To confirm</LtPill>}
  </span>
);

/** The current address with the loop id swapped for the partner's (path or query), so a new tab opens the same view. */
export function partnerHref(path: string, search: string, loopId: string, partnerId: string): string {
  const esc = loopId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(`(^|[/=])${esc}(?=$|[/&?#])`, 'gi');
  const swap = (s: string) => s.replace(re, (_m, pre: string) => `${pre}${partnerId}`);
  const encoded = encodeURIComponent(loopId);
  const swapEnc = (s: string) => (encoded === loopId ? s : s.split(encoded).join(encodeURIComponent(partnerId)));
  return `${swap(path)}${swapEnc(swap(search))}`;
}

/** The partner loop; a plain click switches this page to it through `onOpen` (the page's own loop switch). */
export const PartnerLink: React.FC<{ loopId: string; partnerId: string; onOpen: (id: string) => void; prefix?: string; suffix?: string }> = ({
  loopId, partnerId, onOpen, prefix = 'with', suffix,
}) => {
  const loc = useLocation();
  return (
    <span className="lt6-partner">
      {prefix && <>{prefix}{' '}</>}
      <Link
        className="lt-link" to={partnerHref(loc.pathname, loc.search, loopId, partnerId)} title={`Open ${partnerId} on this page`}
        onClick={e => {
          if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
          e.preventDefault();
          onOpen(partnerId);
        }}
      >
        {partnerId}
      </Link>
      {suffix}
    </span>
  );
};

/**
 * The cascade state in words, the detail in the tooltip. CHG-376: a window's cascade (shares / closed share) reads through the
 * ONE closed-time rule (cascadeClosure), so the header, the KPI and the cause never disagree; a single instant's state (a
 * System Response event's start) keeps its state word.
 */
export const CascadeStateChip: React.FC<{ state?: string | null; closure?: ClosureInput | null; when?: string | null }> = ({ state, closure, when }) => {
  const c = closure ? cascadeClosure(closure) : null;
  const tone = c ? c.tone : cascadeStateTone(state);
  const title = [
    c ? c.help : cascadeStateHelp(state),
    when ? `From the newest result (${when}).` : null,
  ].filter(Boolean).join(' ');
  return (
    <LtPill tone={tone === 'plain' ? undefined : tone} glyph={tone === 'warn' ? '!' : undefined} title={title}>
      {c ? c.word : cascadeStateWord(state)}
    </LtPill>
  );
};

/** CHG-432: the chip's tooltip - the PRM text as the device sent it, then the window's conditions (worst first) and diagnostics. */
export function deviceTip(health: InstrumentHealth | null | undefined, conditions?: readonly string[] | null, diagnostics?: readonly string[] | null): string | undefined {
  const prm = [health?.faultCode, health?.faultDescription].filter(Boolean).join(': ');
  const conds = conditionsText(conditions);
  const parts = [
    prm ? `${prm}.` : null,
    conds ? `Active: ${conds}.` : null,
    ...(diagnostics ?? []).filter(d => d && d !== prm).map(d => `${d}.`),
  ].filter(Boolean);
  return parts.length ? parts.join(' ') : undefined;
}

export const DeviceChip: React.FC<{
  tag: string; health: InstrumentHealth | null | undefined; label?: string;
  /** CHG-432: the window's active conditions on this signal (worst first) and its diagnostics, for the tooltip. */
  conditions?: readonly string[] | null; diagnostics?: readonly string[] | null;
}> = ({ tag, health, label, conditions, diagnostics }) => (
  <span className="lt6-device" title={deviceTip(health, conditions, diagnostics)}>
    {label && <span className="lt6-device__label">{label}</span>}
    <Link className="lt-link lt-mono" to={`/cpm/registry/instruments/${encodeURIComponent(tag)}`} title={`Open device ${tag}`}>{tag}</Link>
    <DeviceState health={health} showSource={false} />
  </span>
);

/** The devices of one signal (usually one), or "No device" in muted words. */
export const SignalDevices: React.FC<{ devices: SignalDevice[] | undefined }> = ({ devices }) => {
  if (!devices?.length) return <span className="lt-muted" title="No device is linked to this signal in the Loop Registry.">No device</span>;
  return (
    <span className="lt6-devices">
      {devices.map(d => <DeviceChip key={d.link.linkId} tag={d.device?.tagName ?? d.link.tagKey} health={d.health} />)}
    </span>
  );
};

/** A check that does not apply to the loop's role: the words, the reason in the tooltip. */
export const NotApplicableForRole: React.FC<{ role: string | null | undefined }> = ({ role }) => (
  <span className="lt6-na" title={notApplicableHelp(role)}>{NOT_APPLICABLE_FOR_ROLE}</span>
);
