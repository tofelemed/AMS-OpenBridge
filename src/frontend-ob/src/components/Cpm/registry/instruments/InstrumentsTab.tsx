/**
 * CHG-325 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, tiles and
 * render): the Instruments tab of Loop Registry. Three to-do counts you can click (owner Q8: no state tiles; the state counts
 * are in the list's State dropdown): Loops without a device, No live message (filters the list), Tags not in the list. Pressing
 * a pressed card returns to the list. The view is kept in the address (?view=nodev|unknown|never) beside the page's other
 * parameters; area and unit come from the plant selector at the top (owner Q7).
 * CHG-450 (UI cleanup, owner review 21 Dec): the counts are the Overview's KPI cards (same card, same grid, no description, no
 * "!": the warning edge says it); the device-health line under them went. Its two pages open from "Health settings" and
 * "Health effects" at the end of the list's filter row, beside "Import" (administrators only, owner Q5: an Engineer sees it
 * disabled with the reason). The tab owns the import dialog.
 * CHG-453 (owner, 21 Dec, second look): those three buttons sit at the top right, in the card row's free columns, not in the
 * filter row (where they wrapped onto a second line).
 */
import React, { useMemo, useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { useCoverage } from '../../../../hooks/useLoopTypes';
import { useAuthStore } from '../../../../store/authStore';
import ReasonedButton from '../../ReasonedButton';
import { useCpmScope } from '../../plantScope';
import { isElevated } from '../structures/structureWords';
import { gapInScope, inScope, parseView, type InstrumentView } from './deviceWords';
import { DeviceList } from './DeviceList';
import { LoopsWithoutDeviceView, UnknownTagsView } from './CoverageViews';
import { DeviceImportDialog } from './DeviceImportDialog';
import { healthEffectsHref, healthModeHref } from './health/healthWords';
import '../looptypes/looptypes.css';
import './instruments.css';

/** One to-do count as the Overview's KPI card, pressed while its view is shown. */
const Card: React.FC<{
  pressed: boolean; label: string; value: number | null; warn?: boolean; tip: string; onClick: () => void;
}> = ({ pressed, label, value, warn, tip, onClick }) => (
  <button type="button" aria-pressed={pressed} title={tip} onClick={onClick}
    className={`cpm-kpicard cpm-kpicard--headed cpm-kpicard--link cpm-kpicard--${warn && value ? 'warn' : 'muted'}`}>
    <span className="cpm-kpicard__head"><span className="cpm-kpicard__label">{label}</span></span>
    <span className="cpm-kpicard__figure"><span className="cpm-kpicard__value">{value ?? '—'}</span></span>
  </button>
);

export const InstrumentsTab: React.FC = () => {
  const [params, setParams] = useSearchParams();
  const navigate = useNavigate();
  const view = parseView(params.get('view'));
  const scope = useCpmScope();
  const coverage = useCoverage();
  const canImport = useAuthStore(s => s.hasPermission('cpm.manage') && isElevated(s.user));
  const [importOpen, setImportOpen] = useState(false);

  const go = (next: InstrumentView) => setParams(p => {
    const to = next === view ? 'list' : next;
    if (to === 'list') p.delete('view'); else p.set('view', to);
    return p;
  }, { replace: true });
  const back = () => go('list');

  const cov = coverage.data;
  const gaps = useMemo(() => (cov?.loopsWithoutDevice ?? []).filter(g => gapInScope(g, scope)), [cov, scope]);
  const silent = useMemo(() => (cov?.devicesNeverReported ?? []).filter(d => inScope(d, scope)), [cov, scope]);
  const unknown = cov?.unknownTags ?? [];
  const silentKeys = useMemo(() => new Set(silent.map(d => d.tagKey)), [silent]);
  const onImport = canImport ? () => setImportOpen(true) : undefined;

  const actions = (
    <>
      <ObcButton variant="normal" onClick={() => navigate(healthModeHref(params))}>Health settings</ObcButton>
      <ObcButton variant="normal" onClick={() => navigate(healthEffectsHref(params))}>Health effects</ObcButton>
      <ReasonedButton variant="raised" disabled={!canImport} reason="Needs an administrator" onClick={() => setImportOpen(true)}>Import</ReasonedButton>
    </>
  );

  const body = (() => {
    if (view === 'list') return <DeviceList onImport={onImport} />;
    if (!cov) {
      return coverage.isError
        ? (
          <p className="lt-error" role="alert">
            {'The to-do counts could not be loaded. '}
            <ObcButton variant="flat" onClick={() => void coverage.refetch()}>Retry</ObcButton>
          </p>
        )
        : <p className="lt-note">Loading…</p>;
    }
    if (view === 'never') return <DeviceList only={silentKeys} onShowAll={back} onImport={onImport} />;
    if (view === 'unknown') return <UnknownTagsView tags={unknown} onBack={back} />;
    return <LoopsWithoutDeviceView gaps={cov.loopsWithoutDevice} onBack={back} />;
  })();

  return (
    <>
      <div className="cpm-kpicards cpm-kpicards--5 in-cards">
        <div className="in-cards__group" role="group" aria-label="To do">
          <Card pressed={view === 'nodev'} label="Loops without a device" value={cov ? gaps.length : null} warn onClick={() => go('nodev')}
            tip="Active loops with no device linked to their PV, or no positioner when they have a valve" />
          <Card pressed={view === 'never'} label="No live message" value={cov ? silent.length : null} onClick={() => go('never')}
            tip="Devices that have sent no live message yet" />
          <Card pressed={view === 'unknown'} label="Tags not in the list" value={cov ? unknown.length : null} warn onClick={() => go('unknown')}
            tip="Devices that report a state but are missing from the imported device list" />
        </div>
        <div className="in-cards__actions" role="group" aria-label="Instrument actions">{actions}</div>
      </div>
      {coverage.isError && view === 'list' && (
        <p className="lt-error" role="status">
          {'The to-do counts could not be loaded. '}
          <ObcButton variant="flat" onClick={() => void coverage.refetch()}>Retry</ObcButton>
        </p>
      )}
      <section className="cpm-surface cpm-reg-card" aria-label="Instruments">{body}</section>
      {importOpen && <DeviceImportDialog onClose={() => setImportOpen(false)} />}
    </>
  );
};

export default InstrumentsTab;
