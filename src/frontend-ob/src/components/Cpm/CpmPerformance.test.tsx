// @vitest-environment jsdom
// Task 8: a gate opens in a dialog and no column; the selected-loop band appears only after a selection;
// a last verdict is named as last, in the band and the dialog only.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import CpmPerformance from './CpmPerformance';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: ({ children, onClick, disabled }: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) =>
    <button onClick={onClick} disabled={disabled}>{children}</button>,
}));
const kpiProps = vi.hoisted(() => ({ last: undefined as undefined | { fleetTotal: number | null } }));
vi.mock('./performance/PerformanceKpis', () => {
  const C = (p: { fleetTotal: number | null }) => { kpiProps.last = p; return null; };
  return { default: C, PerformanceKpis: C };
});
vi.mock('./performance/HowToReadDialog', () => ({ default: () => null }));
vi.mock('./plantScope', () => ({ useCpmScope: () => ({ params: {} }) }));
vi.mock('./kpi/useFleetKpis', () => ({ useFleetKpis: () => ({ data: undefined, isError: false }) }));

const KEYS = ['G0', 'G3', 'G5', 'G15'];
const BASE_ROWS = [{
  loopId: 'FIC10301', displayName: 'Feed flow', loopType: 'flow', windowEnd: null, diagnosis: 'NOT_EVALUATED', confidence: null,
  gates: { G0: 'PASS', G3: 'PASS', G5: 'WARN', G15: 'NOT_EVALUATED' },
  lastVerdict: { windowEnd: '2026-10-06T19:15:00Z', diagnosis: 'SUSPECTED_STICTION', confidence: 0.6, ageMs: 5 * 86_400_000 },
}];
// CHG-377: a confirmed cascade - the master carries the problem, the slave is counted on it
const PAIR_ROWS = [
  { loopId: 'LT_TIC10101', displayName: 'Reactor temperature', loopType: 'temperature', windowEnd: '2026-12-19T10:00:00Z',
    diagnosis: 'SUSPECTED_OSCILLATION', confidence: 0.8, gates: { G0: 'PASS', G3: 'PASS', G5: 'WARN', G15: 'SUSPECTED' },
    normalMode: 'AUT', cascade: { role: 'MASTER', partner_loop_id: 'LT_FIC10102', counted_on_loop_id: 'LT_TIC10101' } },
  { loopId: 'LT_FIC10102', displayName: 'Cooling water flow', loopType: 'flow', windowEnd: '2026-12-19T10:00:00Z',
    diagnosis: 'EXCLUDED_COUNTED_ON_PARTNER', confidence: null, gates: { G0: 'PASS', G3: 'PASS', G5: 'WARN', G15: 'NOT_EVALUATED' },
    normalMode: 'CAS', normalModePct: 0.97,
    cascade: { role: 'SLAVE', partner_loop_id: 'LT_TIC10101', counted_on_loop_id: 'LT_TIC10101', own_exclusion: 'EXCLUDED_COUNTED_ON_PARTNER', own_diagnosis: 'SUSPECTED_OSCILLATION' } },
];
const data = vi.hoisted(() => ({ rows: [] as unknown[], structures: [] as unknown[] }));
const ROWS = BASE_ROWS;
data.rows = ROWS;
vi.mock('../../hooks/useLoopTypes', () => ({ useStructures: () => ({ data: data.structures }) }));
const CASCADE = {
  structureId: 's1', kind: 'CASCADE', status: 'CONFIRMED', validFrom: '2026-12-01T00:00:00Z', validTo: null,
  members: [{ loopId: 'LT_TIC10101', role: 'MASTER' }, { loopId: 'LT_FIC10102', role: 'SLAVE' }],
};
vi.mock('../../hooks/useCpm', () => ({
  useCpmLoops: () => ({ data: { loops: [] } }),
  useCpmResolutions: () => ({ data: { fusion: { firesOn: ['12h', '24h'] }, windows: [] } }),
  useFleetSummary: () => ({ data: { loops: { total: 5, monitored: 3 } } }),
  useFleetHeatmap: () => ({ data: { loops: data.rows, gateKeys: KEYS, total: data.rows.length }, isLoading: false, isError: false }),
  useFleetRankings: () => ({ data: undefined }),
  useLatestGates: () => ({
    isLoading: false, isError: false, error: null,
    data: { gates: [{ key: 'G5', status: 'WARN', reason: 'ACF peak', methodRunId: null }], metadata: {}, windowStart: null, windowEnd: null, observabilityFlags: [] },
  }),
  useCpmCalculations: () => ({ data: { gates: [] } }),
  useCpmLoop: () => ({ data: undefined }),
  useGateCatalogue: () => ({ data: undefined }),
}));
afterEach(() => { cleanup(); data.rows = BASE_ROWS; data.structures = []; });

const page = (url: string) => render(<MemoryRouter initialEntries={[url]}><CpmPerformance /></MemoryRouter>);

describe('Performance list', () => {
  // CHG-200 (final test #23; CHG-098): a disabled control says why on screen, not in a hover title only
  it('says on screen why Window Inspector is not open yet, until a loop is chosen', () => {
    page('/cpm/performance?rows=all');
    const button = screen.getByRole('button', { name: 'Window Inspector ↗' }) as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    expect(screen.getByText('Select a loop in the list first.')).toBeTruthy();
  });

  it('opens a gate in a dialog, not a side column', () => {
    const { container } = page('/cpm/performance?rows=all&view=matrix');
    fireEvent.click(screen.getByRole('button', { name: /^FIC10301, gate G5/ }));
    expect(screen.getByRole('dialog', { name: 'G5 · Oscillation (ACF)' })).toBeTruthy();
    expect(container.querySelector('.cpm-matrix-layout--split')).toBeNull();
    expect(container.querySelector('.cpm-inspector')).toBeNull();
  });

  it('shows the selected-loop band only once a loop is selected', () => {
    page('/cpm/performance?rows=all');
    expect(screen.queryByRole('region', { name: 'Selected loop' })).toBeNull();
    cleanup();
    page('/cpm/performance?rows=all&loop=FIC10301');
    const band = screen.getByRole('region', { name: 'Selected loop' });
    expect(within(band).getByText('FIC10301')).toBeTruthy();
    expect(within(band).getByRole('button', { name: 'Review FIC10301 →' })).toBeTruthy();
    expect(within(band).getByRole('button', { name: 'Open loop' })).toBeTruthy();
  });

  it('labels a last verdict as last, in the band and the dialog only', () => {
    page('/cpm/performance?rows=all');
    expect(screen.queryAllByText(/last verdict/)).toHaveLength(0);
    cleanup();
    page('/cpm/performance?rows=all&loop=FIC10301&gate=G5');
    const band = screen.getByRole('region', { name: 'Selected loop' });
    const dialog = screen.getByRole('dialog');
    expect(within(band).getByText(/^last verdict /)).toBeTruthy();
    expect(within(dialog).getByText(/^last verdict /)).toBeTruthy();
    expect(screen.getAllByText(/last verdict/)).toHaveLength(2);
    expect(screen.queryByText(/current/i)).toBeNull();
  });

  it('has no ? on the page title (CHG-156)', () => {
    page('/cpm/performance?rows=all');
    expect(screen.getByRole('heading', { level: 1, name: 'Performance' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Performance' })).toBeNull();
  });

  it('puts the Findings / Gate matrix toggle beside How to read, at the top right of the panel (CHG-156)', () => {
    page('/cpm/performance?rows=all');
    const right = screen.getByRole('button', { name: 'How to read' }).closest('.cpm-panel-head__right')!;
    const toggle = within(right as HTMLElement).getByRole('group', { name: 'Performance list view' });
    fireEvent.click(within(toggle).getByRole('button', { name: 'Gate matrix' }));
    expect(screen.getByRole('grid', { name: 'Gates by loop' })).toBeTruthy();
  });

  it('no longer carries the old ranking list or its words', () => {
    page('/cpm/performance?rows=all');
    for (const gone of ['Opportunity ranking', 'Loops needing attention', 'driven by', 'Selected row · latest fused result', 'Final diagnosis'])
      expect(screen.queryByText(new RegExp(gone))).toBeNull();
  });

  // CHG-153: the capability tile's X/Y counts one population, the monitored loops (its drill-down), not every active loop
  it('hands the capability tile the monitored loops as its total', () => {
    page('/cpm/performance?rows=all');
    expect(kpiProps.last?.fleetTotal).toBe(3);
  });
});

describe('Performance list: loop types (CHG-377)', () => {
  const withPair = () => { data.rows = [...BASE_ROWS, ...PAIR_ROWS]; data.structures = [CASCADE]; };

  it('shows no role filter when no loop is in a confirmed cascade', () => {
    page('/cpm/performance?rows=all');
    expect(screen.queryByRole('combobox', { name: 'Loop role' })).toBeNull();
  });

  it('shows each loop\'s role and declared normal mode, and a loop counted on its partner as such', () => {
    withPair();
    page('/cpm/performance?rows=all');
    expect(screen.getByText('Cascade master · Normal mode Automatic')).toBeTruthy();
    expect(screen.getByText('Cascade slave · Normal mode Cascade').getAttribute('title')).toContain('97 %');
    const counted = screen.getByTestId('counted-on-partner');
    expect(counted.textContent).toBe('Counted on LT_TIC10101');
    expect(counted.getAttribute('title')).toContain('Oscillation');
    expect(screen.queryByText(/Excluded/)).toBeNull();
  });

  it('says "Counted on" in the selected-loop band too', () => {
    withPair();
    page('/cpm/performance?rows=all&loop=LT_FIC10102');
    const band = screen.getByRole('region', { name: 'Selected loop' });
    expect(within(band).getByTestId('counted-on-partner').textContent).toBe('Counted on LT_TIC10101');
  });

  it('filters by role through the address, with a count per role', () => {
    withPair();
    page('/cpm/performance?rows=all&role=slave');
    const select = screen.getByRole('combobox', { name: 'Loop role' }) as HTMLSelectElement;
    expect(select.value).toBe('slave');
    expect([...select.options].map(o => o.text)).toEqual(['Any role', 'Single loop 1', 'Cascade master 1', 'Cascade slave 1']);
    expect(screen.queryByText('FIC10301')).toBeNull();
    expect(screen.queryByText('LT_TIC10101', { selector: 'strong' })).toBeNull();
    expect(screen.getByText('LT_FIC10102', { selector: 'strong' })).toBeTruthy();
  });

  it('counts the pair\'s problem once in Needs attention, on the loop it is counted on', () => {
    withPair();
    page('/cpm/performance');
    const rowFilter = screen.getByRole('combobox', { name: 'Row filter' }) as HTMLSelectElement;
    expect([...rowFilter.options][0].text).toBe('Needs attention 2');
    expect(screen.getByText('LT_TIC10101', { selector: 'strong' })).toBeTruthy();
    expect(screen.queryByText('LT_FIC10102', { selector: 'strong' })).toBeNull();
  });

  it('gives a loop counted on its partner its own result band, never Excluded', () => {
    withPair();
    page('/cpm/performance?rows=all');
    const result = screen.getByRole('combobox', { name: 'Result' }) as HTMLSelectElement;
    const words = [...result.options].map(o => o.text);
    expect(words).toContain('Counted on the partner loop');
    expect(words).not.toContain('Excluded');
  });
});
