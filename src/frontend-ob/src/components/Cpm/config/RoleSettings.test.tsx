// @vitest-environment jsdom
// CHG-338: Gate Configuration's read-only settings per role. The words (checks, rules, limits with units, meanings without the
// engine references), the page (a card per role a confirmed structure uses, the pair limits, the later types as not used yet,
// nothing technical on screen, a 404 as one muted line), and the line on a loop's page: only a confirmed cascade member gets it.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { RoleDefaults } from '../../../api/cpm/looptypes';
import { technicalIn } from '../governance/plainWordsCheck';
import { checkWord, pairMeaning, pairValue, pairWord, roleViews, ruleWord } from './roleWords';

vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-connection-off', () => ({ ObiConnectionOff: () => null }));
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { onClick: p.onClick }, p.children),
}));

const CONTRACT: RoleDefaults = {
  contract: 'loop-roles', version: 1,
  pair: {
    closed_target_share: { value: 0.95, unit: 'fraction', meaning: 'Cascade closed: the share of the window both loops should be in a closed state (SME default, as for normal mode)' },
    follow_max_lag_s: { value: 600, unit: 's', meaning: 'The longest lag searched for how late the slave PV follows its SP, and for who leads' },
    link_tolerance_pct_of_span: { value: 1.0, unit: '% of slave SP span', meaning: 'Link check: slave SP further than this from the scaled master output while closed' },
    speed_ratio_poor_max: { value: 3.0, unit: 'ratio', meaning: 'At or below this the two loops are too close in speed (cause rule 6)' },
  },
  roles: {
    'CASCADE/SLAVE': { normal_mode_default: 'CAS', engine_phase: 2, note: 'The SP moves by design: set point checks are off.',
      checks: { SP_BEHAVIOUR: 'OFF', MODE: 'AS_TODAY', EFFORT: 'WHILE_SP_QUIET', RESPONSE: 'PHASE_3', INTERACTION: 'PAIR' } },
    'RATIO/RATIO_SLAVE': { normal_mode_default: 'CAS', engine_phase: 5, note: 'Listed for Phase 5; a ratio structure cannot be confirmed in this release.',
      checks: { MODE: 'AS_TODAY', SP_BEHAVIOUR: 'OFF', CONTROL_ERROR: 'PHASE_5' } },
    'CASCADE/MASTER': { normal_mode_default: 'AUT', engine_phase: 2, note: 'No valve: valve checks are off.',
      checks: { MODE: 'AS_TODAY', VALVE_SHAPE: 'OFF', CONTROL_ERROR: 'WHILE_CLOSED' } },
    'SPLIT_RANGE/VALVE_A': { normal_mode_default: undefined, engine_phase: 5, note: 'Listed for Phase 5.', checks: { MODE: 'AS_TODAY' } },
  },
};

const rel = vi.hoisted(() => ({ defaults: vi.fn(), membership: vi.fn() }));
vi.mock('../../../hooks/useLoopRelations', () => ({
  useRoleDefaults: () => rel.defaults(),
  useLoopMembership: (id: string) => rel.membership(id),
}));

import { RoleSettingsPage } from './RoleSettingsPage';
import { RoleDefaultsLine } from './RoleDefaultsLine';

const ok = <T,>(data: T) => ({ data, isLoading: false, isError: false, error: null, refetch: vi.fn() });
const page = (url = '/cpm/config/roles?site=hdpe') => render(
  <MemoryRouter initialEntries={[url]}><Routes><Route path="/cpm/config/roles" element={<RoleSettingsPage />} /></Routes></MemoryRouter>,
);

beforeEach(() => {
  rel.defaults.mockReset().mockReturnValue(ok(CONTRACT));
  rel.membership.mockReset().mockReturnValue({ cascade: null, memberships: [] });
});
afterEach(cleanup);

describe('roleWords', () => {
  it('puts the roles in use first, in order, and drops the build-plan notes', () => {
    const v = roleViews(CONTRACT.roles);
    expect(v.map(r => r.key)).toEqual(['CASCADE/MASTER', 'CASCADE/SLAVE', 'RATIO/RATIO_SLAVE', 'SPLIT_RANGE/VALVE_A']);
    expect(v.map(r => r.inUse)).toEqual([true, true, false, false]);
    expect(v[1].appliesTo).toBe('Cascade slaves (inner loops)');
    expect(v[1].checks.map(c => c.check)).toEqual(['MODE', 'SP_BEHAVIOUR', 'EFFORT', 'RESPONSE', 'INTERACTION']);
    expect(v[2].note).toBeNull();
    expect(roleViews(undefined)).toEqual([]);
  });

  it('turns codes into words', () => {
    expect(checkWord('VALVE_SHAPE')).toBe('Valve (stiction, shape, position)');
    expect(ruleWord('WHILE_SP_QUIET')).toBe('While the set point is quiet');
    expect(ruleWord('OFF')).toBe('Off');
    expect(pairWord('speed_ratio_poor_max')).toBe('Speed ratio: too close up to');
  });

  it('writes each limit with its unit, and its meaning without engine references', () => {
    expect(pairValue({ value: 0.95, unit: 'fraction' })).toBe('95 %');
    expect(pairValue({ value: 0.05, unit: 'fraction' })).toBe('5 %');
    expect(pairValue({ value: 600, unit: 's' })).toBe('600 s');
    expect(pairValue({ value: 1, unit: '% of slave SP span' })).toBe('1 % of the slave set-point range');
    expect(pairValue({ value: 5, unit: 'pp of output' })).toBe('5 points of output');
    expect(pairValue({ value: 4, unit: 'ratio' })).toBe('4');
    expect(pairMeaning('Too close in speed (cause rule 6)')).toBe('Too close in speed');
    expect(pairMeaning('Runs only then (the G1 pass share)')).toBe('Runs only then');
    expect(pairMeaning('Slave SP far (both in % of their range)')).toBe('Slave set point far (both in % of their range)');
  });
});

describe('RoleSettingsPage', () => {
  it('shows a card per role in use, the pair limits and the later types, in plain words', () => {
    page();
    expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('Settings per role');
    expect(screen.getByRole('link', { name: /Gate Configuration/ }).getAttribute('href')).toBe('/cpm/config?site=hdpe');
    const slave = screen.getByRole('region', { name: 'Cascade · Slave (inner loop)' });
    expect(slave.textContent).toContain('Cascade slaves (inner loops)');
    expect(slave.textContent).toContain('Normal mode');
    expect(within(slave).getByText('While the set point is quiet')).toBeTruthy();
    expect(within(slave).getByText('Off').getAttribute('title')).toContain('Does not apply to this role');
    const limits = screen.getByRole('region', { name: 'Pair limits' });
    expect(within(limits).getByText('95 %')).toBeTruthy();
    expect(within(limits).getByText('Cascade closed: target share').getAttribute('title')).not.toMatch(/SME/);
    const later = screen.getByRole('region', { name: 'Other structure types' });
    expect(later.textContent).toContain('Ratio loops');
    expect(later.textContent).toContain('Set-point behaviour');
    expect(later.textContent).not.toMatch(/Phase/);
    expect(technicalIn(document.body.textContent ?? '')).toEqual([]);
  });

  it('is one muted line when the settings are not there yet', () => {
    rel.defaults.mockReturnValue({ data: undefined, isLoading: false, isError: true, error: { status: 404 }, refetch: vi.fn() });
    page();
    expect(screen.getByRole('status').textContent).toBe('Settings per role are not available yet.');
  });
});

describe('RoleDefaultsLine', () => {
  const line = () => render(<MemoryRouter initialEntries={['/cpm/config/loops/FIC10102?site=hdpe']}><RoleDefaultsLine loopId="FIC10102" /></MemoryRouter>);

  it('names the role and links the settings for a confirmed cascade member', () => {
    rel.membership.mockReturnValue({ cascade: { kind: 'CASCADE', role: 'SLAVE', waiting: false, partners: [{ loopId: 'TIC10101', role: 'MASTER' }] }, memberships: [] });
    line();
    const note = screen.getByRole('note');
    expect(note.textContent).toContain('Cascade slave with TIC10101: the settings for cascade slaves also apply.');
    expect(within(note).getByRole('link', { name: 'Settings per role' }).getAttribute('href')).toBe('/cpm/config/roles?site=hdpe');
  });

  it('shows nothing for a loop in no confirmed cascade', () => {
    line();
    expect(document.body.textContent).toBe('');
  });
});
