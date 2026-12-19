// @vitest-environment jsdom
// CHG-335 / CHG-336 (loop types Phase 6B round 1): the window panels gain the cascade state, the partner and the device states
// for a cascade member with linked devices, and nothing at all for a loop in no structure with no device.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const state = vi.hoisted(() => ({
  cascade: null as null | { kind: string; role: string; partners: Array<{ loopId: string; role: string }> },
  typed: null as null | { kind: string; role: string; partners: Array<{ loopId: string; role: string }> },
  links: [] as Array<{ signalRole: string; validTo?: string | null }>,
  row: undefined as unknown,
  summaries: [] as unknown[],
  cw: null as unknown,
}));
vi.mock('../../../hooks/useLoopRelations', () => ({
  useLoopMembership: () => ({ memberships: [], cascade: state.cascade, typed: state.typed, partnerId: state.cascade?.partners[0]?.loopId ?? null }),
  useLoopDevices: () => ({ bySignal: new Map([['PV', [{ link: { linkId: 'l1', tagKey: 'FT2' }, device: { tagName: 'FT-2' }, health: null }]]]) }),
  useDeviceHealthHistories: (tags: string[]) => tags.map(tag => ({
    tag, isLoading: false, isError: false, rows: [{ observationId: 'o', observedAt: '2026-12-01T00:00:00Z', receivedAt: '2026-12-01T00:00:00Z', state: 'F', commLoss: false }],
  })),
}));
vi.mock('../../../hooks/useLoopTypes', () => ({ useLoopLinks: () => ({ data: state.links }) }));
vi.mock('../evidence/useWindowAt', () => ({ useWindowAt: (loop?: string) => ({ row: loop ? state.row : undefined }) }));
vi.mock('../../../api/cpm/gates', () => ({ getWindowSummaries: async () => ({ windows: state.summaries }) }));
// CHG-379: the cascade window read; null = a cplm-api without it (404), which keeps round 1's reading
vi.mock('../../../api/cpm/looptypes', async orig => ({
  ...(await orig<typeof import('../../../api/cpm/looptypes')>()),
  getCascadeWindow: async () => { if (!state.cw) throw Object.assign(new Error('not found'), { status: 404 }); return state.cw; },
}));
vi.mock('echarts-for-react', () => ({ default: () => null }));
vi.mock('../../../hooks/useCpm', () => ({
  useCpmLoops: () => ({ data: { loops: [] } }),
  useCpmTrend: () => ({ isLoading: false, data: { points: [] } }),
}));
import { WindowPairFacts } from './WindowPairFacts';
import { ReplayPairLanes, partnerOption } from './ReplayPairLanes';

afterEach(() => { cleanup(); state.cascade = null; state.typed = null; state.links = []; state.row = undefined; state.summaries = []; state.cw = null; });

const wrap = (node: React.ReactNode) => render(
  <QueryClientProvider client={new QueryClient()}><MemoryRouter>{node}</MemoryRouter></QueryClientProvider>);
const START = '2026-12-01T00:00:00Z';
const END = '2026-12-01T12:00:00Z';

describe('WindowPairFacts', () => {
  it('adds nothing for a loop in no structure and with no device', () => {
    const { container } = wrap(<WindowPairFacts loopId="TIC9" kind="12h" windowStart={START} windowEnd={END} />);
    expect(container.textContent).toBe('');
  });

  it('shows the cascade state shares, the partner and the device states for a cascade member', async () => {
    state.cascade = { kind: 'CASCADE', role: 'MASTER', partners: [{ loopId: 'FIC2', role: 'SLAVE' }] };
    state.links = [{ signalRole: 'PV' }];
    state.row = { cascade: { state_shares: { CLOSED: 0.9, OPEN: 0.1 } } };
    wrap(<WindowPairFacts loopId="TIC1" kind="12h" windowStart={START} windowEnd={END} />);
    expect((await screen.findByTestId('window-cascade')).textContent).toMatch(/Cascade closed 90 % · Cascade open 10 %/);
    const partner = screen.getByText(/FIC2/).closest('a')!;
    expect(partner.getAttribute('href')).toMatch(/^\/trend\?loop=FIC2&from=2026-12-01T00%3A00%3A00.000Z&to=2026-12-01T12%3A00%3A00.000Z$/);
    expect(screen.getByText('PV · FT-2')).toBeTruthy();
    expect(screen.getByText('F Failure')).toBeTruthy();
  });

  it('CHG-388: a feedforward member shows the window figures from the row\'s structure object, nothing without it', () => {
    state.typed = { kind: 'FEEDFORWARD', role: 'SLAVE', partners: [{ loopId: 'FIC9', role: 'FF_INPUT' }] };
    state.row = { structure: { kind: 'FEEDFORWARD', signal_state: 'OK', ff_explained_share: 0.45, feedback_effort_factor: 0.6 } };
    wrap(<WindowPairFacts loopId="TIC5" kind="12h" windowStart={START} windowEnd={END} />);
    const block = screen.getByTestId('window-structure');
    expect(block.textContent).toContain('Feedforward');
    expect(block.textContent).toContain('45 %');
    cleanup();
    state.row = {};
    wrap(<WindowPairFacts loopId="TIC5" kind="12h" windowStart={START} windowEnd={END} />);
    expect(screen.queryByTestId('window-structure')).toBeNull();
  });

  it('never reads a cascade for a short window: no shares row', () => {
    state.cascade = { kind: 'CASCADE', role: 'SLAVE', partners: [{ loopId: 'TIC1', role: 'MASTER' }] };
    state.row = { cascade: { state_shares: { CLOSED: 1 } } };
    wrap(<WindowPairFacts loopId="FIC2" kind="15m" windowStart={START} windowEnd={END} />);
    // the panel asks for the window's row only on 12 h / 24 h, so the shares row stays out
    expect(screen.queryByTestId('window-cascade')).toBeNull();
    expect(screen.getByText('Partner signals')).toBeTruthy();
  });
});

describe('ReplayPairLanes', () => {
  it('adds nothing for a loop in no structure and with no device', () => {
    const { container } = wrap(<ReplayPairLanes loopId="TIC9" kind="12h" windowStart={START} windowEnd={END} cursorTs={null} timeZone="UTC" />);
    expect(container.textContent).toBe('');
  });

  it('shows the partner section and, once read, the cascade band', async () => {
    state.cascade = { kind: 'CASCADE', role: 'MASTER', partners: [{ loopId: 'FIC2', role: 'SLAVE' }] };
    state.summaries = [{ windowEnd: '2026-12-01T11:45:00Z', cascade: { dominant_state: 'OPEN', closed_share: 0.2 } },
      { windowEnd: END, cascade: { dominant_state: 'OPEN', closed_share: 0.1 } }];
    wrap(<ReplayPairLanes loopId="TIC1" kind="12h" windowStart={START} windowEnd={END} cursorTs={null} timeZone="UTC" />);
    expect(screen.getByTestId('partner-replay').textContent).toMatch(/Partner loop\s*FIC2\s*slave/i);
    expect(screen.getByText('No samples for FIC2 in this window.')).toBeTruthy();
    expect(await screen.findByText('Cascade')).toBeTruthy();
    expect(screen.getAllByText('Cascade open').length).toBeGreaterThan(0);
  });

  it('holds the partner chart to the window range', () => {
    const o = partnerOption([{ ts: 5, pv: 1 }], 5, '', 'UTC', { from: 0, to: 10 }) as { xAxis: { min: number; max: number } };
    expect([o.xAxis.min, o.xAxis.max]).toEqual([0, 10]);
  });
});

describe('round 2a: the cascade window read (CHG-379)', () => {
  const runs = [{ from_ms: Date.parse(START), to_ms: Date.parse('2026-12-01T09:00:00Z'), state: 'CLOSED' },
    { from_ms: Date.parse('2026-12-01T09:00:00Z'), to_ms: Date.parse(END), state: 'OPEN_SLAVE_MANUAL' }];

  it('Window Inspector: the closed-time words, the partner finding and the state runs of the window', async () => {
    state.cascade = { kind: 'CASCADE', role: 'MASTER', partners: [{ loopId: 'FIC2', role: 'SLAVE' }] };
    state.cw = {
      loopId: 'TIC1', windowKind: '12h', cascade: { state_shares: { CLOSED: 0.75, OPEN_SLAVE_MANUAL: 0.25 } }, stateSegments: runs,
      partner: { loopId: 'FIC2', diagnosis: 'INSUFFICIENT_DATA' },
    };
    wrap(<WindowPairFacts loopId="TIC1" kind="12h" windowStart={START} windowEnd={END} />);
    expect((await screen.findByTestId('window-cascade')).textContent).toMatch(/Mostly closed \(75 %\)/);
    expect(await screen.findByText('Slave in manual')).toBeTruthy();
    expect(screen.getByText('States')).toBeTruthy();
    expect(screen.getByTitle('FIC2: its result for the same window.').textContent).toMatch(/^ · .+/);
  });

  it('Replay: the band draws the runs, not one mark per window', async () => {
    state.cascade = { kind: 'CASCADE', role: 'MASTER', partners: [{ loopId: 'FIC2', role: 'SLAVE' }] };
    state.cw = { loopId: 'TIC1', windowKind: '12h', stateSegments: runs };
    state.summaries = [{ windowEnd: END, cascade: { dominant_state: 'OPEN', closed_share: 0.1 } }];
    wrap(<ReplayPairLanes loopId="TIC1" kind="12h" windowStart={START} windowEnd={END} cursorTs={null} timeZone="UTC" />);
    expect(await screen.findByText('Slave in manual')).toBeTruthy();
    expect(screen.getByText('Cascade closed')).toBeTruthy();
    expect(screen.queryByText('Cascade open')).toBeNull();
  });
});
