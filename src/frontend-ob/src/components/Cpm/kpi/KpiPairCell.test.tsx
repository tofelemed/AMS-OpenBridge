// @vitest-environment jsdom
// CHG-379 (loop types Phase 6B round 2a): a KPI list gains a Cascade column only when a row is a cascade member; a loop counted
// on its partner reads "Counted on <loop>" (never poor, never not assessable); the closed time follows the one rule.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { FleetKpiRow } from '../../../api/cpm/fleetKpis';
import { KpiRowsTable } from './KpiRowsTable';
import { normalModeText } from './KpiPairCell';
import { decidingText, verdictText } from './kpiProof';
import { reasonLabel } from './fleetKpiView';

vi.mock('../../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../../cpa/siteTime')>()), siteZone: () => 'UTC' }));

const row = (loopId: string, extra: Partial<FleetKpiRow> = {}): FleetKpiRow => ({
  loopId, state: 'Assessed', outcome: 'Acceptable', diagnosis: 'NO_CALL', windowKind: '12h', windowEnd: '2026-12-18T15:00:00Z', ageSeconds: 60,
  deciding: { label: 'Time closed (of known time)', value: 0.9311, threshold: 0.95, unit: 'fraction', comparator: '<', measured: true },
  inputs: {}, ...extra,
} as FleetKpiRow);
const pair = {
  structureId: 's1', role: 'SLAVE', partnerLoopId: 'LT_TIC10101', dominantState: 'CLOSED', closedShare: 0.8297, openShare: 0.0614,
  unknownShare: 0.1089, closedOfKnown: 0.9311, cause: 'CASCADE_NOT_CLOSED', normalMode: 'CAS', normalModePct: 0.97,
};

afterEach(cleanup);

describe('KPI list: cascade members', () => {
  it('adds a Cascade column with role, partner link, the closed-time words and the normal mode', () => {
    render(<MemoryRouter><KpiRowsTable rows={[row('LT_FIC10102', { pair, rowKey: 'oscillating' })]} kpi="oscillating" /></MemoryRouter>);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toContain('Cascade');
    const cell = within(screen.getByTestId('kpi-pair'));
    expect(cell.getByText('Cascade · slave')).toBeTruthy();
    expect(cell.getByRole('link', { name: 'LT_TIC10101' }).getAttribute('href')).toContain('LT_TIC10101');
    expect(cell.getByText('Mostly closed (93 %)')).toBeTruthy();
    expect(cell.getByText('Normal mode Cascade · 97 %')).toBeTruthy();
  });

  it('on the Cascade open list the closed time is in Measured only, not again in the Cascade cell', () => {
    render(<MemoryRouter><KpiRowsTable rows={[row('LT_FIC10102', { pair, rowKey: 'cascade-open' })]} kpi="cascade-open" /></MemoryRouter>);
    const cell = within(screen.getByTestId('kpi-pair'));
    expect(cell.getByText('Cascade · slave')).toBeTruthy();
    expect(cell.queryByText('Mostly closed (93 %)')).toBeNull();
  });

  it('has no Cascade column when no row is a member', () => {
    render(<MemoryRouter><KpiRowsTable rows={[row('A')]} kpi="acceptable" /></MemoryRouter>);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).not.toContain('Cascade');
  });

  it('a loop counted on its partner is assessed and says where its problem is counted', () => {
    const counted = row('LT_TIC10101', { outcome: 'CountedOnPartner', diagnosis: 'EXCLUDED_COUNTED_ON_PARTNER', pair: { ...pair, role: 'MASTER', countedOnLoopId: 'LT_FIC10102', countedHere: false } });
    expect(verdictText(counted)).toBe('Counted on LT_FIC10102');
    expect(verdictText({ ...counted, pair: null })).toBe('Counted on the partner loop');
  });

  it('says "counted on" once: no Measured column beside the verdict (CHG-379)', () => {
    const counted = row('LT_TIC10101', { outcome: 'CountedOnPartner', deciding: { ...row('x').deciding, label: 'Excluded: counted on partner', measured: false, value: null }, pair: { ...pair, role: 'MASTER', countedOnLoopId: 'LT_FIC10102', countedHere: false } });
    expect(decidingText(counted)).toBe('Counted on LT_FIC10102');
    render(<MemoryRouter><KpiRowsTable rows={[counted]} kpi="counted-on-partner" /></MemoryRouter>);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).not.toContain('Measured');
    expect(screen.queryByText(/Excluded/)).toBeNull();
  });

  it('role exclusions read as plain reasons; no normal mode, no text', () => {
    expect(['WAITING_FOR_SLAVE', 'BYPASSED', 'NOT_CONTROLLING'].map(reasonLabel))
      .toEqual(['waiting for the slave', 'bypassed (master drives the valve)', 'not controlling']);
    expect(normalModeText({ ...pair, normalMode: null })).toBeNull();
  });
});
