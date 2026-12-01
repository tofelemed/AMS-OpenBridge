// @vitest-environment jsdom
// CHG-234: the Backfill screen. Start waits for a check, a 409 says another run is active, polling stops when the run is done.
// CHG-245/246/247 (v2.10.2): All loops tick box, typed "all" never sent as ids, times read in the plant zone, the server's own
// message on a refusal, the panel finds the user's running run again, Start off when nothing can be loaded.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const api = vi.hoisted(() => ({ previewBackfill: vi.fn(), startBackfill: vi.fn(), getBackfill: vi.fn(), cancelBackfill: vi.fn(), listBackfills: vi.fn() }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
// The OpenBridge checkbox item: its label is part of the control, so a click on the text ticks it (modelled with a <label>).
vi.mock('@oicl/openbridge-webcomponents-react/components/checkbox-item/checkbox-item', () => ({
  ObcCheckboxItem: (p: { status?: string; disabled?: boolean; label?: string; onChange?: (e: { detail: { status: string } }) => void }) =>
    React.createElement('label', null,
      React.createElement('input', {
        type: 'checkbox', checked: p.status === 'checked', disabled: p.disabled,
        onChange: (e: React.ChangeEvent<HTMLInputElement>) => p.onChange?.({ detail: { status: e.target.checked ? 'checked' : 'unchecked' } }),
      }),
      p.label),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/icon-button/icon-button', () => ({
  ObcIconButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('./backfillApi', async () => {
  const real = await vi.importActual<typeof import('./backfillApi')>('./backfillApi');
  return { ...real, ...api };
});

import { BackfillPanel } from './BackfillPanel';
import { POLL_MS } from './useBackfillRun';
import { setActiveZone } from '../../../cpa/activeZone';
import { stamp } from '../../Cpm/events/eventTime';
import { useAuthStore } from '../../../store/authStore';

const PREVIEW = {
  loops: [{ loopId: 'FIC101', firstOtUtc: 'a', lastOtUtc: 'b', hours: [{ hourUtc: 'h', expected: 720, onOt: 700, inOurs: 100, toLoad: 600 }] }],
  skipped: [{ loopId: 'XX', reason: 'Retired loop' }],
};
/** An axios-shaped refusal: axios.isAxiosError reads only the flag. */
const httpError = (status: number, data?: object) =>
  Object.assign(new Error(`Request failed with status code ${status}`), { isAxiosError: true, response: { status, data } });
const show = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <BackfillPanel dataSourceId="ds-1" sourceName="OT history" onClose={vi.fn()} />
  </QueryClientProvider>,
);
const range = (from: string, to: string, zone = 'UTC') => {
  fireEvent.change(screen.getByLabelText(`From · ${zone}`), { target: { value: from } });
  fireEvent.change(screen.getByLabelText(`To · ${zone}`), { target: { value: to } });
};
const typeLoops = (text: string) => fireEvent.change(screen.getByRole('textbox', { name: 'Loops' }), { target: { value: text } });
const fill = () => {
  range('2026-11-01T00:00', '2026-11-02T00:00');
  typeLoops('FIC101, FIC101 TIC7');
};
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
const allLoops = () => screen.getByRole('checkbox', { name: 'All loops' }) as HTMLInputElement;
const signIn = (username: string) => useAuthStore.setState({
  user: { user_id: 'u', username, email: '', role: 'Admin', is_active: true, permissions: ['ingestion.manage'] }, status: 'authenticated', accessToken: 't',
});

beforeEach(() => {
  Object.values(api).forEach(v => v.mockReset());
  setActiveZone('UTC');
  useAuthStore.setState({ user: null, status: 'unauthenticated', accessToken: null });
  api.previewBackfill.mockResolvedValue(PREVIEW);
  api.startBackfill.mockResolvedValue({ backfillId: 'run-1' });
  api.listBackfills.mockResolvedValue([]);
});
afterEach(() => { cleanup(); vi.useRealTimers(); setActiveZone('UTC'); });

describe('Backfill screen', () => {
  it('start is disabled until a check has run', async () => {
    show();
    expect(button('Check').disabled).toBe(true);
    fill();
    expect(button('Check').disabled).toBe(false);
    expect(button('Start').disabled).toBe(true);
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    expect(api.previewBackfill).toHaveBeenCalledWith({ dataSourceId: 'ds-1', loopIds: ['FIC101', 'TIC7'], fromUtc: '2026-11-01T00:00:00.000Z', toUtc: '2026-11-02T00:00:00.000Z' });
    expect(screen.getByText('Already here')).toBeTruthy();
    expect(screen.getByText('FIC101').closest('tr')?.textContent).toBe('FIC101620700100');
    fireEvent.change(screen.getByLabelText('To · UTC'), { target: { value: '2026-11-03T00:00' } });
    expect(button('Start').disabled).toBe(true);
  });

  it('shows the server message on a 409', async () => {
    api.startBackfill.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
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

describe('Backfill screen, v2.10.2 fixes', () => {
  // CHG-245 (DEF-3)
  it('All loops sends allLoops and no loop ids, and turns the loop field off', async () => {
    show();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    expect(button('Check').disabled).toBe(true);
    fireEvent.click(allLoops());
    expect(allLoops().checked).toBe(true);
    expect((screen.getByRole('textbox', { name: 'Loops' }) as HTMLTextAreaElement).disabled).toBe(true);
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    const body = { dataSourceId: 'ds-1', allLoops: true, fromUtc: '2026-11-01T00:00:00.000Z', toUtc: '2026-11-02T00:00:00.000Z' };
    expect(api.previewBackfill.mock.calls[0][0]).toStrictEqual(body);
    fireEvent.click(button('Start'));
    await waitFor(() => expect(api.startBackfill).toHaveBeenCalled());
    expect(api.startBackfill.mock.calls[0][0]).toStrictEqual(body);
  });

  it.each(['All loops', 'all', 'ALL  LOOPS', 'FIC101, all loops'])('typed "%s" is never sent as loop ids', text => {
    show();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops(text);
    expect(button('Check').disabled).toBe(true);
    expect(screen.getByText('Tick All loops instead')).toBeTruthy();
    fireEvent.click(button('Check'));
    expect(api.previewBackfill).not.toHaveBeenCalled();
  });

  it('a typed "All loops" is ignored once the box is ticked', async () => {
    show();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops('All loops');
    fireEvent.click(allLoops());
    expect(screen.queryByText('Tick All loops instead')).toBeNull();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(api.previewBackfill.mock.calls[0][0]).not.toHaveProperty('loopIds');
  });

  // CHG-247 (DEF-4)
  it('a preview with only unknown loops shows no rows and keeps Start off', async () => {
    api.previewBackfill.mockResolvedValue({ loops: [], skipped: [{ loopId: 'All', reason: 'Unknown loop' }, { loopId: 'loops', reason: 'Unknown loop' }] });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(screen.getAllByRole('listitem')).toHaveLength(2));
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryAllByRole('row')).toHaveLength(0);
    expect(button('Start').disabled).toBe(true);
  });

  it('does not poll before Start', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(api.getBackfill).not.toHaveBeenCalled();
  });

  // CHG-246 (DEF-5)
  it('reads From and To in the plant zone (Tehran 11:42 is 08:12Z)', async () => {
    setActiveZone('Asia/Tehran');
    show();
    range('2026-11-29T11:42', '2026-11-30T11:42', 'GMT+3:30');
    typeLoops('TIC30206');
    fireEvent.click(button('Check'));
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(api.previewBackfill.mock.calls[0][0]).toMatchObject({ fromUtc: '2026-11-29T08:12:00.000Z', toUtc: '2026-11-30T08:12:00.000Z' });
  });

  it('labels carry the zone tag', () => {
    setActiveZone('Asia/Dubai');
    show();
    expect(screen.getByLabelText('From · GST')).toBeTruthy();
    expect(screen.getByLabelText('To · GST')).toBeTruthy();
  });

  it('a time copied from the gap list gives the same instant', async () => {
    setActiveZone('Asia/Tehran');
    const gapStart = '2026-11-29T08:12:00Z';
    expect(stamp(gapStart)).toBe('29 Nov 11:42'); // what the gap list shows
    show();
    range('2026-11-29T11:42', '2026-11-29T12:42', 'GMT+3:30');
    typeLoops('TIC30206');
    fireEvent.click(button('Check'));
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(Date.parse(api.previewBackfill.mock.calls[0][0].fromUtc)).toBe(Date.parse(gapStart));
  });

  // CHG-246 (T1)
  it('a 400 shows the server message', async () => {
    api.previewBackfill.mockRejectedValue(httpError(400, { error: 'The range can be at most 7 days', field: 'toUtc' }));
    show();
    fill();
    fireEvent.click(button('Check'));
    expect((await screen.findByRole('alert')).textContent).toBe('The range can be at most 7 days');
    expect(button('Start').disabled).toBe(true);
  });

  it('a 409 without a server message still says another backfill is running', async () => {
    api.startBackfill.mockRejectedValue(httpError(409));
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
  });

  // CHG-246 (owner, 1 Dec): Check only reads, so it stays on while a run moves; Start stays off until the run has ended
  it('during an active run Check is enabled and Start is disabled', async () => {
    api.getBackfill.mockResolvedValue({ backfillId: 'run-1', state: 'LOADING' });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading'));
    expect(button('Check').disabled).toBe(false);
    expect(button('Start').disabled).toBe(true);
    fireEvent.click(button('Check'));
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByText('Already here')).toBeTruthy());
    expect(button('Check').disabled).toBe(false);
    expect(button('Start').disabled).toBe(true);
  });

  // review I-2: an answer for what the fields no longer say is dropped, so Start never sends what nobody checked
  it('a late answer for FIC101 after ticking All loops leaves no table and Start off', async () => {
    let answer: (v: typeof PREVIEW) => void = () => undefined;
    api.previewBackfill.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    show();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops('FIC101');
    fireEvent.click(button('Check'));
    fireEvent.click(allLoops());
    await act(async () => { answer(PREVIEW); await Promise.resolve(); });
    await waitFor(() => expect(button('Check').disabled).toBe(false));
    expect(screen.queryByText('Already here')).toBeNull();
    expect(screen.queryByRole('table')).toBeNull();
    expect(button('Start').disabled).toBe(true);
    expect(api.startBackfill).not.toHaveBeenCalled();
    // a new Check for All loops arms Start for exactly that
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    expect(api.previewBackfill.mock.calls[1][0]).toHaveProperty('allLoops', true);
  });

  it('a late refusal for an edited range is not shown', async () => {
    let refuse: (e: unknown) => void = () => undefined;
    api.previewBackfill.mockReturnValueOnce(new Promise((_, reject) => { refuse = reject; }));
    show();
    fill();
    fireEvent.click(button('Check'));
    fireEvent.change(screen.getByLabelText('To · UTC'), { target: { value: '2026-11-03T00:00' } });
    await act(async () => { refuse(httpError(400, { error: 'The range can be at most 7 days' })); await Promise.resolve(); });
    await waitFor(() => expect(button('Check').disabled).toBe(false));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  // review M-9: the tick box's own label ticks it
  it('clicking the All loops text ticks the box', () => {
    show();
    fireEvent.click(screen.getByText('All loops'));
    expect(allLoops().checked).toBe(true);
    expect((screen.getByRole('textbox', { name: 'Loops' }) as HTMLTextAreaElement).disabled).toBe(true);
  });

  // review M-8: a source without active loops says so (the server's words) instead of a blank result
  it('All loops on a source with no active loops shows the server message', async () => {
    api.previewBackfill.mockRejectedValue(httpError(400, { error: 'This source has no active loops', field: 'loopIds' }));
    show();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    fireEvent.click(allLoops());
    fireEvent.click(button('Check'));
    expect((await screen.findByRole('alert')).textContent).toBe('This source has no active loops');
    expect(screen.queryByRole('table')).toBeNull();
    expect(button('Start').disabled).toBe(true);
  });

  // CHG-246 (T1) + review M-7: only this user's own manual run of this source is taken over
  const OWN = { backfillId: 'run-9', state: 'LOADING', trigger: 'MANUAL', createdBy: 'op1', dataSourceId: 'ds-1' };

  it('reopening shows the running run of this user on this source', async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([{ ...OWN, dataSourceId: 'DS-1' }]);
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'LOADING', publishedCount: 12 });
    show();
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading'));
    expect(api.getBackfill).toHaveBeenCalledWith('run-9');
    expect(button('Cancel')).toBeTruthy();
    expect(button('Start').disabled).toBe(true);
  });

  it.each([
    ['another user', { createdBy: 'op2' }],
    ['an ended run', { state: 'DONE' }],
    ['another source', { dataSourceId: 'ds-2' }],
    ['a run without a source', { dataSourceId: undefined }],
    ['an automatic run', { trigger: 'AUTO' }],
    ['a gap-list Retry', { gapIds: ['g1'] }],
  ])('does not take over %s', async (_name, over) => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([{ ...OWN, ...over }]);
    show();
    await waitFor(() => expect(api.listBackfills).toHaveBeenCalled());
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 50)); });
    expect(screen.queryByRole('status')).toBeNull();
    expect(api.getBackfill).not.toHaveBeenCalled();
  });

  it("a 409 on Start for this user's own run shows its progress instead", async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValueOnce([]).mockResolvedValue([{ ...OWN, state: 'QUEUED' }]);
    api.startBackfill.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'QUEUED' });
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Waiting'));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('a 409 on Start shows the server text when the list names no source', async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([{ ...OWN, dataSourceId: undefined }]);
    api.startBackfill.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
    show();
    fill();
    fireEvent.click(button('Check'));
    await waitFor(() => expect(button('Start').disabled).toBe(false));
    fireEvent.click(button('Start'));
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
    expect(screen.queryByRole('status')).toBeNull();
  });
});
