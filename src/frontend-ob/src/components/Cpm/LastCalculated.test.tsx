// @vitest-environment jsdom
// CHG-455 (owner, 31 Dec 2026): when the results stop, one short text in the page header says when the figures were calculated:
// "Last calculated 31 Dec · 14:15" in amber, or "No result available". Nothing while the results are current.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, renderHook } from '@testing-library/react';
import type { FleetKpis } from '../../api/cpm/fleetKpis';

vi.mock('../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../cpa/siteTime')>()), siteZone: () => 'UTC' }));

import { LastCalculated } from './LastCalculated';
import { useResultTime } from './useResultTime';

const NOW = Date.parse('2026-12-31T14:30:00Z');
const MIN = 60_000;
const H = 60 * MIN;
const kpis = (over: Partial<FleetKpis>) => ({ basis: { freshSeconds: 3600 }, ...over }) as FleetKpis;
const iso = (ms: number) => new Date(ms).toISOString();

beforeEach(() => { vi.useFakeTimers({ now: NOW }); });
afterEach(() => { cleanup(); vi.useRealTimers(); });

const show = (p: React.ComponentProps<typeof LastCalculated>) => render(<LastCalculated {...p} />).container;

describe('LastCalculated', () => {
  it('shows nothing while the result is current', () => {
    expect(show({ at: NOW - 15 * MIN, late: false }).childElementCount).toBe(0);
  });

  it('says the time in amber once the result is old, with no tooltip', () => {
    const c = show({ at: NOW - 24 * H, late: true });
    expect(c.textContent).toBe('Last calculated 30 Dec · 14:30');
    expect(c.querySelector('[title]')).toBeNull();
  });

  it('says "No result available" when the window kind has none', () => {
    expect(show({ at: null, late: false }).textContent).toBe('No result available');
  });

  it('shows nothing while loading or when nothing could be read: the connection strip and the error card say that', () => {
    expect(show({ at: undefined, late: false }).childElementCount).toBe(0);
  });
});

describe('useResultTime', () => {
  const read = (k: FleetKpis | undefined, kind = '12h') => renderHook(() => useResultTime(k, kind)).result;

  it('reads the picture time; a last picture is late whatever its age', () => {
    expect(read(kpis({ pictureAt: iso(NOW - 15 * MIN), lastPicture: false })).current).toEqual({ at: NOW - 15 * MIN, late: false, past: false });
    expect(read(kpis({ pictureAt: iso(NOW - 15 * MIN), lastPicture: true })).current).toMatchObject({ late: true, past: false });
  });

  it('is late once older than the served limit, and past once older than one window length', () => {
    expect(read(kpis({ pictureAt: iso(NOW - 61 * MIN) })).current).toMatchObject({ late: true, past: false });
    expect(read(kpis({ pictureAt: iso(NOW - 13 * H) })).current).toMatchObject({ late: true, past: true });
    expect(read(kpis({ pictureAt: iso(NOW - 13 * H) }), '24h').current).toMatchObject({ late: true, past: false });
    expect(read(kpis({ pictureAt: iso(NOW - 25 * H) }), '24h').current).toMatchObject({ past: true });
  });

  it('turns late by itself while the page stays open', () => {
    const k = kpis({ pictureAt: iso(NOW - 50 * MIN) });
    const r = read(k);
    expect(r.current.late).toBe(false);
    act(() => { vi.advanceTimersByTime(10 * MIN + 1000); });
    expect(r.current.late).toBe(true);
  });

  it('falls back to the newest result on a cplm-api without the field', () => {
    expect(read(kpis({ newestResultAt: iso(NOW - 15 * MIN) })).current).toMatchObject({ at: NOW - 15 * MIN, late: false });
  });

  it('knows "none" from "not known yet"', () => {
    expect(read(kpis({ pictureAt: null, newestResultAt: iso(NOW) })).current).toEqual({ at: null, late: false, past: false });
    expect(read(undefined).current).toEqual({ at: undefined, late: false, past: false });
  });
});
