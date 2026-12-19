// CHG-381 (loop types Phase 6B round 2b): Add structure with an override - two or more competing loops, the selector setting,
// the readiness from cplm-api (POST structures/readiness, p5 DraftReadinessView) and the save words: an Administrator saves a
// ready structure, an Engineer sends it for confirmation.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean; title?: string }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled, title: p.title }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));

const { create, asked } = vi.hoisted(() => ({ create: vi.fn(), asked: vi.fn() }));
const ready = {
  kind: 'OVERRIDE', ready: true,
  items: ['PIC1', 'FIC2', 'TIC3'].map(loopId => ({ key: 'selected', label: 'Selected signal', state: 'MET', loopId, signal: 'SEL' })),
};
vi.mock('../../../../hooks/useLoopTypes', () => {
  const q = (data: unknown) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: () => undefined });
  return {
    useDraftReadiness: (req: unknown) => { if (req) asked(req); return q(req ? ready : undefined); },
    useCreateStructure: () => ({ mutateAsync: (r: unknown) => { create(r); return Promise.resolve({ structure: { structureId: 'n' } }); }, isPending: false }),
    useEditStructure: () => ({ mutateAsync: vi.fn(), isPending: false }),
    useRetireStructure: () => ({ mutateAsync: vi.fn(), isPending: false }),
  };
});

import { StructureFormDialog } from './StructureFormDialog';

const loops = ['PIC1', 'FIC2', 'TIC3'].map(loopId => ({ loopId, isActive: true }) as CpmLoop);
const show = (elevated: boolean, onDone = vi.fn()) => render(
  <MemoryRouter><StructureFormDialog loops={loops} elevated={elevated} onClose={() => undefined} onDone={onDone} /></MemoryRouter>,
);

beforeEach(() => { create.mockReset(); asked.mockReset(); });
afterEach(cleanup);

describe('Add structure: override', () => {
  it('takes three competing loops and the selector, shows it is ready, and an Administrator saves it', async () => {
    const onDone = vi.fn();
    show(true, onDone);
    const dialog = screen.getByRole('dialog', { name: 'Add structure' });
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Structure' }), { target: { value: 'OVERRIDE' } });
    fireEvent.change(within(dialog).getAllByRole('combobox', { name: 'Competing loop' })[0], { target: { value: 'PIC1' } });
    fireEvent.change(within(dialog).getAllByRole('combobox', { name: 'Competing loop' })[1], { target: { value: 'FIC2' } });
    expect(within(dialog).queryByText('Ready to confirm')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: '+ Add competing loop' }));
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    expect(within(dialog).getByText('Choose the added competing loop, or remove it')).toBeTruthy();
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Competing loop 3' }), { target: { value: 'TIC3' } });
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Selector takes' }), { target: { value: 'LOW' } });
    expect(within(dialog).getAllByText('Selected signal')).toHaveLength(3);
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(create.mock.calls[0][0]).toMatchObject({
      kind: 'OVERRIDE', parameters: { selector: 'LOW' },
      members: [{ loopId: 'PIC1', role: 'CANDIDATE' }, { loopId: 'FIC2', role: 'CANDIDATE' }, { loopId: 'TIC3', role: 'CANDIDATE' }],
    });
    await vi.waitFor(() => expect(onDone).toHaveBeenCalled());
  });

  it('an Engineer sends it for confirmation; a cascade never asks readiness', () => {
    show(false);
    const dialog = screen.getByRole('dialog', { name: 'Add structure' });
    expect(within(dialog).getByRole('button', { name: 'Send for confirmation' })).toBeTruthy();
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Master loop (outer)' }), { target: { value: 'PIC1' } });
    fireEvent.change(within(dialog).getByRole('combobox', { name: 'Slave loop (inner)' }), { target: { value: 'FIC2' } });
    expect(asked).not.toHaveBeenCalled();
    expect(within(dialog).queryByText(/later version/)).toBeNull();
  });
});
