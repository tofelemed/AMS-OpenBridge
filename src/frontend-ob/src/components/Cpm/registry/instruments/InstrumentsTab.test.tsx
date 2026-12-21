// CHG-325..328 (owner-approved sample loop-types-instruments.html): the Instruments tab. Three to-do tiles with the coverage
// counts (a click presses the tile and shows its view; Never reported filters the list); the state counts only in the State
// dropdown; a row opens the device's own page (CHG-329, no side drawers) and its back link keeps the list's filters; Import device list is an administrator's (an Engineer reads the reason, no Apply).
// CHG-450 (UI cleanup): the counts are the Overview's KPI cards; Health settings, Health effects and Import end the filter row;
// the list is Device · Type · State · Linked loop · Last report; the device page has no id, lifecycle or last change.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { CoverageReport, ImportPlan, InstrumentListItem } from '../../../../api/cpm/instruments';
import { useAuthStore } from '../../../../store/authStore';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean; title?: string }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled, title: p.title }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-link-remove', () => ({ ObiLinkRemove: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-file-upload-google', () => ({ ObiFileUploadGoogle: () => null }));
vi.mock('../../plantLocation', () => ({
  usePlantLocations: () => ({ data: { units: [{ contextualPath: 'hdpe/section_100/u1001', name: '1001 · Polymerization Reactor 1' }] } }),
}));

const devices: InstrumentListItem[] = [
  { device: { tagKey: 'FT10405', tagName: 'FT10405', deviceTypeCode: 'Flow Transmitter', manufacturerName: 'Yokogawa', modelNumber: 'EJA110E', unitId: 'U-1001', protocol: 'FF-H1' },
    inLastImport: true, health: { state: 'OK', noComm: false, stateSince: '2026-12-02T14:10:00Z' }, links: [{ linkId: 'l1', loopId: 'FIC10405', signalRole: 'PV', linkKind: 'PRIMARY' }] },
  { device: { tagKey: 'FT10406', tagName: 'FT10406', deviceTypeCode: 'Flow Transmitter', unitId: 'U-1001' },
    inLastImport: true, health: { state: 'F', noComm: false, stateSince: '2026-12-17T21:05:00Z' }, links: [] },
  { device: { tagKey: 'PT60278', tagName: 'PT60278', deviceTypeCode: 'Pressure Transmitter', manufacturerName: 'Rosemount', modelNumber: '2088', unitId: 'U-6002', protocol: 'HART', deviceId: 'DEV-0412' },
    inLastImport: true, health: { state: 'S', noComm: true, noCommSince: '2026-12-17T09:00:00Z', stateSince: '2026-12-16T06:40:00Z', faultDescription: 'Sensor value out of range', faultCode: '62', lastObservedAt: '2026-12-16T06:40:00Z', freshnessBasis: 'CHANGE_ONLY', faultCause: 'Process pressure above the limit', faultRemedy: 'Check the sensor range' } as InstrumentListItem['health'],
    links: [{ linkId: 'l2', loopId: 'PIC60278', signalRole: 'PV', linkKind: 'PRIMARY' }] },
  { device: { tagKey: 'LT_40101', tagName: 'LT_40101', deviceTypeCode: 'Level Transmitter', unitId: 'U-4001' }, inLastImport: true, health: null, links: [] },
];
const coverage: CoverageReport = {
  loops: 10, devices: 4,
  loopsWithoutDevice: [{ loopId: 'FIC10406', displayName: 'Hydrogen feed', unit: 'u1001', missing: ['VALVE'] }, { loopId: 'TIC30401', unit: 'u3001', missing: ['PV'] }],
  devicesNeverReported: [{ tagKey: 'LT_40101', tagName: 'LT_40101', unitId: 'U-4001', linked: false }],
  unknownTags: [{ tagKey: 'FT10411', tagName: 'FT10411', deviceType: 'Flow', state: 'OK', noComm: false, messages: 3 }],
};
const plan: ImportPlan = {
  counts: { new: 1, changed: 1, unchanged: 5, decommissioned: 0, rejected: 1, notInFile: 2 },
  rows: [
    { line: 2, tagName: 'TT20604', tagKey: 'TT20604', outcome: 'NEW', changes: {}, warnings: [], record: { tagKey: 'TT20604', tagName: 'TT20604', deviceTypeCode: 'Temperature Transmitter' } },
    { line: 3, tagName: 'PT60278', tagKey: 'PT60278', outcome: 'CHANGED', changes: { model_number: { from: '3051', to: '2088' } }, warnings: [] },
    { line: 4, tagName: 'FT10405', tagKey: 'FT10405', outcome: 'UNCHANGED', changes: {}, warnings: [] },
    { line: 212, tagName: 'FT 10#33', outcome: 'REJECTED', reason: 'the tag has characters that are not allowed', changes: {}, warnings: [] },
  ],
  notInFile: ['A', 'B'], missingColumns: [], ignoredColumns: [],
};

const ok = <T,>(data: T) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: vi.fn() });
const importMutate = vi.fn();
vi.mock('../../../../hooks/useLoopTypes', () => ({
  useInstruments: () => ok(devices),
  useCoverage: () => ok(coverage),
  useInstrument: (tag: string | null) => ({
    one: ok({ device: devices.find(d => d.device.tagName === tag), links: [{ linkId: 'l2', loopId: 'PIC60278', signalRole: 'PV', tagKey: 'PT60278', linkKind: 'PRIMARY', validFrom: '2026-12-01T00:00:00Z', origin: 'MANUAL', createdBy: 'a', createdAt: '2026-12-01T00:00:00Z' }] }),
    health: ok([{ observationId: 'o1', receivedAt: '2026-12-16T06:40:00Z', state: 'S', commLoss: false, faultDescription: 'Sensor value out of range' }]),
    history: ok([{ historyId: 1, action: 'CHANGE', changes: '{"model_number":{"From":"3051","To":"2088"}}', actor: 'a', at: '2026-12-18T08:00:00Z' }]),
  }),
  useEndLink: () => ({ mutate: vi.fn(), isPending: false }),
  useCachedInstrument: () => undefined,
  useImportDevices: () => ({ mutate: importMutate, isPending: false }),
}));

import { InstrumentsTab } from './InstrumentsTab';
import { DevicePage } from './DevicePage';

const as = (role: string) => useAuthStore.setState({ user: { user_id: '1', username: 'u', email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const show = (at = '/cpm/registry?tab=instruments') =>
  render(<MemoryRouter initialEntries={[at]}><InstrumentsTab /></MemoryRouter>);
const tile = (cap: string) => [...document.querySelectorAll<HTMLButtonElement>('.in-cards__group > .cpm-kpicard')].find(b => b.querySelector('.cpm-kpicard__label')?.textContent === cap)!;
const openImport = () => { show(); fireEvent.click(screen.getByRole('button', { name: 'Import' })); };
const rowTags = () => screen.getAllByRole('row').slice(1).map(r => within(r).getAllByRole('cell')[0].querySelector('strong')?.textContent);

beforeEach(() => { importMutate.mockReset(); as('Admin'); });
afterEach(cleanup);

describe('InstrumentsTab', () => {
  it('shows the three to-do counts as KPI cards and a click presses the card and shows its view', () => {
    show();
    expect(tile('Loops without a device').querySelector('.cpm-kpicard__value')!.textContent).toBe('2');
    expect(tile('Loops without a device').className).toContain('cpm-kpicard--warn');
    expect(tile('No live message').textContent).toBe('No live message1');
    expect(tile('Tags not in the list').textContent).toBe('Tags not in the list1');
    expect(document.querySelector('.lt-tile, .lt-tile__sub')).toBeNull();
    expect(rowTags()).toEqual(['FT10405', 'FT10406', 'PT60278', 'LT_40101']);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toEqual(['Device', 'Type', 'State', 'Linked loop', 'Last report', 'Open the device']);
    expect(within(screen.getByText('FT10405').closest('td')!).queryByText(/Yokogawa/)).toBeNull();
    expect(screen.getByText('FT10406').closest('tr')!.querySelector('td[data-label="Linked loop"]')!.textContent).toBe('—');   // not linked
    const filters = screen.getByRole('group', { name: 'Device filters' });
    expect(Array.from(filters.querySelectorAll('button')).map(b => b.textContent)).toEqual(['Export CSV']);
    // CHG-453: the tab's own buttons sit at the top right, beside the cards
    expect(Array.from(screen.getByRole('group', { name: 'Instrument actions' }).querySelectorAll('button')).map(b => b.textContent))
      .toEqual(['Health settings', 'Health effects', 'Import']);
    expect((screen.getByLabelText('Find device') as HTMLInputElement).placeholder).toBe('Search devices');

    fireEvent.click(tile('No live message'));
    expect(tile('No live message').getAttribute('aria-pressed')).toBe('true');
    expect(rowTags()).toEqual(['LT_40101']);
    fireEvent.click(tile('No live message'));
    expect(tile('No live message').getAttribute('aria-pressed')).toBe('false');
    expect(rowTags()).toHaveLength(4);

    fireEvent.click(tile('Tags not in the list'));
    expect(screen.getByRole('heading', { name: /Tags not in the list/ })).toBeTruthy();
    expect(screen.getByText('FT10411')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '‹ All devices' }));
    expect(tile('Tags not in the list').getAttribute('aria-pressed')).toBe('false');

    fireEvent.click(tile('Loops without a device'));
    expect(screen.getByText('Valve positioner')).toBeTruthy();
    expect(screen.queryByText('Hydrogen feed')).toBeNull();   // the loop cell is the tag only
    expect(screen.getByText('FIC10406').getAttribute('title')).toBe('Hydrogen feed');
    const links = screen.getAllByRole('link', { name: 'Link devices' }) as HTMLAnchorElement[];
    expect(links[0].getAttribute('href')).toMatch(/^\/cpm\/registry\/FIC10406\?.*link=VP/);   // only the positioner is missing
    expect(links[1].getAttribute('href')).toMatch(/^\/cpm\/registry\/TIC30401\?.*link=PV/);
    expect(links[0].getAttribute('href')).not.toContain('edit=');
  });

  it('scopes the loops without a device by the plant selector’s unit', () => {
    show('/cpm/registry?tab=instruments&view=nodev&site=hdpe&unit=u1001');
    expect(tile('Loops without a device').textContent).toContain('1');
    expect(screen.getByText('FIC10406')).toBeTruthy();
    expect(screen.queryByText('TIC30401')).toBeNull();
  });

  it('counts each state only in the State dropdown, over the other filters', () => {
    show();
    const state = screen.getByRole('combobox', { name: 'State' });
    const labels = within(state).getAllByRole('option').map(o => o.textContent);
    expect(labels).toEqual(['All states', 'OK (1)', 'Failure (1)', 'Function check (0)', 'Out of specification (0)',
      'Maintenance request (0)', 'No comm (1)', 'Not checked (1)']);
    fireEvent.change(screen.getByRole('combobox', { name: 'Type' }), { target: { value: 'Flow' } });
    expect(within(state).getAllByRole('option').map(o => o.textContent)).toContain('Not checked (0)');
    fireEvent.change(state, { target: { value: 'F' } });
    expect(rowTags()).toEqual(['FT10406']);
    expect(within(screen.getByRole('combobox', { name: 'Type' })).getAllByRole('option').map(o => o.textContent)).toEqual(['All types', 'Flow (1)']);
  });

  it('opens the device’s own page on a row click, and its back link returns to the filtered list', () => {
    render(
      <MemoryRouter initialEntries={['/cpm/registry?tab=instruments']}>
        <Routes>
          <Route path="/cpm/registry" element={<InstrumentsTab />} />
          <Route path="/cpm/registry/instruments/:tag" element={<DevicePage />} />
        </Routes>
      </MemoryRouter>,
    );
    fireEvent.change(screen.getByRole('combobox', { name: 'Type' }), { target: { value: 'Pressure' } });
    fireEvent.click(screen.getByText('PT60278').closest('tr')!);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByRole('heading', { level: 1, name: 'PT60278' })).toBeTruthy();
    expect(screen.getByText('Pressure transmitter · Rosemount 2088 · HART')).toBeTruthy();
    expect(screen.getByText('Process pressure above the limit')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'PIC60278' })).toBeTruthy();
    expect(screen.queryByText('DEV-0412')).toBeNull();   // CHG-450: no technical id, lifecycle or last change
    expect(screen.queryByText('Lifecycle')).toBeNull();
    expect(screen.queryByText('from file')).toBeNull();
    expect(screen.getByRole('heading', { name: 'State history' })).toBeTruthy();   // it has a live message
    // CHG-439: the last report, how freshness is known, and the exact diagnostic on the state chip
    expect(screen.getByText('Changes only')).toBeTruthy();
    expect(screen.getByText(/^16 Dec · \d\d:\d\d · .+ ago$/)).toBeTruthy();
    expect(document.querySelector('.lt-ne[title="62 (S): Sensor value out of range"]')).toBeTruthy();
    expect(screen.queryByText(/from the device list file/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /End link/ }));
    expect(screen.getByRole('dialog', { name: 'End link' })).toBeTruthy();
    fireEvent.click(within(screen.getByRole('dialog', { name: 'End link' })).getByRole('button', { name: 'Cancel' }));
    const back = screen.getByRole('link', { name: /Instruments/ });
    expect(back.getAttribute('href')).toBe('/cpm/registry?tab=instruments&dtype=Pressure');
    fireEvent.click(back);
    expect((screen.getByRole('combobox', { name: 'Type' }) as HTMLSelectElement).value).toBe('Pressure');
    expect(rowTags()).toEqual(['PT60278']);
  });

  it('lets an Engineer read the list but not import', () => {
    as('Engineer');
    show();
    expect((screen.getByRole('button', { name: 'Import' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Needs an administrator')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Health settings' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('runs the dry run, filters the review by its counts, then applies', async () => {
    importMutate.mockImplementation((_a: unknown, o: { onSuccess: (r: unknown) => void }) => o.onSuccess({ applied: false, plan }));
    openImport();
    expect(screen.queryByText(/The file is read as Instrumental exports it/)).toBeNull();
    const dialog = screen.getByRole('dialog', { name: 'Import device list' });
    const file = new File(['tag_name,device_id\nTT20604,D1\nPT60278,D2\n'], 'devices.csv', { type: 'text/csv' });
    await act(async () => { fireEvent.change(within(dialog).getByTestId('device-file'), { target: { files: [file] } }); });
    expect(await within(dialog).findByText('devices.csv · 2 rows')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Next: Review →' }));
    expect(importMutate.mock.calls[0][0]).toMatchObject({ fileName: 'devices.csv', apply: false });
    expect(within(dialog).queryByText('FT10405')).toBeNull();
    expect(within(dialog).getByText('Model 3051 → 2088')).toBeTruthy();
    expect(within(dialog).getByText('2 devices in the list are not in this file. They stay in the list.')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: /Unchanged 5/ }));
    expect(within(dialog).getByText('FT10405')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Next: Apply →' }));
    expect(within(dialog).getByText(/1 new, 1 changed, 0 decommissioned\. 1 refused row is skipped\./)).toBeTruthy();
    importMutate.mockImplementation((_a: unknown, o: { onSuccess: (r: unknown) => void }) => o.onSuccess({ applied: true, plan }));
    fireEvent.click(within(dialog).getByRole('button', { name: 'Apply 2 changes' }));
    expect(importMutate.mock.calls[1][0]).toMatchObject({ apply: true });
    expect(within(dialog).getByText('Applied')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Close' })).toBeTruthy();
  });
});
