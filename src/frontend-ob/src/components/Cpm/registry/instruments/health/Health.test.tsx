// @vitest-environment jsdom
// CHG-339: the device-health line of the Instruments tab and its two sub-pages. The line names the site's mode and what health
// would change (both links keep the tab's query); a 404 is one muted line. The settings page: site, units, history; an Admin
// opens the centred dialog, an Engineer sees the buttons disabled with the reason; the 14-day guard needs the tick, which is sent
// as acknowledgeShortWatch; "Follow the site" sends mode null; a refusal shows in the server's words. The effects page: the
// summary counts narrow the list, rows read in words, "‹ Instruments" keeps the tab's filters.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { HealthEffectPage, HealthModeOverview, HealthModeRequest } from '../../../../../api/cpm/looptypes';
import { useAuthStore } from '../../../../../store/authStore';
import { technicalIn } from '../../../governance/plainWordsCheck';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean; title?: string }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled, title: p.title }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));
vi.mock('../../../plantLocation', () => ({
  usePlantLocations: () => ({ data: { units: [{ contextualPath: 'hdpe/section_100/u1001', name: '1001 · Polymerization Reactor 1' }] } }),
}));

const overview: HealthModeOverview = {
  default: 'WATCH',
  site: { mode: 'WATCH', linkedLoops: 12, watchDays: 20, changedAt: null },
  units: [
    { unit: 'u1001', override: null, effective: 'WATCH', linkedLoops: 8, watchDays: 9 },
    { unit: 'u2001', override: 'ENFORCE', effective: 'ENFORCE', linkedLoops: 4, watchDays: 30 },
  ],
};
const effects: HealthEffectPage = {
  total: 2,
  summary: { windows: 2, loops: 2, byEffect: { LIMITED: 1, NO_COMM: 1 } },
  items: [
    { loopId: 'FIC10405', windowKind: 'LONG_12H', windowStart: '2026-12-18T00:00:00Z', windowEnd: '2026-12-18T12:00:00Z', healthMode: 'WATCH', applied: false,
      changed: ['diagnosis', 'G7'], effects: ['LIMITED'], withDiagnosis: 'EXCLUDED_INSTRUMENT_HEALTH', withoutDiagnosis: 'SUSPECTED_STICTION' },
    { loopId: 'PIC60278', windowKind: 'LONG_12H', windowStart: '2026-12-18T00:00:00Z', windowEnd: '2026-12-18T12:00:00Z', healthMode: 'WATCH', applied: false,
      changed: ['flags'], effects: ['NO_COMM'], withDiagnosis: 'NO_CALL', withoutDiagnosis: 'NO_CALL' },
  ],
};

const ok = <T,>(data: T) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: vi.fn() });
const missing = () => ({ data: undefined, isLoading: false, isError: true, isSuccess: false, error: { status: 404 }, refetch: vi.fn() });
const hooks = vi.hoisted(() => ({
  mode: vi.fn(), history: vi.fn(), effects: vi.fn(), mutate: vi.fn(),
}));
vi.mock('../../../../../hooks/useLoopRelations', () => ({
  useHealthMode: () => hooks.mode(),
  useHealthModeHistory: () => hooks.history(),
  useHealthEffects: (q: unknown) => hooks.effects(q),
  useSetHealthMode: () => ({ mutate: hooks.mutate, isPending: false }),
}));

import { HealthLine } from './HealthLine';
import { HealthModePage } from './HealthModePage';
import { HealthEffectsPage } from './HealthEffectsPage';

const as = (role: string) => useAuthStore.setState({ user: { user_id: '1', username: 'u', email: 'u@x', role, is_active: true, permissions: ['cpm.manage'] } });
const at = (url: string) => render(
  <MemoryRouter initialEntries={[url]}>
    <Routes>
      <Route path="/cpm/registry" element={<HealthLine />} />
      <Route path="/cpm/registry/instruments/health" element={<HealthModePage />} />
      <Route path="/cpm/registry/instruments/health/effects" element={<HealthEffectsPage />} />
    </Routes>
  </MemoryRouter>,
);
const plain = () => technicalIn(document.body.textContent ?? '');

beforeEach(() => {
  as('Admin');
  hooks.mode.mockReset().mockReturnValue(ok(overview));
  hooks.history.mockReset().mockReturnValue(ok([
    { id: 1, scope: 'UNIT', unit: 'u2001', modeFrom: null, modeTo: 'ENFORCE', changedBy: 'admin', changedAt: '2026-12-10T08:00:00Z', note: 'Two weeks watched', acknowledgedShortWatch: false },
  ]));
  hooks.effects.mockReset().mockReturnValue(ok(effects));
  hooks.mutate.mockReset();
});
afterEach(cleanup);

describe('HealthLine (Instruments tab)', () => {
  it('names the site mode and what health would change, both links keeping the tab’s query', () => {
    at('/cpm/registry?tab=instruments&dq=FT');
    const line = screen.getByRole('group', { name: 'Device health' });
    expect(line.textContent).toContain('Watch only');
    expect(line.textContent).toContain('1 unit with their own setting');
    expect(within(line).getByRole('link', { name: 'Settings and history' }).getAttribute('href')).toBe('/cpm/registry/instruments/health?tab=instruments&dq=FT');
    const count = within(line).getByRole('link', { name: /2 windows on 2 loops/ });
    expect(count.getAttribute('href')).toBe('/cpm/registry/instruments/health/effects?tab=instruments&dq=FT');
    expect(line.textContent).toContain('What health changed');   // one unit uses health in results
    expect(plain()).toEqual([]);
  });

  it('is one muted line when the switch is not there yet', () => {
    hooks.mode.mockReturnValue(missing());
    at('/cpm/registry?tab=instruments');
    expect(screen.getByRole('status').textContent).toBe('Device health use is not available yet.');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('HealthModePage', () => {
  it('shows the site, the units and the history; the back link returns to the tab', () => {
    at('/cpm/registry/instruments/health?tab=instruments&dq=FT');
    expect(screen.getByRole('link', { name: /Instruments/ }).getAttribute('href')).toBe('/cpm/registry?tab=instruments&dq=FT');
    const units = screen.getByRole('region', { name: 'Plant units' });
    expect(within(units).getByText('1001 · Polymerization Reactor 1')).toBeTruthy();
    expect(within(units).getByText('Follows the site')).toBeTruthy();
    expect(within(units).getAllByRole('link', { name: 'Show' })[0].getAttribute('href')).toContain('hunit=u1001');
    const history = screen.getByRole('region', { name: 'History' });
    expect(history.textContent).toContain('Follows the site → Use in results');
    expect(plain()).toEqual([]);
  });

  it('an Engineer sees the buttons disabled with the reason', () => {
    as('Engineer');
    at('/cpm/registry/instruments/health');
    const site = screen.getByRole('region', { name: 'Whole site' });
    expect((within(site).getByRole('button', { name: 'Change' }) as HTMLButtonElement).disabled).toBe(true);
    expect(site.textContent).toContain('Only an Admin or SuperAdmin can change this');
  });

  it('switching a unit watched 9 days to use in results needs the tick, sent with the request', () => {
    at('/cpm/registry/instruments/health');
    const units = screen.getByRole('region', { name: 'Plant units' });
    fireEvent.click(within(units).getAllByRole('button', { name: 'Change' })[0]);
    const dialog = screen.getByRole('dialog');
    fireEvent.click(within(dialog).getByRole('radio', { name: /Use in results/ }));
    const save = within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    expect(dialog.textContent).toContain('Confirm the shorter watch first');
    fireEvent.click(within(dialog).getByRole('checkbox', { name: /I confirm the shorter watch/ }));
    fireEvent.change(within(dialog).getByLabelText('Note'), { target: { value: 'Early start' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(hooks.mutate.mock.calls[0][0] as HealthModeRequest)
      .toEqual({ scope: 'UNIT', unit: 'u1001', mode: 'ENFORCE', note: 'Early start', acknowledgeShortWatch: true });
  });

  it('a unit can follow the site again (mode null); a refusal stays in the dialog in the server’s words', () => {
    hooks.mutate.mockImplementation((_req: unknown, cb: { onError: (e: unknown) => void }) => cb.onError(new Error('Only an Admin or SuperAdmin can switch instrument health on or off.')));
    at('/cpm/registry/instruments/health');
    fireEvent.click(within(screen.getByRole('region', { name: 'Plant units' })).getAllByRole('button', { name: 'Change' })[1]);
    const dialog = screen.getByRole('dialog');
    fireEvent.click(within(dialog).getByRole('radio', { name: /Follow the site/ }));
    expect(within(dialog).queryByRole('checkbox')).toBeNull();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(hooks.mutate.mock.calls[0][0]).toMatchObject({ scope: 'UNIT', unit: 'u2001', mode: null });
    expect(within(dialog).getByRole('alert').textContent).toBe('Only an Admin or SuperAdmin can switch instrument health on or off.');
  });

  it('the site watched 20 days switches without the tick', () => {
    at('/cpm/registry/instruments/health');
    fireEvent.click(within(screen.getByRole('region', { name: 'Whole site' })).getByRole('button', { name: 'Change' }));
    const dialog = screen.getByRole('dialog');
    fireEvent.click(within(dialog).getByRole('radio', { name: /Use in results/ }));
    expect(within(dialog).queryByRole('checkbox')).toBeNull();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(hooks.mutate.mock.calls[0][0]).toEqual({ scope: 'SITE', unit: null, mode: 'ENFORCE', note: null, acknowledgeShortWatch: undefined });
  });
});

describe('HealthEffectsPage', () => {
  it('lists the windows in words; an effect count narrows the list; back keeps the tab’s filters', () => {
    at('/cpm/registry/instruments/health/effects?tab=instruments&dq=FT&hperiod=30d');
    expect(screen.getByRole('link', { name: /Instruments/ }).getAttribute('href')).toBe('/cpm/registry?tab=instruments&dq=FT');
    expect(hooks.effects.mock.calls.at(-1)![0]).toMatchObject({ limit: 50, offset: 0 });
    expect(screen.getByText('Result limited')).toBeTruthy();
    expect(screen.getByText('Finding, Check G7')).toBeTruthy();
    expect(screen.getAllByText('Would apply', { selector: 'span.cpm-pill' })).toHaveLength(2);
    expect(screen.getByRole('link', { name: 'FIC10405' }).getAttribute('href')).toContain('/cpm/explorer');

    fireEvent.click(screen.getByRole('button', { name: 'No comm from the device 1' }));
    expect(hooks.effects.mock.calls.at(-1)![0]).toMatchObject({ limit: 1000, offset: 0 });
    expect(screen.queryByRole('link', { name: 'FIC10405' })).toBeNull();
    expect(screen.getByRole('link', { name: 'PIC60278' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '2 windows · 2 loops' }));
    expect(screen.getByRole('link', { name: 'FIC10405' })).toBeTruthy();
  });

  it('is one muted line when the list is not there yet', () => {
    hooks.effects.mockReturnValue(missing());
    at('/cpm/registry/instruments/health/effects');
    expect(screen.getByRole('status').textContent).toBe('This list is not available yet.');
  });
});
