/**
 * CHG-376 (loop types Phase 6B round 2a, plan 5.2 "Overview: one problem per pair; Cascade open KPI with drill-down; health KPI
 * with drill-down"): what the operating picture gains. Each part shows only where it has something to count, so a plant with
 * no cascade and no linked device sees the Overview exactly as before.
 * - Device health card: loops whose result device health changed (or would change, while device health is watch only) in the
 *   last 24 hours, of the loops in scope with a linked device. One read (GET /instruments/health-effects, limit 1: only the
 *   summary is used), in the page's plant scope. The card opens "What health would change" with the same scope and period, so
 *   the list has exactly the counted loops. Shown only when a loop in scope has a linked device.
 *   CHG-455: without a result in those 24 hours nothing could be counted, so 0 shows as "—".
 * - Counted on the partner: one link in the monitored-count line when the engine counted a pair's problem on the other loop
 *   (figure `counted-on-partner`, only sent when > 0); it opens that KPI's list.
 * The Cascade open card itself is an ordinary KPI card (OperatingPicture's Card): the server sends the figure only when the
 * scope has a measured cascade.
 */
import React, { useContext, useMemo } from 'react';
import { QueryClientContext } from '@tanstack/react-query';
import { Link as RouterLink } from 'react-router-dom';
import { ObiDiagnosticGoogle } from '@oicl/openbridge-webcomponents-react/icons/icon-diagnostic-google';
import type { FleetKpiFigure, FleetKpiScope } from '../../../api/cpm/fleetKpis';
import { useHealthEffects } from '../../../hooks/useLoopRelations';
import { kpiHref } from '../cpaHref';
import { useDeadline } from '../evidence/useRunClock';
import { timeMs } from '../useResultTime';
import { KpiCard } from '../kpi/KpiCard';
import { pct } from '../kpi/fleetKpiView';
import { healthEffectsHref, periodFrom } from '../registry/instruments/health/healthWords';

export const DEVICE_HEALTH_TITLE =
  'Loops whose result device health changed in the last 24 hours, or would change while device health is watch only.';

/** The address of the list behind the device-health card: the same plant scope and period as its count. */
export const deviceHealthHref = (scope: FleetKpiScope): string =>
  healthEffectsHref('', { hperiod: '1d', hsite: scope.site ?? '', harea: scope.area ?? '', hunit: scope.unit ?? '' });

const DAY_MS = 24 * 60 * 60_000;
type DeviceHealthProps = {
  scope: FleetKpiScope;
  /** The newest result of the scope (null: none; absent: not known, the count then stands as it is). */
  newestResultAt?: string | null;
};

const DeviceHealthInner: React.FC<DeviceHealthProps> = ({ scope, newestResultAt }) => {
  // the period starts 24 h back, rounded to the minute (stable read key while the page is open)
  const from = useMemo(() => periodFrom('1d'), []);
  const q = useHealthEffects({ site: scope.site || undefined, area: scope.area || undefined, unit: scope.unit || undefined, from, limit: 1 });
  const newest = timeMs(newestResultAt);
  const quiet = useDeadline(newest, DAY_MS) || (newestResultAt !== undefined && newest == null);
  const s = q.data?.summary;
  if (!s || !s.linkedLoops) return null;
  const unknown = quiet && s.loops === 0;
  return (
    <KpiCard headed Icon={ObiDiagnosticGoogle} value={unknown ? '—' : s.loops} label="Device health"
      tone={s.loops > 0 ? 'warn' : 'muted'} iconTone={s.loops > 0 ? 'warn' : 'none'}
      title={DEVICE_HEALTH_TITLE} to={deviceHealthHref(scope)}
      sub={unknown ? 'No result in the last 24 hours' : <>{pct(s.loops, s.linkedLoops)} % of {s.linkedLoops} loops with a device</>} />
  );
};

/** Nothing where no query client is provided (the picture mounted on its own, as in some tests). */
export const DeviceHealthCard: React.FC<DeviceHealthProps> = props =>
  (useContext(QueryClientContext) ? <DeviceHealthInner {...props} /> : null);

/** " · 2 counted on the partner loop" in the monitored line; nothing when no loop is. */
export const CountedOnPartnerNote: React.FC<{ figure: FleetKpiFigure | undefined; scope: FleetKpiScope }> = ({ figure, scope }) => {
  if (!figure || figure.count <= 0) return null;
  return (
    <>
      {' · '}
      <RouterLink className="cpm-link" to={kpiHref(figure.key, scope)}
        title="A cascade pair has one problem. It is counted once, on the loop that causes it; the other loop is judged but not counted again.">
        {`${figure.count} counted on the partner loop`}
      </RouterLink>
    </>
  );
};
