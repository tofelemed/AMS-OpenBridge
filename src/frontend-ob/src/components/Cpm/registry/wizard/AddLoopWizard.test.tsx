// CHG-098 (SME review 2 #28): Next is blocked with the reason on screen; signal paths copy with a visible confirmation; the
// edit review shows only the changed settings with their effect; the fixed pipeline windows are help, not a step.
// CHG-168 (owner review, the approved sample and the answers of 11 Nov): a dialog titled "Add loop" / "Edit configuration" with
// tabs Identity · Classification · Signals · Review and "Next: X →" (forward only through Next, back any time); help behind ?;
// the ranges beside the signal paths; the review open; a Monitored switch (3a) and three valve-position choices (3b).
// CHG-451 (owner review 21 Dec 2026): an edit opens every tab and saves from any tab; only the Ranges ? is left; no Copy.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import type { CpmLoop, CpmReadiness } from '../../../../api/cpmApi';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; disabled?: boolean; title?: string; onClick?: () => void }) =>
    React.createElement('button', { disabled: p.disabled, title: p.title, onClick: p.onClick }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/components/icon-button/icon-button', () => ({
  ObcIconButton: (p: { children?: React.ReactNode; disabled?: boolean; onClick?: () => void }) =>
    React.createElement('button', { disabled: p.disabled, onClick: p.onClick }, p.children),
}));
// CHG-317..328: the loop-types reads (structures, normal mode, devices) answer empty here.
vi.mock('../../../../hooks/useLoopTypes', () => {
  const q = (data: unknown) => ({ data, isLoading: false, isError: false, isSuccess: true, error: null, refetch: () => undefined });
  const m = () => ({ mutate: () => undefined, mutateAsync: () => Promise.resolve({}), isPending: false });
  return {
    LT_KEYS: { normalMode: (id: string) => ['nm', id], readiness: (id: string) => ['rd', id] },
    // CHG-381..383 (Phase 5): readiness and the member-signal catalogue (not asked for a cascade)
    useDraftReadiness: () => ({ ...q(undefined), isSuccess: false }), useStructureReadiness: () => ({ ...q(undefined), isSuccess: false }),
    useMemberSignals: () => ({ ...q(undefined), isSuccess: false }),
    useStructures: () => q([]), useStructureHistory: () => q([]), useNormalMode: () => q({ normalMode: null }),
    useInstruments: () => q([]), useCoverage: () => q(undefined), useLoopLinks: () => q([]), useLoopSuggestions: () => q([]), useDeviceOptions: () => q([]),
    useInstrument: () => ({ one: q(undefined), health: q([]), history: q([]) }),
    useCreateStructure: m, useEditStructure: m, useDecideStructure: m, useRetireStructure: m, useSetNormalMode: m,
    useCreateLink: m, useEndLink: m, useImportDevices: m,
  };
});
const mutate = vi.fn();
let readiness: Partial<CpmReadiness> | undefined;
let activateError: Error | null = null;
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
  useActivateLoop: () => ({ mutate, isPending: false, isError: !!activateError, error: activateError }),
  useCpmReadiness: (id?: string) => ({ data: id ? readiness : undefined }),
  useCpmResolutions: () => ({ data: undefined }),
  useCpmLoops: () => ({ data: { loops: [] } }),
}));
vi.mock('../../plantLocation', async (orig) => ({
  ...(await orig<typeof import('../../plantLocation')>()),
  PlantLocationPicker: () => null,
  usePlantLocations: () => ({ data: undefined }),
}));

import { AddLoopWizard } from '../../AddLoopWizard';

const loop = {
  loopId: '45FIC-109', assetId: null, displayName: 'Feed flow', site: 'marun', area: 'hdpe', unit: 'u45',
  loopType: 'FIC', criticality: 'medium', isActive: true, monitoringEnabled: true,
  tags: { PV: 'marun/hdpe/u45/45fic-109.pv', SP: 'marun/hdpe/u45/45fic-109.sp', OP: 'marun/hdpe/u45/45fic-109.op', MODE: 'marun/hdpe/u45/45fic-109.mode' },
  observabilityFlags: [], links: [], stepTestApproved: false, thresholdProfileId: null,
  engineering: { pvMin: 0, pvMax: 250, pvUnit: 'kg/h' },
} as unknown as CpmLoop;

const next = () => screen.getByRole('button', { name: /^Next: / }) as HTMLButtonElement;
const tab = (name: string) => screen.getByRole('tab', { name }) as HTMLButtonElement;
const pathInput = (role: string) => document.getElementById(`cpm-wizard-path-${role}`) as HTMLInputElement;
const edit = (l: CpmLoop = loop) => render(<AddLoopWizard existing={[l]} editLoop={l} onClose={() => {}} />);
const update = () => screen.getByRole('button', { name: 'Update loop' }) as HTMLButtonElement;
const go = (name: string) => fireEvent.click(tab(name));
const saveEdit = (l: CpmLoop, change?: () => void) => {
  edit(l);
  change?.();
  fireEvent.click(update());
  return mutate.mock.calls[0][0] as Record<string, unknown>;
};

afterEach(() => { cleanup(); vi.useRealTimers(); });
beforeEach(() => { mutate.mockReset(); readiness = undefined; activateError = null; });

describe('AddLoopWizard tabs', () => {
  it('is a dialog titled Edit loop, after the button that opens it (CHG-201), with five tabs, no step count and no eyebrow', () => {
    edit();
    expect(screen.getByRole('dialog', { name: 'Edit loop' })).toBeTruthy();
    expect(screen.getAllByRole('tab').map(t => t.textContent)).toEqual(['Identity', 'Classification', 'Structure', 'Signals', 'Review']);
    for (const gone of ['Step 1 of 4', 'Governed registry workflow', 'Edit loop 45FIC-109', 'Windows & profile']) expect(screen.queryByText(gone)).toBeNull();
    // CHG-451: the tag only under the title; an edit has no Next / Back, Update loop on every tab
    expect(document.querySelector('.ui-dialog__subtitle')?.textContent).toBe('45FIC-109');
    expect(screen.queryByRole('button', { name: /^Next: / })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Back' })).toBeNull();
    expect(update().disabled).toBe(false);
  });

  it('opens every tab of an edit at once, and saves from any of them', () => {
    edit();
    for (const name of ['Signals', 'Structure', 'Review', 'Classification']) {
      go(name);
      expect(tab(name).getAttribute('aria-selected')).toBe('true');
      expect(update()).toBeTruthy();
    }
  });

  it('opens an edit on the tab asked for (the loop page)', () => {
    render(<AddLoopWizard existing={[loop]} editLoop={loop} startOn="signals" onClose={() => {}} />);
    expect(tab('Signals').getAttribute('aria-selected')).toBe('true');
  });

  it('keeps Add step by step: forward only through Next', () => {
    render(<AddLoopWizard existing={[]} onClose={() => {}} />);
    expect(tab('Signals').getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(tab('Signals'));
    expect(tab('Identity').getAttribute('aria-selected')).toBe('true');
    expect(next().textContent).toBe('Next: Classification →');
  });

  it('is titled Add loop for a new loop, and says why Next waits', () => {
    render(<AddLoopWizard existing={[loop]} onClose={() => {}} />);
    expect(screen.getByRole('dialog', { name: 'Add loop' })).toBeTruthy();
    expect(document.querySelector('.ui-dialog__subtitle')).toBeNull();
    expect(next().disabled).toBe(true);
    expect(next().title).toBe('Tag is required');
    fireEvent.change(screen.getByLabelText('Tag *'), { target: { value: '45fic-109' } });
    expect(screen.getByText('This tag already exists')).toBeTruthy();
    expect(next().title).toBe('Tag: this tag already exists');
  });

  it('keeps the tag fixed in an edit, without a note under it', () => {
    edit();
    expect((screen.getByLabelText('Tag *') as HTMLInputElement).disabled).toBe(true);
    expect(screen.queryByText('The identity; it cannot change')).toBeNull();
  });

  it('keeps only the Ranges ?, its words without gate codes', () => {
    edit();
    const helps = () => document.querySelectorAll('.ui-toggletip__button');
    for (const name of ['Identity', 'Classification', 'Structure', 'Review']) {
      go(name);
      expect(helps()).toHaveLength(0);
    }
    go('Signals');
    expect(helps()).toHaveLength(1);
    expect(screen.queryByText(/OP range scales the output/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Ranges' }));
    expect(screen.getByText(/OP range scales the output to 0–100 %/)).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/G3|G10|G2r|G13|G14/);
  });
});

describe('AddLoopWizard checks (edit)', () => {
  it('blocks Update loop on a half-declared range, the reason beside the field and on the button, from any tab', () => {
    edit();
    go('Signals');
    fireEvent.change(screen.getByLabelText('OP minimum'), { target: { value: '5' } });
    expect(update().disabled).toBe(true);
    expect(screen.getAllByText(/OP range is half-declared/).length).toBeGreaterThan(0);
    expect(update().title).toMatch(/^OP maximum: OP range is half-declared/);
    go('Identity');
    expect(update().disabled).toBe(true);
  });

  it('lays the signals out as one table, blocks a malformed path, and reviews only the changes with their effect', () => {
    edit();
    go('Signals');
    expect([...document.querySelectorAll('.cpm-sig-table thead th')].map(th => th.textContent!.replace('?', '').trim())).toEqual(['Signal', 'Path', 'Range / unit']);
    expect([...document.querySelectorAll('.cpm-sig-table tbody th')].map(th => th.textContent)).toEqual(['PV *', 'SP *', 'OP *', 'Mode *', 'VP']);
    expect(screen.queryByRole('button', { name: /^Copy / })).toBeNull();
    expect(pathInput('pv').title).toBe('marun/hdpe/u45/45fic-109.pv');
    fireEvent.change(pathInput('pv'), { target: { value: 'root.marun.u45.fic.pv' } });
    expect(update().disabled).toBe(true);
    expect(update().title).toMatch(/^PV path: Not a UNS contextual path/);
    fireEvent.change(pathInput('pv'), { target: { value: 'marun/hdpe/u45/45fic-109x.pv' } });
    go('Review');
    expect(screen.getByRole('heading', { name: 'Changes' })).toBeTruthy();
    const changes = screen.getByTestId('cpm-review-changes');
    expect(changes.textContent).toContain('marun/hdpe/u45/45fic-109.pv');
    expect(changes.textContent).toContain('marun/hdpe/u45/45fic-109x.pv');
    expect(changes.textContent).toMatch(/new path from the next window/);
    expect(changes.textContent).not.toContain('Criticality');
    const all = screen.getByRole('region', { name: 'All settings' });
    expect(within(all).getByText('…/45fic-109.sp').getAttribute('title')).toBe('marun/hdpe/u45/45fic-109.sp');
    expect(screen.queryByText('All settings after saving')).toBeNull();
    expect(screen.queryByRole('button', { name: 'How this loop is evaluated' })).toBeNull();
  });

  it('says No changes when nothing has changed', () => {
    edit();
    go('Review');
    expect(screen.getByText('No changes.')).toBeTruthy();
  });

  it('shows the empty VP field as a hint, not as a value, and adds the derived VP on request', () => {
    edit();
    go('Signals');
    expect(pathInput('vp').placeholder).toBe('Not mapped');
    fireEvent.click(screen.getByRole('button', { name: '+ add VP as …/45fic-109.vp' }));
    expect(pathInput('vp').value).toBe('marun/hdpe/u45/45fic-109.vp');
  });
});

describe('AddLoopWizard saving (edit)', () => {
  it('keeps assetId and stepTestApproved through an edit', () => {
    const req = saveEdit({ ...loop, assetId: 'a1b2', stepTestApproved: true } as unknown as CpmLoop);
    expect(req.assetId).toBe('a1b2');
    expect(req.stepTestApproved).toBe(true);
    expect(req.enableMonitoring).toBe(true);
  });

  it('keeps NOT_INSTALLED through an edit', () => {
    const req = saveEdit({ ...loop, engineering: { ...loop.engineering, vpApplicability: 'NOT_INSTALLED' } } as unknown as CpmLoop);
    expect((req.engineering as Record<string, string>).vpApplicability).toBe('NOT_INSTALLED');
  });

  it('keeps a derived VP applicability derived unless the user changes it', () => {
    const drive = { ...loop, model: { serviceFamily: 'FLOW', dynamicClass: 'FAST_SELF_REG', objectiveType: 'TIGHT', topology: 'SINGLE',
      commandPath: 'OP_TO_VFD', acquisition: { mode: 'PERIODIC' }, classificationSource: 'EXPLICIT' } } as unknown as CpmLoop;
    expect((saveEdit(drive).engineering as Record<string, string>).vpApplicability).toBeUndefined();
  });

  it('offers three valve-position choices and saves Not fitted (owner answer 3b; CHG-201: the word the list uses)', () => {
    const req = saveEdit(loop, () => {
      go('Signals');
      const vp = screen.getByLabelText('Valve position') as HTMLSelectElement;
      expect(Array.from(vp.options).map(o => o.textContent)).toEqual(['Expected', 'Not fitted', 'Not applicable']);
      fireEvent.change(vp, { target: { value: 'NOT_INSTALLED' } });
      fireEvent.click(screen.getByRole('tab', { name: 'Identity' }));
    });
    expect((req.engineering as Record<string, string>).vpApplicability).toBe('NOT_INSTALLED');
  });

  it('drops Not installed from Interacting loops, unless the loop already has it', () => {
    edit();
    go('Signals');
    const peers = () => Array.from((screen.getByLabelText('Interacting loops') as HTMLSelectElement).options).map(o => o.textContent);
    expect(peers()).toEqual(['Derive (expected)', 'Expected', 'Not applicable']);
    cleanup();
    edit({ ...loop, engineering: { ...loop.engineering, peerApplicability: 'NOT_INSTALLED' } } as unknown as CpmLoop);
    go('Signals');
    expect(peers()).toEqual(['Derive (expected)', 'Expected', 'Not fitted', 'Not applicable']);
  });

  it('switches monitoring off and on, with the change and its effect in the review (owner answer 3a)', () => {
    const req = saveEdit(loop, () => {
      go('Classification');
      fireEvent.click(screen.getByRole('checkbox', { name: 'Monitored' }));
      go('Review');
      expect(screen.getByTestId('cpm-review-changes').textContent).toMatch(/on.*off.*No new results are produced after saving/);
      fireEvent.click(screen.getByRole('tab', { name: 'Identity' }));
    });
    expect(req.enableMonitoring).toBe(false);
    mutate.mockReset();
    cleanup();
    const req2 = saveEdit({ ...loop, monitoringEnabled: false } as unknown as CpmLoop, () => {
      go('Classification');
      expect((screen.getByRole('checkbox', { name: 'Monitored' }) as HTMLInputElement).checked).toBe(false);
      fireEvent.click(screen.getByRole('checkbox', { name: 'Monitored' }));
      fireEvent.click(screen.getByRole('tab', { name: 'Identity' }));
    });
    expect(req2.enableMonitoring).toBe(true);
  });

  it('shows the readiness after saving, the message of a missing check behind its ?', async () => {
    readiness = { ready: true, degraded: true, checks: [
      { id: 'tag_pv', label: 'Signal PV', ok: true, message: null },
      { id: 'tag_vp', label: 'Signal VP (valve position, G14)', ok: false, message: 'Map the VP tag.', state: 'EXPECTED_UNMAPPED' },
    ] };
    mutate.mockImplementation((_req, o: { onSuccess: (l: CpmLoop) => void }) => o.onSuccess(loop));
    saveEdit(loop);
    // CHG-324: the normal mode and a new structure are saved after the loop, so the readiness follows a moment later
    expect(await screen.findByText('Ready · degraded')).toBeTruthy();
    expect(screen.queryAllByRole('tab').length).toBe(0);
    expect(screen.getByText('Signal PV').nextElementSibling!.textContent).toContain('OK');
    expect(screen.getByText('Signal VP (valve position, G14)').nextElementSibling!.textContent).toContain('Missing');
    expect(screen.queryByText('Map the VP tag.')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Signal VP (valve position, G14)' }));
    expect(screen.getByText('Map the VP tag.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Close' })).toBeTruthy();
  });

  it('keeps the server error in sight', () => {
    activateError = new Error('Loop is locked by another change');
    saveEdit(loop);
    expect(screen.getByText('Loop is locked by another change')).toBeTruthy();
  });
});

describe('AddLoopWizard (add)', () => {
  it('waits for a site before Classification', () => {
    render(<AddLoopWizard existing={[]} onClose={() => {}} />);
    fireEvent.change(screen.getByLabelText('Tag *'), { target: { value: 'fic9' } });
    fireEvent.change(screen.getByLabelText('Description *'), { target: { value: 'Feed' } });
    expect(next().disabled).toBe(true);
    expect(next().title).toBe('Site is required');
  });
});
