// CHG-381 / CHG-383 (loop types Phase 6B round 2b): the loop form with the Phase 5 kinds. A ratio loop in a waiting ratio shows
// "Structure signals" on Signals (wild flow, ratio set point; the p5 member-signals catalogue), typed paths are saved as tags,
// and stored member signals are always sent back. A split-range draft shows its settings and readiness; an Administrator's
// not-ready structure is saved to wait.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure } from '../../../../api/cpm/structures';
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

const { mutate, structures, draftReadiness, draftAsked } = vi.hoisted(() => ({
  mutate: vi.fn(), structures: { list: [] as unknown[] }, draftReadiness: { value: undefined as unknown }, draftAsked: vi.fn(),
}));
// the p5 member-signals DTO (cplm-api MemberSignals.ViewJson)
const catalogue = {
  signals: [
    { role: 'wild_flow', registryRole: 'WILD_FLOW', kinds: ['RATIO'], carriedBy: 'RATIO_SLAVE', unit: 'engineering unit of the wild flow', required: 'unless a WILD_FLOW member loop is registered (its PV is used)', meaning: '' },
    { role: 'ratio_sp', registryRole: 'RATIO_SP', kinds: ['RATIO'], carriedBy: 'RATIO_SLAVE', unit: 'ratio', required: 'unless the structure setting ratio is given', meaning: '' },
    { role: 'vp_b', registryRole: 'VP_B', kinds: ['SPLIT_RANGE'], carriedBy: 'MASTER', unit: '% open', required: 'unless a VALVE_B member loop is registered (its PV is the position)', meaning: '' },
    { role: 'sel', registryRole: 'SEL', kinds: ['OVERRIDE'], carriedBy: 'CANDIDATE', unit: 'flag 1 / 0', required: 'always', meaning: '' },
  ],
  settings: { RATIO: { ratio: '...' }, SPLIT_RANGE: { aClosedAt: '...' }, OVERRIDE: { selector: '...' }, FEEDFORWARD: {} },
};
vi.mock('../../../../hooks/useLoopTypes', () => {
  const q = (data: unknown) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: () => undefined });
  const m = () => () => ({ mutate: () => undefined, mutateAsync: () => Promise.resolve({}), isPending: false });
  return {
    LT_KEYS: { normalMode: (id: string) => ['nm', id], readiness: (id: string) => ['rd', id] },
    useStructures: () => q(structures.list), useNormalMode: () => q({ loopId: 'FIC10403', normalMode: null }),
    useDraftReadiness: (req: unknown) => { if (req) draftAsked(req); return q(req ? draftReadiness.value : undefined); },
    useStructureReadiness: () => q(undefined), useMemberSignals: () => q(catalogue),
    useInstruments: () => q([]), useLoopLinks: () => q([]), useLoopSuggestions: () => q([]), useDeviceOptions: () => q([]),
    useCreateStructure: m(), useSetNormalMode: m(), useEditStructure: m(), useDecideStructure: m(), useRetireStructure: m(), useEndLink: m(), useCreateLink: m(),
  };
});
// CHG-435 (loop types R02): Normal mode required reads its own hook (quietly absent here)
vi.mock('../../../../hooks/useLoopTypeSettings', () => ({
  useRequiredDuty: () => ({ data: undefined, isSuccess: false, isError: true }),
  useSetRequiredDuty: () => ({ mutate: () => undefined, isPending: false }),
  // CHG-428: the loop class beside it
  useLoopClass: () => ({ data: undefined, isSuccess: false, isError: true }),
  useSetLoopClass: () => ({ mutate: () => undefined, isPending: false }),
}));
vi.mock('../../../../hooks/useCpm', () => ({
  useCpmRegistryContract: () => ({ data: undefined }),
  useActivateLoop: () => ({ mutate, isPending: false, isError: false, error: null }),
  useCpmReadiness: () => ({ data: undefined }),
  useCpmResolutions: () => ({ data: undefined }),
  useCpmLoops: () => ({ data: { loops: ['FIC10401', 'PV30320A', 'PV30320B'].map(loopId => ({ loopId, isActive: true, displayName: '' })) } }),
}));
vi.mock('../../plantLocation', async (orig) => ({ ...(await orig<typeof import('../../plantLocation')>()), PlantLocationPicker: () => null, usePlantLocations: () => ({ data: undefined }) }));

import { AddLoopWizard } from '../../AddLoopWizard';

const loop = {
  loopId: 'FIC10403', assetId: null, displayName: 'Ratio flow', site: 'marun', area: 'hdpe', unit: 'u45',
  loopType: 'FIC', criticality: 'medium', isActive: true, monitoringEnabled: true,
  tags: { PV: 'marun/hdpe/u45/fic10403.pv', SP: 'marun/hdpe/u45/fic10403.sp', OP: 'marun/hdpe/u45/fic10403.op', MODE: 'marun/hdpe/u45/fic10403.mode', VP_B: 'marun/hdpe/u45/fic10403.vpb' },
  observabilityFlags: [], links: [], stepTestApproved: false, thresholdProfileId: null, engineering: null, model: null,
} as unknown as CpmLoop;
const ratio: ControlStructure = {
  structureId: 'r1', kind: 'RATIO', name: '', status: 'PROPOSED', validFrom: '2026-12-01T00:00:00Z', createdBy: 'eng1', createdAt: '', updatedAt: '',
  members: [{ loopId: 'FIC10403', role: 'RATIO_SLAVE' }],
};

const as = (role: string) => useAuthStore.setState({ user: { user_id: '1', username: 'u', email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const go = (name: string) => fireEvent.click(screen.getByRole('tab', { name }));
const update = () => screen.getByRole('button', { name: 'Update loop' }) as HTMLButtonElement;
const open = (l: CpmLoop = loop) => render(<MemoryRouter><AddLoopWizard existing={[l]} editLoop={l} onClose={() => undefined} /></MemoryRouter>);
const plain = { ...loop, tags: { ...(loop.tags as Record<string, string>), VP_B: undefined } } as unknown as CpmLoop;

beforeEach(() => { mutate.mockReset(); draftAsked.mockReset(); structures.list = []; draftReadiness.value = undefined; });
afterEach(cleanup);

describe('loop form, Phase 5 kinds', () => {
  it('shows the ratio loop\'s structure signals and saves them as tags, keeping the stored ones', () => {
    as('Engineer');
    structures.list = [ratio];
    open();
    go('Signals');
    // CHG-451: rows of the one Signals table, after the main signals
    // its ratio role carries wild flow and ratio set point; valve B position shows because it is stored
    expect(screen.getByRole('textbox', { name: 'Wild flow' })).toBeTruthy();
    expect(screen.getByRole('textbox', { name: 'Ratio set point' })).toBeTruthy();
    expect((screen.getByRole('textbox', { name: 'Valve B position' }) as HTMLInputElement).value).toBe('marun/hdpe/u45/fic10403.vpb');
    expect(screen.getByText('Wild flow').closest('label')!.getAttribute('title')).toMatch(/^Needed unless the wild flow has its own loop in the structure\./);
    fireEvent.click(screen.getByRole('button', { name: /add as .*fic10403\.wild_flow/ }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Ratio set point' }), { target: { value: 'bad path' } });
    expect(screen.getByText('Contains a space: UNS paths have no spaces')).toBeTruthy();
    expect(update().disabled).toBe(true);
    fireEvent.change(screen.getByRole('textbox', { name: 'Ratio set point' }), { target: { value: '' } });
    go('Review');
    expect(screen.getByTestId('cpm-review-changes').textContent).toMatch(/Wild flow.*not set.*fic10403\.wild_flow/);
    fireEvent.click(update());
    const tags = (mutate.mock.calls[0][0] as { tags: Array<{ signalRole: string; unsPath: string }> }).tags;
    expect(tags).toContainEqual({ signalRole: 'WILD_FLOW', unsPath: 'marun/hdpe/u45/fic10403.wild_flow' });
    expect(tags).toContainEqual({ signalRole: 'VP_B', unsPath: 'marun/hdpe/u45/fic10403.vpb' });
    expect(tags.some(t => t.signalRole === 'RATIO_SP')).toBe(false);
  });

  it('a loop in no Phase 5 structure, with none stored, has no structure signal rows', () => {
    as('Engineer');
    open(plain);
    go('Signals');
    expect(screen.queryByRole('textbox', { name: 'Wild flow' })).toBeNull();
    expect(document.querySelectorAll('.cpm-sig-table tbody tr')).toHaveLength(5);
  });

  it('a split-range draft: settings, readiness without the note, and an Administrator saves it to wait', () => {
    as('Admin');
    draftReadiness.value = {
      kind: 'SPLIT_RANGE', ready: false,
      items: [
        { key: 'controller', label: 'Split-range controller', state: 'MET', loopId: 'FIC10403' },
        { key: 'splitPoints', label: 'Split points', state: 'MISSING', detail: 'Enter the split points: valve A closed point, valve B open point.' },
        { key: 'valveA', label: 'Valve A position', state: 'MET', loopId: 'PV30320A' },
        { key: 'valveB', label: 'Valve B position', state: 'MET', loopId: 'FIC10403', signal: 'VP_B' },
      ],
    };
    open();
    go('Structure');
    fireEvent.click(screen.getByRole('button', { name: '+ Add structure' }));
    fireEvent.change(screen.getByRole('combobox', { name: 'Structure' }), { target: { value: 'SPLIT_RANGE' } });
    expect(screen.getAllByRole('combobox', { name: 'This loop' })[0].textContent).toMatch(/Controller.*Valve A.*Valve B/);
    // Phase 4 role-only labels: "Valve A (optional)" (was "Valve A loop (optional)")
    fireEvent.change(screen.getByLabelText('Valve A (optional)'), { target: { value: 'PV30320A' } });
    fireEvent.change(screen.getByRole('textbox', { name: 'Valve A closed at' }), { target: { value: '120' } });
    expect(screen.getByText('Valve A closed point must be a number from 0 to 100')).toBeTruthy();
    expect(update().disabled).toBe(true);
    fireEvent.change(screen.getByRole('textbox', { name: 'Valve A closed at' }), { target: { value: '50' } });
    fireEvent.change(screen.getByRole('textbox', { name: 'Note' }), { target: { value: 'typing' } });
    expect(screen.getByText('Not ready to confirm')).toBeTruthy();
    expect(screen.getByText('Enter the split points: valve A closed point, valve B open point.')).toBeTruthy();
    expect(screen.getByText('FIC10403 · Valve B position')).toBeTruthy();
    const asked = draftAsked.mock.calls.at(-1)![0] as { note: unknown; parameters: unknown; members: unknown[] };
    expect(asked.note).toBeNull();
    expect(asked.parameters).toEqual({ aClosedAt: 50 });
    expect(asked.members).toEqual([{ loopId: 'FIC10403', role: 'MASTER', outputDrives: null }, { loopId: 'PV30320A', role: 'VALVE_A', outputDrives: null }]);
    go('Review');
    expect(screen.getByText('Saved to wait: not ready to confirm')).toBeTruthy();
    expect(update().title).toBe('The split range waits: not ready to confirm');
    expect(screen.getByText(/Split range controller with PV30320A/)).toBeTruthy();
  });
});
