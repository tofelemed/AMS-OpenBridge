// @vitest-environment jsdom
/** Signals (CHG-158, the owner's design): signal and what it means, value, unit and Show in trend; a foot with the two links only. */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../api/cpmApi';

const nav = vi.hoisted(() => vi.fn());
vi.mock('react-router-dom', async orig => ({ ...(await orig<typeof import('react-router-dom')>()), useNavigate: () => nav }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { onClick: p.onClick }, p.children),
}));
vi.mock('../../../hooks/useCpm', () => ({
  useCpmReadiness: () => ({ data: { checks: [{ id: 'binding_provenance', ok: true }] }, isError: false }),
}));
vi.mock('./summary/useSignalValues', () => ({
  useSignalValues: () => ({
    signals: [
      { role: 'PV', value: '12.35', unit: '', note: '' },
      { role: 'SP', value: '12.00', unit: '', note: '' },
      { role: 'OP', value: '48.20', unit: '%', note: '' },
    ],
    mode: { label: 'AUTO' },
    quality: { tone: 'good', text: 'Good' },
  }),
}));

// CHG-333: the loop's linked devices by signal (empty = a loop with no device, which must look as before)
const devs = vi.hoisted(() => ({ bySignal: new Map<string, unknown[]>() }));
vi.mock('../../../hooks/useLoopRelations', () => ({ useLoopDevices: () => ({ bySignal: devs.bySignal, links: [], isLoading: false, isError: false }) }));

import { SignalsTab } from './SignalsTab';
import { deviceCellFor } from './signalDevices';

afterEach(() => { cleanup(); nav.mockReset(); devs.bySignal = new Map(); });

const LOOP = {
  loopId: 'FIC00701', loopType: 'FIC', tags: { PV: 'root.a.pv', SP: 'root.a.sp', OP: 'root.a.op', MODE: 'root.a.mode', UTILITY: 'root.a.util' },
} as unknown as CpmLoop;
const tab = () => render(<MemoryRouter><SignalsTab loop={LOOP} /></MemoryRouter>);

describe('SignalsTab', () => {
  it('shows signal, value, unit and Show in trend, with what the signal means as a second line', () => {
    tab();
    const pv = screen.getByRole('row', { name: /PV/ });
    expect(within(pv).getByText('12.35')).toBeTruthy();
    expect(within(pv).getByText('The flow currently measured on this loop.')).toBeTruthy();
    expect(within(pv).queryByText('root.a.pv')).toBeNull();
    expect(within(screen.getByRole('row', { name: /SP/ })).getByText('The flow the controller is trying to reach.')).toBeTruthy();
    expect(within(screen.getByRole('row', { name: /OP/ })).getByText('How far the controller is driving the valve open.')).toBeTruthy();
    expect(within(screen.getByRole('row', { name: /MODE/ })).getByText('Whether the loop runs automatically, manually or in cascade.')).toBeTruthy();
    expect(within(pv).getByRole('button', { name: 'Show in trend ↗' })).toBeTruthy();
    // CHG-158 (owner review): no Unit column; a unit is written with its value
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toEqual(['Signal', 'Value', 'Trend']);
    expect(screen.getByRole('row', { name: /OP/ }).querySelector('.cpm-signal-table__value')?.textContent).toBe('48.20 %');
    expect(screen.getByRole('row', { name: /PV/ }).querySelector('.cpm-signal-table__value')?.textContent).toBe('12.35');
    // a role the engine has no live value for is a dash, never 0
    expect(within(screen.getByRole('row', { name: /UTILITY/ })).getByText('—')).toBeTruthy();
  });

  it('sends Show in trend to a trend of that signal only', () => {
    tab();
    fireEvent.click(within(screen.getByRole('row', { name: /SP/ })).getByRole('button', { name: 'Show in trend ↗' }));
    const href = String(nav.mock.calls[0][0]);
    expect(href).toContain('/trend?loop=');
    expect(href).toContain('roles=SP');
    expect(href).not.toContain('PV');
  });

  it('ends with Signal bindings → and Open signals in Trend ↗ only: the quality is on Summary, the binding in the readiness', () => {
    tab();
    expect(screen.queryByText('Good')).toBeNull();
    expect(screen.queryByText(/Asset-model binding|RESOLVED/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Signal bindings →' }));
    expect(String(nav.mock.calls[0][0])).toContain('/cpm/registry');
    expect(screen.getByRole('button', { name: 'Open signals in Trend ↗' })).toBeTruthy();
  });

  it('drops the heading that restated the table', () => {
    tab();
    expect(screen.queryByText('Signal mappings')).toBeNull();
    expect(screen.queryByText(/role\(s\) mapped/)).toBeNull();
  });

  it('CHG-333: a loop with no linked device gains no device line', () => {
    tab();
    expect(screen.queryByText('Device')).toBeNull();
    expect(screen.queryByText('No device')).toBeNull();
  });

  it('CHG-333: shows the device and its state under PV, and "No device" where the registry expects one', () => {
    devs.bySignal = new Map([['PV', [{
      link: { linkId: 'k1', tagKey: 'FT00701', signalRole: 'PV' }, device: { tagKey: 'FT00701', tagName: 'FT-00701' },
      health: { state: 'F', noComm: true },
    }]]]);
    tab();
    const pv = screen.getByRole('row', { name: /PV/ });
    expect(within(pv).getByRole('link', { name: 'FT-00701' }).getAttribute('href')).toBe('/cpm/registry/instruments/FT-00701');
    expect(within(pv).getByText('Failure')).toBeTruthy();
    expect(within(pv).getByText('No comm')).toBeTruthy();
    // no VP mapped: the OP row is where the valve device belongs
    expect(within(screen.getByRole('row', { name: /OP/ })).getByText('No device')).toBeTruthy();
    expect(within(screen.getByRole('row', { name: /SP/ })).queryByText('Device')).toBeNull();
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toEqual(['Signal', 'Value', 'Trend']);
  });
});

describe('deviceCellFor (CHG-333)', () => {
  const one = new Map([['PV', [{ link: { linkId: 'a' } }]]]) as unknown as Map<string, never[]>;
  it('expects the valve device on VP when the loop maps VP, else on OP; nothing on other roles or without any device', () => {
    expect(deviceCellFor('VP', { PV: 'p', VP: 'v', OP: 'o' }, one)).toEqual([]);
    expect(deviceCellFor('OP', { PV: 'p', VP: 'v', OP: 'o' }, one)).toBeNull();
    expect(deviceCellFor('OP', { PV: 'p', OP: 'o' }, one)).toEqual([]);
    expect(deviceCellFor('SP', { PV: 'p', SP: 's' }, one)).toBeNull();
    expect(deviceCellFor('PV', { PV: 'p' }, one)).toHaveLength(1);
    expect(deviceCellFor('PV', { PV: 'p' }, new Map())).toBeNull();
  });
});
