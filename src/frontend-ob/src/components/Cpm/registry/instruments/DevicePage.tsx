'use client';

/**
 * CHG-327 / CHG-329 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, fillDev;
 * owner change of 18 Dec to decision 10: no side drawers): one device's own page, /cpm/registry/instruments/:tag, a sub-page of
 * Loop Registry built like a loop's page; "‹ Instruments" returns to the list at its address. State (now, since, and the last fault with its cause and what to do while
 * the state is not OK), Linked to (every link, ended ones kept; an administrator may end an open link, owner Q5), State history
 * (each message, "No comm" keeps the last state), Device (plant unit, lifecycle, Instrumental's id, the last device-list change).
 * Each part loads and fails on its own; a missing field never breaks the page. End link opens the centred End link dialog.
 * CHG-439 (loop types R02, workstream C H8): State gains Last report (when and how long ago) and Reports ("Changes only" with its
 * ?), each only when cplm-api sends it.
 */
import React, { useState } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObiLinkRemove } from '@oicl/openbridge-webcomponents-react/icons/icon-link-remove';
import type { InstrumentLink } from '../../../../api/cpm/instruments';
import { useCachedInstrument, useInstrument } from '../../../../hooks/useLoopTypes';
import { useAuthStore } from '../../../../store/authStore';
import { Toggletip } from '../../../../ui/Toggletip';
import { queryErrorCopy } from '../../queryErrorCopy';
import { EmptyState } from '../../shared';
import { usePlantLocations } from '../../plantLocation';
import { listPageHref, loopPageHref } from '../registryUrl';
import { Section } from '../detail/Section';
import { isElevated } from '../structures/structureWords';
import { DeviceState, Kv, LtPill, Ne107Chip, NoCommMark, SubPage } from '../looptypes/LtParts';
import { fmtDay, fmtWhen } from '../looptypes/ltTime';
import { deviceLine, historyText, isDecommissioned, LINK_KIND_WORD, unitWord } from './deviceWords';
import { EndLinkDialog } from './EndLinkDialog';
import { CHANGES_ONLY_HELP, freshnessWord, lastReportAt, reportAge } from './freshness';
import './instruments.css';

const Wait: React.FC<{ q: { isLoading: boolean; isError: boolean; error: unknown; refetch: () => unknown } }> = ({ q }) => {
  if (q.isLoading) return <p className="in-wait">Loading…</p>;
  if (q.isError) {
    return (
      <p className="in-wait">
        {queryErrorCopy(q.error)} <button type="button" className="lt-link" onClick={() => void q.refetch()}>Retry</button>
      </p>
    );
  }
  return null;
};

const lifecycleWord = (s: string | null | undefined): string => {
  if (isDecommissioned(s)) return 'Decommissioned';
  const t = (s ?? '').trim();
  if (!t || t.toUpperCase() === 'OPERATIONAL') return 'Operational';
  return t.charAt(0).toUpperCase() + t.slice(1).toLowerCase();
};

const LinksPart: React.FC<{ links: InstrumentLink[]; admin: boolean; tag: string }> = ({ links, admin, tag }) => {
  const [params] = useSearchParams();
  const [ending, setEnding] = useState<InstrumentLink | null>(null);
  if (links.length === 0) return <p className="lt-note">Not linked to a loop.</p>;
  const sorted = [...links].sort((a, b) => Number(!!a.validTo) - Number(!!b.validTo) || b.validFrom.localeCompare(a.validFrom));
  return (
    <>
      <table className="lt-mini">
        <thead><tr><th>Loop</th><th>Signal</th><th>As</th><th>From</th><th>To</th>{admin && <th><span className="ui-sr">End</span></th>}</tr></thead>
        <tbody>
          {sorted.map(l => (
            <tr key={l.linkId} className={l.validTo ? 'lt-ended' : undefined}>
              <td><Link className="lt-link" to={loopPageHref(l.loopId, params)}>{l.loopId}</Link></td>
              <td data-label="Signal">{l.signalRole}</td>
              <td data-label="As">{LINK_KIND_WORD[l.linkKind] ?? l.linkKind}</td>
              <td data-label="From" className="cpm-nowrap">{fmtDay(l.validFrom)}</td>
              <td data-label="To" className="cpm-nowrap">{l.validTo ? fmtDay(l.validTo) : '—'}</td>
              {admin && (
                <td className="lt-mini__act">
                  {!l.validTo && (
                    <ObcButton variant="normal" showLeadingIcon onClick={() => setEnding(l)}>
                      <ObiLinkRemove slot="leading-icon" />
                      End link
                    </ObcButton>
                  )}
                </td>
              )}
            </tr>
          ))}
        </tbody>
      </table>
      {ending && <EndLinkDialog link={ending} tag={tag} onClose={() => setEnding(null)} />}
    </>
  );
};

export const DevicePage: React.FC = () => {
  const { tag = '' } = useParams();
  const [params] = useSearchParams();
  const { one, health, history } = useInstrument(tag);
  const units = usePlantLocations().data?.units;
  const admin = isElevated(useAuthStore(s => s.user));
  const listHref = listPageHref(params);
  const cached = useCachedInstrument(tag);
  const shown = one.data?.device ?? cached ?? null;
  const d = shown?.device;
  const h = shown?.health ?? null;
  const notOk = !!h?.state && h.state !== 'OK';
  const last = history.data?.[0];

  if (!d) {
    return (
      <SubPage backHref={listHref} backLabel="Instruments" title={tag}>
        {one.isError ? <Wait q={one} /> : <EmptyState level={2} title="Loading device…" />}
      </SubPage>
    );
  }

  return (
    <SubPage backHref={listHref} backLabel="Instruments" title={d.tagName} lead={deviceLine(d)}
      pills={isDecommissioned(d.lifecycleStatus) ? <LtPill tone="muted" glyph="⊘">Decommissioned</LtPill> : undefined}>
      <Section title="State">
        <Kv label="Now"><DeviceState health={h} /></Kv>
        <Kv label="Since">{h?.stateSince ? fmtDay(h.stateSince) : 'Never reported'}</Kv>
        {lastReportAt(h) && <Kv label="Last report">{[fmtWhen(lastReportAt(h)), reportAge(h)].filter(Boolean).join(' · ')}</Kv>}
        {freshnessWord(h) && (
          <Kv label="Reports">
            <span className="lt-fieldlabel">
              {freshnessWord(h)}
              <Toggletip variant="how-to" label={freshnessWord(h)!}><p>{CHANGES_ONLY_HELP}</p></Toggletip>
            </span>
          </Kv>
        )}
        {notOk && h?.faultDescription && <Kv label="Last fault">{h.faultDescription}</Kv>}
        {notOk && h?.faultCause && <Kv label="Cause">{h.faultCause}</Kv>}
        {notOk && h?.faultRemedy && <Kv label="What to do">{h.faultRemedy}</Kv>}
      </Section>

      <Section title="Device">
        <Kv label="Plant unit">{unitWord(d.unitId, units)}</Kv>
        <Kv label="Lifecycle">{lifecycleWord(d.lifecycleStatus)}</Kv>
        <Kv label="Instrumental id">{d.deviceId ? <span className="lt-mono">{d.deviceId}</span> : '—'}</Kv>
        {last && <Kv label="Last change">{`${fmtDay(last.at)}: ${historyText(last)}`}</Kv>}
        {history.isError && <Wait q={history} />}
      </Section>

      <Section title="Linked to" wide help={(
        <Toggletip variant="how-to" label="Linked to"><p>Set in the loop’s Signals. Ending a link keeps its history.</p></Toggletip>
      )}>
        {one.data ? <LinksPart links={one.data.links ?? []} admin={admin} tag={d.tagName} /> : <Wait q={one} />}
      </Section>

      <Section title="State history" wide>
        {health.data
          ? (health.data.length === 0
            ? <p className="lt-note">No state received yet.</p>
            : health.data.map(r => (
              <div key={r.observationId} className="lt-hist">
                <span>{fmtWhen(r.observedAt ?? r.receivedAt)}</span>
                <span>
                  {r.commLoss
                    ? <><NoCommMark since={r.observedAt ?? r.receivedAt} /> last state kept</>
                    : <Ne107Chip state={r.state ?? null} />}
                  {r.faultDescription && <span className="lt-sub">{r.faultDescription}</span>}
                </span>
              </div>
            )))
          : <Wait q={health} />}
      </Section>
    </SubPage>
  );
};

export default DevicePage;
