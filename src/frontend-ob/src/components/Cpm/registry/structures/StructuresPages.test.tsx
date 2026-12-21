// CHG-318 / CHG-319 / CHG-329 (loop types Phase 6A; owner change of 18 Dec: no side drawers): the Structures tab lists the
// structures with their filters in the address; a row opens the structure's own page; "‹ Structures" returns to the same list.
// Waiting: the proposer cannot decide, another person confirms or rejects; Reject and End open centred dialogs.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ControlStructure } from '../../../../api/cpm/structures';
import type { CpmLoop } from '../../../../api/cpmApi';
import { useAuthStore } from '../../../../store/authStore';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean; title?: string }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled, title: p.title }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-file-upload-google', () => ({ ObiFileUploadGoogle: () => null }));

const base = { name: '', note: null, validFrom: '2026-12-01T00:00:00Z', createdAt: '2026-12-01T00:00:00Z', updatedAt: '2026-12-01T00:00:00Z' };
const structures: ControlStructure[] = [
  { ...base, structureId: 'c1', kind: 'CASCADE', status: 'CONFIRMED', createdBy: 'admin', confirmedAt: '2026-12-01T00:00:00Z', confirmedBy: 'admin',
    members: [{ loopId: 'TIC10101', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'FIC10102', role: 'SLAVE', outputDrives: 'VALVE' }] },
  { ...base, structureId: 'c2', kind: 'CASCADE', status: 'PROPOSED', createdBy: 'eng1', note: 'From the DCS',
    members: [{ loopId: 'TIC20601', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'LIC20601', role: 'SLAVE', outputDrives: 'VALVE' }] },
  { ...base, structureId: 'r1', kind: 'RATIO', status: 'PROPOSED', createdBy: 'admin',
    members: [{ loopId: 'FIC10403', role: 'RATIO_SLAVE' }, { loopId: 'FIC10401', role: 'WILD_FLOW' }] },
];
// CHG-382: the p5 readiness DTO (cplm-api StructureReadinessView) of the waiting ratio: wild flow met by its loop, ratio missing
const ratioReadiness = {
  structureId: 'r1', kind: 'RATIO', status: 'PROPOSED', ready: false,
  items: [
    { key: 'wildFlow', label: 'Wild flow', state: 'MET', loopId: 'FIC10401', signal: null, detail: null, optional: null },
    { key: 'ratio', label: 'Ratio', state: 'MISSING', loopId: 'FIC10403', signal: 'RATIO_SP', optional: null,
      detail: 'Enter the ratio, or add a ratio set point signal to FIC10403 in the Loop Registry.' },
  ],
};
const ok = <T,>(data: T) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: vi.fn() });
const decide = vi.fn();
vi.mock('../../../../hooks/useLoopTypes', () => ({
  LT_KEYS: { normalMode: (id: string) => ['cpm', 'structures', 'normal-mode', id], readiness: (id: string) => ['cpm', 'structures', id, 'readiness'] },
  useStructureReadiness: (id: string | null, enabled?: boolean) => (enabled !== false && id === 'r1' ? ok(ratioReadiness) : { ...ok(undefined), isSuccess: false }),
  useDraftReadiness: () => ({ ...ok(undefined), isSuccess: false }),
  useStructures: () => ok(structures),
  useStructureHistory: () => ok([{ historyId: 1, structureId: 'c2', action: 'PROPOSE', actor: 'eng1', at: '2026-12-01T08:00:00Z', note: null }]),
  useDecideStructure: () => ({ mutate: decide, isPending: false }),
  useRetireStructure: () => ({ mutate: vi.fn(), isPending: false }),
  useCreateStructure: () => ({ mutateAsync: vi.fn(), isPending: false }),
  useEditStructure: () => ({ mutateAsync: vi.fn(), isPending: false }),
}));
vi.mock('../../../../api/cpm/structures', () => ({
  getNormalMode: (loopId: string) => Promise.resolve({ loopId, normalMode: 'AUT' }),
  getStructureReadiness: () => Promise.resolve(ratioReadiness),
}));
const loops = ['TIC10101', 'FIC10102', 'TIC20601', 'LIC20601', 'FIC10403', 'FIC10401'].map(loopId => ({ loopId, isActive: true, site: 'hdpe' }) as CpmLoop);
vi.mock('../../../../hooks/useCpm', () => ({ useCpmLoops: () => ({ data: { loops } }) }));

import { StructuresTab } from './StructuresTab';
import { StructurePage, shownHistory } from './StructurePage';

const as = (username: string, role: string) =>
  useAuthStore.setState({ user: { user_id: '1', username, email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const show = (at = '/cpm/registry?tab=structures') => render(
  <QueryClientProvider client={new QueryClient()}>
    <MemoryRouter initialEntries={[at]}>
      <Routes>
        <Route path="/cpm/registry" element={<StructuresTab loops={loops} addOpen={false} importOpen={false} onDialogClose={() => undefined} />} />
        <Route path="/cpm/registry/structures/:structureId" element={<StructurePage />} />
      </Routes>
    </MemoryRouter>
  </QueryClientProvider>,
);
const titles = () => screen.getAllByRole('row').slice(1).map(r => within(r).getAllByRole('cell')[0].querySelector('strong')?.textContent);
const heads = () => within(screen.getAllByRole('row')[0]).getAllByRole('columnheader').map(h => h.textContent);

beforeEach(() => { decide.mockReset(); as('eng2', 'Engineer'); });
afterEach(cleanup);

describe('Structures', () => {
  it('lists structures, counts each filter and shows the waiting ones', () => {
    show();
    expect(titles()).toEqual(['TIC10101 → FIC10102', 'TIC20601 → LIC20601', 'FIC10401 → FIC10403']);
    // CHG-452: Name · Type · Status · From; one pill per status cell
    expect(heads()).toEqual(['Name', 'Type', 'Status', 'From', 'Open the structure']);
    const cascade = screen.getByText('TIC20601 → LIC20601').closest('tr')!;
    expect(within(cascade).getByText('Cascade')).toBeTruthy();
    expect(within(cascade).getByText('Ready to confirm')).toBeTruthy();
    expect(within(cascade).queryByText('Waiting')).toBeNull();
    expect(screen.getByText('waiting for confirmation')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Show' }));
    expect(titles()).toEqual(['TIC20601 → LIC20601', 'FIC10401 → FIC10403']);
    const kinds = within(screen.getByRole('combobox', { name: 'Structure' })).getAllByRole('option').map(o => o.textContent);
    expect(kinds).toContain('Cascade (1)');
    expect(kinds).toContain('Ratio (1)');
  });

  it('opens a structure on its own page, not a drawer, and returns to the same filtered list', () => {
    show();
    fireEvent.change(screen.getByRole('combobox', { name: 'Structure' }), { target: { value: 'CASCADE' } });
    fireEvent.click(screen.getByText('TIC20601 → LIC20601').closest('tr')!);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByRole('heading', { level: 1, name: 'TIC20601 → LIC20601' })).toBeTruthy();
    expect(document.querySelector('.lt-approve')?.textContent).toBe('Proposed by eng1');
    expect(screen.getByText('From the DCS')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'TIC20601' }).getAttribute('href')).toBe('/cpm/registry/TIC20601?tab=structures&skind=CASCADE');
    fireEvent.click(screen.getByRole('button', { name: 'Confirm' }));
    expect(decide.mock.calls[0][0]).toEqual({ id: 'c2', decision: 'confirm' });
    fireEvent.click(screen.getByRole('button', { name: 'Reject' }));
    const dialog = screen.getByRole('dialog', { name: 'Reject' });
    expect(within(dialog).getByText('Write a reason first')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    const back = screen.getByRole('link', { name: /Structures/ });
    expect(back.getAttribute('href')).toBe('/cpm/registry?tab=structures&skind=CASCADE');
    fireEvent.click(back);
    expect(titles()).toEqual(['TIC10101 → FIC10102', 'TIC20601 → LIC20601']);
  });

  it('keeps the proposer from deciding, and lets an Engineer end a confirmed structure (owner Q6)', () => {
    as('eng1', 'Engineer');
    show('/cpm/registry/structures/c2?tab=structures');
    expect(document.querySelector('.lt-approve')?.textContent).toBe('Proposed by you');
    expect((screen.getByRole('button', { name: 'Confirm' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Another person must confirm it')).toBeTruthy();
    cleanup();
    show('/cpm/registry/structures/c1?tab=structures');
    expect(screen.queryByRole('columnheader', { name: 'Output sets' })).toBeNull();
    expect(screen.getByText('Slave drives')).toBeTruthy();
    expect(screen.getByText('Control valve')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'End' }));
    const dialog = screen.getByRole('dialog', { name: 'End' });
    expect(within(dialog).getByText('End on')).toBeTruthy();
    expect(within(dialog).getByText('Reason')).toBeTruthy();
  });

  // CHG-452
  it('drops a Proposed line that the same person confirms directly in the same minute', () => {
    const h = (historyId: number, action: 'PROPOSE' | 'CONFIRM', actor: string, at: string, note: string | null = null) =>
      ({ historyId, structureId: 'c1', action, actor, at, note });
    const ids = (rows: ReturnType<typeof h>[]) => shownHistory(rows).map(r => r.historyId);
    expect(ids([h(1, 'PROPOSE', 'admin', '2026-12-01T08:00:10Z'), h(2, 'CONFIRM', 'admin', '2026-12-01T08:00:40Z', '[confirmed directly]')])).toEqual([2]);
    expect(ids([h(1, 'PROPOSE', 'eng1', '2026-12-01T08:00:10Z'), h(2, 'CONFIRM', 'admin', '2026-12-01T08:00:40Z')])).toEqual([1, 2]);
  });

  it('says when a structure does not exist', () => {
    show('/cpm/registry/structures/nope?tab=structures');
    expect(screen.getByText('No such structure')).toBeTruthy();
  });

  // CHG-382 (loop types Phase 6B round 2b)
  it('marks a waiting ratio on the list with what is missing', async () => {
    show();
    const row = screen.getByText('FIC10401 → FIC10403').closest('tr')!;
    const mark = await within(row).findByText('1 missing');
    expect(within(row).queryByText('Waiting')).toBeNull();
    expect(mark.closest('[title]')?.getAttribute('title')).toMatch(/^Not ready: 1 missing Enter the ratio/);
  });

  it('shows a ratio\'s readiness on its page and keeps Confirm until it is ready', () => {
    show('/cpm/registry/structures/r1?tab=structures');
    expect(screen.getByRole('heading', { name: 'Ready to confirm' })).toBeTruthy();
    expect(screen.getByText('Not ready to confirm')).toBeTruthy();
    // CHG-452: a met item from a member loop is not repeated (the Loops card has it)
    expect(screen.queryByText('Loop FIC10401')).toBeNull();
    expect(screen.getByText(/Enter the ratio, or add a ratio set point signal/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open FIC10403 signals' }).getAttribute('href'))
      .toBe('/cpm/registry/FIC10403?tab=structures&edit=signals');
    expect((screen.getByRole('button', { name: 'Confirm' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Not ready: 1 missing')).toBeTruthy();
  });
});
