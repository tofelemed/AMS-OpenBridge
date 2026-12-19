// CHG-321..324 (loop types Phase 6A, owner decisions 1 and 4 of 18 Dec): the loop form's Structure tab sits between
// Classification and Signals. It holds the normal mode and this loop's structures; a new structure is saved right after the
// loop (it needs the loop registered), listed in the review first. An Engineer's cascade is sent for confirmation, an
// Administrator's is confirmed on save. The replaced "Control structure" value is kept as it was and shown read-only.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';
import { useAuthStore } from '../../../../store/authStore';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; disabled?: boolean; title?: string; onClick?: () => void }) =>
    React.createElement('button', { disabled: p.disabled, title: p.title, onClick: p.onClick }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/icon-button/icon-button', () => ({
  ObcIconButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { onClick: p.onClick }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-content-copy-google', () => ({ ObiContentCopyGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));

const { createStructure, setNormalMode, createLink, mutate } = vi.hoisted(() => ({ createStructure: vi.fn(), setNormalMode: vi.fn(), createLink: vi.fn(), mutate: vi.fn() }));
vi.mock('../../../../hooks/useLoopTypes', () => {
  const q = (data: unknown) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: () => undefined });
  const m = (fn?: (...a: unknown[]) => unknown) => () => ({ mutate: fn ?? (() => undefined), mutateAsync: (a: unknown) => Promise.resolve(fn?.(a)), isPending: false });
  return {
    LT_KEYS: { normalMode: (id: string) => ['nm', id], readiness: (id: string) => ['rd', id] },
    // CHG-381..383 (Phase 5): readiness and the member-signal catalogue (not asked for a cascade)
    useDraftReadiness: () => ({ ...q(undefined), isSuccess: false }), useStructureReadiness: () => ({ ...q(undefined), isSuccess: false }),
    useMemberSignals: () => ({ ...q(undefined), isSuccess: false }),
    useStructures: () => q([]), useNormalMode: () => q({ loopId: 'TIC20601', normalMode: null }),
    useInstruments: () => q([]), useLoopLinks: () => q([]),
    useLoopSuggestions: () => q([{ signalRole: 'PV', kind: 'PRIMARY', tagKey: 'TT20601', tagName: 'TT20601', deviceTypeCode: 'Temperature Transmitter', twinValve: false }]),
    useDeviceOptions: () => q([]),
    useCreateStructure: m(a => { createStructure(a); return { structure: { structureId: 'n1', kind: 'CASCADE', status: 'PROPOSED', members: [{ loopId: 'TIC20601', role: 'MASTER' }, { loopId: 'LIC20601', role: 'SLAVE' }] } }; }),
    useSetNormalMode: m(a => setNormalMode(a)),
    useEditStructure: m(), useDecideStructure: m(), useRetireStructure: m(), useEndLink: m(),
    useCreateLink: m(createLink),
  };
});
// CHG-435 (loop types R02): Normal mode required beside the normal mode of a registered loop
vi.mock('../../../../hooks/useLoopTypeSettings', () => ({
  useRequiredDuty: () => ({ data: { loopId: 'TIC20601', kind: 'EXCEPT_MODES', exceptModes: ['AUT'] }, isSuccess: true, isError: false }),
  useSetRequiredDuty: () => ({ mutate: () => undefined, isPending: false }),
  // CHG-428: the loop class beside it
  useLoopClass: () => ({ data: { loopId: 'TIC20601', measurementKind: 'VOTED_2OO3', operationClass: 'CONTINUOUS' }, isSuccess: true, isError: false }),
  useSetLoopClass: () => ({ mutate: () => undefined, isPending: false }),
}));
vi.mock('../../../../hooks/useCpm', () => ({
  useCpmRegistryContract: () => ({ data: undefined }),
  useActivateLoop: () => ({ mutate, isPending: false, isError: false, error: null }),
  useCpmReadiness: () => ({ data: undefined }),
  useCpmResolutions: () => ({ data: undefined }),
  useCpmLoops: () => ({ data: { loops: [{ loopId: 'LIC20601', isActive: true, displayName: 'Level' }] } }),
}));
vi.mock('../../plantLocation', async (orig) => ({ ...(await orig<typeof import('../../plantLocation')>()), PlantLocationPicker: () => null }));

import { AddLoopWizard } from '../../AddLoopWizard';

const loop = {
  loopId: 'TIC20601', assetId: null, displayName: 'Reactor temperature', site: 'marun', area: 'hdpe', unit: 'u45',
  loopType: 'TIC', criticality: 'medium', isActive: true, monitoringEnabled: true,
  tags: { PV: 'marun/hdpe/u45/tic20601.pv', SP: 'marun/hdpe/u45/tic20601.sp', OP: 'marun/hdpe/u45/tic20601.op', MODE: 'marun/hdpe/u45/tic20601.mode' },
  observabilityFlags: [], links: [], stepTestApproved: false, thresholdProfileId: null, engineering: { pvMin: 0, pvMax: 250, pvUnit: 'C' },
  model: { topology: 'CASCADE_MASTER', classificationSource: 'EXPLICIT' },
} as unknown as CpmLoop;

const as = (role: string) => useAuthStore.setState({ user: { user_id: '1', username: 'u', email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const next = () => fireEvent.click(screen.getByRole('button', { name: /^Next: / }));
const open = () => render(<MemoryRouter><AddLoopWizard existing={[loop]} editLoop={loop} onClose={() => undefined} /></MemoryRouter>);

beforeEach(() => { createStructure.mockReset(); setNormalMode.mockReset(); mutate.mockReset(); createLink.mockReset(); });
afterEach(cleanup);

describe('loop form Structure tab', () => {
  it('sits between Classification and Signals, no Control structure field left in Classification', () => {
    as('Engineer');
    open();
    expect(screen.getAllByRole('tab').map(t => t.textContent)).toEqual(['Identity', 'Classification', 'Structure', 'Signals', 'Review']);
    next();
    expect(screen.queryByLabelText('Control structure')).toBeNull();
    next();
    expect(screen.getByRole('combobox', { name: 'Normal mode' })).toBeTruthy();
    // CHG-435: Normal mode required, changed in its centred dialog
    expect(screen.getByText('Always, except in Automatic')).toBeTruthy();
    fireEvent.click(screen.getAllByRole('button', { name: 'Change' })[0]);
    expect((screen.getByRole('combobox', { name: 'Required' }) as HTMLSelectElement).value).toBe('EXCEPT_MODES');
    expect((screen.getByRole('checkbox', { name: 'Automatic' }) as HTMLInputElement).checked).toBe(true);
    fireEvent.click(within(screen.getByRole('dialog', { name: 'Normal mode required' })).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog', { name: 'Normal mode required' })).toBeNull();
    // CHG-428: Loop class beside it, changed in its centred dialog
    expect(screen.getByText('Voted measurement (2 of 3)')).toBeTruthy();
    fireEvent.click(screen.getAllByRole('button', { name: 'Change' })[1]);
    expect((screen.getByRole('combobox', { name: 'Measurement' }) as HTMLSelectElement).value).toBe('VOTED_2OO3');
    fireEvent.click(within(screen.getByRole('dialog', { name: 'Loop class' })).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog', { name: 'Loop class' })).toBeNull();
    expect(screen.getByText('Single loop')).toBeTruthy();
    expect(screen.getByText(/Earlier setting:/)).toBeTruthy();
  });

  it('saves the normal mode and an Engineer’s cascade after the loop, sent for confirmation', async () => {
    as('Engineer');
    mutate.mockImplementation((req: Record<string, unknown>, o: { onSuccess: (l: CpmLoop) => unknown }) => o.onSuccess(loop));
    open();
    next(); next();
    fireEvent.change(screen.getByRole('combobox', { name: 'Normal mode' }), { target: { value: 'AUT' } });
    fireEvent.click(screen.getByRole('button', { name: '+ Add structure' }));
    expect((screen.getByRole('button', { name: /^Next: / }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Slave loop'), { target: { value: 'LIC20601' } });
    next(); next();
    expect(screen.getByTestId('cpm-review-changes').textContent).toMatch(/Normal mode.*Not set.*Automatic/);
    expect(screen.getByText(/Cascade master of LIC20601/)).toBeTruthy();
    expect(screen.getByText('Waits for a second person to confirm')).toBeTruthy();
    expect(screen.getByText('The cascade is sent for confirmation')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Update loop' }));
    expect((mutate.mock.calls[0][0] as { model?: { topology?: string } }).model?.topology).toBe('CASCADE_MASTER');
    expect(await screen.findByText('Sent for confirmation')).toBeTruthy();
    expect(setNormalMode).toHaveBeenCalledWith({ loopId: 'TIC20601', normalMode: 'AUT' });
    expect(createStructure.mock.calls[0][0]).toMatchObject({
      kind: 'CASCADE', members: [{ loopId: 'TIC20601', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'LIC20601', role: 'SLAVE', outputDrives: 'VALVE' }],
    });
  });

  it('shows the PV device on Signals: an Administrator links the suggested one, an Engineer reads why not', () => {
    as('Engineer');
    open();
    next(); next(); next();
    expect(screen.getAllByText('Only an administrator can link devices').length).toBeGreaterThan(0);
    cleanup();
    as('Admin');
    open();
    next(); next(); next();
    expect((screen.getByRole('combobox', { name: 'Instrument' }) as HTMLSelectElement).value).toBe('TT20601');
    fireEvent.click(screen.getAllByRole('button', { name: 'Confirm' })[0]);
    expect(createLink.mock.calls[0][0]).toMatchObject({ loopId: 'TIC20601', req: { signalRole: 'PV', tagName: 'TT20601', fromSuggestion: true } });
  });
});
