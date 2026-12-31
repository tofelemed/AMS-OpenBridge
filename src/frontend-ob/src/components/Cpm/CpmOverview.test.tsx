// CHG-177 (owner review, Overview v2, the approved sample docs/theme/redesign/samples/overview-v2-proposal.html and the
// answers of 12 Nov 2026): one grid; How to read beside 12h | 24h in three titled parts (it took the page-foot Calculation
// basis and the chart's ?); no page foot, no Top-priority finding, no empty "Select a loop" panel; the chosen loop beside
// the queue rows, or under the one-line queue at full width when it comes from ?loop=; a missing loop is one line;
// Recent events last.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { CpmRankedLoop } from '../../api/cpmApi';

const { rankingsHook, loopHook, kpisHook } = vi.hoisted(() => ({ rankingsHook: vi.fn(), loopHook: vi.fn(), kpisHook: vi.fn() }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: ({ children, onClick }: { children?: React.ReactNode; onClick?: () => void }) =>
    <button type="button" onClick={() => onClick?.()}>{children}</button>,
}));
vi.mock('../../hooks/useCpm', () => ({
  useFleetRankings: (...a: unknown[]) => rankingsHook(...a),
  useCpmLoop: (id: string | undefined) => loopHook(id),
}));
vi.mock('./kpi/useFleetKpis', () => ({ useFleetKpis: (...a: unknown[]) => kpisHook(...a) }));
vi.mock('./plantScope', () => ({
  useCpmScope: () => ({ site: '', area: '', unit: '', active: false, params: {}, matches: () => true, set: () => undefined }),
}));
vi.mock('./overview/OperatingPicture', () => ({ default: () => <div data-testid="cards" /> }));
vi.mock('./overview/LoopFocus', () => ({ default: ({ loopId }: { loopId: string }) => <section data-testid="focus">{loopId}</section> }));
vi.mock('./overview/RecentEvents', () => ({ default: () => <section data-testid="events" /> }));

vi.mock('../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../cpa/siteTime')>()), siteZone: () => 'UTC' }));

import { CpmOverview } from './CpmOverview';

const loop = (id: string): CpmRankedLoop => ({
  rank: 1, loopId: id, displayName: `Loop ${id}`, site: 'hdpe', area: 'section_400', unit: null, loopType: 'FIC', criticality: 'high',
  windowEnd: '2026-11-12T07:00:00Z', diagnosis: 'CONFIRMED_OSCILLATION', severity: 'HIGH', confidence: 1,
  metrics: { effortRatio: null, triangularity: null, horchOddness: null, acfPeriodS: null, goodErrorPct: 0.41, mae: 1 },
  observabilityFlags: [], leadingHypothesis: null, priority: 'HIGH', ackState: null,
} as unknown as CpmRankedLoop);
const KPIS = {
  basis: { windowKind: '12h', freshSeconds: 3600, normalModeMin: 0.95, saturationMax: 0.1, g0CompletenessMin: 0.95, g0BadQualityMax: 0.5,
    findingBands: ['SUSPECTED', 'CONFIRMED'], symptomBands: [], noFaultCodes: [], reference: '' },
  monitored: 241, kpis: [],
};
const ranked = (loops: CpmRankedLoop[], shelvedCount = 0) =>
  rankingsHook.mockReturnValue({ data: { loops, shelvedCount }, isLoading: false, isError: false, error: null, refetch: vi.fn() });

beforeEach(() => {
  ranked([]);
  loopHook.mockReturnValue({ data: undefined, isLoading: false });
  kpisHook.mockReturnValue({ data: KPIS, isError: false });
});
afterEach(cleanup);

const Where = () => <output data-testid="where">{useLocation().pathname + useLocation().search}</output>;
const show = (url = '/cpm') => render(<MemoryRouter initialEntries={[url]}><CpmOverview /><Where /></MemoryRouter>);
const work = (c: HTMLElement) => c.querySelector('.cpm-ov-work')!;

describe('Overview v2 (CHG-177)', () => {
  it('has no page foot: no Calculation basis and no Configuration & coverage', () => {
    const { container } = show();
    expect(screen.queryByText('Calculation basis')).toBeNull();
    expect(screen.queryByText(/Configuration & coverage/)).toBeNull();
    expect(container.querySelector('footer')).toBeNull();
  });

  it('has no Top-priority finding, even with rows', () => {
    ranked([loop('FIC10301')]);
    show();
    expect(screen.queryByText('Top-priority finding')).toBeNull();
  });

  it('puts How to read top right, before 12h | 24h', () => {
    const { container } = show();
    const actions = container.querySelector('.cpm-workspace-header__actions')!;
    const howTo = within(actions as HTMLElement).getByRole('button', { name: 'How to read' });
    const toggle = within(actions as HTMLElement).getByRole('group', { name: 'Fused evaluation window' });
    expect(howTo.compareDocumentPosition(toggle) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  // CHG-455: only when the results stopped, left of How to read; a failed refresh keeps the review list
  it('says when the figures were calculated once they are old, left of How to read', () => {
    kpisHook.mockReturnValue({ data: { ...KPIS, pictureAt: '2026-12-30T14:15:00Z', lastPicture: true }, isError: false });
    const { container } = show();
    const text = container.querySelector('.cpm-lastcalc')!;
    expect(text.textContent).toBe('Last calculated 30 Dec · 14:15');
    expect(text.nextElementSibling).toBe(screen.getByRole('button', { name: 'How to read' }));
  });

  it('says nothing about the time while the results are current', () => {
    kpisHook.mockReturnValue({ data: { ...KPIS, pictureAt: new Date(Date.now() - 20 * 60_000).toISOString(), lastPicture: false }, isError: false });
    expect(show().container.querySelector('.cpm-lastcalc')).toBeNull();
  });

  it('keeps the review rows and the chosen loop when a refresh fails', () => {
    rankingsHook.mockReturnValue({ data: { loops: [loop('FIC10301')], shelvedCount: 0 }, isLoading: false, isError: true, error: new Error('boom'), refetch: vi.fn() });
    const { container } = show();
    expect(container.querySelectorAll('.cpm-queue-row')).toHaveLength(1);
    expect(screen.queryByText('Priority queue unavailable')).toBeNull();
    expect(work(container).className).not.toContain('cpm-ov-work--solo');
  });

  it('hands the review list its own picture', () => {
    rankingsHook.mockReturnValue({ data: { loops: [], shelvedCount: 0, pictureAt: '2026-12-30T14:15:00Z', lastPicture: true }, isLoading: false, isError: false, error: null, refetch: vi.fn() });
    show();
    expect(screen.getByText('No findings')).toBeTruthy();
  });

  it('How to read holds the cards, the findings, the queue and the trend, in four titled parts', () => {
    show();
    fireEvent.click(screen.getByRole('button', { name: 'How to read' }));
    const dialog = screen.getByRole('dialog', { name: 'How to read' });
    expect(within(dialog).getAllByRole('heading', { level: 3 }).map(h => h.textContent)).toEqual(['The cards', 'Findings', 'Loops requiring review', 'The trend']);
    const text = dialog.textContent ?? '';
    expect(text).toContain('Each monitored loopCounted once, from its newest 12h result, at most 60 min old. When data stops, the cards keep the last complete picture.');
    expect(text).toContain('In auto modeAUTO / CASCADE ≥ 95 % of the window.');
    expect(text).toContain('Saturated / at limitOP fully open or closed > 10 % of the window.');
    // CHG-456 / CHG-457: how a finding is counted
    expect([...within(dialog).getByRole('region', { name: 'Findings' }).querySelectorAll('.cpm-howto__row')].map(r => [...r.children].map(c => c.textContent))).toEqual([
      ['Finding', 'Suspected or confirmed: evidence score 75 or more, and seen in 2 of the last 3 complete windows within 4 days. Windows with missing data or in manual are skipped.'],
      ['Detected', 'Weaker, or seen in one window so far. Shown as "+N detected".'],
      ['Oscillating', 'At least 3 regular periods, and the valve moves. Slower than about 50 minutes: suspected at most; slower than about 75 minutes: detected at most.'],
      ['Excessive actuator effort', 'The valve moves at least 6 times as much as the PV, both in % of their range.'],
      ['Valve at its limit', 'For more than half of the window: no oscillation, sticking or effort finding. The loop is under Saturated / at limit.'],
    ]);
    expect(text).toContain('OrderPriority (loop criticality × finding severity), then time outside the good-error band, then how long the condition has persisted, then evidence score.');
    expect(text).toContain('Shelved loopsLeft out; listed in Loop Events.');
    expect(text).toContain('Shaded bandThe lowest-to-highest PV inside each plotted point.');
  });

  it('with an empty queue and no loop chosen, draws no chosen-loop panel and no Select a loop', () => {
    const { container } = show();
    expect(screen.queryByTestId('focus')).toBeNull();
    expect(screen.queryByText('Select a loop')).toBeNull();
    expect(work(container).children).toHaveLength(1);
  });

  it('with an empty queue and ?loop=, the chosen loop takes the full width under the queue line', () => {
    loopHook.mockImplementation((id: string | undefined) => ({ data: id ? { loopId: 'FIC10301', displayName: 'Flow controller' } : undefined, isLoading: false }));
    const { container } = show('/cpm?loop=fic10301');
    expect(screen.getByTestId('focus').textContent).toBe('FIC10301');
    expect(work(container).className).toContain('cpm-ov-work--solo');
    expect(work(container).lastElementChild).toBe(screen.getByTestId('focus'));
  });

  it('with rows, the top row is chosen by default and sits beside the rows', () => {
    ranked([loop('FIC10301'), loop('PIC40102')]);
    const { container } = show();
    expect(screen.getByTestId('focus').textContent).toBe('FIC10301');
    expect(work(container).className).not.toContain('cpm-ov-work--solo');
  });

  it('a row click chooses that loop, kept in ?loop=', () => {
    ranked([loop('FIC10301'), loop('PIC40102')]);
    const { container } = show();
    fireEvent.click(container.querySelectorAll('.cpm-queue-row')[1].querySelector('.cpm-pill')!);
    expect(screen.getByTestId('focus').textContent).toBe('PIC40102');
    expect(screen.getByTestId('where').textContent).toBe('/cpm?loop=PIC40102');
  });

  it('a loop that does not exist gives one line', () => {
    const { container } = show('/cpm?loop=ZZZ999');
    expect(container.querySelector('.cpm-empty-line')!.textContent).toBe('No loop ZZZ999');
    expect(screen.queryByRole('button', { name: 'Open Performance' })).toBeNull();
    expect(container.querySelector('.cpm-empty')).toBeNull();
  });

  it('View all opens Performance on Needs attention, carrying the window', () => {
    show('/cpm?window=24h');
    fireEvent.click(screen.getByRole('button', { name: 'View all →' }));
    expect(screen.getByTestId('where').textContent).toBe('/cpm/performance?window=24h&rows=attention');
  });

  it('lays the page out as the cards, the queue with the chosen loop, then Recent events last', () => {
    ranked([loop('FIC10301')]);
    const { container } = show();
    const parts = [...container.querySelector('.cpm-screen')!.children];
    expect(parts.map(e => e.getAttribute('data-testid') ?? e.className.split(' ')[0])).toEqual(['cpm-workspace-header', 'cards', 'cpm-ov-work', 'events']);
  });
});
