// @vitest-environment jsdom
// CHG-337 (loop types Phase 6B round 1): the pair measures of a cascade member on Calculations - one more group under the 19,
// the "Pair measures" category, a pair row selects as the others do and the right column shows its inputs and limits. A loop
// in no cascade keeps the page exactly as it was (the 19 rows, the six categories; CpmCalculations.page.test.tsx).
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { NOW, atResult, kpiRow, matrix, windowList } from './calc/calcTestFixtures';
import { CASCADE, DEFAULTS } from './calc/pair/pairFixtures';

const { state } = vi.hoisted(() => ({ state: { matrix: null as unknown, defaults: null as unknown } }));

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('./context/LoopBand', () => ({
  LoopBand: (p: { loopId?: string; children?: React.ReactNode; end?: React.ReactNode }) => React.createElement('div', null, p.loopId, p.children, p.end),
}));
vi.mock('./evidence/useEvidence', () => ({ useEvidenceManifest: () => ({ data: { readiness: 'COMPLETE' } }) }));
vi.mock('./evidence/useWindowAt', async importOriginal => ({
  ...(await importOriginal<typeof import('./evidence/useWindowAt')>()),
  useWindowAt: () => atResult(undefined),
}));
vi.mock('./evidence/useEvidenceWindows', async importOriginal => ({
  ...(await importOriginal<typeof import('./evidence/useEvidenceWindows')>()),
  useEvidenceWindows: () => windowList(),
}));
vi.mock('../../hooks/useCpm', () => ({
  useCpmLoops: () => ({ data: { loops: [{ loopId: 'FIC10401', timezone: 'UTC', loopType: 'FIC', engineering: { pvUnit: 'kg/h' } }] } }),
  useLatestGates: () => ({ data: state.matrix, isError: false }),
  useCpmKpis: () => ({ data: { samples: [kpiRow(NOW)] }, isError: false }),
  useCpmKpisRange: () => ({ data: { samples: [kpiRow(NOW)] }, isError: false, isLoading: false }),
  useCpmCalculations: () => ({ data: { calculationVersion: '3.0.0', gates: [] } }),
}));
vi.mock('../../hooks/useLoopRelations', () => ({ useRoleDefaults: () => ({ data: state.defaults, isLoading: false }) }));

import { CpmCalculations } from './CpmCalculations';

const Where: React.FC = () => <output data-testid="where">{decodeURIComponent(useLocation().search)}</output>;
const mount = (search = '?loop=FIC10401') => render(
  <MemoryRouter initialEntries={[`/cpm/calculations${search}`]}><CpmCalculations /><Where /></MemoryRouter>);
const pairList = () => screen.getByRole('list', { name: 'Pair with LT_FIC10102' });
const url = () => screen.getByTestId('where').textContent ?? '';
const panel = () => screen.getByRole('complementary');

beforeEach(() => {
  state.matrix = matrix(NOW, { cascade: CASCADE });
  state.defaults = DEFAULTS;
});
afterEach(cleanup);

describe('Calculations: pair measures of a cascade member', () => {
  it('adds the pair group under the 19, with each value and result', () => {
    mount();
    expect(within(screen.getByRole('list', { name: 'Calculations' })).getAllByRole('listitem')).toHaveLength(19);
    const rows = within(pairList()).getAllByRole('listitem');
    expect(rows).toHaveLength(9);
    expect(rows[0].textContent).toContain('97 %');   // CHG-376: closed share of the known time (0.96 / 0.99)
    expect(rows[0].textContent).toContain('Cascade closed');
    expect(rows[3].textContent).toContain('Too close');
  });

  it('adds "Pair measures" to the category filter, which shows the pair group alone', () => {
    mount();
    const options = [...(screen.getByLabelText('Category') as HTMLSelectElement).options].map(o => o.text);
    expect(options.at(-1)).toBe('Pair measures');
    fireEvent.change(screen.getByLabelText('Category'), { target: { value: 'Pair' } });
    expect(screen.queryByRole('list', { name: 'Calculations' })).toBeNull();
    expect(within(pairList()).getAllByRole('listitem')).toHaveLength(9);
    expect(screen.queryByText('No calculation matches the filters')).toBeNull();
  });

  it('hides the pair group under a gate filter', () => {
    mount('?loop=FIC10401&gate=G3');
    expect(screen.queryByRole('list', { name: 'Pair with LT_FIC10102' })).toBeNull();
  });

  it('a pair row selects it: the panel shows its inputs and the limits it was compared with', () => {
    mount();
    fireEvent.click(within(pairList()).getByText('Slave follows'));
    expect(url()).toContain('metric=pair-follow');
    expect(within(panel()).getByRole('heading', { name: 'Slave follows' })).toBeTruthy();
    expect(panel().textContent).toContain('Samples outside the band');
    expect(panel().textContent).toContain('12 s');
    expect(panel().textContent).toContain('Compared with');
    expect(panel().textContent).toContain('3 % of the slave’s span');
  });

  it('the speed ratio panel says its basis and opens System Response', () => {
    mount('?loop=FIC10401&metric=pair-speed');
    expect(panel().textContent).toContain('From the integral times');
    expect(within(panel()).getByText('Open System Response →')).toBeTruthy();
  });

  it('without role defaults the panel says the limits are not available, quietly', () => {
    state.defaults = undefined;
    mount('?loop=FIC10401&metric=pair-closed');
    expect(panel().textContent).toContain('The limits are not available.');
  });

  it('a window with no cascade object shows no pair group and no pair category', () => {
    state.matrix = matrix(NOW);
    mount('?loop=FIC10401&metric=pair-follow');
    expect(screen.queryByRole('list', { name: /Pair with/ })).toBeNull();
    expect([...(screen.getByLabelText('Category') as HTMLSelectElement).options].map(o => o.text)).not.toContain('Pair measures');
    expect(within(panel()).getByRole('heading', { name: 'Sample completeness' })).toBeTruthy();
  });
});
