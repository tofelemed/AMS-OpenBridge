// CHG-381 (loop types Phase 6B round 2b, cplm-api CHG-357 shapes and StructureSettings): the Phase 5 kinds in the structure
// form - members and roles per kind, the settings as the server checks them, the readiness body without the note, and a stored
// structure back as a draft.
import { describe, expect, it } from 'vitest';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { draftOf, draftProblem, emptyDraft, partnerLabel, readinessRequestOf, requestOf, rolesOf, type StructureDraft } from './structureDraft';
import { draftSettingsOf, settingsOf, settingsProblem, storedSettings } from './structureSettings';
import { roleShort, structureTitle } from './structureWords';

const draft = (p: Partial<StructureDraft>): StructureDraft => ({ ...emptyDraft('A'), ...p });

describe('Phase 5 members', () => {
  it('a ratio needs only its ratio loop; the wild flow loop is optional', () => {
    const d = draft({ kind: 'RATIO', settings: { ratio: '2.5' } });
    expect(partnerLabel(d)).toBe('Wild flow (optional)');
    expect(draftProblem(d)).toBeNull();
    expect(requestOf(d)).toEqual({ kind: 'RATIO', validFrom: null, note: null, parameters: { ratio: 2.5 }, members: [{ loopId: 'A', role: 'RATIO_SLAVE', outputDrives: null }] });
    expect(requestOf({ ...d, loopB: 'W' }).members.map(m => m.role)).toEqual(['RATIO_SLAVE', 'WILD_FLOW']);
    // the loop form: this loop is the wild flow, so the ratio loop must be chosen
    expect(draftProblem({ ...d, side: 1 })).toBe('Choose the controlled flow');
  });

  it('a split range is its controller with optional valve loops, or both valve loops', () => {
    const d = draft({ kind: 'SPLIT_RANGE' });
    expect(rolesOf(d)).toEqual(['MASTER', 'VALVE_A', 'VALVE_B']);
    expect(draftProblem(d)).toBeNull();
    expect(requestOf({ ...d, loopC: 'VB' }).members).toEqual([
      { loopId: 'A', role: 'MASTER', outputDrives: null }, { loopId: 'VB', role: 'VALVE_B', outputDrives: null },
    ]);
    const valveA = draft({ kind: 'SPLIT_RANGE', side: 1 });
    expect(rolesOf(valveA)).toEqual(['VALVE_A', 'MASTER', 'VALVE_B']);
    expect(draftProblem(valveA)).toBe('Choose the controller, or both valve loops');
    expect(draftProblem({ ...valveA, loopC: 'VB' })).toBeNull();
    expect(roleShort('SPLIT_RANGE', 'MASTER')).toBe('Controller');
  });

  it('an override takes two or more competing loops', () => {
    const d = draft({ kind: 'OVERRIDE' });
    expect(draftProblem(d)).toBe('Choose both competing loops');
    const three = { ...d, loopB: 'B', extra: ['C'], settings: { selector: 'low' } };
    expect(requestOf(three)).toMatchObject({ parameters: { selector: 'LOW' }, members: [{ loopId: 'A', role: 'CANDIDATE' }, { loopId: 'B', role: 'CANDIDATE' }, { loopId: 'C', role: 'CANDIDATE' }] });
    expect(draftProblem({ ...three, extra: [''] })).toBe('Choose the added competing loop, or remove it');
    expect(draftProblem({ ...three, extra: ['b'] })).toBe('Choose a different loop for each role');
  });

  it('a feedforward needs its corrected loop; the input loop is optional; the output drives a valve or a drive', () => {
    const d = draft({ kind: 'FEEDFORWARD', slaveDrives: 'VFD' });
    expect(draftProblem(d)).toBeNull();
    expect(requestOf(d).members).toEqual([{ loopId: 'A', role: 'SLAVE', outputDrives: 'VFD' }]);
    expect(requestOf(d).parameters).toBeUndefined();
  });

  it('titles a structure without its optional loops', () => {
    const s = (kind: ControlStructure['kind'], members: ControlStructure['members']) => ({ kind, members });
    expect(structureTitle(s('RATIO', [{ loopId: 'FIC2', role: 'RATIO_SLAVE' }]))).toBe('FIC2');
    expect(structureTitle(s('SPLIT_RANGE', [{ loopId: 'PIC1', role: 'MASTER' }]))).toBe('PIC1');
    expect(structureTitle(s('FEEDFORWARD', [{ loopId: 'TIC1', role: 'SLAVE' }, { loopId: 'FI9', role: 'FF_INPUT' }]))).toBe('FI9 → TIC1');
  });
});

describe('Phase 5 settings', () => {
  it('checks the values as cplm-api does and sends only the filled keys', () => {
    expect(settingsProblem('RATIO', { ratio: '0' })).toBe('The ratio must be a number above 0');
    expect(settingsProblem('RATIO', { ratio: 'x' })).toBe('The ratio must be a number above 0');
    expect(settingsProblem('RATIO', { ratioLowWildFlow: '-1' })).toMatch(/0 or more/);
    expect(settingsProblem('SPLIT_RANGE', { aClosedAt: '101' })).toBe('Valve A closed point must be a number from 0 to 100');
    expect(settingsProblem('SPLIT_RANGE', { bClosedAt: '50', bOpenAt: '50' })).toBe('Valve B cannot be closed and fully open at the same output');
    expect(settingsProblem('SPLIT_RANGE', { splitDeadBand: '11' })).toMatch(/0 to 10/);
    expect(settingsProblem('OVERRIDE', { selector: 'MID' })).toBe('The selector must be LOW or HIGH');
    expect(settingsOf('SPLIT_RANGE', { aClosedAt: '50', aOpenAt: '100', bClosedAt: '50', bOpenAt: '0', splitDeadBand: '' }))
      .toEqual({ aClosedAt: 50, aOpenAt: 100, bClosedAt: 50, bOpenAt: 0 });
    expect(settingsOf('FEEDFORWARD', { ratio: '2' })).toBeNull();
    expect(settingsOf('CASCADE', {})).toBeNull();
  });

  it('round-trips a stored structure\'s settings and lists them for its page', () => {
    expect(draftSettingsOf('RATIO', { ratio: 2.5, other: 1 })).toEqual({ ratio: '2.5' });
    expect(draftSettingsOf('OVERRIDE', { selector: 'high' })).toEqual({ selector: 'HIGH' });
    expect(storedSettings('SPLIT_RANGE', { aClosedAt: 50, bOpenAt: 0, foo: 1 })).toEqual([['aClosedAt', 50], ['bOpenAt', 0]]);
    const stored: ControlStructure = {
      structureId: 'o1', kind: 'OVERRIDE', name: '', status: 'PROPOSED', validFrom: '2026-12-01T00:00:00Z', createdBy: 'e', createdAt: '', updatedAt: '',
      parameters: { selector: 'LOW' },
      members: [{ loopId: 'PIC1', role: 'CANDIDATE' }, { loopId: 'FIC2', role: 'CANDIDATE' }, { loopId: 'TIC3', role: 'CANDIDATE' }],
    };
    expect(draftOf(stored, 'FIC2')).toMatchObject({ kind: 'OVERRIDE', loopA: 'FIC2', loopB: 'PIC1', extra: ['TIC3'], settings: { selector: 'LOW' } });
  });

  it('asks readiness without the note', () => {
    const d = draft({ kind: 'RATIO', note: 'typing', settings: { ratio: '2' } });
    expect(readinessRequestOf(d).note).toBeNull();
    expect(readinessRequestOf(d).parameters).toEqual({ ratio: 2 });
  });
});
