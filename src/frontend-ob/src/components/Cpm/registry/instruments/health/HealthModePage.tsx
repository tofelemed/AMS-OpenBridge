'use client';

/**
 * CHG-339 (loop types Phase 6B round 1, H2 design section 6; owner decision 10: no side drawers): /cpm/registry/instruments/health,
 * a sub-page of the Instruments tab ("‹ Instruments" returns to the tab at its address). How device health is used: the whole
 * site (mode, how long watched, linked loops, the last change), each plant unit (its own setting or "Follows the site", the
 * mode in use, how long watched, linked loops, what health would change there) and the history of changes. Change opens the
 * centred HealthModeDialog; only an Admin or SuperAdmin may change (the structures rule, isElevated): others see the buttons
 * disabled with the reason. A cplm-api without the switch answers 404: one muted line.
 */
import React, { useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { HealthModeOverview, HealthModeResult } from '../../../../../api/cpm/looptypes';
import { useHealthMode, useHealthModeHistory } from '../../../../../hooks/useLoopRelations';
import { useAuthStore } from '../../../../../store/authStore';
import { Toggletip } from '../../../../../ui/Toggletip';
import { ReasonedButton } from '../../../ReasonedButton';
import { queryErrorCopy } from '../../../queryErrorCopy';
import { EmptyState } from '../../../shared';
import { usePlantLocations } from '../../../plantLocation';
import { Section } from '../../detail/Section';
import { isElevated } from '../../structures/structureWords';
import { Kv, LtPill, SubPage } from '../../looptypes/LtParts';
import { fmtWhen } from '../../looptypes/ltTime';
import { unitWord } from '../deviceWords';
import { HealthModeDialog } from './HealthModeDialog';
import {
  FOLLOW_SITE, healthEffectsHref, historyModeWord, instrumentsHref, isMissing, MODE_HELP, modeWord, ONLY_ADMINS, watchedWord,
} from './healthWords';
import '../../looptypes/looptypes.css';
import './health.css';

const TITLE = 'Device health in results';

const ModeWord: React.FC<{ mode: string }> = ({ mode }) => (
  mode === 'ENFORCE' ? <LtPill tone="info" title={MODE_HELP.ENFORCE}>{modeWord(mode)}</LtPill> : <span title={MODE_HELP.WATCH}>{modeWord(mode)}</span>
);

const History: React.FC<{ unitName: (u: string) => string }> = ({ unitName }) => {
  const q = useHealthModeHistory();
  if (q.isLoading) return <p className="in-wait">Loading…</p>;
  if (q.isError) {
    return (
      <p className="in-wait">
        {isMissing(q.error) ? 'Not available yet.' : queryErrorCopy(q.error)}
        {!isMissing(q.error) && <> <button type="button" className="lt-link" onClick={() => void q.refetch()}>Retry</button></>}
      </p>
    );
  }
  const rows = q.data ?? [];
  if (rows.length === 0) return <p className="lt-note">No change yet. Device health has been watch only from the start.</p>;
  return (
    <table className="lt-mini">
      <thead><tr><th>When</th><th>Where</th><th>Change</th><th>By</th><th>Note</th></tr></thead>
      <tbody>
        {rows.map(h => {
          const unit = h.scope === 'UNIT';
          return (
            <tr key={h.id}>
              <td data-label="When" className="cpm-nowrap">{fmtWhen(h.changedAt)}</td>
              <td data-label="Where">{unit && h.unit ? unitName(h.unit) : 'Whole site'}</td>
              <td data-label="Change">
                {`${historyModeWord(h.modeFrom, unit)} → ${historyModeWord(h.modeTo, unit)}`}
                {h.acknowledgedShortWatch && <span className="lt-sub">Shorter watch confirmed</span>}
              </td>
              <td data-label="By">{h.changedBy}</td>
              <td data-label="Note">{h.note || '—'}</td>
            </tr>
          );
        })}
      </tbody>
    </table>
  );
};

const Units: React.FC<{
  data: HealthModeOverview; admin: boolean; unitName: (u: string) => string; onChange: (unit: string) => void; params: URLSearchParams;
}> = ({ data, admin, unitName, onChange, params }) => {
  if (data.units.length === 0) return <p className="lt-note">No plant unit has a loop yet.</p>;
  return (
    <table className="lt-mini">
      <thead>
        <tr><th>Unit</th><th>Setting</th><th>In use</th><th>Watched for</th><th>Linked loops</th><th>Would change</th><th><span className="ui-sr">Change</span></th></tr>
      </thead>
      <tbody>
        {data.units.map(u => (
          <tr key={u.unit}>
            <td>{unitName(u.unit)}</td>
            <td data-label="Setting">{u.override ? modeWord(u.override) : <span className="lt-muted">{FOLLOW_SITE}</span>}</td>
            <td data-label="In use"><ModeWord mode={u.effective} /></td>
            <td data-label="Watched for" className="cpm-nowrap">{watchedWord(u.watchDays)}</td>
            <td data-label="Linked loops">{u.linkedLoops}</td>
            <td data-label="Would change">
              <Link className="lt-link" to={healthEffectsHref(params, { hunit: u.unit })} title="What device health would change in this unit">Show</Link>
            </td>
            <td className="lt-mini__act">
              <ObcButton variant="normal" disabled={!admin} title={admin ? undefined : ONLY_ADMINS} onClick={() => onChange(u.unit)}>Change</ObcButton>
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
};

export const HealthModePage: React.FC = () => {
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const mode = useHealthMode();
  const units = usePlantLocations().data?.units;
  const admin = isElevated(useAuthStore(s => s.user));
  const [editing, setEditing] = useState<string | null>(null);
  const [receipt, setReceipt] = useState<string | null>(null);
  const back = instrumentsHref(params);
  const unitName = (u: string) => unitWord(u, units);

  if (!mode.data) {
    return (
      <SubPage backHref={back} backLabel="Instruments" title={TITLE}>
        {mode.isError
          ? (
            <p className="lt-note" role="status">
              {isMissing(mode.error) ? 'Device health use is not available yet.' : queryErrorCopy(mode.error)}
              {!isMissing(mode.error) && <> <button type="button" className="lt-link" onClick={() => void mode.refetch()}>Retry</button></>}
            </p>
          )
          : <EmptyState level={2} title="Loading…" />}
      </SubPage>
    );
  }

  const { site } = mode.data;
  const done = (r: HealthModeResult, where: string) => setReceipt(r.changed
    ? `Saved. ${where}: ${modeWord(r.effective).toLowerCase()}${r.republished ? ` (${r.republished} loop${r.republished === 1 ? '' : 's'} updated)` : ''}.`
    : `Nothing changed. ${where} already had this setting.`);

  return (
    <SubPage backHref={back} backLabel="Instruments" title={TITLE}
      actions={<ObcButton className="ui-link" variant="normal" onClick={() => navigate(healthEffectsHref(params))}>What health would change</ObcButton>}>
      {receipt && <p className="hl-receipt cpm-reg-section--wide" role="status">{receipt}</p>}
      <Section title="Whole site" help={(
        <Toggletip variant="how-to" label="Device health in results">
          <p>{`${modeWord('WATCH')}: ${MODE_HELP.WATCH.charAt(0).toLowerCase()}${MODE_HELP.WATCH.slice(1)}`}</p>
          <p>{`${modeWord('ENFORCE')}: ${MODE_HELP.ENFORCE.charAt(0).toLowerCase()}${MODE_HELP.ENFORCE.slice(1)}`}</p>
          <p>Watch for 14 days before using device health in results. A unit can have its own setting.</p>
        </Toggletip>
      )}>
        <div className="hl-site">
          <div className="hl-site__facts">
            <Kv label="Now"><ModeWord mode={site.mode} /></Kv>
            <Kv label="Watched for">{watchedWord(site.watchDays)}</Kv>
            <Kv label="Linked loops">{site.linkedLoops}</Kv>
            {site.changedAt && <Kv label="Last change">{`${fmtWhen(site.changedAt)}${site.changedBy ? ` by ${site.changedBy}` : ''}`}</Kv>}
            {site.note && <Kv label="Note">{site.note}</Kv>}
          </div>
          <ReasonedButton variant="raised" disabled={!admin} reason={admin ? null : ONLY_ADMINS} onClick={() => setEditing('')}>Change</ReasonedButton>
        </div>
      </Section>
      <Section title="History">
        <History unitName={unitName} />
      </Section>
      <Section title="Plant units" wide>
        <Units data={mode.data} admin={admin} unitName={unitName} onChange={u => setEditing(u)} params={params} />
      </Section>
      {editing !== null && (
        <HealthModeDialog overview={mode.data} initial={editing} unitName={unitName}
          onClose={() => setEditing(null)} onDone={done} />
      )}
    </SubPage>
  );
};

export default HealthModePage;
