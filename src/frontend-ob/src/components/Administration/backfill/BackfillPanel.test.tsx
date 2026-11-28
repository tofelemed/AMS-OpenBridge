// @vitest-environment jsdom
// CHG-234: the Backfill screen. Start waits for a check, a 409 says another run is active, polling stops when the run is done.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const api = vi.hoisted(() => ({ previewBackfill: vi.fn(), startBackfill: vi.fn(), getBackfill: vi.fn(), cancelBackfill: vi.fn(), conflict: false }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/icon-button/icon-button', () => ({
  ObcIconButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('./backfillApi', async () => {
  const real = await vi.importActual<typeof import('./backfillApi')>('./backfillApi');
  return { ...real, ...api, isConflict: () => api.conflict };
});

import { BackfillPanel } from './BackfillPanel';
import { POLL_MS } from './useBackfillRun';

const PREVIEW = {
  loops: [{ loopId: 'FIC101', firstOtUtc: 'a', lastOtUtc: 'b', hours: [{ hourUtc: 'h', expected: 720, onOt: 700, inOurs: 100, toLoad: 600 }] }],
  skipped: [{ loopId: 'XX', reason: 'Retired loop' }],
};
const show = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <BackfillPanel dataSourceId="ds-1" sourceName="OT history" onClose={vi.fn()} />
  </QueryClientProvider>,
);
const fill = () => {
  fireEvent.change(screen.getByLabelText('From'), { target: { value: '2026-11-01T00:00' } });
  fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-11-02T00:00' } });
  fireEvent.change(screen.getByRole('textbox', { name: 'Loops' }), { target: { value: 'FIC101, FIC101 TIC7' } });
};
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;

beforeEach(() => {
  Object.values(api).forEach(v => { if (typeof v === 'function') (v as ReturnType<typeof vi.fn>).mockReset(); });
  api.conflict = false;
  api.previewBackfill.mockResolvedValue(PREVIEW);
  api.startBackfill.mockResolvedValue({ backfillId: 'run-1' });
});
afterEach(() => { cleanup(); vi.useRealTimers(); });

describe('Backfill screen', () => {
  it('start is disabled until a check has run', async () => {
    show();
    expect(button('Check').disabled).toBe(true);
    fill();
    expect(button('Check').disabled).toBe(false);
    expect(button('Start').disabled).toBe(true);
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    expect(api.previewBackfill).toHaveBeenCalledWith({ dataSourceId: 'ds-1', loopIds: ['FIC101', 'TIC7'], fromUtc: '2026-11-01T00:00:00Z', toUtc: '2026-11-02T00:00:00Z' });
    expect(screen.getByText('Already here')).toBeTruthy();
    expect(screen.getByText('FIC101').closest('tr')?.textContent).toBe('FIC101620700100');
    fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-11-03T00:00' } });
    expect(button('Start').disabled).toBe(true);
  });

  it('shows the running message on 409', async () => {
    api.conflict = true;
    api.startBackfill.mockRejectedValue(new Error('409'));
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
  });

  it('stops polling when done', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    api.getBackfill
      .mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING' })
      .mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 4200 });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading'));
    expect(button('Cancel')).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS + 100); });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('4200 samples loaded'));
    const calls = api.getBackfill.mock.calls.length;
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS * 3); });
    expect(api.getBackfill.mock.calls.length).toBe(calls);
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
    // (b) the old check no longer arms Start
    expect(button('Start').disabled).toBe(true);
  });

  it('lets the user retry or close when the status cannot be read', async () => {
    api.getBackfill.mockRejectedValueOnce(new Error('boom')).mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 1 });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByText('Could not read the backfill status')).toBeTruthy(), { timeout: 10000 });
    expect(button('Check')).toBeTruthy();
    fireEvent.click(button('Retry'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('1 samples loaded'));
  }, 20000);

  it('shows why a run failed and refreshes after Cancel', async () => {
    api.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING' })
      .mockResolvedValue({ backfillId: 'run-1', state: 'FAILED', error: 'reader timeout' });
    api.cancelBackfill.mockResolvedValue(undefined);
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading'));
    fireEvent.click(button('Cancel'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('The backfill did not finish'));
    expect(screen.getByText('The backfill did not finish').getAttribute('title')).toBe('reader timeout');
    expect(api.getBackfill.mock.calls.length).toBe(2);
  });
  // CHG-234 (Task 3.6)
  it('panel shows results and days updated', async () => {
    api.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'RECALCULATING' })
      .mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 10, resultsUpdated: 42, daysUpdated: 3 });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Recalculating'));
    expect(screen.getByRole('status').textContent).not.toContain('results updated');
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS + 100); });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('42 results updated · 3 days updated'));
  });

  // final review B, minor (c): the backend refuses Cancel once loading has finished, so it is offered only before that
  const startWith = async (run: Record<string, unknown>) => {
    api.getBackfill.mockResolvedValue({ backfillId: 'run-1', ...run });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status')).toBeTruthy());
  };
  it.each(['QUEUED', 'LOADING', 'VERIFYING'])('offers Cancel while the run is %s', async state => {
    await startWith({ state });
    expect(button('Cancel')).toBeTruthy();
  });
  it.each(['LOADED', 'RECALCULATING', 'DONE', 'FAILED', 'CANCELLED'])('offers no Cancel once the run is %s', async state => {
    await startWith({ state });
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  });

  // final review B, minor (d): a DONE run's note is one short plain line, the raw text on hover, never styled as a failure
  it.each([
    ['results too old to recalculate', 'Too old to recalculate'],
    ['nothing to load', 'Nothing to load'],
    ['some results were still arriving', 'Some results were still arriving'],
  ])('shows the DONE note "%s" as a plain line', async (raw, line) => {
    await startWith({ state: 'DONE', publishedCount: 0, resultsUpdated: 0, daysUpdated: 0, error: raw });
    const status = screen.getByRole('status');
    expect(screen.getByText(line).getAttribute('title')).toBe(raw);
    expect(status.querySelector('.cpm-pill--good')).toBeTruthy();
    expect(status.querySelector('.cpm-pill--bad')).toBeNull();
    expect(status.textContent).not.toContain('did not finish');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('shows an unknown DONE note as it came', async () => {
    await startWith({ state: 'DONE', publishedCount: 5, error: 'loop list changed' });
    expect(screen.getByText('Loop list changed').getAttribute('title')).toBe('loop list changed');
  });

  // final review B, minor 11: the failure reason is one tooltip, on the text only
  it('carries the failure reason as one tooltip', async () => {
    await startWith({ state: 'FAILED', error: 'reader timeout' });
    expect(document.querySelectorAll('[title="reader timeout"]')).toHaveLength(1);
    expect(screen.getByText('The backfill did not finish').getAttribute('title')).toBe('reader timeout');
  });
});
