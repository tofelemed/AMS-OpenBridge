// @vitest-environment jsdom
/**
 * CHG-331 / CHG-332 (loop types Phase 6B round 1): the shared loop-type rules and the loop header's structure part.
 */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ControlStructure } from '../../../api/cpm/structures';
import type { InstrumentLink } from '../../../api/cpm/instruments';
import { devicesBySignal, membershipsOf } from '../../../hooks/useLoopRelations';
import { cascadeSegments, deviceSegments } from './stateSegments';
import { partnerHref } from './LoopTypeParts';
import { LoopStructureHeader } from './LoopStructureHeader';
import { causeWords, cascadeStateTone, cascadeStateWord } from './cascadeWords';

const S = (over: Partial<ControlStructure>): ControlStructure => ({
  structureId: 's1', kind: 'CASCADE', name: 'c', status: 'CONFIRMED', validFrom: '2026-12-01T00:00:00Z', createdBy: 'admin',
  createdAt: '2026-12-01T00:00:00Z', updatedAt: '2026-12-01T00:00:00Z',
  members: [{ loopId: 'LT_TIC10101', role: 'MASTER' }, { loopId: 'LT_FIC10102', role: 'SLAVE' }], ...over,
});

const structures: ControlStructure[] = [
  S({}),
  S({ structureId: 's2', kind: 'RATIO', status: 'PROPOSED', members: [{ loopId: 'LT_FIC10102', role: 'RATIO_SLAVE' }, { loopId: 'X', role: 'WILD_FLOW' }] }),
  S({ structureId: 's3', status: 'RETIRED', validTo: '2026-12-02T00:00:00Z' }),
];

vi.mock('../../../api/cpm/structures', () => ({ listStructures: () => Promise.resolve(structures) }));
vi.mock('../../../api/cpm/gates', () => ({
  getLatestGates: () => Promise.resolve({ windowEnd: '2026-12-19T06:00:00Z', cascade: { dominant_state: 'OPEN', state_shares: { CLOSED: 0.4 } } }),
}));

afterEach(cleanup);

describe('membershipsOf', () => {
  it('lists open memberships, confirmed first, case-insensitively, and drops ended ones', () => {
    const m = membershipsOf(structures, 'lt_fic10102');
    expect(m.map(x => [x.kind, x.role, x.waiting])).toEqual([['CASCADE', 'SLAVE', false], ['RATIO', 'RATIO_SLAVE', true]]);
    expect(m[0].partners).toEqual([{ loopId: 'LT_TIC10101', role: 'MASTER' }]);
    expect(membershipsOf(structures, 'OTHER')).toEqual([]);
  });
});

describe('devicesBySignal', () => {
  const link = (over: Partial<InstrumentLink>): InstrumentLink => ({
    linkId: 'l1', loopId: 'L', signalRole: 'pv', tagKey: 'PT1', linkKind: 'PRIMARY', validFrom: '2026-12-01T00:00:00Z',
    origin: 'MANUAL', createdBy: 'a', createdAt: '2026-12-01T00:00:00Z', ...over,
  });
  it('keeps links in force now, by upper-case role, with the device state', () => {
    const m = devicesBySignal(
      [link({}), link({ linkId: 'l2', validTo: '2026-12-02T00:00:00Z' }), link({ linkId: 'l3', signalRole: 'VP', tagKey: 'ZV1' })],
      [{ device: { tagKey: 'PT1', tagName: 'PT-1' }, health: { state: 'F', noComm: false } }],
      Date.parse('2026-12-19T00:00:00Z'));
    expect(m.get('PV')?.map(d => [d.link.linkId, d.health?.state])).toEqual([['l1', 'F']]);
    expect(m.get('VP')?.[0].device).toBeNull();
  });
});

describe('state segments', () => {
  const range = { from: Date.parse('2026-12-19T00:00:00Z'), to: Date.parse('2026-12-19T02:00:00Z') };
  it('marks a cascade state at each window end, merges equal neighbours, skips windows without cascade', () => {
    const segs = cascadeSegments([
      { windowEnd: '2026-12-19T00:30:00Z', cascade: { dominant_state: 'CLOSED', closed_share: 0.97 } },
      { windowEnd: '2026-12-19T00:45:00Z', cascade: { dominant_state: 'CLOSED' } },
      { windowEnd: '2026-12-19T01:00:00Z', cascade: { dominant_state: 'OPEN_SLAVE_MANUAL' } },
      { windowEnd: '2026-12-19T01:15:00Z', cascade: null },
    ], range);
    expect(segs.map(s => [s.label, s.tone, new Date(s.startMs).toISOString().slice(11, 16), new Date(s.endMs).toISOString().slice(11, 16)]))
      .toEqual([['Cascade closed', 'muted', '00:15', '00:45'], ['Slave in manual', 'warn', '00:45', '01:00']]);
    expect(segs[0].detail).toContain('97 %');
  });
  it('runs device states until the next row, keeps the last real state under No comm', () => {
    const segs = deviceSegments([
      { observationId: 'b', observedAt: '2026-12-19T01:00:00Z', receivedAt: 'x', state: null, commLoss: true },
      { observationId: 'a', observedAt: '2026-12-19T00:30:00Z', receivedAt: 'x', state: 'F', commLoss: false, faultCode: '50' },
    ], range, range.to);
    expect(segs.map(s => [s.label, s.tone])).toEqual([['F Failure', 'bad'], ['F Failure · No comm', 'bad']]);
    expect(segs[1].endMs).toBe(range.to);
  });
});

describe('words and partnerHref', () => {
  it('names states and causes plainly', () => {
    expect(cascadeStateWord('PRIMARY_DIRECT')).toBe('Master drives the valve');
    expect(cascadeStateWord(null)).toBe('Cascade state unknown');
    expect(cascadeStateTone('CLOSED')).toBe('plain');
    expect(cascadeStateTone('OPEN')).toBe('warn');
    expect(causeWords('SLAVE_VALVE', 'LT_FIC10102')).toBe('Slave valve (LT_FIC10102)');
  });
  it('swaps the loop in the path or the query only as a whole id', () => {
    expect(partnerHref('/cpm/explorer', '?loop=LT_TIC10101&tab=Signals', 'LT_TIC10101', 'LT_FIC10102')).toBe('/cpm/explorer?loop=LT_FIC10102&tab=Signals');
    expect(partnerHref('/cpm/config/loops/LT_TIC10101', '', 'LT_TIC10101', 'B')).toBe('/cpm/config/loops/B');
    expect(partnerHref('/x', '?loop=LT_TIC101012', 'LT_TIC10101', 'B')).toBe('/x?loop=LT_TIC101012');
  });
});

describe('LoopStructureHeader', () => {
  const renderIt = (loopId: string, onLoop = vi.fn()) => render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={[`/cpm/explorer?loop=${loopId}`]}><LoopStructureHeader loopId={loopId} onLoop={onLoop} /></MemoryRouter>
    </QueryClientProvider>,
  );

  it('shows the role, the partner (switching the page) and the cascade state now', async () => {
    const onLoop = vi.fn();
    renderIt('LT_TIC10101', onLoop);
    expect(await screen.findByText('Cascade · master')).toBeTruthy();
    // CHG-376: the one closed-time rule (closed 40 % of the known time, mostly open)
    expect(await screen.findByText('Cascade open (closed 40 %)')).toBeTruthy();
    fireEvent.click(screen.getByRole('link', { name: 'LT_FIC10102' }));
    expect(onLoop).toHaveBeenCalledWith('LT_FIC10102');
  });

  it('shows nothing for a single loop, and nothing without a query client', async () => {
    const { container } = renderIt('SINGLE01');
    await new Promise(r => setTimeout(r, 20));
    expect(container.textContent).toBe('');
    const bare = render(<MemoryRouter><LoopStructureHeader loopId="LT_TIC10101" onLoop={() => {}} /></MemoryRouter>);
    expect(bare.container.textContent).toBe('');
  });
});
