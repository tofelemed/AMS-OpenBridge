// @vitest-environment jsdom
// CHG-436..438 (loop types R02, screens UI-2): the settings block in the structure form - ratio groups, a split range given as
// valve A / B or as a list (one at a time), and a cascade's link settings.
import React, { useState } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import type { StructureKind } from '../../../../api/cpm/structures';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void; disabled?: boolean }) =>
    React.createElement('button', { onClick: p.onClick, disabled: p.disabled }, p.children),
}));

import { StructureSettingsFields } from './StructureSettingsFields';
import type { SettingsDraft } from './structureSettings';
import type { BranchDraft } from './structureSettingsR02';

let last: { settings: SettingsDraft; branches?: BranchDraft[] } = { settings: {} };
const Host: React.FC<{ kind: StructureKind; initial?: SettingsDraft }> = ({ kind, initial = {} }) => {
  const [settings, setSettings] = useState<SettingsDraft>(initial);
  const [branches, setBranches] = useState<BranchDraft[] | undefined>();
  return (
    <StructureSettingsFields kind={kind} settings={settings} branches={branches}
      onChange={(s, b) => { setSettings(s); setBranches(b); last = { settings: s, branches: b }; }} />
  );
};

afterEach(cleanup);

describe('structure settings fields', () => {
  it('shows a cascade its link settings', () => {
    render(<Host kind="CASCADE" />);
    fireEvent.change(screen.getByRole('textbox', { name: /Link rate limit/ }), { target: { value: '0' } });
    expect(screen.getByText('The link rate limit must be a number above 0')).toBeTruthy();
    expect(screen.getByRole('textbox', { name: /Link bias/ })).toBeTruthy();
    // CHG-428: the cascade's levels in the same group
    const levels = screen.getByRole('textbox', { name: /Cascade levels/ }) as HTMLInputElement;
    expect(levels.placeholder).toBe('Empty: 2');
    fireEvent.change(levels, { target: { value: '7' } });
    expect(screen.getByText('The cascade levels must be a whole number from 2 to 6')).toBeTruthy();
  });

  it('shows the ratio settings and says a broken density pair beside the empty one', () => {
    render(<Host kind="RATIO" />);
    expect((screen.getByRole('combobox', { name: /Ratio basis/ }) as HTMLSelectElement).value).toBe('');
    expect((screen.getByRole('combobox', { name: /Reverse wild flow/ }) as HTMLSelectElement).value).toBe('EXCLUDE');
    fireEvent.change(screen.getByRole('textbox', { name: /Wild flow density/ }), { target: { value: '1000' } });
    expect(screen.getByText('Enter both densities, or neither')).toBeTruthy();
  });

  it('gives a split range as valve A and B or as a list, one at a time', () => {
    render(<Host kind="SPLIT_RANGE" initial={{ aClosedAt: '0', aOpenAt: '50' }} />);
    expect(screen.getByRole('textbox', { name: /Valve A closed at/ })).toBeTruthy();
    expect(screen.getAllByRole('option', { name: /Valve [AB]$/ })).toHaveLength(2);
    fireEvent.change(screen.getByRole('combobox', { name: /^Valves/ }), { target: { value: 'LIST' } });
    expect(screen.queryByRole('textbox', { name: /Valve A closed at/ })).toBeNull();
    expect((screen.getByRole('textbox', { name: 'Valve 1 closed at' }) as HTMLInputElement).value).toBe('0');
    expect(last.settings.aClosedAt).toBeUndefined();
    fireEvent.click(screen.getByRole('button', { name: '+ Add valve' }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Valve 3 name' }), { target: { value: 'c' } });
    expect(screen.getByRole('option', { name: 'Valve C' })).toBeTruthy();
    fireEvent.change(screen.getByRole('textbox', { name: 'Valve 3 closed at' }), { target: { value: '150' } });
    expect(screen.getByText('Valve C closed point must be a number from 0 to 100')).toBeTruthy();
    expect(last.branches).toHaveLength(3);
    fireEvent.change(screen.getByRole('combobox', { name: /^Valves/ }), { target: { value: 'AB' } });
    expect(last.branches).toBeUndefined();
    expect((screen.getByRole('textbox', { name: /Valve A closed at/ }) as HTMLInputElement).value).toBe('0');
  });

  it('shows nothing for a feedforward', () => {
    const { container } = render(<Host kind="FEEDFORWARD" />);
    expect(container.textContent).toBe('');
  });
});
