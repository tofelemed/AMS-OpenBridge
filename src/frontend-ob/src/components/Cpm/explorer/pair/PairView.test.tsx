// @vitest-environment jsdom
/**
 * CHG-333 (loop types Phase 6B round 1): Loop Explorer > Relationships, the Pair view - both loops with role and normal mode,
 * the partner opening its own Relationships tab, who leads, the cascade band; a waiting structure is one muted line; a single
 * loop shows nothing; missing engine data hides its part quietly.
 */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const nav = vi.hoisted(() => vi.fn());
const state = vi.hoisted(() => ({
  membership: { memberships: [] as unknown[], cascade: null as unknown, partnerId: null as string | null },
  latest: undefined as unknown,
  windows: [] as unknown[],
  summaries: vi.fn(),
}));
vi.mock('react-router-dom', async orig => ({ ...(await orig<typeof import('react-router-dom')>()), useNavigate: () => nav }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { type: 'button', onClick: p.onClick }, p.children),
}));
vi.mock('../../../../hooks/useLoopRelations', () => ({ useLoopMembership: () => state.membership }));
vi.mock('../../../../hooks/useLoopTypes', () => ({
  useNormalMode: (id: string) => ({ data: { loopId: id, normalMode: id === 'TIC1' ? 'AUT' : 'CAS' }, isLoading: false }),
}));
vi.mock('../../../../hooks/useCpm', () => ({ useLatestGates: () => ({ data: state.latest }) }));
vi.mock('../../../../api/cpm/gates', () => ({
  getWindowSummaries: (...a: unknown[]) => { state.summaries(...a); return Promise.resolve({ windows: state.windows }); },
}));

import { PairView } from './PairView';
import { whoLeadsLine } from './pairLogic';

const STRUCTURE = {
  structureId: 'S1', kind: 'CASCADE', status: 'CONFIRMED',
  members: [{ loopId: 'TIC1', role: 'MASTER' }, { loopId: 'FIC2', role: 'SLAVE' }],
};
const cascadeOf = (waiting = false) => ({
  structure: { ...STRUCTURE, status: waiting ? 'PROPOSED' : 'CONFIRMED' }, kind: 'CASCADE', role: 'MASTER', waiting,
  partners: [{ loopId: 'FIC2', role: 'SLAVE' }],
});

const show = (loopId = 'TIC1') => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter><PairView loopId={loopId} windowKind="12h" /></MemoryRouter>
  </QueryClientProvider>,
);

beforeEach(() => {
  state.membership = { memberships: [], cascade: null, partnerId: null };
  state.latest = undefined;
  state.windows = [];
  state.summaries.mockReset();
});
afterEach(() => { cleanup(); nav.mockReset(); });

describe('PairView', () => {
  it('shows nothing for a single loop and reads nothing', () => {
    const { container } = show();
    expect(container.textContent).toBe('');
    expect(state.summaries).not.toHaveBeenCalled();
  });

  it('shows both loops with role and normal mode; the partner opens its own Relationships tab', () => {
    const c = cascadeOf();
    state.membership = { memberships: [c], cascade: c, partnerId: 'FIC2' };
    show();
    const cards = screen.getAllByTestId('pair-member');
    expect(cards).toHaveLength(2);
    expect(cards[0].textContent).toContain('TIC1');
    expect(cards[0].textContent).toContain('This loop');
    expect(cards[0].textContent).toContain('Master (outer loop)');
    expect(cards[0].textContent).toContain('Automatic');
    expect(cards[1].textContent).toContain('Slave (inner loop)');
    expect(cards[1].textContent).toContain('Cascade');
    fireEvent.click(screen.getByRole('button', { name: 'FIC2' }));
    const href = String(nav.mock.calls[0][0]);
    expect(href).toContain('loop=FIC2');
    expect(href).toContain('tab=Relationships');
    expect(href).toContain('window=12h');
  });

  it('names who leads from the newest result and draws the cascade band from the window summaries', async () => {
    const c = cascadeOf();
    state.membership = { memberships: [c], cascade: c, partnerId: 'FIC2' };
    state.latest = { windowEnd: '2026-12-19T10:00:00Z', cascade: { who_leads: 'MASTER', who_leads_lag_s: 40 } };
    const now = Date.now();
    state.windows = [
      { windowEnd: new Date(now - 3_600_000).toISOString(), cascade: { dominant_state: 'CLOSED', closed_share: 0.97 } },
      { windowEnd: new Date(now - 2_700_000).toISOString(), cascade: { dominant_state: 'OPEN', closed_share: 0.1 } },
    ];
    show();
    expect(screen.getByText('Master leads · 40 s')).toBeTruthy();
    await waitFor(() => expect(screen.getByRole('group', { name: 'Cascade state over the last 24 hours' })).toBeTruthy());
    expect(screen.getByText('Cascade closed')).toBeTruthy();
    expect(screen.getByText('Cascade open')).toBeTruthy();
    expect(state.summaries).toHaveBeenCalledTimes(1);
    expect(state.summaries.mock.calls[0][0]).toBe('TIC1');
  });

  it('degrades quietly: no who-leads row and no band when the engine wrote no pair data', async () => {
    const c = cascadeOf();
    state.membership = { memberships: [c], cascade: c, partnerId: 'FIC2' };
    state.windows = [{ windowEnd: new Date(Date.now() - 3_600_000).toISOString(), cascade: null }];
    show();
    await waitFor(() => expect(state.summaries).toHaveBeenCalled());
    expect(screen.getAllByTestId('pair-member')).toHaveLength(2);
    expect(screen.queryByText('Who leads')).toBeNull();
    expect(screen.queryByRole('group', { name: /Cascade state/ })).toBeNull();
  });

  it('a structure waiting for confirmation is one muted line and no pair', () => {
    const c = cascadeOf(true);
    state.membership = { memberships: [c], cascade: null, partnerId: null };
    show();
    expect(screen.getByText('Cascade with FIC2 waits for confirmation. It is not used yet.')).toBeTruthy();
    expect(screen.queryAllByTestId('pair-member')).toHaveLength(0);
    expect(state.summaries).not.toHaveBeenCalled();
  });
});

describe('whoLeadsLine', () => {
  it('names the lead and its lag, the undecided case without a lag, and nothing without data', () => {
    expect(whoLeadsLine({ who_leads: 'SLAVE', who_leads_lag_s: 4.2 })?.text).toBe('Slave leads · 4.2 s');
    expect(whoLeadsLine({ who_leads: 'NOT_DECIDED', who_leads_lag_s: 12 })?.text).toBe('Not decided');
    expect(whoLeadsLine({ who_leads: 'MASTER', who_leads_lag_s: null })?.text).toBe('Master leads');
    expect(whoLeadsLine(null)).toBeNull();
    expect(whoLeadsLine({})).toBeNull();
  });
});
