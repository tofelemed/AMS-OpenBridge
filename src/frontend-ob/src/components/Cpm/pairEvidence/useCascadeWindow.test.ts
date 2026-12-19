// CHG-379 (loop types Phase 6B round 2a): the cascade band of one window from the engine's state runs.
import { describe, expect, it } from 'vitest';
import type { CascadeWindow } from '../../../api/cpm/looptypes';
import { cascadeRunRow } from './useCascadeWindow';

const range = { from: 0, to: 10_000 };
const cw = (extra: Partial<CascadeWindow>): CascadeWindow => ({ loopId: 'LT_TIC10101', windowKind: '12h', ...extra });

describe('cascadeRunRow', () => {
  it('draws the window runs (top-level stateSegments first, else the pair record copy)', () => {
    const row = cascadeRunRow(cw({ stateSegments: [{ from_ms: 0, to_ms: 6000, state: 'CLOSED' }, { from_ms: 6000, to_ms: 10_000, state: 'OPEN_SLAVE_MANUAL' }] }), range);
    expect(row?.segments.map(s => s.label)).toEqual(['Cascade closed', 'Slave in manual']);
    const fromRecord = cascadeRunRow(cw({ cascade: { state_segments: [{ from_ms: 0, to_ms: 10_000, state: 'OPEN' }] } }), range);
    expect(fromRecord?.segments.map(s => s.label)).toEqual(['Cascade open']);
  });
  it('is null without runs or range (the page falls back to round 1)', () => {
    expect(cascadeRunRow(cw({ reason: 'NO_WINDOW' }), range)).toBeNull();
    expect(cascadeRunRow(cw({ stateSegments: [] }), range)).toBeNull();
    expect(cascadeRunRow(cw({ stateSegments: [{ from_ms: 0, to_ms: 1, state: 'CLOSED' }] }), null)).toBeNull();
  });
});
