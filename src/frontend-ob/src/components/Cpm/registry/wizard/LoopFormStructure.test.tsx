// CHG-321..324 (loop types Phase 6A, owner decisions 1 and 4 of 18 Dec): the loop form's Structure tab sits between
// Classification and Signals. It holds the normal mode and this loop's structures; a new structure is saved right after the
// loop (it needs the loop registered), listed in the review first. An Engineer's cascade is sent for confirmation, an
// Administrator's is confirmed on save. The replaced "Control structure" value is kept as it was.
// CHG-451 (owner review 21 Dec 2026): every tab of an edit opens at once; Normal mode required, Loop class and device links
// moved to the loop page; the structures link to their pages (no Change / End here).
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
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
vi.mock('../../plantLocation', async (orig) => ({ ...(await orig<typeof import('../../plantLocation')>()), PlantLocationPicker: () => null, usePlantLocations: () => ({ data: undefined }) }));

import { AddLoopWizard } from '../../AddLoopWizard';

const loop = {
  loopId: 'TIC20601', assetId: null, displayName: 'Reactor temperature', site: 'marun', area: 'hdpe', unit: 'u45',
  loopType: 'TIC', criticality: 'medium', isActive: true, monitoringEnabled: true,
  tags: { PV: 'marun/hdpe/u45/tic20601.pv', SP: 'marun/hdpe/u45/tic20601.sp', OP: 'marun/hdpe/u45/tic20601.op', MODE: 'marun/hdpe/u45/tic20601.mode' },
  observabilityFlags: [], links: [], stepTestApproved: false, thresholdProfileId: null, engineering: { pvMin: 0, pvMax: 250, pvUnit: 'C' },
  model: { topology: 'CASCADE_MASTER', classificationSource: 'EXPLICIT' },
} as unknown as CpmLoop;

const as = (role: string) => useAuthStore.setState({ user: { user_id: '1', username: 'u', email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const go = (name: string) => fireEvent.click(screen.getByRole('tab', { name }));
const update = () => screen.getByRole('button', { name: 'Update loop' }) as HTMLButtonElement;
const open = () => render(<MemoryRouter><AddLoopWizard existing={[loop]} editLoop={loop} onClose={() => undefined} /></MemoryRouter>);

beforeEach(() => { createStructure.mockReset(); setNormalMode.mockReset(); mutate.mockReset(); createLink.mockReset(); });
afterEach(cleanup);

describe('loop form Structure tab', () => {
  it('sits between Classification and Signals, no Control structure field left in Classification', () => {
    as('Engineer');
    open();
    expect(screen.getAllByRole('tab').map(t => t.textContent)).toEqual(['Identity', 'Classification', 'Structure', 'Signals', 'Review']);
    go('Classification');
    expect(screen.queryByLabelText('Control structure')).toBeNull();
    go('Structure');
    expect(screen.getByRole('combobox', { name: 'Normal mode' })).toBeTruthy();
    // CHG-451: Normal mode required and Loop class are on the loop page; no Change / End / "?" / Earlier setting here
    expect(screen.queryByText('Always, except in Automatic')).toBeNull();
    expect(screen.queryByText('Voted measurement (2 of 3)')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
    expect(document.querySelectorAll('.ui-toggletip__button')).toHaveLength(0);
    expect(screen.getByText('Single loop')).toBeTruthy();
    expect(screen.queryByText(/Earlier setting:/)).toBeNull();
  });

  it('saves the normal mode and an Engineer’s cascade after the loop, sent for confirmation', async () => {
    as('Engineer');
    mutate.mockImplementation((req: Record<string, unknown>, o: { onSuccess: (l: CpmLoop) => unknown }) => o.onSuccess(loop));
    open();
    go('Structure');
    fireEvent.change(screen.getByRole('combobox', { name: 'Normal mode' }), { target: { value: 'AUT' } });
    fireEvent.click(screen.getByRole('button', { name: '+ Add structure' }));
    expect(update().disabled).toBe(true);
    // Phase 4 (CHG-45x) role-only labels: "Slave" (was "Slave loop")
    fireEvent.change(screen.getByLabelText('Slave'), { target: { value: 'LIC20601' } });
    go('Review');
    expect(screen.getByTestId('cpm-review-changes').textContent).toMatch(/Normal mode.*Not set.*Automatic/);
    expect(screen.getByText(/Cascade master of LIC20601/)).toBeTruthy();
    expect(screen.getByText('Waits for a second person to confirm')).toBeTruthy();
    expect(update().title).toBe('The cascade is sent for confirmation');
    fireEvent.click(update());
    expect((mutate.mock.calls[0][0] as { model?: { topology?: string } }).model?.topology).toBe('CASCADE_MASTER');
    expect(await screen.findByText('Sent for confirmation')).toBeTruthy();
    expect(setNormalMode).toHaveBeenCalledWith({ loopId: 'TIC20601', normalMode: 'AUT' });
    expect(createStructure.mock.calls[0][0]).toMatchObject({
      kind: 'CASCADE', members: [{ loopId: 'TIC20601', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'LIC20601', role: 'SLAVE', outputDrives: 'VALVE' }],
    });
  });

  it('links no device on Signals: that is on the loop page', () => {
    as('Admin');
    open();
    go('Signals');
    expect(screen.queryByRole('combobox', { name: 'Instrument' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Confirm' })).toBeNull();
    expect(createLink).not.toHaveBeenCalled();
  });
});
