// @vitest-environment jsdom
// CHG-430 / CHG-432 / CHG-434 (loop types R02 screens): what the pages draw from the R02 fields - the partner's separate issue
// and an unresolved cause on the Investigation cause lines, a device's active conditions and PRM text in its tooltip, and the
// linked loop of an open episode. A loop or episode without them draws exactly as before.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { CpmGateMatrix } from '../../../api/cpm/gates';
import type { CpmCascade } from '../../../api/cpm/looptypes';
import type { CpmEventFrame } from '../../../api/cpmApi';

vi.mock('../../../hooks/useLoopRelations', () => ({
  useLoopDevices: () => ({ bySignal: new Map(), links: [], isLoading: false, isError: false }),
}));
import { PairCauseLines } from '../pairEvidence/PairCauseLines';
import { EpisodePairFacts, EpisodePairRow } from '../events/EventPairLine';
import { deviceTip } from './LoopTypeParts';

afterEach(cleanup);

const matrix = (cascade: Partial<CpmCascade>) =>
  ({ loopId: 'TIC1', diagnosis: 'DETECTED_OSCILLATION', observabilityFlags: [], cascade }) as unknown as CpmGateMatrix;
const wrap = (node: React.ReactNode) => render(
  <QueryClientProvider client={new QueryClient()}>
    <MemoryRouter initialEntries={['/cpm/events?loop=FIC2']}>{node}</MemoryRouter>
  </QueryClientProvider>);

describe('Investigation cause lines (CHG-430)', () => {
  it('an unresolved cause names no loop and lists its candidates', () => {
    wrap(<dl><PairCauseLines matrix={matrix({ cause: 'SLAVE_LIMITED_OR_NOT_FOLLOWING', cause_loop_id: 'FIC2', unresolved: true,
      hypotheses: [{ cause: 'SLAVE_VALVE', loop_id: 'FIC2', status: 'CANDIDATE', supporting: [], contradicting: [] }] })} onLoop={vi.fn()} /></dl>);
    const cause = screen.getByTestId('pair-cause');
    expect(cause.textContent).toMatch(/Not decided — possible causes: slave valve/);
    expect(cause.querySelector('a')).toBeNull();
  });

  it('the partner’s separate issue gets its own line with the loop linked; none without it', () => {
    wrap(<dl><PairCauseLines matrix={matrix({ cause: 'SLAVE_VALVE', cause_loop_id: 'FIC2', independent_cause: 'MASTER_TUNING_OR_DISTURBANCE',
      independent_cause_loop_id: 'TIC1' })} onLoop={vi.fn()} /></dl>);
    expect(screen.getByTestId('independent-issue').textContent).toMatch(/^Also: .*on this loop/);
    cleanup();
    wrap(<dl><PairCauseLines matrix={matrix({ cause: 'SLAVE_VALVE', cause_loop_id: 'FIC2' })} onLoop={vi.fn()} /></dl>);
    expect(screen.queryByTestId('independent-issue')).toBeNull();
  });
});

describe('device tooltip (CHG-432)', () => {
  it('the exact PRM text, then every active condition worst first, then further diagnostics', () => {
    expect(deviceTip({ faultCode: 'F-112', faultDescription: 'Sensor break' } as never, ['F_AFFECTS_SIGNAL', 'MAINTENANCE'], ['M-301 (M): calibration due']))
      .toBe('F-112: Sensor break. Active: Failure on this signal · Maintenance request. M-301 (M): calibration due.');
  });
});

describe('linked episode (CHG-434)', () => {
  const ev = (over: Partial<CpmEventFrame & { linkedLoopId: string }>) =>
    ({ loop_id: 'FIC2', pair: null, ...over }) as Pick<CpmEventFrame, 'loop_id' | 'pair'> & { linkedLoopId?: string };

  it('an open episode whose finding moved to the partner links it, in the row and in the panel', () => {
    wrap(<><EpisodePairRow event={ev({ linkedLoopId: 'TIC1' })} /><dl><EpisodePairFacts event={ev({ linkedLoopId: 'TIC1' })} /></dl></>);
    expect(screen.getByTestId('episode-pair').textContent).toBe('Linked to TIC1');
    const link = screen.getByTestId('episode-linked').querySelector('a')!;
    expect(link.textContent).toBe('TIC1');
    expect(link.getAttribute('href')).toBe('/cpm/events?loop=TIC1');
  });

  it('a standalone episode draws nothing', () => {
    const { container } = wrap(<><EpisodePairRow event={ev({})} /><EpisodePairFacts event={ev({})} /></>);
    expect(container.textContent).toBe('');
  });
});
