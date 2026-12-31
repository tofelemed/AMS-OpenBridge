// @vitest-environment jsdom
// CHG-158 (owner review): no ? on the Loop Explorer title; the loop is chosen in the band at the top, loop or not.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';

const gates = vi.hoisted(() => ({ calls: [] as unknown[][], answer: { data: undefined, isError: false, error: null } as unknown }));
vi.mock('../../hooks/useCpm', () => ({
  useCpmLoops: () => ({ data: { loops: [{ loopId: 'FIC1', tags: {}, links: [] }] }, isLoading: false, isError: false, error: null, refetch: () => {} }),
  useLatestGates: (...a: unknown[]) => { gates.calls.push(a); return gates.answer; },
}));
vi.mock('../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../cpa/siteTime')>()), siteZone: () => 'UTC' }));
vi.mock('./explorer/LoopWorkspace', () => ({ default: () => <div data-testid="workspace" />, TABS: ['Summary', 'Signals'], isNoVerdictYet: (e: { status?: number } | null) => e?.status === 404 }));
vi.mock('./explorer/summary/LoopSummaryRow', () => ({ default: () => <div data-testid="summary-row" /> }));
const scope = vi.hoisted(() => ({ active: false, hit: true }));
vi.mock('./plantScope', () => ({ useCpmScope: () => ({ active: scope.active, matches: () => scope.hit, params: {} }), loopMatchesQuery: () => true }));
vi.mock('./explorer/summary/WindowKindToggle', () => ({
  default: (p: { onChange: (k: string) => void }) => <button type="button" onClick={() => p.onChange('24h')}>to 24h</button>,
}));

import CpmExplorer from './CpmExplorer';

afterEach(() => { cleanup(); scope.active = false; scope.hit = true; gates.calls.length = 0; gates.answer = { data: undefined, isError: false, error: null }; });

describe('CpmExplorer', () => {
  it('has no ? on the page title', () => {
    render(<MemoryRouter initialEntries={['/cpm/explorer']}><CpmExplorer /></MemoryRouter>);
    expect(screen.getByRole('heading', { level: 1, name: 'Loop Explorer' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Loop Explorer' })).toBeNull();
  });

  // CHG-158: the page switch wins over a short window chosen on the Calculations tab
  it('drops the Calculations tab short window when the 12h / 24h switch is used', () => {
    const Where: React.FC = () => { const l = useLocation(); return <span data-testid="where">{l.search}</span>; };
    render(<MemoryRouter initialEntries={['/cpm/explorer?calcWindow=5m']}>
      <Routes><Route path="*" element={<><CpmExplorer /><Where /></>} /></Routes>
    </MemoryRouter>);
    fireEvent.click(screen.getByRole('button', { name: 'to 24h' }));
    const q = new URLSearchParams(screen.getByTestId('where').textContent ?? '');
    expect(q.get('window')).toBe('24h');
    expect(q.get('calcWindow')).toBeNull();
  });

  // CHG-158 (owner review): no left list before a loop is chosen; the same control as after, in the same place
  it('offers the loop control in the band at the top while no loop is chosen, and no left list', () => {
    render(<MemoryRouter initialEntries={['/cpm/explorer']}><CpmExplorer /></MemoryRouter>);
    expect(screen.queryByRole('complementary', { name: 'Loops' })).toBeNull();
    const band = screen.getByRole('region', { name: 'Loop and its controls' });
    expect(band.querySelector('.cpm-band--card') ?? (band.classList.contains('cpm-band--card') ? band : null)).toBeTruthy();
    expect(screen.getByRole('combobox', { name: 'Loop' }).getAttribute('placeholder')).toBe('Search loops');
    expect(screen.getByText('Choose a loop above to open its summary, signals, calculations and history.')).toBeTruthy();
  });

  // CHG-455: the chosen loop's own window end, left of the switch, only once it is more than 60 minutes old
  describe('last calculated (CHG-455)', () => {
    const at = (url: string) => render(<MemoryRouter initialEntries={[url]}><CpmExplorer /></MemoryRouter>).container.querySelector('.cpm-lastcalc');
    const ago = (h: number) => new Date(Date.now() - h * 3_600_000).toISOString();

    it('names the window end of the chosen loop directly before the switch once it is old', () => {
      gates.answer = { data: { windowEnd: '2026-12-30T14:15:00Z' }, isError: false, error: null };
      const text = at('/cpm/explorer?loop=fic1&window=24h')!;
      expect(text.textContent).toBe('Last calculated 30 Dec · 14:15');
      expect(text.nextElementSibling).toBe(screen.getByRole('button', { name: 'to 24h' }));
      expect(gates.calls.at(-1)!.slice(0, 2)).toEqual(['FIC1', '24h']);
      cleanup();
      gates.answer = { data: { windowEnd: ago(0.25) }, isError: false, error: null };
      expect(at('/cpm/explorer?loop=FIC1')).toBeNull();
      cleanup();
      gates.answer = { data: { windowEnd: ago(1.1) }, isError: false, error: null };
      expect(at('/cpm/explorer?loop=FIC1')!.textContent).toMatch(/^Last calculated /);
      cleanup();
      gates.answer = { data: { windowEnd: ago(0.25), lastStored: true }, isError: false, error: null };
      expect(at('/cpm/explorer?loop=FIC1')).toBeNull();
    });

    it('says No result available for a loop without a result, and nothing without a loop', () => {
      gates.answer = { data: undefined, isError: true, error: { status: 404 } };
      expect(at('/cpm/explorer?loop=FIC1')!.textContent).toBe('No result available');
      cleanup();
      gates.answer = { data: undefined, isError: false, error: null };
      expect(at('/cpm/explorer')).toBeNull();
      expect(gates.calls.at(-1)![0]).toBeUndefined();
    });
  });

  it('says No loops in this scope only when the header scope holds none', () => {
    scope.active = true;
    render(<MemoryRouter initialEntries={['/cpm/explorer']}><CpmExplorer /></MemoryRouter>);
    expect(screen.getByText('Select a loop')).toBeTruthy();
    cleanup();
    scope.hit = false;
    render(<MemoryRouter initialEntries={['/cpm/explorer']}><CpmExplorer /></MemoryRouter>);
    expect(screen.getByText('No loops in this scope')).toBeTruthy();
  });
});
