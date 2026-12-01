// @vitest-environment jsdom
// CHG-251: Administration › Backfill, the steps Range → What's missing → Result (the owner-approved sample
// docs/theme/redesign/samples/backfill-tab-proposal.html). The CHG-234/245/246/247 rules moved from the old dialog are in
// BackfillTab.rules.test.tsx.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';

const api = vi.hoisted(() => ({
  previewBackfill: vi.fn(), startBackfill: vi.fn(), getBackfill: vi.fn(), cancelBackfill: vi.fn(), listBackfills: vi.fn(), listDataSources: vi.fn(),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) => React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));
// The OpenBridge tag: its label renders as the tag's text (one tag per total).
vi.mock('@oicl/openbridge-webcomponents-react/components/tag/tag', () => ({
  ObcTag: (p: { label?: string }) => React.createElement('span', { 'data-testid': 'total-tag' }, p.label),
}));
// The OpenBridge checkbox item: its label is part of the control, so a click on the text ticks it (modelled with a <label>).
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

import { setActiveZone } from '../../../cpa/activeZone';
import {
  NEXT, PREVIEW, allLoops, bigPreview, button, fill, httpError, loopsBox, next, open, range, show, signIn, signOut, source, tab, toMissing,
} from './backfillTestKit';
import { plural } from './stepParts';

const OWN = { backfillId: 'run-9', state: 'LOADING', trigger: 'MANUAL', createdBy: 'op1', dataSourceId: 'ds-1' };
/** Range filled, checked and started: the Result step for run-1, whose status reads `run`. */
const startWith = async (run: Record<string, unknown>) => {
  api.getBackfill.mockResolvedValue({ backfillId: 'run-1', ...run });
  await open();
  fireEvent.click(await toMissing());
  await waitFor(() => expect(tab('Result').getAttribute('aria-selected')).toBe('true'));
};

beforeEach(() => {
  Object.values(api).forEach(v => v.mockReset());
  setActiveZone('UTC');
  signOut();
  api.listDataSources.mockResolvedValue([source('ds-1', 'OT history'), source('mq', 'Broker', { sourceType: 'MQTT' }), source('off', 'Old history', { isActive: false })]);
  api.previewBackfill.mockResolvedValue(PREVIEW);
  api.startBackfill.mockResolvedValue({ backfillId: 'run-1' });
  api.listBackfills.mockResolvedValue([]);
});
afterEach(() => { cleanup(); vi.useRealTimers(); setActiveZone('UTC'); });

describe('plural', () => {
  it('writes the count with its noun in the right number', () => {
    expect(plural(1, 'sample', 'samples')).toBe('1 sample');
    expect(plural(0, 'sample', 'samples')).toBe('0 samples');
    expect(plural(95_612, 'sample', 'samples')).toBe('95,612 samples');
  });
});

describe('Backfill tab, Range', () => {
  it('shows the step tabs and the Range buttons with their texts', async () => {
    await open();
    expect(screen.getAllByRole('tab').map(t => t.textContent)).toEqual(['Range', "What's missing", 'Result']);
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect(tab('Result').getAttribute('aria-disabled')).toBe('true');
    expect(screen.getAllByRole('button').filter(b => b.getAttribute('role') !== 'tab').map(b => b.textContent))
      .toEqual(expect.arrayContaining(['Cancel', NEXT]));
    expect(screen.getByLabelText('From · UTC')).toBeTruthy();
    expect(screen.getByText('All loops')).toBeTruthy();
    expect(screen.queryByText(/Step \d/)).toBeNull();
  });

  it('one plant history source shows as text', async () => {
    await open();
    expect(screen.getByText('OT history')).toBeTruthy();
    expect(screen.queryByRole('combobox', { name: 'Source' })).toBeNull();
    expect(screen.queryByText('Broker')).toBeNull();
  });

  it('two plant history sources give a select, and the Check reads the chosen one', async () => {
    api.listDataSources.mockResolvedValue([source('ds-1', 'OT history'), source('ds-2', 'Second history')]);
    await open();
    const select = screen.getByRole('combobox', { name: 'Source' }) as HTMLSelectElement;
    expect([...select.options].map(o => o.textContent)).toEqual(['OT history', 'Second history']);
    fireEvent.change(select, { target: { value: 'ds-2' } });
    fill();
    next();
    await waitFor(() => expect(api.previewBackfill).toHaveBeenCalled());
    expect(api.previewBackfill.mock.calls[0][0]).toMatchObject({ dataSourceId: 'ds-2' });
  });

  it('no plant history source gives one line and no steps', async () => {
    api.listDataSources.mockResolvedValue([source('mq', 'Broker', { sourceType: 'MQTT' })]);
    show();
    expect(await screen.findByText('Add a plant history source in Data sources.')).toBeTruthy();
    expect(screen.queryAllByRole('tab')).toHaveLength(0);
    expect(screen.queryAllByRole('button')).toHaveLength(0);
  });

  // review M-10
  it('a plant history source that is turned off says to turn it on', async () => {
    api.listDataSources.mockResolvedValue([source('mq', 'Broker', { sourceType: 'MQTT' }), source('off', 'Old history', { isActive: false })]);
    show();
    expect(await screen.findByText('Turn on the plant history source in Data sources.')).toBeTruthy();
    expect(screen.queryByText('Add a plant history source in Data sources.')).toBeNull();
    expect(screen.queryAllByRole('tab')).toHaveLength(0);
  });

  it('Next runs the Check with the plant-time range and All loops (Tehran 21:30 is 18:00Z)', async () => {
    setActiveZone('Asia/Tehran');
    await open();
    range('2026-11-29T21:30', '2026-11-30T16:30', 'GMT+3:30');
    fireEvent.click(allLoops());
    next();
    await waitFor(() => expect(tab("What's missing").getAttribute('aria-selected')).toBe('true'));
    expect(api.previewBackfill.mock.calls[0][0]).toStrictEqual({ dataSourceId: 'ds-1', fromUtc: '2026-11-29T18:00:00.000Z', toUtc: '2026-11-30T13:00:00.000Z', allLoops: true });
  });

  it('Next with an empty field stays on Range and says why', async () => {
    await open();
    next();
    expect(screen.getByRole('alert').textContent).toBe('From and To are required');
    range('2026-11-01T00:00', '2026-11-02T00:00');
    next();
    expect(screen.getByRole('alert').textContent).toBe('Enter at least one loop or tick All loops');
    expect(api.previewBackfill).not.toHaveBeenCalled();
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
  });

  it('Cancel clears the inputs', async () => {
    await open();
    fill();
    fireEvent.click(allLoops());
    fireEvent.click(button('Cancel'));
    expect((screen.getByLabelText('From · UTC') as HTMLInputElement).value).toBe('');
    expect(loopsBox().value).toBe('');
    expect(allLoops().checked).toBe(false);
  });
});

describe("Backfill tab, What's missing", () => {
  it('says one loop, one hour and one slot in the singular (lab check, 1 Dec)', async () => {
    api.previewBackfill.mockResolvedValue({
      loops: [{ loopId: 'FIC30202', hours: [{ hourUtc: '2026-11-29T15:00:00Z', expected: 720, onOt: 2384, inOurs: 719, toLoad: 1 }] }],
      skipped: [],
    });
    await open();
    await toMissing();
    expect(screen.getAllByTestId('total-tag').map(t => t.textContent)).toEqual(['1 loop', '1 hour', '1 slot missing', '2,384 samples available']);
  });

  it('shows the totals first, then each loop, then the loops not loaded', async () => {
    api.previewBackfill.mockResolvedValue(bigPreview());
    await open();
    await toMissing();
    expect(screen.getAllByTestId('total-tag').map(t => t.textContent)).toEqual(['58 loops', '19 hours', '95,612 slots missing', '2,661,840 samples available']);
    expect(screen.getByRole('list', { name: 'Totals' })).toBeTruthy();
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toEqual(['Loop', 'Missing', 'Available', 'Hours with gaps']);
    expect(screen.getByText('LIC00000').closest('tr')?.title.split('\n')[0]).toBe('29 Nov 18:00 · 87 missing · 2,416 available');
    expect(screen.getAllByRole('listitem').filter(i => !i.closest('[aria-label="Totals"]')).map(i => i.textContent))
      .toEqual(['Not loaded: PIC51208 — no data on the plant history']);
    fireEvent.click(button('+ 52 more'));
    expect(within(screen.getByRole('table')).getAllByRole('row')).toHaveLength(59);
  });

  it('Start is off when nothing can be loaded', async () => {
    api.previewBackfill.mockResolvedValue({ loops: [], skipped: [{ loopId: 'All', reason: 'Unknown loop' }, { loopId: 'loops', reason: 'Unknown loop' }] });
    await open();
    const start = await toMissing();
    expect(start.disabled).toBe(true);
    expect(screen.getAllByRole('listitem').map(i => i.textContent)).toEqual(['Not loaded: All — Unknown loop', 'Not loaded: loops — Unknown loop']);
    expect(screen.queryByRole('table')).toBeNull();
  });

  // Review Focus 2
  it('changing the range after the Check clears What\'s missing until a new Check', async () => {
    await open();
    await toMissing();
    fireEvent.click(button('← Back'));
    expect((screen.getByLabelText('To · UTC') as HTMLInputElement).value).toBe('2026-11-02T00:00');
    expect(tab("What's missing").getAttribute('aria-disabled')).toBeNull();
    fireEvent.change(screen.getByLabelText('To · UTC'), { target: { value: '2026-11-03T00:00' } });
    expect(tab("What's missing").getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(tab("What's missing"));
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByRole('button', { name: 'Start' })).toBeNull();
    next();
    expect((await screen.findByRole('button', { name: 'Start' }) as HTMLButtonElement).disabled).toBe(false);
    expect(api.previewBackfill).toHaveBeenCalledTimes(2);
  });

  it('Start sends exactly what was checked and lands on Result', async () => {
    api.getBackfill.mockResolvedValue({ backfillId: 'run-1', state: 'QUEUED' });
    await open();
    fireEvent.click(await toMissing());
    await waitFor(() => expect(api.startBackfill).toHaveBeenCalled());
    expect(api.startBackfill.mock.calls[0][0]).toStrictEqual(api.previewBackfill.mock.calls[0][0]);
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Waiting'));
    // owner, 1 Dec: Range stays open during a run; What's missing waits for a new Check
    expect(tab('Range').getAttribute('aria-disabled')).toBeNull();
    expect(tab("What's missing").getAttribute('aria-disabled')).toBe('true');
  });

  // review M-9
  it('Back is off while Start is in flight', async () => {
    let answer: (v: { backfillId: string }) => void = () => undefined;
    api.startBackfill.mockReturnValueOnce(new Promise(resolve => { answer = resolve; }));
    api.getBackfill.mockResolvedValue({ backfillId: 'run-1', state: 'QUEUED' });
    await open();
    fireEvent.click(await toMissing());
    expect(button('← Back').disabled).toBe(true);
    expect(button('Start').disabled).toBe(true);
    await act(async () => { answer({ backfillId: 'run-1' }); await Promise.resolve(); });
    await waitFor(() => expect(tab('Result').getAttribute('aria-selected')).toBe('true'));
  });

  // review M-11
  it("a refused Start shows the server words and stays on What's missing", async () => {
    api.startBackfill.mockRejectedValue(httpError(400, { error: 'The range can be at most 7 days' }));
    await open();
    fireEvent.click(await toMissing());
    expect((await screen.findByRole('alert')).textContent).toBe('The range can be at most 7 days');
    expect(tab("What's missing").getAttribute('aria-selected')).toBe('true');
    expect(tab('Result').getAttribute('aria-disabled')).toBe('true');
    expect(button('Start').disabled).toBe(false);
    expect(button('← Back').disabled).toBe(false);
  });
});

// owner, 1 Dec: "Check stays enabled during a run; Start stays off" (review M-1)
describe('Backfill tab, during a run', () => {
  it('Range and the Check stay open, Start stays off, and Result still shows the run', async () => {
    await startWith({ state: 'LOADING', loopsTotal: 58, loopsDone: 41, publishedCount: 67_540 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading · 41 of 58 loops'));
    fireEvent.click(tab('Range'));
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect((screen.getByLabelText('To · UTC') as HTMLInputElement).value).toBe('2026-11-02T00:00');
    fireEvent.change(screen.getByLabelText('To · UTC'), { target: { value: '2026-11-03T00:00' } });
    expect(button(NEXT).disabled).toBe(false);
    next();
    const start = (await screen.findByRole('button', { name: 'Start' })) as HTMLButtonElement;
    expect(api.previewBackfill).toHaveBeenCalledTimes(2);
    expect(api.previewBackfill.mock.calls[1][0]).toMatchObject({ toUtc: '2026-11-03T00:00:00.000Z' });
    expect(start.disabled).toBe(true);
    expect(button('← Back').disabled).toBe(false);
    fireEvent.click(tab('Result'));
    expect(tab('Result').getAttribute('aria-selected')).toBe('true');
    expect(screen.getByRole('status').textContent).toContain('Loading · 41 of 58 loops · 67,540 samples loaded');
    expect(button('Cancel')).toBeTruthy();
    expect(api.startBackfill).toHaveBeenCalledTimes(1);
  });

  it('Start comes back once the run has ended', async () => {
    await startWith({ state: 'DONE', publishedCount: 3 });
    await waitFor(() => expect(button('New backfill').disabled).toBe(false));
    fireEvent.click(tab('Range'));
    next();
    expect(((await screen.findByRole('button', { name: 'Start' })) as HTMLButtonElement).disabled).toBe(false);
  });

  it("the user's own run found on opening keeps Range open and Start off", async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([OWN]);
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'LOADING' });
    show();
    await waitFor(() => expect(tab('Result').getAttribute('aria-selected')).toBe('true'));
    fireEvent.click(tab('Range'));
    fill();
    next();
    expect(((await screen.findByRole('button', { name: 'Start' })) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(tab('Result'));
    expect(screen.getByRole('status').textContent).toContain('Loading');
  });
});

describe('Backfill tab, Result', () => {
  it('shows the run state with its counts while loading, and Cancel', async () => {
    await startWith({ state: 'LOADING', loopsTotal: 58, loopsDone: 41, publishedCount: 67_540 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading · 41 of 58 loops · 67,540 samples loaded'));
    expect(button('Cancel')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New backfill' })).toBeNull();
  });

  // review M-3
  it.each([
    ['while loading', { state: 'LOADING', loopsTotal: 1, loopsDone: 1, publishedCount: 1 }, 'Loading · 1 of 1 loop · 1 sample loaded'],
    ['at the end', { state: 'DONE', publishedCount: 1, resultsUpdated: 1, daysUpdated: 1 }, 'Done: 1 sample loaded, 1 result recalculated, 1 day updated'],
  ])('says one sample, result, day and loop in the singular %s', async (_name, run, line) => {
    await startWith(run);
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain(line));
  });

  // review M-4
  it('a waiting run shows no loop count before loading starts', async () => {
    await startWith({ state: 'QUEUED', loopsTotal: 58, loopsDone: 0, publishedCount: 0 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Waiting'));
    expect(screen.getByRole('status').textContent).not.toContain('of 58');
    expect(screen.getByRole('status').textContent).not.toContain('loaded');
  });

  // review M-11
  it('a failed run with no server text says it did not finish', async () => {
    await startWith({ state: 'FAILED', error: '  ' });
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Failed: The backfill did not finish'));
  });

  it('New backfill is off while the first status read is on its way', async () => {
    api.getBackfill.mockReturnValue(new Promise(() => undefined));
    await open();
    fireEvent.click(await toMissing());
    await waitFor(() => expect(tab('Result').getAttribute('aria-selected')).toBe('true'));
    expect(button('New backfill').disabled).toBe(true);
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('leaves the loop count out when the run does not carry it', async () => {
    await startWith({ state: 'LOADING', publishedCount: 548 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading · 548 samples loaded'));
    expect(screen.getByRole('status').textContent).not.toContain('loops');
  });

  it('says what was done at the end', async () => {
    await startWith({ state: 'DONE', publishedCount: 95_612, resultsUpdated: 1_312, daysUpdated: 2 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Done: 95,612 samples loaded, 1,312 results recalculated, 2 days updated'));
    expect(button('New backfill').disabled).toBe(false);
  });

  // Review Focus 4
  it('a failed run says why in the server words, and New backfill is on', async () => {
    await startWith({ state: 'FAILED', error: 'The history did not answer in time' });
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Failed: The history did not answer in time'));
    expect(button('New backfill').disabled).toBe(false);
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  });

  it('a cancelled run says so, and New backfill is on', async () => {
    await startWith({ state: 'CANCELLED', publishedCount: 12 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Cancelled'));
    expect(button('New backfill').disabled).toBe(false);
  });

  it('New backfill stays off while the results are recalculated', async () => {
    await startWith({ state: 'RECALCULATING', publishedCount: 12 });
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Recalculating'));
    expect(button('New backfill').disabled).toBe(true);
  });

  it('New backfill returns to Range with empty inputs', async () => {
    await startWith({ state: 'DONE', publishedCount: 1 });
    await waitFor(() => expect(button('New backfill').disabled).toBe(false));
    fireEvent.click(button('New backfill'));
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
    expect((screen.getByLabelText('From · UTC') as HTMLInputElement).value).toBe('');
    expect((screen.getByLabelText('To · UTC') as HTMLInputElement).value).toBe('');
    expect(loopsBox().value).toBe('');
    expect(allLoops().checked).toBe(false);
    expect(tab("What's missing").getAttribute('aria-disabled')).toBe('true');
    expect(screen.queryByRole('status')).toBeNull();
  });

  // Review Focus 1
  it("opening the tab while the user's own run moves lands on Result for that run", async () => {
    signIn('op1');
    api.listBackfills.mockResolvedValue([OWN]);
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'LOADING', loopsTotal: 58, loopsDone: 41, publishedCount: 67_540 });
    show();
    await waitFor(() => expect(screen.getByRole('status').textContent).toContain('Loading · 41 of 58 loops · 67,540 samples loaded'));
    expect(api.getBackfill).toHaveBeenCalledWith('run-9');
    expect(tab('Result').getAttribute('aria-selected')).toBe('true');
    expect(tab('Range').getAttribute('aria-disabled')).toBeNull();
    expect(button('Cancel')).toBeTruthy();
  });

  it('a resumed run on the second source selects that source for the next backfill', async () => {
    signIn('op1');
    api.listDataSources.mockResolvedValue([source('ds-1', 'OT history'), source('ds-2', 'Second history')]);
    api.listBackfills.mockResolvedValue([{ ...OWN, dataSourceId: 'DS-2' }]);
    api.getBackfill.mockResolvedValue({ backfillId: 'run-9', state: 'DONE', publishedCount: 3 });
    show();
    await waitFor(() => expect(button('New backfill').disabled).toBe(false));
    fireEvent.click(button('New backfill'));
    expect((screen.getByRole('combobox', { name: 'Source' }) as HTMLSelectElement).value).toBe('ds-2');
    expect(tab('Range').getAttribute('aria-selected')).toBe('true');
  });
});
