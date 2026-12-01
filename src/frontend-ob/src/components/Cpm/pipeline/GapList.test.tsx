// @vitest-environment jsdom
// CHG-234 Task 5.4: the gap list on Pipeline Health. Source-wide gaps read "All loops"; Retry / Dismiss need ingestion.manage
// and only show on gaps still open to action; a 409 on Retry says another run is active.
// CHG-246 (v2.10.2): a refused Retry / Dismiss shows the server's own words; From and To name the plant zone. Plant defect:
// Retry and Dismiss sit in one row with the standard gap.
// CHG-251 (Backfill tab design, 1 Dec): after Retry the row follows its run ("Loading · N samples loaded", Retry / Dismiss off),
// the list is read again when the run ends, and a refusal or a failed run is the row's own message line.
import React from 'react';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const api = vi.hoisted(() => ({ listGaps: vi.fn(), retryGap: vi.fn(), dismissGap: vi.fn() }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('./gapsApi', async () => {
  const real = await vi.importActual<typeof import('./gapsApi')>('./gapsApi');
  return { ...real, ...api };
});
const run = vi.hoisted(() => ({ getBackfill: vi.fn() }));
vi.mock('../../Administration/backfill/backfillApi', async () => {
  const real = await vi.importActual<typeof import('../../Administration/backfill/backfillApi')>('../../Administration/backfill/backfillApi');
  return { ...real, ...run };
});

import { GapList } from './GapList';
import { useAuthStore } from '../../../store/authStore';
import { setActiveZone } from '../../../cpa/activeZone';
import { POLL_MS } from '../../Administration/backfill/useBackfillRun';

const gap = (over: object) => ({
  gapId: 'g1', dataSourceId: 'ds', loopId: 'FIC101', startUtc: '2026-11-01T10:00:00Z', endUtc: '2026-11-01T11:00:00Z',
  state: 'CLOSED', origin: 'live', reason: 'Source stopped', backfillId: null, ...over,
});
/** An axios-shaped refusal: axios.isAxiosError reads only the flag. */
const httpError = (status: number, data?: object) =>
  Object.assign(new Error(`Request failed with status code ${status}`), { isAxiosError: true, response: { status, data } });
const grant = (permissions: string[]) => useAuthStore.setState({
  user: { user_id: 'u', username: 'x', email: '', role: 'Admin', is_active: true, permissions }, status: 'authenticated', accessToken: 't',
});
const show = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><GapList /></QueryClientProvider>,
);

/** The row of a loop, and the message line under it (null when there is none). */
const rowOf = async (loop: string) => (await screen.findByText(loop)).closest('tr') as HTMLElement;
const messageOf = (row: HTMLElement) => {
  const next = row.nextElementSibling as HTMLElement | null;
  return next?.classList.contains('ui-table__detail') ? next : null;
};
const isOff = (row: HTMLElement, name: string) => (within(row).getByRole('button', { name }) as HTMLButtonElement).disabled;
const tick = async (ms: number) => { await act(async () => { await vi.advanceTimersByTimeAsync(ms); }); };

beforeEach(() => {
  Object.values(api).forEach(v => v.mockReset());
  run.getBackfill.mockReset();
  setActiveZone('UTC');
  grant(['ingestion.view', 'ingestion.manage']);
});
afterEach(() => { cleanup(); vi.useRealTimers(); setActiveZone('UTC'); });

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
    api.retryGap.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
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

  // CHG-246 (T1)
  it("a 409 on Dismiss shows the server's reason", async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    api.dismissGap.mockRejectedValue(httpError(409, { error: 'This gap changed just now; check its state and try again' }));
    show();
    fireEvent.click(await screen.findByRole('button', { name: 'Dismiss' }));
    expect((await screen.findByRole('alert')).textContent).toBe('This gap changed just now; check its state and try again');
  });

  it("a 409 on Retry shows the server's reason, the running text only when it sent none", async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    api.retryGap.mockRejectedValueOnce(httpError(409, { error: 'This gap changed while the backfill was starting; nothing was loaded' }))
      .mockRejectedValueOnce(httpError(409));
    show();
    fireEvent.click(await screen.findByRole('button', { name: 'Retry' }));
    expect((await screen.findByRole('alert')).textContent).toBe('This gap changed while the backfill was starting; nothing was loaded');
    await waitFor(() => expect((screen.getByRole('button', { name: 'Retry' }) as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(api.retryGap).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('Another backfill is running'));
  });

  // CHG-246 (DEF-5)
  it('names the zone in the From and To headings', async () => {
    setActiveZone('Asia/Dubai');
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    show();
    await screen.findByText('FIC101');
    expect(screen.getByRole('columnheader', { name: 'From · GST' })).toBeTruthy();
    expect(screen.getByRole('columnheader', { name: 'To · GST' })).toBeTruthy();
    expect(screen.getByText('1 Nov 14:00')).toBeTruthy(); // 10:00Z in Dubai
  });

  // plant defect (a): the two buttons overlapped; they now share one flex row with the standard gap, never wrapping
  it('puts Retry and Dismiss in one row with the standard gap', async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    show();
    const retry = await screen.findByRole('button', { name: 'Retry' });
    const group = retry.parentElement as HTMLElement;
    expect(group.className).toBe('cpm-pipeline-gaps__actions');
    expect(screen.getByRole('button', { name: 'Dismiss' }).parentElement).toBe(group);
    const css = readFileSync(join(__dirname, '../../../styles/cpm-pipeline.css'), 'utf8').replace(/\r\n/g, '\n');
    const at = css.indexOf('\n.cpm-pipeline-gaps__actions {');
    expect(at).toBeGreaterThan(-1);
    const rule = css.slice(at, css.indexOf('}', at));
    expect(rule).toMatch(/display: inline-flex/);
    expect(rule).toMatch(/gap: var\(--traverse-space-2\)/);
    expect(rule).toMatch(/white-space: nowrap/);
    expect(rule).not.toMatch(/position: absolute|flex-wrap: wrap|\d+px/);
  });

  // CHG-251: the row follows the run its Retry started, read every POLL_MS; the other rows stay as they are
  it('after Retry the row shows "Loading · N samples loaded" and Retry / Dismiss are off while its run moves', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    api.listGaps.mockResolvedValue([gap({ gapId: 'g1', state: 'OPEN', endUtc: null }), gap({ gapId: 'g2', loopId: 'TIC7', state: 'WAITING' })]);
    api.retryGap.mockResolvedValue({ backfillId: 'run-1' });
    run.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING', publishedCount: 548 })
      .mockResolvedValue({ backfillId: 'run-1', state: 'LOADING', publishedCount: 1548 });
    show();
    const row = await rowOf('FIC101');
    const other = await rowOf('TIC7');
    fireEvent.click(within(row).getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(within(row).getByRole('status').textContent).toBe('Loading · 548 samples loaded'));
    expect(run.getBackfill).toHaveBeenCalledWith('run-1');
    expect(isOff(row, 'Retry')).toBe(true);
    expect(isOff(row, 'Dismiss')).toBe(true);
    await tick(POLL_MS + 100);
    await waitFor(() => expect(within(row).getByRole('status').textContent).toBe('Loading · 1,548 samples loaded'));
    expect(within(other).queryByRole('status')).toBeNull();
    expect(isOff(other, 'Retry')).toBe(false);
    expect(isOff(other, 'Dismiss')).toBe(false);
    expect(screen.queryByText('Backfill started')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('when the run is DONE the list is read again and the row shows its new state', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let reads = 0;
    api.listGaps.mockImplementation(async () => {
      reads += 1;
      return [gap({ gapId: 'g1', state: reads <= 2 ? 'OPEN' : 'RECALCULATED', endUtc: null })];
    });
    api.retryGap.mockResolvedValue({ backfillId: 'run-1' });
    run.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING', publishedCount: 548 })
      .mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 548, resultsUpdated: 12, daysUpdated: 1 });
    show();
    const row = await rowOf('FIC101');
    fireEvent.click(within(row).getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(within(row).getByRole('status').textContent).toBe('Loading · 548 samples loaded'));
    const before = reads;
    await tick(POLL_MS + 100);
    await waitFor(() => expect(within(row).getByText('Recalculated')).toBeTruthy());
    expect(reads).toBeGreaterThan(before);
    expect(within(row).queryByRole('status')).toBeNull();
    expect(within(row).queryByRole('button', { name: 'Retry' })).toBeNull();
    const polls = run.getBackfill.mock.calls.length;
    await tick(POLL_MS * 3);
    expect(run.getBackfill.mock.calls.length).toBe(polls);
  });

  it("a FAILED run says \"Failed: <reason>\" in the row's message line and gives Retry back", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    api.listGaps.mockResolvedValue([gap({ gapId: 'g1', state: 'OPEN', endUtc: null }), gap({ gapId: 'g2', loopId: 'TIC7', state: 'WAITING' })]);
    api.retryGap.mockResolvedValue({ backfillId: 'run-1' });
    run.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING', publishedCount: 10 })
      .mockResolvedValue({ backfillId: 'run-1', state: 'FAILED', publishedCount: 10, error: 'The history did not answer in time' });
    show();
    const row = await rowOf('FIC101');
    fireEvent.click(within(row).getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(within(row).getByRole('status')).toBeTruthy());
    await tick(POLL_MS + 100);
    await waitFor(() => expect(messageOf(row)?.textContent).toBe('Failed: The history did not answer in time'));
    expect(within(messageOf(row) as HTMLElement).getByRole('alert')).toBeTruthy();
    expect(messageOf(await rowOf('TIC7'))).toBeNull();
    expect(within(row).queryByRole('status')).toBeNull();
    expect(within(row).getByText('Open')).toBeTruthy();
    expect(isOff(row, 'Retry')).toBe(false);
    expect(isOff(row, 'Dismiss')).toBe(false);
  });

  // Review Focus 5: a refusal is the row's own message line, in the server's words
  it("a refused Retry shows the server's text in that row's message line, and the row follows no run", async () => {
    api.listGaps.mockResolvedValue([gap({ gapId: 'g1', state: 'OPEN', endUtc: null }), gap({ gapId: 'g2', loopId: 'TIC7', state: 'WAITING' })]);
    api.retryGap.mockRejectedValue(httpError(409, { error: 'This gap changed while the backfill was starting; nothing was loaded' }));
    show();
    const row = await rowOf('TIC7');
    fireEvent.click(within(row).getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(messageOf(row)?.textContent).toBe('This gap changed while the backfill was starting; nothing was loaded'));
    expect(messageOf(await rowOf('FIC101'))).toBeNull();
    expect(within(row).queryByRole('status')).toBeNull();
    expect(run.getBackfill).not.toHaveBeenCalled();
  });

  it('a run whose state cannot be read leaves the row as it is', async () => {
    api.listGaps.mockResolvedValue([gap({ gapId: 'g1', state: 'WAITING' })]);
    api.retryGap.mockResolvedValue({ backfillId: 'run-1' });
    run.getBackfill.mockRejectedValue(new Error('boom'));
    show();
    const row = await rowOf('FIC101');
    fireEvent.click(within(row).getByRole('button', { name: 'Retry' }));
    await waitFor(() => expect(run.getBackfill).toHaveBeenCalledWith('run-1'));
    await waitFor(() => expect(isOff(row, 'Retry')).toBe(false));
    expect(within(row).queryByRole('status')).toBeNull();
    expect(within(row).getByText('Waiting')).toBeTruthy();
  });

  it('a Dismiss or a refused Retry follows no run', async () => {
    api.listGaps.mockResolvedValue([gap({ state: 'WAITING' })]);
    api.dismissGap.mockResolvedValue(undefined);
    api.retryGap.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
    show();
    fireEvent.click(await screen.findByRole('button', { name: 'Dismiss' }));
    await waitFor(() => expect(api.dismissGap).toHaveBeenCalled());
    await waitFor(() => expect((screen.getByRole('button', { name: 'Retry' }) as HTMLButtonElement).disabled).toBe(false));
    expect(screen.queryByRole('status')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
    expect(screen.queryByRole('status')).toBeNull();
    expect(run.getBackfill).not.toHaveBeenCalled();
  });
});
