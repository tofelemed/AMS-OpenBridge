// @vitest-environment jsdom
// CHG-337 (loop types Phase 6B round 1): the cascade block of a System Response event, and the model pair on the Models tab.
// Both show nothing for a loop in no cascade, and the pair degrades to one muted line without a record.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';

const { state } = vi.hoisted(() => ({ state: { cascade: null as unknown, pair: {} as Record<string, unknown>, defaults: undefined as unknown } }));
vi.mock('../../../../hooks/useLoopRelations', () => ({
  useLoopMembership: () => ({ cascade: state.cascade }),
  useCascadeResponse: () => state.pair,
  useRoleDefaults: () => ({ data: state.defaults }),
}));

import { CascadeEventBlock } from './CascadeEventBlock';
import { PairModelsCard } from './PairModelsCard';

const inRouter = (node: React.ReactNode) => render(<MemoryRouter>{node}</MemoryRouter>);
afterEach(cleanup);

describe('CascadeEventBlock', () => {
  it('shows nothing for an event with no cascade object', () => {
    const { container } = inRouter(<CascadeEventBlock result={{ event_id: 'e' }} />);
    expect(container.textContent).toBe('');
  });

  it('says the model, the partner as a link, the input, both moments and the closed share', () => {
    inRouter(<CascadeEventBlock result={{ cascade: {
      model: 'INNER', role: 'SLAVE', partner_loop_id: 'LT_TIC10101', input: 'OWN_OUTPUT', reference: 'REMOTE',
      own_mode_at_start: 'CAS', partner_mode_at_start: 'AUT', state_at_start: 'CLOSED',
      own_mode_at_end: 'AUT', partner_mode_at_end: 'UNKNOWN', state_at_end: 'OPEN', closed_share: 0.82,
    } }} />);
    const block = screen.getByRole('region', { name: 'Cascade' });
    expect(block.textContent).toContain('Inner model (slave)');
    expect(within(block).getByRole('link', { name: 'LT_TIC10101' }).getAttribute('href')).toBe('/cpm/response?loop=LT_TIC10101');
    expect(block.textContent).toContain('Own output · Set point from the master');
    expect(block.textContent).toContain('Cascade closed');
    expect(block.textContent).toContain('This loop Cascade · partner Automatic');
    expect(block.textContent).toContain('Cascade open');
    expect(block.textContent).toContain('This loop Automatic · partner —');
    expect(block.textContent).toContain('82 % of the event');
  });
});

const record = (over: Record<string, unknown> = {}) => ({
  pairRecordId: 'p', structureId: 's1', masterLoopId: 'LT_TIC10101', slaveLoopId: 'LT_FIC10102', speedRatio: 6.2, speedRatioState: 'GOOD',
  speedRatioReason: null, speedRatioBasis: 'MODEL', ratioLowerBound: null, thresholds: { good: 4, preferred: 10, poorMax: 3 }, computedAtMs: Date.UTC(2026, 11, 18, 8),
  purpose: 'LIVE',
  inner: { loopId: 'LT_FIC10102', family: 'FOPDT', deadTimeS: 2, timeConstantS: 8, effectiveTimeS: 10, effectiveTimeBasis: 'DEAD_TIME_PLUS_LAGS', modelState: 'VALIDATED', t0Ms: Date.UTC(2026, 11, 18, 6) },
  outer: { loopId: 'LT_TIC10101', family: 'SOPDT', deadTimeS: 20, timeConstantS: 40, effectiveTimeS: 62, effectiveTimeBasis: 'DEAD_TIME_PLUS_LAGS', modelState: 'CANDIDATE', t0Ms: Date.UTC(2026, 11, 18, 7) },
  ...over,
});

describe('PairModelsCard', () => {
  beforeEach(() => {
    state.cascade = { structure: { structureId: 's1' }, kind: 'CASCADE', role: 'MASTER', waiting: false, partners: [{ loopId: 'LT_FIC10102', role: 'SLAVE' }] };
    state.pair = { data: { structureId: 's1', latest: record(), history: [] }, isLoading: false, isError: false };
    state.defaults = undefined;
  });

  it('shows nothing for a loop in no cascade', () => {
    state.cascade = null;
    const { container } = inRouter(<PairModelsCard loopId="FIC1" timeZone="UTC" />);
    expect(container.textContent).toBe('');
  });

  it('shows the inner and outer models side by side and the ratio with its band', () => {
    inRouter(<PairModelsCard loopId="LT_TIC10101" timeZone="UTC" />);
    const inner = screen.getByRole('group', { name: 'Inner model' });
    const outer = screen.getByRole('group', { name: 'Outer model' });
    expect(inner.textContent).toContain('First order with dead time');
    expect(inner.textContent).toContain('10 s');
    expect(inner.textContent).toContain('Dead time plus time constants');
    expect(within(inner).getByRole('link', { name: 'LT_FIC10102' }).getAttribute('href')).toBe('/cpm/response?loop=LT_FIC10102&tab=models');
    expect(within(outer).queryByRole('link')).toBeNull();     // this loop's own side
    expect(outer.textContent).toContain('62 s');
    const card = screen.getByRole('region', { name: 'Model pair' });
    expect(card.textContent).toContain('6.2');
    expect(card.textContent).toContain('Good');
    expect(card.textContent).toContain('Good from 4 · preferred 10 · too close at or below 3');
  });

  it('not resolvable: the reason in words and the lower bound', () => {
    state.pair = { data: { structureId: 's1', latest: record({ speedRatio: null, speedRatioState: 'NOT_RESOLVABLE', speedRatioReason: 'SAMPLES_TOO_SLOW', ratioLowerBound: 7.5, outer: null }), history: [] } };
    inRouter(<PairModelsCard loopId="LT_TIC10101" timeZone="UTC" />);
    const card = screen.getByRole('region', { name: 'Model pair' });
    expect(card.textContent).toContain('Not resolvable');
    expect(card.textContent).toContain('Samples too slow to tell the two speeds apart');
    expect(card.textContent).toContain('At least 7.5');
    expect(screen.getByRole('group', { name: 'Outer model' }).textContent).toContain('No model yet');
  });

  it('no record yet, or a 404: one muted line', () => {
    state.pair = { data: { structureId: 's1', latest: null, history: [] }, isLoading: false };
    inRouter(<PairModelsCard loopId="LT_TIC10101" timeZone="UTC" />);
    expect(screen.getByRole('region', { name: 'Model pair' }).textContent).toContain('No model pair yet');
    cleanup();
    state.pair = { data: undefined, isLoading: false, isError: true };
    inRouter(<PairModelsCard loopId="LT_TIC10101" timeZone="UTC" />);
    expect(screen.getByRole('region', { name: 'Model pair' }).textContent).toContain('No model pair yet');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
