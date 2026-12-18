/**
 * CHG-325 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, tiles and
 * render): the Instruments tab of Loop Registry. Three to-do counts you can click (owner Q8: no state tiles; the state counts
 * are in the list's State dropdown): Loops without a device, Never reported (filters the list), Tags not in the list. Pressing a
 * pressed tile returns to the list. The view is kept in the address (?view=nodev|unknown|never) beside the page's other
 * parameters; area and unit come from the plant selector at the top (owner Q7). The page header's Import device list button
 * belongs to the page; this tab renders the dialog while `importOpen`.
 * CHG-339 (loop types Phase 6B round 1): one line under the tiles says how device health is used in results and what it would
 * change; both open sub-pages (health/HealthModePage, health/HealthEffectsPage). The tiles are unchanged.
 */
import React, { useMemo } from 'react';
import { useSearchParams } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { useCoverage } from '../../../../hooks/useLoopTypes';
import { useCpmScope } from '../../plantScope';
import { gapInScope, inScope, parseView, type InstrumentView } from './deviceWords';
import { DeviceList } from './DeviceList';
import { LoopsWithoutDeviceView, UnknownTagsView } from './CoverageViews';
import { DeviceImportDialog } from './DeviceImportDialog';
import { HealthLine } from './health/HealthLine';   // CHG-339
import '../looptypes/looptypes.css';
import './instruments.css';

const Tile: React.FC<{
  pressed: boolean; cap: string; value: number | null; warn?: boolean; sub: string; tip: string; onClick: () => void;
}> = ({ pressed, cap, value, warn, sub, tip, onClick }) => (
  <button type="button" className="lt-tile" aria-pressed={pressed} title={tip} onClick={onClick}>
    <span className="lt-tile__cap">{cap}</span>
    <span className="lt-tile__val">{warn && value ? <b aria-hidden>!</b> : null}{value ?? '—'}</span>
    <span className="lt-tile__sub">{sub}</span>
  </button>
);

export const InstrumentsTab: React.FC<{
  importOpen: boolean;
  onImportClose: () => void;
  /** Opens the import dialog from the empty device list (administrators only; absent = no action there). */
  onImport?: () => void;
}> = ({ importOpen, onImportClose, onImport }) => {
  const [params, setParams] = useSearchParams();
  const view = parseView(params.get('view'));
  const scope = useCpmScope();
  const coverage = useCoverage();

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
  const silentLinked = silent.filter(d => d.linked).length;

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
      <div className="lt-tiles" role="group" aria-label="To do">
        <Tile pressed={view === 'nodev'} cap="Loops without a device" value={cov ? gaps.length : null} warn
          sub="PV device or valve positioner missing" onClick={() => go('nodev')}
          tip="Active loops with no device linked to their PV, or no positioner when they have a valve" />
        <Tile pressed={view === 'never'} cap="Never reported" value={cov ? silent.length : null}
          sub={cov ? `${silentLinked} of them linked to a loop` : '\u00a0'} onClick={() => go('never')}
          tip="Devices that have not sent any state yet" />
        <Tile pressed={view === 'unknown'} cap="Tags not in the list" value={cov ? unknown.length : null} warn
          sub="Reported, but not in the device list" onClick={() => go('unknown')}
          tip="Devices that report a state but are missing from the imported device list" />
      </div>
      <HealthLine />
      {coverage.isError && view === 'list' && (
        <p className="lt-error" role="status">
          {'The to-do counts could not be loaded. '}
          <ObcButton variant="flat" onClick={() => void coverage.refetch()}>Retry</ObcButton>
        </p>
      )}
      <section className="cpm-surface cpm-reg-card" aria-label="Instruments">{body}</section>
      {importOpen && <DeviceImportDialog onClose={onImportClose} />}
    </>
  );
};

export default InstrumentsTab;
