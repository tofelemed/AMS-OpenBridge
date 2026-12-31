// @vitest-environment jsdom
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, useLocation } from 'react-router-dom';
import CpmKpiDrilldown from './CpmKpiDrilldown';
import { useFleetKpiLoops, useFleetKpiTrend, useFleetKpis } from './kpi/useFleetKpis';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: ({ children, onClick }: { children: React.ReactNode; onClick?: () => void }) => <button type="button" onClick={onClick}>{children}</button>,
}));
vi.mock('./kpi/KpiTrendChart', () => ({ KpiTrendChart: () => <p>chart</p> }));
vi.mock('./kpi/KpiRowsTable', () => ({ KpiRowsTable: () => <p>rows</p> }));
vi.mock('../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../cpa/siteTime')>()), siteZone: () => 'UTC' }));
vi.mock('./plantScope', () => ({ useCpmScope: () => ({ params: {}, active: false }) }));
vi.mock('../../hooks/useLoopTypes', () => ({ useStructures: () => ({ data: [] }) }));   // CHG-387: the shared structure list
vi.mock('./kpi/useFleetKpis', () => ({ useFleetKpis: vi.fn(), useFleetKpiLoops: vi.fn(), useFleetKpiTrend: vi.fn() }));

const figure = (key: string, count = 165) => ({
  key, label: 'Stale', count, denominator: 241, denominatorLabel: 'monitored loops', rule: 'Newest 12h result older than 60 min',
});
const kpis = {
  kpis: [figure('stale'), figure('not-assessable', 12)],
  computedAt: '2026-11-06T12:14:24Z',
  basis: { freshSeconds: 3600 },
  states: { notAssessable: 12 },
  notAssessableByReason: [{ reason: 'INSUFFICIENT_DATA', count: 7 }, { reason: 'EXCLUDED_MAINTENANCE', count: 5 }],
  segments: [],
};
const list = (total: number, extra: object = {}) => ({ data: { total, matched: total, rows: [{ loopId: 'FIC1' }], figure: null, ...extra }, isError: false });

const Where: React.FC = () => <output data-testid="url">{useLocation().search}</output>;
const open = (url: string) => render(<MemoryRouter initialEntries={[url]}><CpmKpiDrilldown /><Where /></MemoryRouter>);
const url = () => screen.getByTestId('url').textContent;

beforeEach(() => {
  vi.mocked(useFleetKpis).mockReturnValue({ data: kpis, isError: false } as never);
  vi.mocked(useFleetKpiLoops).mockReturnValue(list(165) as never);
  vi.mocked(useFleetKpiTrend).mockReturnValue({
    data: { days: [{ asOf: '2026-11-05T20:00:00Z', day: '2026-11-05', stale: { count: 141, denominator: 241 } }] }, isError: false,
  } as never);
});
afterEach(cleanup);

describe('CpmKpiDrilldown', () => {
  it('shows the number, the trend and the loops, and keeps the calculation behind the ?', () => {
    open('/cpm?review=stale');
    const band = within(screen.getByRole('region', { name: 'KPI and its controls' }));
    expect(band.getByText('165')).toBeTruthy();
    expect(band.getByText(/^of 241 monitored loops ·/).textContent).toBe('of 241 monitored loops · 68 %');
    expect(screen.getByRole('heading', { name: '165 loops' })).toBeTruthy();
    for (const term of ['Formula', 'Threshold', 'Basis', 'Why this KPI', 'Computed']) expect(screen.queryByText(term)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'How this number is calculated' }));
    for (const term of ['Rule', 'Formula', 'Threshold', 'Basis', 'Computed']) expect(screen.getByText(term)).toBeTruthy();
    expect(screen.getByText('No result for > 60 min')).toBeTruthy();
  });

  it('shows no change since 24 h ago and no "matches" pill (CHG-155)', () => {
    const { container } = open('/cpm?review=stale');
    expect(container.textContent).not.toMatch(/\bpp\b/);
    expect(screen.queryByText('Since 24 h ago')).toBeNull();
    expect(screen.queryByText(/^matches/)).toBeNull();
  });

  // CHG-455: the time of the figures beside the switch; — where no loop was judged
  describe('last calculated (CHG-455)', () => {
    const last = { ...kpis, pictureAt: '2026-12-30T14:15:00Z', lastPicture: true, performance: { assessed: 0 },
      kpis: [figure('stale'), { ...figure('acceptable', 0), label: 'Performing acceptably' }, { ...figure('oscillating', 0), label: 'Oscillating', denominator: 0, denominatorLabel: 'assessed loops' }] };
    const band = () => screen.getByRole('region', { name: 'KPI and its controls' });

    it('says when the figures were calculated, directly before 12h | 24h, also for a KPI that is as of now', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: last, isError: false } as never);
      open('/cpm?review=stale');
      const text = band().querySelector('.cpm-lastcalc')!;
      expect(text.textContent).toBe('Last calculated 30 Dec · 14:15');
      expect(text.nextElementSibling).toBe(screen.getByRole('group', { name: 'Fused evaluation window' }));
    });

    it('keeps the number, the trend and the rows when a refresh fails, with no error panel', () => {
      const failed = (hook: unknown) => vi.mocked(hook as typeof useFleetKpis).mockReturnValue({ ...vi.mocked(hook as typeof useFleetKpis)({} as never), isError: true, error: new Error('Failed to fetch') } as never);
      for (const hook of [useFleetKpis, useFleetKpiLoops, useFleetKpiTrend]) failed(hook);
      open('/cpm?review=stale');
      expect(screen.queryByText(/unavailable/)).toBeNull();
      expect(screen.getByRole('heading', { name: '165 loops' })).toBeTruthy();
    });

    it('says nothing there while a trend day is picked: the list names that day', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: last, isError: false } as never);
      open('/cpm?review=stale&day=2026-11-05T20:00:00Z');
      expect(band().querySelector('.cpm-lastcalc')).toBeNull();
    });

    it('shows — and no 0 % where no loop was assessed', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: last, isError: false } as never);
      open('/cpm?review=oscillating');
      expect(band().querySelector('.cpm-kpicard__value')!.textContent).toBe('—');
      expect(band().querySelector('.cpm-kpi-figure__of')!.textContent).toBe('of 0 assessed loops');
      cleanup();
      open('/cpm?review=acceptable');
      expect(band().querySelector('.cpm-kpicard__value')!.textContent).toBe('—');
      expect(band().textContent).not.toMatch(/0 %/);
    });
  });

  // CHG-456: the lists behind "+N detected" on three Overview cards
  describe('detected lists (CHG-456)', () => {
    const card = (key: string, label: string, count: number, detected?: number) => ({ ...figure(key, count), label, detected, denominatorLabel: 'assessed loops' });
    const withDetected = { ...kpis, performance: { assessed: 241 }, kpis: [card('oscillating', 'Oscillating', 0, 16), card('valve', 'Suspected valve problem', 0, 0), card('saturated', 'Saturated / at limit', 5)] };
    const pick = () => screen.getByRole('combobox', { name: 'Show another KPI' }) as HTMLSelectElement;

    it('shows the number, the rule and the icon tone of a detected list', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: withDetected, isError: false } as never);
      vi.mocked(useFleetKpiLoops).mockReturnValue(list(16, { figure: { ...card('oscillating-detected', 'Oscillation detected', 16), rule: 'Weaker' } }) as never);
      open('/cpm?review=oscillating-detected');
      const band = screen.getByRole('region', { name: 'KPI and its controls' });
      expect(band.querySelector('.cpm-kpicard__value')!.textContent).toBe('16');
      expect(band.querySelector('.cpm-kpi-figure__icon')!.className).toContain('cpm-kpicard__icon--warn');
      expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('Oscillation detected');
      expect(screen.getByRole('heading', { name: '16 loops' })).toBeTruthy();
      expect(screen.getByText('chart')).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: 'How this number is calculated' }));
      expect(screen.getByText('Detected: score 35 to 74, or found in one window so far')).toBeTruthy();
    });

    it('names each one in the dropdown after its card, only when the server has it', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: withDetected, isError: false } as never);
      open('/cpm?review=oscillating-detected');
      const options = [...pick().options].map(o => o.textContent);
      expect(options.slice(options.indexOf('Oscillating'), options.indexOf('Oscillating') + 4)).toEqual(['Oscillating', 'Oscillation detected', 'Suspected valve problem', 'Valve problem detected']);
      expect(options).not.toContain('Excessive effort detected');
      expect(pick().selectedOptions[0].textContent).toBe('Oscillation detected');
    });

    it('is named also before the figures arrive', () => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: undefined, isError: false } as never);
      vi.mocked(useFleetKpiLoops).mockReturnValue({ data: undefined, isError: false } as never);
      open('/cpm?review=effort-detected');
      expect(pick().selectedOptions[0].textContent).toBe('Excessive effort detected');
    });
  });

  it('names one loop in the singular', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(1) as never);
    open('/cpm?review=stale');
    expect(screen.getByRole('heading', { name: '1 loop' })).toBeTruthy();
  });

  it('always names the KPI in its dropdown, even one the list does not hold', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(3, { figure: { ...figure('bar-stale', 3), label: 'Stale only' } }) as never);
    open('/cpm?review=bar-stale');
    const pick = screen.getByRole('combobox', { name: 'Show another KPI' }) as HTMLSelectElement;
    expect(pick.value).toBe('bar-stale');
    expect(pick.selectedOptions[0].textContent).toBe('Stale only');
    expect(screen.queryByText('chart')).toBeNull();
  });

  it('moves to another KPI and clears its reason', () => {
    open('/cpm?review=not-assessable&reason=INSUFFICIENT_DATA');
    fireEvent.change(screen.getByRole('combobox', { name: 'Show another KPI' }), { target: { value: 'stale' } });
    expect(url()).toBe('?review=stale');
  });

  it('narrows by reason from one dropdown, with its counts', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(12) as never);
    open('/cpm?review=not-assessable');
    const reason = screen.getByRole('combobox', { name: 'Narrow by reason' }) as HTMLSelectElement;
    expect([...reason.options].map(o => o.textContent)[0]).toBe('All reasons · 12');
    fireEvent.change(reason, { target: { value: 'EXCLUDED_MAINTENANCE' } });
    expect(url()).toContain('reason=EXCLUDED_MAINTENANCE');
    fireEvent.change(reason, { target: { value: '' } });
    expect(url()).not.toContain('reason');
  });

  it('keeps a reason the counts no longer hold, so the filter can still be undone', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(0, { rows: [] }) as never);
    open('/cpm?review=not-assessable&reason=GONE');
    expect((screen.getByRole('combobox', { name: 'Narrow by reason' }) as HTMLSelectElement).value).toBe('GONE');
  });

  it('sets the trend range from one dropdown, and 14 days leaves the address clean', () => {
    open('/cpm?review=stale');
    const range = screen.getByRole('combobox', { name: 'Trend range' });
    fireEvent.change(range, { target: { value: '90' } });
    expect(url()).toContain('range=90');
    fireEvent.change(range, { target: { value: '14' } });
    expect(url()).not.toContain('range');
  });

  it('offers the way back from a picked day', () => {
    open('/cpm?review=stale&day=2026-11-05T20:00:00Z');
    fireEvent.click(screen.getByRole('button', { name: 'Back to now' }));
    expect(url()).not.toContain('day');
  });

  it('offers to clear a search that finds nothing', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(0, { rows: [] }) as never);
    open('/cpm?review=stale');
    fireEvent.change(screen.getByRole('searchbox', { name: 'Search loops' }), { target: { value: 'zz' } });
    expect(screen.getByText('No loop matches the search')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Clear search' }));
    expect((screen.getByRole('searchbox', { name: 'Search loops' }) as HTMLInputElement).value).toBe('');
  });

  it('says "Not stored for that day" for a picked day with no capability list, not an empty KPI', () => {
    vi.mocked(useFleetKpiLoops).mockReturnValue(list(0, { rows: [] }) as never);
    open('/cpm?review=capability&day=2026-11-05T20:00:00Z');
    expect(screen.getByText('Not stored for that day')).toBeTruthy();
    expect(screen.queryByText('No loop is in this KPI')).toBeNull();
  });
});
