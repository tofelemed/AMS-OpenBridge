// @vitest-environment jsdom
// CHG-455 (owner, 31 Dec 2026): Performance says when its figures were calculated once they are old, first in the header, like the Overview.
// It replaces the line "Stale · Newest fused window emitted … ago" (CHG-170); the way to Pipeline Health stays while the result is old.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';

const state = vi.hoisted(() => ({ kpis: undefined as unknown, access: true, tiles: undefined as undefined | { past?: boolean }, heatmapFailed: false }));
vi.mock('../../cpa/siteTime', async orig => ({ ...(await orig<typeof import('../../cpa/siteTime')>()), siteZone: () => 'UTC' }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: ({ children, onClick }: { children?: React.ReactNode; onClick?: () => void }) => <button onClick={onClick}>{children}</button>,
}));
vi.mock('./performance/PerformanceKpis', () => {
  const Tiles = (p: { past?: boolean }) => { state.tiles = p; return null; };
  return { default: Tiles, PerformanceKpis: Tiles };
});
vi.mock('./performance/HowToReadDialog', () => ({ default: () => null }));
vi.mock('./plantScope', () => ({ useCpmScope: () => ({ params: {} }) }));
vi.mock('./access', () => ({ usePipelineAccess: () => state.access }));
vi.mock('./kpi/useFleetKpis', () => ({ useFleetKpis: () => ({ data: state.kpis, isError: false }) }));
vi.mock('../../hooks/useCpm', () => ({
  useCpmLoops: () => ({ data: { loops: [] } }),
  useCpmResolutions: () => ({ data: { fusion: { firesOn: ['12h', '24h'] }, windows: [] } }),
  useFleetSummary: () => ({ data: { loops: { total: 1, monitored: 1 } } }),
  useFleetHeatmap: () => ({
    data: { loops: [{ loopId: 'FIC10301', displayName: 'Feed flow', loopType: 'flow', windowEnd: null, diagnosis: 'NO_CALL', confidence: 0.4, gates: { G0: 'PASS' } }], gateKeys: ['G0'], total: 1 },
    isLoading: false, isError: state.heatmapFailed, error: state.heatmapFailed ? new Error('Failed to fetch') : null, refetch: vi.fn(),
  }),
  useFleetRankings: () => ({ data: undefined }),
  useCpmLoop: () => ({ data: undefined }),
  useGateCatalogue: () => ({ data: undefined }),
}));
// CHG-377: the role filter reads the one shared structure list (none here: every loop is a single loop)
vi.mock('../../hooks/useLoopTypes', () => ({ useStructures: () => ({ data: [] }) }));

import CpmPerformance from './CpmPerformance';

const H = 3_600_000;
const ago = (h: number) => new Date(Date.now() - h * H).toISOString();
const page = () => render(<MemoryRouter initialEntries={['/cpm/performance']}><CpmPerformance /></MemoryRouter>);
const text = () => document.querySelector('.cpm-lastcalc');
const give = (over: object) => { state.kpis = { basis: { freshSeconds: 3600, windowKind: '12h' }, ...over }; };
afterEach(() => { cleanup(); state.kpis = undefined; state.access = true; state.heatmapFailed = false; });

describe('Performance, last calculated (CHG-455)', () => {
  it('names the picture time first in the header once it is old, and no stale line', () => {
    give({ pictureAt: '2026-12-30T14:15:00Z', lastPicture: true, newestResultAt: ago(0.1) });
    page();
    expect(text()!.textContent).toBe('Last calculated 30 Dec · 14:15');
    expect(document.querySelector('.cpm-workspace-header__actions')!.firstElementChild).toBe(text());
    expect(document.body.textContent).not.toMatch(/Stale ·|emitted|Newest fused/);
  });

  it('keeps the way to Pipeline Health while the result is old, for users who can open it', () => {
    give({ pictureAt: ago(1.5), lastPicture: false });
    page();
    expect(screen.getByRole('button', { name: 'Pipeline Health ↗' })).toBeTruthy();
    cleanup();
    state.access = false;
    page();
    expect(screen.queryByRole('button', { name: 'Pipeline Health ↗' })).toBeNull();
    cleanup();
    state.access = true;
    give({ pictureAt: ago(0.3), lastPicture: false });
    page();
    expect(screen.queryByRole('button', { name: 'Pipeline Health ↗' })).toBeNull();
    expect(text()).toBeNull();
  });

  it('drops the tile colours once the result is older than its window', () => {
    give({ pictureAt: ago(3), lastPicture: true });
    page();
    expect(state.tiles!.past).toBe(false);
    cleanup();
    give({ pictureAt: ago(13), lastPicture: true });
    page();
    expect(state.tiles!.past).toBe(true);
  });

  it('keeps the gate table when a refresh fails, with no error panel above it', () => {
    state.heatmapFailed = true;
    page();
    expect(screen.queryByText('Gate matrix unavailable')).toBeNull();
    expect(document.querySelector('.cpm-matrix-toolbar')).toBeTruthy();
  });
});
