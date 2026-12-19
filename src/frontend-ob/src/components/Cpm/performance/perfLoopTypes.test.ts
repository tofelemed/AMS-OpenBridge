// CHG-377 (loop types Phase 6B round 2a): Performance's role, normal mode and "counted on the partner" rules.
import { describe, expect, it } from 'vitest';
import type { CpmHeatmapLoop } from '../../../api/cpmApi';
import type { ControlStructure } from '../../../api/cpm/structures';
import {
  countedTitle, loopTypeLine, matchesRole, parseRoleFilter, perfLoopTypes, resultBandOf, roleCounts,
} from './perfLoopTypes';

const row = (loopId: string, diagnosis: string, extra: Record<string, unknown> = {}) =>
  ({ loopId, displayName: loopId, loopType: 'flow', windowEnd: null, diagnosis, confidence: null, gates: {}, ...extra }) as unknown as CpmHeatmapLoop;

const structure = (status: string, kind = 'CASCADE', validTo: string | null = null) => ({
  structureId: `${kind}-${status}`, kind, status, validFrom: '2026-12-01T00:00:00Z', validTo,
  members: [{ loopId: 'TIC-1', role: 'MASTER' }, { loopId: 'fic-2', role: 'SLAVE' }],
}) as unknown as ControlStructure;

const NOW = Date.parse('2026-12-19T12:00:00Z');

describe('perfLoopTypes', () => {
  it('takes master / slave from a confirmed cascade only, any casing; others are single loops', () => {
    const rows = [row('tic-1', 'NO_CALL'), row('FIC-2', 'NO_CALL'), row('PIC-3', 'NO_CALL')];
    const t = perfLoopTypes(rows, [structure('CONFIRMED')], NOW);
    expect(['TIC-1', 'FIC-2', 'PIC-3'].map(k => t.get(k)?.role)).toEqual(['master', 'slave', 'single']);
    expect(t.get('FIC-2')?.partner).toBe('TIC-1');
    const waiting = perfLoopTypes(rows, [structure('PROPOSED')], NOW);
    expect(waiting.get('TIC-1')?.role).toBe('single');
    const ended = perfLoopTypes(rows, [structure('CONFIRMED', 'CASCADE', '2026-12-10T00:00:00Z')], NOW);
    expect(ended.get('TIC-1')?.role).toBe('single');
  });

  it('keeps another confirmed kind (Phase 5) out of the three roles', () => {
    const t = perfLoopTypes([row('TIC-1', 'NO_CALL')], [structure('CONFIRMED', 'RATIO')], NOW);
    expect(t.get('TIC-1')?.role).toBe('other');
    expect(matchesRole(t.get('TIC-1'), '')).toBe(true);
    expect(matchesRole(t.get('TIC-1'), 'single')).toBe(false);
  });

  it('marks a loop counted on its partner, from the diagnosis or the cascade, naming the partner and its own finding', () => {
    const rows = [
      row('FIC-2', 'EXCLUDED_COUNTED_ON_PARTNER', { cascade: { counted_on_loop_id: 'TIC-1', own_diagnosis: 'SUSPECTED_OSCILLATION' } }),
      row('TIC-1', 'SUSPECTED_OSCILLATION', { cascade: { counted_on_loop_id: 'TIC-1', partner_loop_id: 'FIC-2' } }),
      row('LIC-4', 'NO_CALL', { cascade: { own_exclusion: 'COUNTED_ON_PARTNER', partner_loop_id: 'LIC-5' } }),
      row('XIC-6', 'EXCLUDED_COUNTED_ON_PARTNER'),
    ];
    const t = perfLoopTypes(rows, [structure('CONFIRMED')], NOW);
    expect(t.get('FIC-2')?.countedOn).toBe('TIC-1');
    expect(t.get('FIC-2')?.ownFinding).toMatch(/Oscillation/);
    expect(t.get('TIC-1')?.countedOn).toBeNull();
    expect(t.get('LIC-4')?.countedOn).toBe('LIC-5');
    expect(t.get('XIC-6')?.countedOn).toBe('the partner loop');
    expect(countedTitle(t.get('FIC-2')!)).toContain('counted once on TIC-1');
    expect(resultBandOf(rows[0], t.get('FIC-2'))).toBe('COUNTED');
    expect(resultBandOf(rows[1], t.get('TIC-1'))).toBe('SUSPECTED');
  });

  it('words the line under the loop: role and declared normal mode, nothing for a plain single loop', () => {
    const rows = [row('TIC-1', 'NO_CALL', { normalMode: 'AUT' }), row('FIC-2', 'NO_CALL', { normalMode: 'CAS', normalModePct: 0.5 }),
      row('PIC-3', 'NO_CALL'), row('LIC-4', 'NO_CALL', { normalMode: 'AUT' })];
    const t = perfLoopTypes(rows, [structure('CONFIRMED')], NOW);
    expect(loopTypeLine(t.get('TIC-1'))?.text).toBe('Cascade master · Normal mode Automatic');
    expect(loopTypeLine(t.get('FIC-2'))?.title).toBe('Cascade slave, with TIC-1. Normally runs in Cascade; in it 50 % of this window.');
    expect(loopTypeLine(t.get('PIC-3'))).toBeNull();
    expect(loopTypeLine(t.get('LIC-4'))?.text).toBe('Normal mode Automatic');
  });

  it('counts the roles and reads the filter from the address', () => {
    const rows = [row('TIC-1', 'NO_CALL'), row('FIC-2', 'NO_CALL'), row('PIC-3', 'NO_CALL')];
    const t = perfLoopTypes(rows, [structure('CONFIRMED')], NOW);
    expect(roleCounts(rows, t)).toEqual({ single: 1, master: 1, slave: 1 });
    expect(parseRoleFilter('slave')).toBe('slave');
    expect(parseRoleFilter('ratio')).toBe('');
    expect(parseRoleFilter(null)).toBe('');
  });
});
