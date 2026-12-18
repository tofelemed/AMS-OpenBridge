// @vitest-environment jsdom
// CHG-335 (loop types Phase 6B round 1): the Investigation result's cause names the loop and the device; nothing for a loop in
// no cascade.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { CpmGateMatrix } from '../../../api/cpm/gates';
import type { CpmCascade } from '../../../api/cpm/looptypes';

const devices = vi.hoisted(() => ({ map: new Map<string, unknown[]>() }));
vi.mock('../../../hooks/useLoopRelations', () => ({
  useLoopDevices: () => ({ bySignal: devices.map, links: [], isLoading: false, isError: false }),
}));
import { PairCauseLines } from './PairCauseLines';

afterEach(() => { cleanup(); devices.map = new Map(); });

const matrix = (cascade: Partial<CpmCascade> | null, o: Partial<CpmGateMatrix> = {}) =>
  ({ loopId: 'TIC1', diagnosis: 'EXCLUDED_COUNTED_ON_PARTNER', observabilityFlags: [], cascade, ...o }) as unknown as CpmGateMatrix;

const mount = (m: CpmGateMatrix, onLoop = vi.fn()) => {
  const qc = new QueryClient();
  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={['/cpm/investigation?loop=TIC1&tab=Result']}>
        <dl><PairCauseLines matrix={m} onLoop={onLoop} /></dl>
      </MemoryRouter>
    </QueryClientProvider>);
  return onLoop;
};

describe('PairCauseLines', () => {
  it('draws nothing for a loop in no cascade', () => {
    mount(matrix(null, { diagnosis: 'CONFIRMED_OSCILLATION' }));
    expect(document.querySelector('.pe-cause')).toBeNull();
  });

  it('names the cause loop as a link that opens this page for it, and the counted-on partner', () => {
    const onLoop = mount(matrix({ cause: 'SLAVE_VALVE', cause_loop_id: 'FIC2', counted_on_loop_id: 'FIC2', cause_reason: 'VP lags OP',
      own_exclusion: 'COUNTED_ON_PARTNER', own_diagnosis: 'DETECTED_OSCILLATION' }));
    const cause = screen.getByTestId('pair-cause');
    expect(cause.textContent).toMatch(/In the cascade: Slave valve\s*on FIC2/);
    expect(cause.getAttribute('title')).toBe('VP lags OP');
    const link = cause.querySelector('a')!;
    expect(link.getAttribute('href')).toBe('/cpm/investigation?loop=FIC2&tab=Result');
    fireEvent.click(link);
    expect(onLoop).toHaveBeenCalledWith('FIC2');
    expect(screen.getByTestId('counted-on').textContent).toMatch(/Counted on FIC2.*own finding: Oscillation detected/i);
  });

  it('says "this loop" without a link when the cause sits here', () => {
    mount(matrix({ cause: 'MASTER_TUNING_OR_DISTURBANCE', cause_loop_id: 'TIC1', counted_on_loop_id: 'TIC1' }, { diagnosis: 'DETECTED_OSCILLATION' }));
    expect(screen.getByTestId('pair-cause').textContent).toMatch(/on this loop/);
    expect(screen.getByTestId('pair-cause').querySelector('a')).toBeNull();
    expect(screen.queryByTestId('counted-on')).toBeNull();
  });

  it('names the device of an instrument cause, with its state', () => {
    devices.map = new Map([['PV', [{ link: { linkId: 'l1', tagKey: 'FT2' }, device: { tagName: 'FT-2' }, health: { state: 'F', noComm: false } }]]]);
    mount(matrix({ cause: 'INSTRUMENT', cause_loop_id: 'FIC2', counted_on_loop_id: 'FIC2' }, { diagnosis: 'EXCLUDED_INSTRUMENT_HEALTH' }));
    const lines = screen.getAllByTestId('instrument-cause');
    expect(lines[0].textContent).toMatch(/Device\s*PV\s*FT-2/);
    expect(lines[0].querySelector('a[href="/cpm/registry/instruments/FT-2"]')).toBeTruthy();
  });
});
