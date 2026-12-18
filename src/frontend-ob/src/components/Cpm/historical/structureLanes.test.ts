/**
 * CHG-334 (loop types Phase 6B round 1): which extra lanes Historical draws - Cascade only when a window in the range carries a
 * cascade state, one lane per linked device only when it has a state in the range; a device on two signals is one lane.
 */
import { describe, expect, it } from 'vitest';
import type { SignalDevice } from '../../../hooks/useLoopRelations';
import { laneDevices, structureLanes } from './structureLanes';

const H = 3_600_000;
const T = Date.UTC(2026, 11, 18, 0, 0, 0);
const sd = (tagKey: string, tagName?: string) => ({ link: { linkId: tagKey, tagKey }, device: tagName ? { tagKey, tagName } : null, health: null }) as unknown as SignalDevice;

describe('laneDevices', () => {
  it('lists each device once in PV, VP, OP order, naming every signal it serves', () => {
    const by = new Map([['OP', [sd('ZV1', 'ZV-1')]], ['PV', [sd('FT1', 'FT-1')]], ['VP', [sd('ZV1', 'ZV-1')]]]);
    expect(laneDevices(by)).toEqual([
      { tagKey: 'FT1', tagName: 'FT-1', roles: ['PV'] },
      { tagKey: 'ZV1', tagName: 'ZV-1', roles: ['VP', 'OP'] },
    ]);
    expect(laneDevices(new Map())).toEqual([]);
  });
});

describe('structureLanes', () => {
  const range = { from: T, to: T + 6 * H, now: T + 6 * H };

  it('draws nothing for a loop in no structure and with no device', () => {
    expect(structureLanes({ windows: [{ windowEnd: new Date(T + H).toISOString(), cascade: null }], devices: [], ...range })).toEqual([]);
  });

  it('draws the Cascade lane from the windows and a lane per device with a state in the range', () => {
    const lanes = structureLanes({
      ...range,
      windows: [
        { windowEnd: new Date(T + H).toISOString(), cascade: { dominant_state: 'CLOSED' } },
        { windowEnd: new Date(T + H + 15 * 60_000).toISOString(), cascade: { dominant_state: 'OPEN' } },
      ],
      devices: [
        { device: { tagKey: 'FT1', tagName: 'FT-1', roles: ['PV'] }, rows: [{ observationId: 'a', receivedAt: new Date(T + 2 * H).toISOString(), state: 'F', commLoss: false }] },
        // reported only before the range: no state inside it, so no lane
        { device: { tagKey: 'ZV1', tagName: 'ZV-1', roles: ['VP'] }, rows: [] },
      ],
    });
    expect(lanes.map(l => l.key)).toEqual(['cascade', 'device-FT1']);
    expect(lanes[0].segments.map(s => s.label)).toEqual(['Cascade closed', 'Cascade open']);
    expect(lanes[1]).toMatchObject({ name: 'FT-1', title: 'Device FT-1 (PV)' });
    expect(lanes[1].segments[0]).toMatchObject({ tone: 'bad', startMs: T + 2 * H, endMs: T + 6 * H });
  });
});
