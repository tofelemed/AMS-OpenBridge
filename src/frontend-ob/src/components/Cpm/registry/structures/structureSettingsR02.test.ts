// CHG-436..438 (loop types R02, screens UI-2): the R02 structure settings checked as cplm-api StructureSettingsReader checks them,
// and sent as it reads them (densities as a pair, low below high, a list of valves or the A / B points, never both).
import { describe, expect, it } from 'vitest';
import { draftSettingsOf, settingsOf, settingsProblem, settingsProblems, storedSettings } from './structureSettings';
import { branchesOf, draftBranchesOf, toListMode, toPointsMode, valveNames, type BranchDraft } from './structureSettingsR02';
import { draftOf, requestOf } from './structureDraft';
import { settingLabel, settingText } from './settingWords';
import type { ControlStructure } from '../../../../api/cpm/structures';

const keys = (p: Array<[string, string]>) => p.map(([k]) => k);
const valve = (name: string, closedAt: string, openAt: string, available = ''): BranchDraft => ({ name, closedAt, openAt, available });

describe('ratio settings (R02 B)', () => {
  it('sends the example body', () => {
    const s = {
      ratio: '1.5', ratioLowWildFlow: '2.5', ratioBias: '-0.5', ratioBasis: 'mass', ratioConversion: '1.2', wildDensity: '1000',
      controlledDensity: '850', ratioSpLow: '10', ratioSpHigh: '80', reverseFlow: 'ALLOW',
    };
    expect(settingsProblems('RATIO', s)).toEqual([]);
    expect(settingsOf('RATIO', s)).toEqual({
      ratio: 1.5, ratioLowWildFlow: 2.5, ratioBias: -0.5, ratioBasis: 'MASS', ratioConversion: 1.2, wildDensity: 1000,
      controlledDensity: 850, ratioSpLow: 10, ratioSpHigh: 80, reverseFlow: 'ALLOW',
    });
  });

  it('asks for both densities or neither, and never sends one alone', () => {
    expect(settingsProblems('RATIO', { wildDensity: '1000' })).toEqual([['controlledDensity', 'Enter both densities, or neither']]);
    expect(settingsOf('RATIO', { wildDensity: '1000' })).toBeNull();
    expect(settingsProblems('RATIO', { ratioConversion: '1.2' })).toEqual([]);   // the factor alone is enough
  });

  it('refuses a low limit not below the high one, a zero conversion and a word bias', () => {
    expect(settingsProblem('RATIO', { ratioSpLow: '80', ratioSpHigh: '10' })).toBe('The set point low limit must be below the high limit');
    expect(settingsOf('RATIO', { ratioSpLow: '80', ratioSpHigh: '10', ratio: '2' })).toEqual({ ratio: 2 });
    expect(keys(settingsProblems('RATIO', { ratioConversion: '0', ratioBias: 'x', controlledDensity: '-1' })))
      .toEqual(['ratioBias', 'ratioConversion', 'controlledDensity']);
  });
});

describe('split range settings (R02 B)', () => {
  it('sends the valve position and availability with the A / B points', () => {
    const s = { aClosedAt: '0', aOpenAt: '50', bClosedAt: '50', bOpenAt: '100', aAvailable: 'true', bAvailable: 'false', vpBranch: 'a' };
    expect(settingsProblems('SPLIT_RANGE', s)).toEqual([]);
    expect(settingsOf('SPLIT_RANGE', s)).toEqual({ aClosedAt: 0, aOpenAt: 50, bClosedAt: 50, bOpenAt: 100, aAvailable: true, bAvailable: false, vpBranch: 'A' });
  });

  it('takes a list of 2 to 8 valves instead of the points, never both', () => {
    const list = [valve('a', '0', '33', 'true'), valve('B', '33', '66'), valve('c', '66', '100', 'false')];
    const s = { aClosedAt: '0', aOpenAt: '50', splitDeadBand: '1', vpBranch: 'C' };
    expect(settingsProblems('SPLIT_RANGE', s, list)).toEqual([]);
    expect(settingsOf('SPLIT_RANGE', s, list)).toEqual({
      splitDeadBand: 1, vpBranch: 'C',
      branches: [{ name: 'A', closedAt: 0, openAt: 33, available: true }, { name: 'B', closedAt: 33, openAt: 66 }, { name: 'C', closedAt: 66, openAt: 100, available: false }],
    });
  });

  it('says what is wrong with a listed valve, and sends no partial list', () => {
    const list = [valve('A', '0', '50'), valve('a', '50', '50'), valve('', '', '')];
    expect(settingsProblems('SPLIT_RANGE', {}, list)).toEqual([
      ['branches.1.name', 'The name A is used more than once'],
      ['branches.1.openAt', 'Valve A cannot be closed and fully open at the same output'],
      ['_save', 'Valve 3 in the list needs a name'],
      ['_save', 'Valve 3 needs its closed and fully open points'],
    ]);
    expect(branchesOf(list)).toBeNull();
    expect(settingsProblems('SPLIT_RANGE', {}, [valve('A', '0', '100')])[0]).toEqual(['branches', 'The list needs 2 to 8 valves']);
    expect(settingsProblem('SPLIT_RANGE', { vpBranch: 'C' })).toBe('The valve position must measure one of the valves: A, B');
  });

  it('switches between the points and a list, keeping what was typed', () => {
    const m = toListMode({ aClosedAt: '0', aOpenAt: '50', bAvailable: 'false', vpBranch: 'B', splitDeadBand: '2' });
    expect(m.settings).toEqual({ vpBranch: 'B', splitDeadBand: '2' });
    expect(m.branches).toEqual([valve('A', '0', '50'), valve('B', '', '', 'false')]);
    expect(valveNames(m.branches)).toEqual(['A', 'B']);
    const back = toPointsMode({ vpBranch: 'C' }, [valve('A', '0', '50'), valve('C', '50', '100')]);
    expect(back).toMatchObject({ vpBranch: '', aClosedAt: '0', aOpenAt: '50', bClosedAt: '50', bOpenAt: '100' });
  });

  it('reads a stored list back for Change, and shows it on the page', () => {
    const parameters = { splitDeadBand: 2, vpBranch: 'A', branches: [{ name: 'A', closedAt: 0, openAt: 50 }, { name: 'B', closedAt: 50, openAt: 100, available: false }] };
    expect(draftBranchesOf(parameters)).toEqual([valve('A', '0', '50'), valve('B', '50', '100', 'false')]);
    const s = { structureId: 's', kind: 'SPLIT_RANGE', parameters, members: [{ loopId: 'PIC1', role: 'MASTER' }] } as unknown as ControlStructure;
    const d = draftOf(s)!;
    expect(d.branches).toHaveLength(2);
    expect(requestOf(d).parameters).toEqual({ splitDeadBand: 2, vpBranch: 'A', branches: [{ name: 'A', closedAt: 0, openAt: 50 }, { name: 'B', closedAt: 50, openAt: 100, available: false }] });
    expect(storedSettings('SPLIT_RANGE', parameters).map(([k]) => k)).toEqual(['splitDeadBand', 'vpBranch', 'branches']);
    expect(settingText('branches', parameters.branches)).toBe('A: 0 to 50 %; B: 50 to 100 %, out of service');
    expect(settingText('vpBranch', 'A')).toBe('Valve A');
    expect(settingText('bAvailable', false)).toBe('No');
    expect(draftSettingsOf('SPLIT_RANGE', { aAvailable: false, vpBranch: 'b' })).toEqual({ aAvailable: 'false', vpBranch: 'B' });
  });
});

describe('cascade link settings (R02 L2)', () => {
  it('sends the link bias and rate limit only when filled, and checks them', () => {
    expect(settingsOf('CASCADE', {})).toBeNull();
    expect(settingsOf('CASCADE', { linkBias: '-1.5', linkRateLimit: '0.2' })).toEqual({ linkBias: -1.5, linkRateLimit: 0.2 });
    expect(settingsProblems('CASCADE', { linkBias: 'a', linkRateLimit: '0' })).toEqual([
      ['linkBias', 'The link bias must be a number'], ['linkRateLimit', 'The link rate limit must be a number above 0'],
    ]);
    // a stored cascade's levels survive a Change
    expect(settingsOf('CASCADE', draftSettingsOf('CASCADE', { cascadeLevels: 3, linkBias: 1 }))).toEqual({ linkBias: 1, cascadeLevels: 3 });
    expect(settingLabel('linkRateLimit')).toBe('Link rate limit (per s)');
    expect(settingText('ratioBasis', 'MOLAR')).toBe('Molar');
  });

  it('CHG-428: checks the cascade levels (whole number 2 to 6, empty = not declared) and shows them on the Settings card', () => {
    const msg = 'The cascade levels must be a whole number from 2 to 6';
    for (const bad of ['1', '7', '2.5', 'x']) expect(settingsProblems('CASCADE', { cascadeLevels: bad })).toEqual([['cascadeLevels', msg]]);
    expect(settingsProblems('CASCADE', { cascadeLevels: '6' })).toEqual([]);
    expect(settingsOf('CASCADE', { cascadeLevels: '' })).toBeNull();
    expect(settingsOf('CASCADE', { cascadeLevels: '4' })).toEqual({ cascadeLevels: 4 });
    expect(storedSettings('CASCADE', { cascadeLevels: 3 })).toEqual([['cascadeLevels', 3]]);
    expect(settingLabel('cascadeLevels')).toBe('Cascade levels');
    expect(settingText('cascadeLevels', 3)).toBe('3');
  });
});
