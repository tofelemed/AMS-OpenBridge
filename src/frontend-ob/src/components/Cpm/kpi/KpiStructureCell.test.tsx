// @vitest-environment jsdom
// CHG-387 (loop types Phase 6B round 2b): a KPI list gains a Structure column only when a row is a ratio / split range /
// override / feedforward member (from the shared structure list, or a row `structure` object); EXCLUDED_NOT_SELECTED reads as
// not judged, never a fault.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { FleetKpiRow } from '../../../api/cpm/fleetKpis';
import type { LoopMembership } from '../../../hooks/useLoopRelations';
import { KpiRowsTable } from './KpiRowsTable';
import { reasonLabel } from './fleetKpiView';
import { codeLabel, diagnosisLabel, exclusionLabel } from '../vocabulary';

vi.mock('../../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../../cpa/siteTime')>()), siteZone: () => 'UTC' }));

const row = (loopId: string, extra: Partial<FleetKpiRow> = {}): FleetKpiRow => ({
  loopId, state: 'Assessed', outcome: 'Acceptable', diagnosis: 'NO_CALL', windowKind: '12h', windowEnd: '2026-12-18T15:00:00Z', ageSeconds: 60,
  deciding: { label: 'Oscillation score', value: 0.2, threshold: 0.5, unit: 'score', comparator: '>', measured: true },
  inputs: {}, ...extra,
} as FleetKpiRow);
const override = {
  structure: { structureId: 'o', kind: 'OVERRIDE', members: [] }, kind: 'OVERRIDE', role: 'CANDIDATE', waiting: false,
  partners: [{ loopId: 'LT_FIC40102', role: 'CANDIDATE' }],
} as unknown as LoopMembership;

afterEach(cleanup);

describe('KPI list: Phase 5 members', () => {
  it('adds a Structure column with kind and role, the other loop as a link, and the state when the row carries it', () => {
    const typedOf = (id: string) => (id === 'LT_PIC40101' ? override : null);
    render(<MemoryRouter><KpiRowsTable rows={[
      row('LT_PIC40101', { structure: { kind: 'OVERRIDE', signal_state: 'OK', selected_share: 0.82 } }), row('PIC9'),
    ]} kpi="oscillating" typedOf={typedOf} /></MemoryRouter>);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toContain('Structure');
    const cell = screen.getByTestId('kpi-structure');
    expect(within(cell).getByText('Override · competing loop')).toBeTruthy();
    expect(within(cell).getByRole('link', { name: 'LT_FIC40102' }).getAttribute('href')).toContain('LT_FIC40102');
    expect(within(cell).getByText('Selected 82 %')).toBeTruthy();
  });

  it('no Structure column when no row is a Phase 5 member', () => {
    render(<MemoryRouter><KpiRowsTable rows={[row('A')]} kpi="oscillating" typedOf={() => null} /></MemoryRouter>);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).not.toContain('Structure');
  });

  it('words a not-selected override candidate as judged while selected, never "Excluded"', () => {
    expect(diagnosisLabel('EXCLUDED_NOT_SELECTED')).toBe('Not selected: judged while selected');
    expect(exclusionLabel('EXCLUDED_NOT_SELECTED')).toBe('Not selected: judged while selected');
    expect(reasonLabel('NOT_SELECTED')).toBe('not selected (judged while selected)');
    expect(codeLabel('SELECTED:LT_FIC40102')).toBe('The selector chose LT_FIC40102');
    expect(codeLabel('VALVE_B_STUCK')).toBe('Valve B: stuck');
    expect(codeLabel('ROLE_MASK_FF_MOVING')).toBe('Not checked: the feedforward moved');
  });
});
