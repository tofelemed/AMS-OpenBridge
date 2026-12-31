// @vitest-environment jsdom
// CHG-376 (loop types Phase 6B round 2a): the Overview gains "Cascade open" (only when sent), "Device health" (only with a linked
// device in scope) and "N counted on the partner loop"; each opens the list of exactly the loops it counts.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useFleetKpis } from '../kpi/useFleetKpis';
import { useHealthEffects } from '../../../hooks/useLoopRelations';
import { OperatingPicture } from './OperatingPicture';
import { deviceHealthHref } from './PairHealthCards';

vi.mock('../kpi/useFleetKpis', () => ({ useFleetKpis: vi.fn() }));
vi.mock('../../../hooks/useLoopRelations', () => ({ useHealthEffects: vi.fn() }));

const figure = (key: string, label: string, count: number, denominator = 20, denominatorLabel = 'monitored loops') =>
  ({ key, label, count, denominator, denominatorLabel, rule: 'Rule' });
const base = {
  monitored: 20, computedAt: '2026-12-19T06:00:00Z',
  kpis: [figure('stale', 'Stale', 2)],
  states: { assessed: 18, notAssessable: 0, stale: 2, neverEvaluated: 0 }, notAssessableByReason: [],
  assessed: { acceptable: 10, noFaultLimited: 0, finding: 8, symptomOnly: 0, unrecognised: 0 },
};
const effects = (loops: number, linkedLoops: number) =>
  ({ data: { total: loops, items: [], summary: { windows: loops, loops, byEffect: {}, linkedLoops } } });

const show = (scope = { site: 'hdpe', area: 'section_100' }) => render(
  <QueryClientProvider client={new QueryClient()}>
    <MemoryRouter><OperatingPicture scope={scope} windowKind="12h" /></MemoryRouter>
  </QueryClientProvider>,
);
const hrefs = () => screen.getAllByRole('link').map(l => l.getAttribute('href'));

beforeEach(() => {
  vi.mocked(useFleetKpis).mockReturnValue({ data: base, isError: false } as never);
  vi.mocked(useHealthEffects).mockReturnValue(effects(0, 0) as never);
});
afterEach(cleanup);

describe('Overview: cascade and device health', () => {
  it('a plant with no cascade and no linked device sees the cards as before', () => {
    const { container } = show();
    expect(hrefs()).toHaveLength(1);
    expect(container.querySelector('.cpm-op__count')?.textContent).toBe('20 loops monitored');
    expect(container.querySelector('.cpm-ov-cards__optional')?.childElementCount).toBe(0);
  });

  it('shows Cascade open when sent, opening its list in the same scope and window', () => {
    vi.mocked(useFleetKpis).mockReturnValue({
      data: { ...base, kpis: [...base.kpis, figure('cascade-open', 'Cascade open', 1, 1, 'measured cascades')] }, isError: false,
    } as never);
    show();
    const card = screen.getByRole('link', { name: /Cascade open/ });
    const q = new URLSearchParams(card.getAttribute('href')!.split('?')[1]);
    expect([q.get('review'), q.get('site'), q.get('area'), q.get('window')]).toEqual(['cascade-open', 'hdpe', 'section_100', '12h']);
    expect(card.textContent).toContain('100 % of 1 measured cascades');
  });

  it('names the loops counted on their partner in the monitored line, as a link to that list', () => {
    vi.mocked(useFleetKpis).mockReturnValue({
      data: { ...base, kpis: [...base.kpis, figure('counted-on-partner', 'Counted on partner loop', 2, 18, 'assessed loops')] }, isError: false,
    } as never);
    const { container } = show();
    expect(container.querySelector('.cpm-op__count')?.textContent).toBe('20 loops monitored · 2 counted on the partner loop');
    const link = screen.getByRole('link', { name: '2 counted on the partner loop' });
    expect(new URLSearchParams(link.getAttribute('href')!.split('?')[1]).get('review')).toBe('counted-on-partner');
  });

  // CHG-455: without a result in the last 24 hours nothing could be counted, so 0 would be a false all clear
  it('shows — for Device health when no result came in the last 24 hours, and a real 0 otherwise', () => {
    const at = (h: number) => new Date(Date.now() - h * 3_600_000).toISOString();
    const value = (newestResultAt: string | null | undefined, loops = 0) => {
      vi.mocked(useFleetKpis).mockReturnValue({ data: { ...base, newestResultAt }, isError: false } as never);
      vi.mocked(useHealthEffects).mockReturnValue(effects(loops, 12) as never);
      show();
      const card = screen.getByRole('link', { name: /Device health/ });
      const seen = [card.querySelector('.cpm-kpicard__value')!.textContent, card.textContent];
      cleanup();
      return seen;
    };
    expect(value(at(25))[0]).toBe('—');
    expect(value(at(25))[1]).toContain('No result in the last 24 hours');
    expect(value(null)[0]).toBe('—');
    expect(value(at(2))[0]).toBe('0');
    expect(value(undefined)[0]).toBe('0');
    expect(value(at(25), 3)[0]).toBe('3');
  });

  it('shows Device health with its denominator once a loop in scope has a device, reading the summary in the same scope', () => {
    vi.mocked(useHealthEffects).mockReturnValue(effects(3, 12) as never);
    show();
    const card = screen.getByRole('link', { name: /Device health/ });
    expect(card.textContent).toContain('25 % of 12 loops with a device');
    expect(card.getAttribute('href')).toBe(deviceHealthHref({ site: 'hdpe', area: 'section_100' }));
    expect(card.getAttribute('href')).toContain('hperiod=1d');
    expect(card.getAttribute('href')).toContain('harea=section_100');
    const q = vi.mocked(useHealthEffects).mock.calls.at(-1)![0];
    expect([q.site, q.area, q.unit, q.limit]).toEqual(['hdpe', 'section_100', undefined, 1]);
  });
});
