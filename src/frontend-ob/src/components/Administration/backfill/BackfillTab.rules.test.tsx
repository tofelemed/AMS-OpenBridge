// @vitest-environment jsdom
// CHG-251: the rules the old Backfill dialog pinned (BackfillPanel.test.tsx, CHG-234 and the v2.10.2 fixes CHG-245/246/247,
// reviews I-2, M-7, M-8, M-9), now on the Backfill tab. The Check is the Range step's Next; Start is on What's missing.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react';

const api = vi.hoisted(() => ({
  previewBackfill: vi.fn(), startBackfill: vi.fn(), getBackfill: vi.fn(), cancelBackfill: vi.fn(), listBackfills: vi.fn(), listDataSources: vi.fn(),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/checkbox-item/checkbox-item', () => ({
  ObcCheckboxItem: (p: { status?: string; label?: string; onChange?: (e: { detail: { status: string } }) => void }) =>
    React.createElement('label', null,
      React.createElement('input', {
        type: 'checkbox', checked: p.status === 'checked',
        onChange: (e: React.ChangeEvent<HTMLInputElement>) => p.onChange?.({ detail: { status: e.target.checked ? 'checked' : 'unchecked' } }),
      }),
      p.label),
}));
vi.mock('./backfillApi', async () => {
  const real = await vi.importActual<typeof import('./backfillApi')>('./backfillApi');
  const { listDataSources: _skip, ...calls } = api;
  return { ...real, ...calls };
});
vi.mock('../dataSourcesApi', async () => ({ ...(await vi.importActual<typeof import('../dataSourcesApi')>('../dataSourcesApi')), listDataSources: api.listDataSources }));

import { POLL_MS } from './useBackfillRun';
import { setActiveZone } from '../../../cpa/activeZone';
import { stamp } from '../../Cpm/events/eventTime';
import {
  NEXT, PREVIEW, allLoops, button, fill, httpError, loopsBox, next, open, range, show, signIn, signOut, source, tab, toMissing, typeLoops,
} from './backfillTestKit';

const status = () => screen.getByRole('status').textContent ?? '';
const onResult = () => waitFor(() => expect(tab('Result').getAttribute('aria-selected')).toBe('true'));
/** Range filled, checked and started: run-1 on the Result step, reading `run`. */
const startWith = async (run: Record<string, unknown>) => {
  api.getBackfill.mockResolvedValue({ backfillId: 'run-1', ...run });
  await open();
  fireEvent.click(await toMissing());
  await waitFor(() => expect(screen.getByRole('status')).toBeTruthy());
};

beforeEach(() => {
  Object.values(api).forEach(v => v.mockReset());
  setActiveZone('UTC');
  signOut();
  api.listDataSources.mockResolvedValue([source('ds-1', 'OT history')]);
  api.previewBackfill.mockResolvedValue(PREVIEW);
  api.startBackfill.mockResolvedValue({ backfillId: 'run-1' });
  api.listBackfills.mockResolvedValue([]);
});
afterEach(() => { cleanup(); vi.useRealTimers(); setActiveZone('UTC'); });

describe('Backfill rules: Check and Start (CHG-234)', () => {
  it('Start waits for a Check of exactly what is typed', async () => {
    await open();
    const start = await toMissing();
    expect(start.disabled).toBe(false);
    expect(api.previewBackfill).toHaveBeenCalledWith({ dataSourceId: 'ds-1', loopIds: ['FIC101', 'TIC7'], fromUtc: '2026-11-01T00:00:00.000Z', toUtc: '2026-11-02T00:00:00.000Z' });
    expect(screen.getByText('FIC101').closest('tr')?.textContent).toBe('FIC1016207001');
  });

  it.each([
    ['with the server text', { error: 'Another backfill is running' }],
    ['without a server text', undefined],
  ])('a 409 on Start says another backfill is running, %s', async (_name, data) => {
    api.startBackfill.mockRejectedValue(httpError(409, data));
    await open();
    fireEvent.click(await toMissing());
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
    expect(tab("What's missing").getAttribute('aria-selected')).toBe('true');
  });

  it('stops polling when the run is done', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    api.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING' }).mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 4200 });
    await open();
    fireEvent.click(await toMissing());
    await waitFor(() => expect(status()).toContain('Loading'));
    expect(button('Cancel')).toBeTruthy();
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS + 100); });
    await waitFor(() => expect(status()).toContain('4,200 samples loaded'));
    const calls = api.getBackfill.mock.calls.length;
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS * 3); });
    expect(api.getBackfill.mock.calls.length).toBe(calls);
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  });

  it('does not poll before Start', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    await open();
    await toMissing();
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(api.getBackfill).not.toHaveBeenCalled();
  });

  it('offers Retry when the status cannot be read', async () => {
    api.getBackfill.mockRejectedValueOnce(new Error('boom')).mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 1 });
    await open();
    fireEvent.click(await toMissing());
    expect((await screen.findByText('Could not read the backfill status', {}, { timeout: 10000 })).getAttribute('role')).toBe('alert');
    fireEvent.click(button('Retry'));
    await waitFor(() => expect(status()).toContain('1 samples loaded'));
  }, 20000);

  it('refreshes after Cancel and shows why the run failed', async () => {
    api.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'LOADING' }).mockResolvedValue({ backfillId: 'run-1', state: 'FAILED', error: 'reader timeout' });
    api.cancelBackfill.mockResolvedValue(undefined);
    await open();
    fireEvent.click(await toMissing());
    await waitFor(() => expect(status()).toContain('Loading'));
    fireEvent.click(button('Cancel'));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Failed: reader timeout'));
    expect(api.cancelBackfill).toHaveBeenCalledWith('run-1');
    expect(api.getBackfill.mock.calls.length).toBe(2);
  });

  it('shows the results and days only once the recalculation is done (Task 3.6)', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    api.getBackfill.mockResolvedValueOnce({ backfillId: 'run-1', state: 'RECALCULATING' })
      .mockResolvedValue({ backfillId: 'run-1', state: 'DONE', publishedCount: 10, resultsUpdated: 42, daysUpdated: 3 });
    await open();
    fireEvent.click(await toMissing());
    await waitFor(() => expect(status()).toContain('Recalculating'));
    expect(status()).not.toContain('recalculated');
    await act(async () => { await vi.advanceTimersByTimeAsync(POLL_MS + 100); });
    await waitFor(() => expect(status()).toContain('Done: 10 samples loaded, 42 results recalculated, 3 days updated'));
  });

  // final review B (c): the backend refuses Cancel once loading has finished
  it.each(['QUEUED', 'LOADING', 'VERIFYING'])('offers Cancel while the run is %s', async state => {
    await startWith({ state });
    expect(button('Cancel')).toBeTruthy();
  });
  it.each(['LOADED', 'RECALCULATING', 'DONE', 'CANCELLED'])('offers no Cancel once the run is %s', async state => {
    await startWith({ state });
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  });

  // final review B (d): a DONE note is one short plain line, the raw text on hover, never a failure
  it.each([
    ['results too old to recalculate', 'Too old to recalculate'],
    ['nothing to load', 'Nothing to load'],
    ['some results were still arriving', 'Some results were still arriving'],
    ['loop list changed', 'Loop list changed'],
  ])('shows the DONE note "%s" as a plain line', async (raw, line) => {
    await startWith({ state: 'DONE', publishedCount: 0, resultsUpdated: 0, daysUpdated: 0, error: raw });
    expect(screen.getByText(line).getAttribute('title')).toBe(raw);
    expect(status()).not.toContain('Failed');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('Backfill rules: loops and times (CHG-245, CHG-246, CHG-247)', () => {
  it('All loops sends allLoops and no loop ids, and turns the loop field off', async () => {
    api.getBackfill.mockResolvedValue({ backfillId: 'run-1', state: 'QUEUED' });
    await open();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    fireEvent.click(allLoops());
    expect(loopsBox().disabled).toBe(true);
    next();
    fireEvent.click(await screen.findByRole('button', { name: 'Start' }));
    await waitFor(() => expect(api.startBackfill).toHaveBeenCalled());
    const body = { dataSourceId: 'ds-1', allLoops: true, fromUtc: '2026-11-01T00:00:00.000Z', toUtc: '2026-11-02T00:00:00.000Z' };
    expect(api.previewBackfill.mock.calls[0][0]).toStrictEqual(body);
    expect(api.startBackfill.mock.calls[0][0]).toStrictEqual(body);
  });

  it.each(['All loops', 'all', 'ALL  LOOPS', 'FIC101, all loops'])('typed "%s" is never sent as loop ids', async text => {
    await open();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops(text);
    expect(screen.getByText('Tick All loops instead')).toBeTruthy();
    next();
    expect(api.previewBackfill).not.toHaveBeenCalled();
    expect(screen.getAllByText('Tick All loops instead')).toHaveLength(1);
  });

  it('a typed "All loops" is ignored once the box is ticked', async () => {
    await open();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops('All loops');
    fireEvent.click(allLoops());
    expect(screen.queryByText('Tick All loops instead')).toBeNull();
    next();
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(api.previewBackfill.mock.calls[0][0]).not.toHaveProperty('loopIds');
  });

  it('clicking the All loops text ticks the box (review M-9)', async () => {
    await open();
    fireEvent.click(screen.getByText('All loops'));
    expect(allLoops().checked).toBe(true);
    expect(loopsBox().disabled).toBe(true);
  });

  it('labels carry the zone tag', async () => {
    setActiveZone('Asia/Dubai');
    await open();
    expect(screen.getByLabelText('From · GST')).toBeTruthy();
    expect(screen.getByLabelText('To · GST')).toBeTruthy();
  });

  it('a time copied from the gap list gives the same instant', async () => {
    setActiveZone('Asia/Tehran');
    const gapStart = '2026-11-29T08:12:00Z';
    expect(stamp(gapStart)).toBe('29 Nov 11:42');
    await open();
    range('2026-11-29T11:42', '2026-11-29T12:42', 'GMT+3:30');
    typeLoops('TIC30206');
    next();
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(Date.parse(api.previewBackfill.mock.calls[0][0].fromUtc)).toBe(Date.parse(gapStart));
  });

  it.each([
    ['a refused range', { error: 'The range can be at most 7 days', field: 'toUtc' }, false],
    ['a source with no active loops (review M-8)', { error: 'This source has no active loops', field: 'loopIds' }, true],
  ])('a 400 on the Check shows the server words for %s and stays on Range', async (_name, data, all) => {
    api.previewBackfill.mockRejectedValue(httpError(400, data));
    await open();
    if (all) { range('2026-11-01T00:00', '2026-11-02T00:00'); fireEvent.click(allLoops()); } else fill();
    next();
    expect((await screen.findByRole('alert')).textContent).toBe(data.error);
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect(tab("What's missing").getAttribute('aria-disabled')).toBe('true');
  });
});

describe('Backfill rules: stale answers (review I-2)', () => {
  it('a late answer for FIC101 after ticking All loops is dropped', async () => {
    let answer: (v: typeof PREVIEW) => void = () => undefined;
    api.previewBackfill.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    await open();
    range('2026-11-01T00:00', '2026-11-02T00:00');
    typeLoops('FIC101');
    next();
    fireEvent.click(allLoops());
    await act(async () => { answer(PREVIEW); await Promise.resolve(); });
    await waitFor(() => expect(button(NEXT).disabled).toBe(false));
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByRole('table')).toBeNull();
    expect(api.startBackfill).not.toHaveBeenCalled();
    next();
    expect((await screen.findByRole('button', { name: 'Start' }) as HTMLButtonElement).disabled).toBe(false);
    expect(api.previewBackfill.mock.calls[1][0]).toHaveProperty('allLoops', true);
  });

  it('a late refusal for an edited range is not shown', async () => {
    let refuse: (e: unknown) => void = () => undefined;
    api.previewBackfill.mockReturnValueOnce(new Promise((_, reject) => { refuse = reject; }));
    await open();
    fill();
    next();
    fireEvent.change(screen.getByLabelText('To · UTC'), { target: { value: '2026-11-03T00:00' } });
    await act(async () => { refuse(httpError(400, { error: 'The range can be at most 7 days' })); await Promise.resolve(); });
    await waitFor(() => expect(button(NEXT).disabled).toBe(false));
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('Backfill rules: own run only (CHG-246 T1, review M-7)', () => {
  const OWN = { backfillId: 'run-9', state: 'LOADING', trigger: 'MANUAL', createdBy: 'op1', dataSourceId: 'ds-1' };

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
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByRole('status')).toBeNull();
    expect(api.getBackfill).not.toHaveBeenCalled();
  });

  it("a 409 on Start for this user's own run shows its progress instead", async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValueOnce([]).mockResolvedValue([{ ...OWN, state: 'QUEUED' }]);
    api.startBackfill.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'QUEUED' });
    await open();
    fireEvent.click(await toMissing());
    await onResult();
    await waitFor(() => expect(status()).toContain('Waiting'));
    expect(api.getBackfill).toHaveBeenCalledWith('run-9');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('a 409 on Start shows the server text when the list names no source', async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([{ ...OWN, dataSourceId: undefined }]);
    api.startBackfill.mockRejectedValue(httpError(409, { error: 'Another backfill is running' }));
    await open();
    fireEvent.click(await toMissing());
    expect((await screen.findByRole('alert')).textContent).toBe('Another backfill is running');
    expect(screen.queryByRole('status')).toBeNull();
  });
});
