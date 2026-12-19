// CHG-337 (loop types Phase 6B round 1): the pair measures of a cascade member, their inputs and the limits they were compared with.
import { describe, expect, it } from 'vitest';
import type { RoleDefaults } from '../../../../api/cpm/looptypes';
import { CASCADE, DEFAULTS } from './pairFixtures';
import { PAIR_MEASURES, isPairId, pairShownIds, pairViews } from './pairMeasures';

const view = (id: string, c = CASCADE, d: RoleDefaults | null = DEFAULTS) => pairViews(c, d).find(v => v.id === id)!;

describe('pair measures', () => {
  it('lists the nine measures in the engine order, with fixed ids', () => {
    expect(PAIR_MEASURES.map(m => m.name)).toEqual([
      'Cascade closed', 'Link check', 'Slave follows', 'Speed ratio', 'Slave at a limit', 'Cycles', 'Who leads', 'Slave valve follows', 'Slave valve shape',
    ]);
    expect(isPairId('pair-speed')).toBe(true);
    expect(isPairId('PAIR-SPEED')).toBe(true);
    expect(isPairId('CPLM-001')).toBe(false);
    expect(isPairId(null)).toBe(false);
  });

  it('closed share: the value, the window state as the result, every state share as an input, the targets as limits', () => {
    const v = view('pair-closed');
    // CHG-376: closed of the known time (0.96 / 0.99), the KPI's number
    expect(v.value).toBe('97 %');
    expect(v.result).toEqual({ word: 'Cascade closed', tone: 'plain' });
    expect(v.inputs.map(i => `${i.label}: ${i.value}`)).toEqual(['Cascade closed: 96 %', 'Cascade open: 3 %', 'Cascade state unknown: 1 %', 'Samples: 4,320']);
    expect(v.limits).toEqual([
      { label: 'Target', value: '95 %', meaning: 'Cascade closed: the share of the window' },
      { label: 'Needed to judge the pair', value: '90 %', meaning: 'Below this no pair cause is claimed' },
    ]);
  });

  it('slave follows: outside share and lag as inputs, the band in the slave span', () => {
    const v = view('pair-follow');
    expect(v.value).toBe('14 %');
    expect(v.result).toEqual({ word: 'Not following', tone: 'warn' });
    expect(v.inputs).toEqual([{ label: 'Samples outside the band', value: '14 %' }, { label: 'Slave lag', value: '12 s' }]);
    expect(v.limits.map(l => l.value)).toEqual(['3 % of the slave’s span', '10 %', '10.0 min']);
  });

  it('speed ratio from the integral times: says the basis and why the models were not used', () => {
    const v = view('pair-speed');
    expect(v.value).toBe('2.4');
    expect(v.result).toEqual({ word: 'Too close', tone: 'warn' });
    expect(v.inputs).toContainEqual({ label: 'Basis', value: 'From the integral times' });
    expect(v.inputs).toContainEqual({ label: 'From the models', value: 'Not resolvable · Samples too slow to tell the two speeds apart' });
    expect(v.limits.map(l => `${l.label} ${l.value}`)).toEqual(['Good from 4', 'Preferred 10', 'Too close at or below 3']);
    expect(v.note).toBeUndefined();
  });

  it('a speed ratio that is not resolvable gives the reason in words', () => {
    const v = view('pair-speed', { ...CASCADE, speed_ratio_state: 'NOT_RESOLVABLE', speed_ratio: null, speed_ratio_basis: 'MODEL', speed_ratio_model_reason: 'INNER_MODEL_MISSING' });
    expect(v.value).toBeNull();
    expect(v.result.tone).toBe('muted');
    expect(v.note).toBe('No slave model yet');
    expect(v.inputs.some(i => i.label === 'From the models')).toBe(false);
  });

  it('cycles: both periods, "No cycle" for a loop with none', () => {
    const v = view('pair-cycles');
    expect(v.value).toBe('5.0 min / No cycle');
    expect(v.result).toEqual({ word: 'Not on its own', tone: 'plain' });
    expect(v.inputs[2]).toEqual({ label: 'Slave cycles on its own', value: 'No' });
  });

  it('no role defaults: the limits are left out, the values stay', () => {
    const v = view('pair-follow', CASCADE, null);
    expect(v.limits).toEqual([]);
    expect(v.value).toBe('14 %');
  });

  it('an older engine without a field reads Not reported, never a pass', () => {
    const v = view('pair-link', { role: 'SLAVE', partner_loop_id: 'X' });
    expect(v.value).toBeNull();
    expect(v.result).toEqual({ word: 'Not reported', tone: 'muted' });
    expect(view('pair-limit', { role: 'SLAVE' }).result.word).toBe('Not reported');
  });

  it('the filters: search by name, the Pair or All category only, no gate or result filter', () => {
    const all = { search: '', category: 'All', gate: 'all', result: 'all' };
    expect(pairShownIds(all)).toHaveLength(9);
    expect(pairShownIds({ ...all, category: 'Pair' })).toHaveLength(9);
    expect(pairShownIds({ ...all, category: 'Actuator' })).toEqual([]);
    expect(pairShownIds({ ...all, gate: 'G3' })).toEqual([]);
    expect(pairShownIds({ ...all, result: 'Pass' })).toEqual([]);
    expect(pairShownIds({ ...all, search: 'valve' })).toEqual(['pair-valve', 'pair-shape']);
  });
});
