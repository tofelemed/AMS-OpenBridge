/**
 * CHG-377 (loop types Phase 6B round 2a, Performance): the small parts the Performance list gains for structured loops.
 * - LoopTypeSub: one muted line under the loop's name, "Cascade slave · Normal mode Cascade" (the detail in the tooltip);
 *   nothing for a single loop without a declared normal mode.
 * - CountedResult: the Result of a loop whose problem is counted on its partner - "Counted on" + the partner (a link to its
 *   Loop Explorer; plain text inside a button cell), the loop's own finding in the tooltip. Never "Excluded", never a finding.
 * - RoleSelect: the role filter, beside Any result / Any condition, with a count per role (the same rows the list shows).
 * The words and rules are in perfLoopTypes (pure, tested). App pill and sub-line classes only; no new colour.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import { TonePill } from '../shared';
import { explorerHref } from '../cpaHref';
import { ROLE_FILTERS, countedTitle, loopTypeLine, type PerfLoopType, type RoleFilter } from './perfLoopTypes';

export const LoopTypeSub: React.FC<{ t: PerfLoopType | undefined }> = ({ t }) => {
  const line = loopTypeLine(t);
  return line ? <span className="cpm-event-row__sub" title={line.title} data-testid="loop-type-line">{line.text}</span> : null;
};

export const CountedResult: React.FC<{ t: PerfLoopType; windowKind: string; asText?: boolean }> = ({ t, windowKind, asText }) => {
  const known = !!t.countedOn && t.countedOn !== 'the partner loop';
  if (asText) return <span title={countedTitle(t)}>Counted on {t.countedOn}</span>;
  return (
    <span className="cpm-perf-counted" title={countedTitle(t)} data-testid="counted-on-partner">
      <TonePill tone="muted">Counted on</TonePill>{' '}
      {known
        ? <Link className="cpm-link cpm-mono" to={explorerHref(t.countedOn!, { tab: 'Summary', kind: windowKind })}
            title={`Open ${t.countedOn} in the Loop Explorer`}>{t.countedOn}</Link>
        : <span>{t.countedOn}</span>}
    </span>
  );
};

export const RoleSelect: React.FC<{
  value: RoleFilter;
  counts: Record<Exclude<RoleFilter, ''>, number>;
  onChange: (v: RoleFilter) => void;
}> = ({ value, counts, onChange }) => (
  <select className="cpm-select" aria-label="Loop role" value={value} onChange={e => onChange(e.target.value as RoleFilter)}>
    <option value="">Any role</option>
    {/* CHG-386: a Phase 5 role is listed only when a loop in the list has it (or the address asks for it) */}
    {ROLE_FILTERS.filter(f => !f.phase5 || counts[f.value] > 0 || value === f.value)
      .map(f => <option key={f.value} value={f.value}>{`${f.label} ${counts[f.value]}`}</option>)}
  </select>
);
