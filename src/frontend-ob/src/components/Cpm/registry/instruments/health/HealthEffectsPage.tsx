'use client';

/**
 * CHG-339 (loop types Phase 6B round 1, H2 design section 6 "Review"; owner decision 10: no side drawers):
 * /cpm/registry/instruments/health/effects, "What health would change", a sub-page of the Instruments tab ("‹ Instruments"
 * keeps the tab's filters in the address). The HEALTH_EFFECT records: per loop window, whether health changed the result
 * (Applied) or only would have (watch only), the effects in words, what changed, and the finding with and without device health.
 * The summary on top (windows, loops, each effect's count) is clickable: an effect narrows the list, the total shows all. Its own
 * filters ride in the address with an h prefix (unit, loop, applied, period, effect, page). Paged on the server (50 a page);
 * the server has no effect filter, so with one chosen the newest 1000 windows are read once and filtered here (said on screen
 * when more exist). A cplm-api without the list answers 404: one muted line.
 */
import React, { useEffect, useMemo, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import type { HealthEffectItem } from '../../../../../api/cpm/looptypes';
import { useHealthEffects, useHealthMode } from '../../../../../hooks/useLoopRelations';
import { DataTable, type Column } from '../../../../../ui/DataTable';
import { Pagination } from '../../../../../ui/forms/Pagination';
import { Toggletip } from '../../../../../ui/Toggletip';
import { changedWord, healthEffectWord } from '../../../looptypes/cascadeWords';
import { explorerHref, windowsHref } from '../../../cpaHref';
import { diagnosisLabel } from '../../../vocabulary';
import { usePlantLocations } from '../../../plantLocation';
import { LtPill, SubPage } from '../../looptypes/LtParts';
import { fmtWhen } from '../../looptypes/ltTime';
import { useListParams } from '../../looptypes/useListParams';
import { unitWord } from '../deviceWords';
import {
  EFFECT_DEFAULTS, EFFECT_SCAN, effectQuery, effectRows, healthModeHref, instrumentsHref, isMissing, MODE_HELP, modeWord, parsePeriod,
  periodFrom, PERIODS, periodWord, type Period,
} from './healthWords';
import '../../looptypes/looptypes.css';
import './health.css';

const TITLE = 'What health would change';

const columns: Array<Column<HealthEffectItem>> = [
  { key: 'loop', header: 'Loop', cell: i => <Link className="lt-link" to={explorerHref(i.loopId)}>{i.loopId}</Link> },
  {
    key: 'window', header: 'Window',
    cell: i => (
      <Link className="lt-link cpm-nowrap" to={windowsHref(i.loopId, { profile: i.windowKind, window: i.windowEnd })}
        title={`${fmtWhen(i.windowStart)} to ${fmtWhen(i.windowEnd)}. Open this window.`}>
        {fmtWhen(i.windowEnd)}
      </Link>
    ),
  },
  {
    key: 'applied', header: 'Result',
    cell: i => (i.applied
      ? <LtPill tone="info" title={MODE_HELP.ENFORCE}>Applied</LtPill>
      : <LtPill tone="muted" title={`${modeWord(i.healthMode ?? 'WATCH')}: ${MODE_HELP.WATCH.toLowerCase()}`}>Would apply</LtPill>),
  },
  { key: 'effects', header: 'Device health', cell: i => <span className="in-links">{i.effects.map(e => <span key={e} className="lt-line">{healthEffectWord(e)}</span>)}</span> },
  { key: 'changed', header: 'What changes', cell: i => (i.changed.length ? i.changed.map(changedWord).join(', ') : '—') },
  {
    key: 'finding', header: 'Finding',
    cell: i => (
      <span className="hl-finding">
        <span><span className="lt-muted">With health: </span>{diagnosisLabel(i.withDiagnosis)}</span>
        <span><span className="lt-muted">Without: </span>{diagnosisLabel(i.withoutDiagnosis)}</span>
      </span>
    ),
  },
];

/** The loop box: typed freely, sent a moment after typing stops. */
const LoopBox: React.FC<{ value: string; onCommit: (v: string) => void }> = ({ value, onCommit }) => {
  const [text, setText] = useState(value);
  useEffect(() => setText(value), [value]);
  useEffect(() => {
    if (text.trim() === value) return undefined;
    const t = window.setTimeout(() => onCommit(text.trim()), 400);
    return () => window.clearTimeout(t);
  }, [text, value, onCommit]);
  return <input className="cpm-input" type="search" aria-label="Loop" placeholder="Loop, e.g. FIC10405" value={text} onChange={e => setText(e.target.value)} />;
};

export const HealthEffectsPage: React.FC = () => {
  const [currentParams] = useSearchParams();
  const [p, update] = useListParams(EFFECT_DEFAULTS);
  const period: Period = parsePeriod(p.hperiod);
  const from = useMemo(() => periodFrom(period), [period]);
  const query = useMemo(() => effectQuery(p, from), [p, from]);
  const q = useHealthEffects(query);
  const mode = useHealthMode();
  const locations = usePlantLocations().data;
  const units = locations?.units;
  // CHG-379: the Overview's device-health KPI opens this list in its plant scope (hsite / harea): named, and one click clears it
  const scopeSlug = p.harea || p.hsite;
  const scopeName = scopeSlug
    ? [...(locations?.areas ?? []), ...(locations?.sites ?? [])].find(a => a.contextualPath.split('/').pop() === scopeSlug)?.name ?? scopeSlug
    : '';
  const back = instrumentsHref(currentParams);
  const set = (patch: Partial<typeof EFFECT_DEFAULTS>) => update({ ...patch, hpage: '1' });
  const commitLoop = React.useCallback((v: string) => update({ hloop: v, hpage: '1' }), [update]);

  const sum = q.data?.summary;
  const view = q.data ? effectRows(q.data.items, q.data.total, p) : null;
  const effectEntries = useMemo(() => Object.entries(sum?.byEffect ?? {}).sort((a, b) => b[1] - a[1]), [sum]);
  const unitOptions = mode.data?.units.map(u => u.unit) ?? (p.hunit ? [p.hunit] : []);
  const narrowed = !!(p.hunit || p.hloop || p.happlied || p.heffect || p.hsite || p.harea);

  if (q.isError && isMissing(q.error)) {
    return (
      <SubPage backHref={back} backLabel="Instruments" title={TITLE}>
        <p className="lt-note" role="status">This list is not available yet.</p>
      </SubPage>
    );
  }

  return (
    <SubPage backHref={back} backLabel="Instruments" title={TITLE}
      actions={<Link className="lt-link" to={healthModeHref(currentParams)}>Settings and history</Link>}>
      <section className="cpm-surface cpm-reg-section cpm-reg-section--wide" aria-label={TITLE}>
        <div className="cpm-compact cpm-reg-filters hl-filters" role="group" aria-label="Filters">
          <select className="cpm-select" aria-label="Plant unit" value={p.hunit} onChange={e => set({ hunit: e.target.value })}>
            <option value="">All units</option>
            {unitOptions.map(u => <option key={u} value={u}>{unitWord(u, units)}</option>)}
          </select>
          {scopeSlug && (
            <button type="button" className="cpm-pill" aria-pressed aria-label={`Plant scope ${scopeName}: show every area`}
              title="Show every area" onClick={() => set({ hsite: '', harea: '' })}>
              {`${scopeName} ✕`}
            </button>
          )}
          <LoopBox value={p.hloop} onCommit={commitLoop} />
          <select className="cpm-select" aria-label="Applied" value={p.happlied} onChange={e => set({ happlied: e.target.value })}>
            <option value="">Applied or would apply</option>
            <option value="yes">Applied</option>
            <option value="no">Would apply</option>
          </select>
          <select className="cpm-select" aria-label="Period" value={period} onChange={e => set({ hperiod: e.target.value })}>
            {PERIODS.map(([v]) => <option key={v} value={v}>{periodWord(v)}</option>)}
          </select>
          <Toggletip variant="how-to" label={TITLE}>
            <p>Each row is one loop window where device health changes the result, or would change it while health is watch only.</p>
            <p>Rows are kept for 90 days.</p>
          </Toggletip>
        </div>

        {sum && (
          <div className="lt-counts hl-summary" role="group" aria-label="Summary">
            <button type="button" className="cpm-pill" aria-pressed={!p.heffect} onClick={() => set({ heffect: '' })}
              title="Show every window">
              {`${sum.windows} window${sum.windows === 1 ? '' : 's'} · ${sum.loops} loop${sum.loops === 1 ? '' : 's'}`}
            </button>
            {effectEntries.map(([e, n]) => (
              <button key={e} type="button" className="cpm-pill" aria-pressed={p.heffect === e}
                onClick={() => set({ heffect: p.heffect === e ? '' : e })}>
                {`${healthEffectWord(e)} ${n}`}
              </button>
            ))}
          </div>
        )}
        {p.heffect && q.data && q.data.total > EFFECT_SCAN && (
          <p className="lt-note">{`Showing the newest ${EFFECT_SCAN} windows. Narrow the period, unit or loop to see older ones.`}</p>
        )}

        <div className="cpm-reg-list">
          <DataTable caption="Windows" columns={columns} rows={view?.rows ?? []}
            rowKey={i => `${i.loopId}|${i.windowKind}|${i.windowEnd}`}
            loading={q.isLoading} error={q.isError ? q.error : undefined} onRetry={() => void q.refetch()}
            emptyTitle="Nothing would change" emptyReason={`Device health changes no result in this period (${periodWord(period).toLowerCase()}).`}
            filtered={narrowed} filteredTitle="No window matches these filters"
            onResetFilters={() => update({ hunit: '', hloop: '', happlied: '', heffect: '', hsite: '', harea: '', hpage: '1' })} />
        </div>
        {view && view.pageCount > 1 && (
          <div className="cpm-events-pager">
            <Pagination page={view.page} pageCount={view.pageCount} onChange={n => update({ hpage: String(n) })} label="Window pages" />
          </div>
        )}
      </section>
    </SubPage>
  );
};

export default HealthEffectsPage;
