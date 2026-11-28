// @vitest-environment jsdom
// CHG-234 Task 5.4: the gap list on Pipeline Health. Source-wide gaps read "All loops"; Retry / Dismiss need ingestion.manage
// and only show on gaps still open to action; a 409 on Retry says another run is active.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const api = vi.hoisted(() => ({ listGaps: vi.fn(), retryGap: vi.fn(), dismissGap: vi.fn(), conflict: false }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('./gapsApi', async () => {
  const real = await vi.importActual<typeof import('./gapsApi')>('./gapsApi');
  return { ...real, ...api, isConflict: () => api.conflict };
});

import { GapList } from './GapList';
import { useAuthStore } from '../../../store/authStore';

const gap = (over: object) => ({
  gapId: 'g1', dataSourceId: 'ds', loopId: 'FIC101', startUtc: '2026-11-01T10:00:00Z', endUtc: '2026-11-01T11:00:00Z',
  state: 'CLOSED', origin: 'live', reason: 'Source stopped', backfillId: null, ...over,
});
const grant = (permissions: string[]) => useAuthStore.setState({
  user: { user_id: 'u', username: 'x', email: '', role: 'Admin', is_active: true, permissions }, status: 'authenticated', accessToken: 't',
});
const show = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><GapList /></QueryClientProvider>,
);

beforeEach(() => {
  Object.values(api).forEach(v => { if (typeof v === 'function') (v as ReturnType<typeof vi.fn>).mockReset(); });
  api.conflict = false;
  grant(['ingestion.view', 'ingestion.manage']);
});
afterEach(cleanup);

describe('Gap list', () => {
  it('list shows All loops for a source-wide gap', async () => {
    api.listGaps.mockResolvedValue([gap({ gapId: 'a', loopId: null, state: 'OPEN', endUtc: null }), gap({ gapId: 'b', state: 'NOT_ON_OT' })]);
    show();
    expect(await screen.findByText('All loops')).toBeTruthy();
    expect(screen.getByText('FIC101')).toBeTruthy();
    expect(screen.getByText('Open')).toBeTruthy();
    expect(screen.getByText('Not available')).toBeTruthy();
    expect(screen.getByText('Not available').closest('[title]')?.getAttribute('title')).toBe('Source stopped');
  });

  it('retry and dismiss show only with manage and are hidden for ended gaps', async () => {
    api.listGaps.mockResolvedValue([
      gap({ gapId: 'a', state: 'WAITING' }), gap({ gapId: 'b', loopId: 'TIC7', state: 'RECALCULATED' }), gap({ gapId: 'c', loopId: 'PIC9', state: 'DISMISSED' }),
    ]);
    show();
    await screen.findByText('FIC101');
    expect(screen.getAllByRole('button', { name: 'Retry' })).toHaveLength(1);
    expect(screen.getAllByRole('button', { name: 'Dismiss' })).toHaveLength(1);
    cleanup();
    grant(['ingestion.view']);
    show();
    await screen.findByText('FIC101');
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Dismiss' })).toBeNull();
  });

  it('does not read or show anything without ingestion.view', () => {
    grant(['cpm.manage']);
    const { container } = show();
    expect(container.textContent).toBe('');
    expect(api.listGaps).not.toHaveBeenCalled();
  });

  it('a 409 on retry says another backfill is running', async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    api.retryGap.mockRejectedValue(new Error('409'));
    api.conflict = true;
    show();
    fireEvent.click(await screen.findByRole('button', { name: 'Retry' }));
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
    expect(api.retryGap).toHaveBeenCalledWith('g1');
  });

  it('dismiss calls the API and refreshes the list', async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    api.dismissGap.mockResolvedValue(undefined);
    show();
    fireEvent.click(await screen.findByRole('button', { name: 'Dismiss' }));
    await waitFor(() => expect(api.dismissGap).toHaveBeenCalledWith('g1'));
    await waitFor(() => expect(api.listGaps.mock.calls.length).toBeGreaterThan(1));
  });
});
