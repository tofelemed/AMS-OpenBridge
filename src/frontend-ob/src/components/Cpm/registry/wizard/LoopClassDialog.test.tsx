// @vitest-environment jsdom
// CHG-428 (loop types R02, SME 13 / 18): Loop class - the words, the draft, and the dialog that saves it (PUT loop-class).
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean; title?: string }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled, title: p.title }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));

const { saved } = vi.hoisted(() => ({ saved: vi.fn() }));
vi.mock('../../../../hooks/useLoopTypeSettings', () => ({
  useSetLoopClass: () => ({
    isPending: false,
    mutate: (a: { loopId: string; req: unknown }, o: { onSuccess: (v: unknown) => void }) => { saved(a); o.onSuccess({ loopId: a.loopId, ...(a.req as object) }); },
  }),
}));

import { LoopClassDialog } from './LoopClassDialog';
import { classDraftOf, classRequestOf, loopClassWord } from './loopClass';

afterEach(() => { cleanup(); saved.mockReset(); });

describe('loop class words and draft', () => {
  it('reads Standard for the defaults and the declared kinds in words', () => {
    expect(loopClassWord(null)).toBe('Standard');
    expect(loopClassWord({ measurementKind: 'DIRECT', operationClass: 'CONTINUOUS' })).toBe('Standard');
    expect(loopClassWord({ measurementKind: 'VOTED_2OO3', operationClass: 'CONTINUOUS' })).toBe('Voted measurement (2 of 3)');
    expect(loopClassWord({ measurementKind: 'MEDIAN_SELECTED', operationClass: 'CONTINUOUS' })).toBe('Median-selected measurement');
    expect(loopClassWord({ measurementKind: 'DIRECT', operationClass: 'BATCH_RECIPE' })).toBe('Batch / recipe');
    expect(loopClassWord({ measurementKind: 'COMPENSATED', operationClass: 'BATCH_RECIPE' })).toBe('Compensated measurement, Batch / recipe');
  });

  it('falls back to the defaults on unknown words and sends both words', () => {
    expect(classDraftOf({ measurementKind: 'nope', operationClass: 'batch_recipe' })).toEqual({ measurementKind: 'DIRECT', operationClass: 'BATCH_RECIPE' });
    expect(classRequestOf({ measurementKind: 'DIRECT', operationClass: 'CONTINUOUS' })).toEqual({ measurementKind: 'DIRECT', operationClass: 'CONTINUOUS' });
  });
});

describe('Loop class dialog', () => {
  it('opens with the stored class and saves the choices', () => {
    const onClose = vi.fn();
    render(<MemoryRouter><LoopClassDialog loopId="LT_FIC10102" loopClass={{ loopId: 'LT_FIC10102', measurementKind: 'DIRECT', operationClass: 'CONTINUOUS' }} onClose={onClose} /></MemoryRouter>);
    const dialog = screen.getByRole('dialog', { name: 'Loop class' });
    const kind = within(dialog).getByRole('combobox', { name: 'Measurement' }) as HTMLSelectElement;
    expect(kind.value).toBe('DIRECT');
    expect(within(dialog).getAllByRole('option').map(o => o.textContent)).toEqual(['Standard', 'Voted (2 of 3)', 'Median-selected', 'Compensated', 'Continuous', 'Batch / recipe']);
    fireEvent.change(kind, { target: { value: 'COMPENSATED' } });
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Operation' }), { target: { value: 'BATCH_RECIPE' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(saved).toHaveBeenCalledWith({ loopId: 'LT_FIC10102', req: { measurementKind: 'COMPENSATED', operationClass: 'BATCH_RECIPE' } });
    expect(onClose).toHaveBeenCalled();
  });
});
