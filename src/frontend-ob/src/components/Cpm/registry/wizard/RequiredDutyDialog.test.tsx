// @vitest-environment jsdom
// CHG-435 (loop types R02, D10): Normal mode required - the words, the draft, and the dialog that saves it (PUT required-duty).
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
  useSetRequiredDuty: () => ({
    isPending: false,
    mutate: (a: { loopId: string; req: unknown }, o: { onSuccess: (v: unknown) => void }) => { saved(a); o.onSuccess({ loopId: a.loopId, ...(a.req as object) }); },
  }),
}));

import { RequiredDutyDialog } from './RequiredDutyDialog';
import { dutyDraftOf, dutyProblem, dutyRequestOf, dutyWord } from './requiredDuty';

afterEach(() => { cleanup(); saved.mockReset(); });

describe('required duty words and draft', () => {
  it('reads Not set, Always and the approved modes in words', () => {
    expect(dutyWord(null)).toBe('Not set');
    expect(dutyWord({ kind: null })).toBe('Not set');
    expect(dutyWord({ kind: 'ALWAYS' })).toBe('Always');
    expect(dutyWord({ kind: 'EXCEPT_MODES', exceptModes: ['AUT', 'MAN'] })).toBe('Always, except in Automatic, Manual');
  });

  it('needs a mode for an exception list and sends the modes in list order; Not set clears it', () => {
    expect(dutyProblem({ kind: 'EXCEPT_MODES', modes: [] })).toBe('Choose at least one approved mode');
    expect(dutyRequestOf({ kind: 'EXCEPT_MODES', modes: ['AUT', 'OS'] })).toEqual({ kind: 'EXCEPT_MODES', exceptModes: ['OS', 'AUT'] });
    expect(dutyRequestOf({ kind: '', modes: ['AUT'] })).toEqual({ kind: null, exceptModes: null });
    expect(dutyRequestOf({ kind: 'ALWAYS', modes: ['AUT'] })).toEqual({ kind: 'ALWAYS', exceptModes: null });
    expect(dutyDraftOf({ loopId: 'X', kind: 'EXCEPT_MODES', exceptModes: ['aut', 'NOPE'] })).toEqual({ kind: 'EXCEPT_MODES', modes: ['AUT'] });
  });
});

describe('Normal mode required dialog', () => {
  it('asks for an approved mode, then saves the exception list', () => {
    const onClose = vi.fn();
    render(<MemoryRouter><RequiredDutyDialog loopId="LT_FIC10102" duty={{ loopId: 'LT_FIC10102', kind: null }} onClose={onClose} /></MemoryRouter>);
    const dialog = screen.getByRole('dialog', { name: 'Normal mode required' });
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Required' }), { target: { value: 'EXCEPT_MODES' } });
    const save = within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Automatic' }));
    expect(save.disabled).toBe(false);
    fireEvent.click(save);
    expect(saved).toHaveBeenCalledWith({ loopId: 'LT_FIC10102', req: { kind: 'EXCEPT_MODES', exceptModes: ['AUT'] } });
    expect(onClose).toHaveBeenCalled();
  });

  it('opens with the stored duty', () => {
    render(<MemoryRouter><RequiredDutyDialog loopId="X" duty={{ loopId: 'X', kind: 'ALWAYS' }} onClose={() => undefined} /></MemoryRouter>);
    expect((screen.getByRole('combobox', { name: 'Required' }) as HTMLSelectElement).value).toBe('ALWAYS');
    expect(screen.queryByRole('checkbox')).toBeNull();
  });
});
