// @vitest-environment jsdom
/** Relationships: each linked loop opens its own Relationships tab; lineage is a closed disclosure; the G13 text is behind a ?. */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../api/cpmApi';

const nav = vi.hoisted(() => vi.fn());
vi.mock('react-router-dom', async orig => ({ ...(await orig<typeof import('react-router-dom')>()), useNavigate: () => nav }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { type: 'button', onClick: p.onClick }, p.children),
}));
vi.mock('../../../hooks/useCpm', () => ({
  useCpmCalculations: () => ({ data: { gates: [{ observedInResults: true }], engine: 'Flink' } }),
  useLatestGates: () => ({ data: { metadata: { calculationVersion: '2.9' } } }),
}));

// CHG-333: a loop in no structure gains nothing (the Pair view has its own test, ./pair/PairView.test.tsx)
vi.mock('../../../hooks/useLoopRelations', () => ({ useLoopMembership: () => ({ memberships: [], cascade: null, partnerId: null }) }));

import { RelationshipsTab } from './RelationshipsTab';

afterEach(() => { cleanup(); nav.mockReset(); });

const loop = (links: unknown[]) => ({ loopId: 'L1', tags: { PV: 'a' }, links } as unknown as CpmLoop);
const tab = (l: CpmLoop) => render(<MemoryRouter><RelationshipsTab loop={l} /></MemoryRouter>);

describe('RelationshipsTab', () => {
  it('opens the Relationships tab of a linked loop', () => {
    tab(loop([{ relType: 'PEER', toLoopId: 'L2', origin: 'asset-model' }]));
    fireEvent.click(screen.getByRole('button', { name: 'L2' }));
    const href = String(nav.mock.calls[0][0]);
    expect(href).toContain('/cpm/explorer');
    expect(href).toContain('loop=L2');
    expect(href).toContain('tab=Relationships');
  });

  it('keeps the lineage in a disclosure that starts closed', () => {
    const { container } = tab(loop([]));
    const d = container.querySelector('details');
    expect(d).toBeTruthy();
    expect(d!.open).toBe(false);
    expect(d!.textContent).toContain('UNS signals');
  });

  it('keeps the G13 explanation behind a ? and offers the Loop Registry when there are no links', () => {
    tab(loop([]));
    expect(screen.queryByText('Peer topology (G13)')).toBeNull();
    expect(screen.queryByText(/Create asset relationships, then republish evidence/)).toBeNull();
    expect(screen.getByRole('button', { name: 'Peer topology (G13)' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Loop Registry →' }));
    expect(String(nav.mock.calls[0][0])).toContain('/cpm/registry');
  });

  // CHG-203: the old button name went; the links come from the plant model and reach the analysis through Resend to analysis
  it('says in one plain sentence where links come from and names Resend to analysis', () => {
    tab(loop([]));
    fireEvent.click(screen.getByRole('button', { name: 'Peer topology (G13)' }));
    expect(screen.getByText('Link this loop’s interacting loops in the plant model, then use Resend to analysis on its Loop Registry page.')).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/republish|Re-project/i);
  });

  it('names no engine and no calculation version in the lineage (CHG-184)', () => {
    const { container } = tab(loop([]));
    const d = container.querySelector('details')!;
    expect(d.textContent).toContain('1 gates (1 observed)');
    expect(d.textContent).not.toMatch(/Flink|calc 2\.9/);
  });

  it('CHG-333: a loop in no structure shows no Pair view', () => {
    tab(loop([]));
    expect(screen.queryByTestId('pair-view')).toBeNull();
    expect(screen.queryByRole('heading', { name: 'Pair' })).toBeNull();
  });
});
