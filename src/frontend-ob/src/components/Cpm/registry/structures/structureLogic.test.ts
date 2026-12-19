// CHG-314 / CHG-319 / CHG-320 / CHG-313 (loop types Phase 6A): the structure words, the form's request, the CSV import's
// classification and the day sent to the server.
import { describe, expect, it } from 'vitest';
import type { ControlStructure } from '../../../../api/cpm/structures';
import type { CpmLoop } from '../../../../api/cpmApi';
import { dayToSend, todayInput } from '../looptypes/ltTime';
import { classifyStructureCsv, requestsOf } from './structureCsv';
import { draftOf, draftProblem, emptyDraft, requestOf } from './structureDraft';
import {
  confirmBlock, matchesStructure, membershipsByLoop, parseStructureFilter, rejectBlock, statusOf, structureOptions, structureTitle,
} from './structureWords';

const base = { name: '', validFrom: '2026-12-01T00:00:00Z', createdBy: 'eng1', createdAt: '2026-12-01T00:00:00Z', updatedAt: '2026-12-01T00:00:00Z' };
const cascade: ControlStructure = {
  ...base, structureId: 'c1', kind: 'CASCADE', status: 'CONFIRMED', confirmedAt: '2026-12-02T00:00:00Z',
  members: [{ loopId: 'TIC10101', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'FIC10102', role: 'SLAVE', outputDrives: 'VALVE' }],
};
const ratio: ControlStructure = {
  ...base, structureId: 'r1', kind: 'RATIO', status: 'PROPOSED',
  members: [{ loopId: 'FIC10403', role: 'RATIO_SLAVE' }, { loopId: 'FIC10401', role: 'WILD_FLOW' }],
};
const split: ControlStructure = {
  ...base, structureId: 's1', kind: 'SPLIT_RANGE', status: 'PROPOSED',
  members: [{ loopId: 'PIC30320', role: 'MASTER' }, { loopId: 'PV30320A', role: 'VALVE_A' }, { loopId: 'PV30320B', role: 'VALVE_B' }],
};
const ended: ControlStructure = { ...cascade, structureId: 'c0', status: 'RETIRED', validTo: '2026-11-01T00:00:00Z' };
const rejected: ControlStructure = { ...ratio, structureId: 'r0', status: 'RETIRED', confirmedAt: null };
const loop = (loopId: string, isActive = true) => ({ loopId, isActive }) as CpmLoop;

describe('structure words', () => {
  it('names the status and the structure', () => {
    expect([cascade, ratio, ended, rejected].map(statusOf)).toEqual(['OK', 'WAIT', 'END', 'REJ']);
    expect(structureTitle(cascade)).toBe('TIC10101 → FIC10102');
    expect(structureTitle(ratio)).toBe('FIC10401 → FIC10403');
    expect(structureTitle(split)).toBe('PIC30320 · PV30320A / PV30320B');
  });

  it('maps each loop to its open structures only, and filters the registry list', () => {
    const by = membershipsByLoop([cascade, ratio, ended, rejected]);
    expect(by.get('TIC10101')).toEqual([{ structureId: 'c1', kind: 'CASCADE', role: 'MASTER', waiting: false, partners: ['FIC10102'] }]);
    expect(by.get('FIC10403')?.[0].waiting).toBe(true);
    expect(matchesStructure(by.get('LIC1'), 'SINGLE')).toBe(true);
    expect(matchesStructure(by.get('TIC10101'), 'CASCADE')).toBe(true);
    expect(matchesStructure(by.get('TIC10101'), 'WAIT')).toBe(false);
    expect(parseStructureFilter('cascade')).toBe('CASCADE');
    expect(parseStructureFilter('nonsense')).toBe('');
    const labels = structureOptions(['TIC10101', 'FIC10102', 'FIC10403', 'LIC1'], by).map(o => o.label);
    expect(labels).toContain('Single loop (1)');
    expect(labels).toContain('Cascade (2)');
    expect(labels).toContain('Waiting for confirmation (1)');
  });

  it('lets a second person or an Administrator decide; a Phase 5 kind once it is ready (CHG-382)', () => {
    const waiting = { ...cascade, status: 'PROPOSED' as const };
    expect(confirmBlock(waiting, { username: 'eng1', role: 'Engineer' }, true)).toBe('Another person must confirm it');
    expect(confirmBlock(waiting, { username: 'eng2', role: 'Engineer' }, true)).toBeNull();
    expect(confirmBlock(waiting, { username: 'eng1', role: 'Admin' }, true)).toBeNull();
    expect(confirmBlock(ratio, { username: 'eng2', role: 'Engineer' }, true)).toBeNull();
    const notReady = { ready: false, items: [{ key: 'ratio', label: 'Ratio', state: 'MISSING' as const, detail: 'Enter the ratio.' }] };
    expect(confirmBlock(ratio, { username: 'eng2', role: 'Engineer' }, true, notReady)).toBe('Not ready: 1 missing');
    expect(confirmBlock(ratio, { username: 'eng2', role: 'Engineer' }, true, { ready: true, items: [] })).toBeNull();
    expect(confirmBlock(cascade, { username: 'eng2', role: 'Engineer' }, true, notReady)).toBeNull();
    expect(rejectBlock(ratio, { username: 'eng2', role: 'Engineer' }, true)).toBeNull();
    expect(rejectBlock(ratio, { username: 'eng2', role: 'Viewer' }, false)).toMatch(/permission/);
  });
});

describe('structure form', () => {
  it('sends the members the server expects', () => {
    const d = { ...emptyDraft('TIC20601'), loopB: 'LIC20601', note: ' new ' };
    expect(draftProblem(d)).toBeNull();
    expect(requestOf(d)).toEqual({
      kind: 'CASCADE', validFrom: null, note: 'new',
      members: [{ loopId: 'TIC20601', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'LIC20601', role: 'SLAVE', outputDrives: 'VALVE' }],
    });
    expect(requestOf({ ...d, side: 1, slaveDrives: 'VFD' }).members).toEqual([
      { loopId: 'TIC20601', role: 'SLAVE', outputDrives: 'VFD' }, { loopId: 'LIC20601', role: 'MASTER', outputDrives: 'SLAVE_SP' },
    ]);
    expect(requestOf({ ...d, kind: 'RATIO' }).members.map(m => m.outputDrives)).toEqual([null, null]);
  });

  it('says what is missing', () => {
    expect(draftProblem(emptyDraft())).toBe('Choose the first loop');
    expect(draftProblem(emptyDraft('A'))).toBe('Choose the slave loop');
    expect(draftProblem({ ...emptyDraft('A'), loopB: 'a' })).toBe('Choose two different loops');
    expect(draftProblem({ ...emptyDraft('A'), loopB: 'B', day: '2999-01-01' })).toMatch(/future/);
  });

  it('turns a stored two-loop structure back into a draft, from either loop', () => {
    expect(draftOf(cascade)).toMatchObject({ kind: 'CASCADE', side: 0, loopA: 'TIC10101', loopB: 'FIC10102', slaveDrives: 'VALVE' });
    expect(draftOf(cascade, 'FIC10102')).toMatchObject({ side: 1, loopA: 'FIC10102', loopB: 'TIC10101' });
    // CHG-381: a split range (controller + both valve loops) is a draft too; a shape with two loops in one role is not
    expect(draftOf(split)).toMatchObject({ kind: 'SPLIT_RANGE', side: 0, loopA: 'PIC30320', loopB: 'PV30320A', loopC: 'PV30320B' });
    expect(draftOf({ ...ratio, members: [...ratio.members, { loopId: 'FIC10402', role: 'WILD_FLOW' }] })).toBeNull();
  });
});

describe('structure CSV import', () => {
  const loops = [loop('TIC10101'), loop('FIC10102'), loop('LIC1'), loop('LIC2'), loop('OLD', false)];
  it('classifies each row and refuses what cannot be saved, with the reason', () => {
    const csv = [
      'structure,first_loop,second_loop,slave_output,valid_from,note',
      'Cascade,TIC10101,FIC10102,,,',
      'cascade,LIC1,LIC2,VFD,2026-12-01,from the DCS',
      'cascade,LIC1,LIC2,,,',
      'cascade,LIC1,OLD,,,',
      'cascade,LIC1,NOPE,,,',
      'pid,LIC1,LIC2,,,',
      'cascade,LIC2,FIC10102,,,',
      'ratio,LIC1,LIC1,,,',
      'cascade,LIC2,LIC1,,2999-01-01,',
    ].join('\n');
    const { rows, problem } = classifyStructureCsv(csv, loops, [cascade]);
    expect(problem).toBeNull();
    expect(rows.map(r => [r.line, r.outcome, r.reason ?? ''])).toEqual([
      [2, 'UNCHANGED', ''],
      [3, 'NEW', ''],
      [4, 'REFUSED', 'The same structure is in the file twice'],
      [5, 'REFUSED', 'OLD is retired'],
      [6, 'REFUSED', 'NOPE is not a registered loop'],
      [7, 'REFUSED', '“pid” is not a structure'],
      [8, 'REFUSED', 'FIC10102 is already the slave of TIC10101'],
      [9, 'REFUSED', 'The two loops are the same'],
      [10, 'REFUSED', 'The start “2999-01-01” is not a past date'],
    ]);
    expect(requestsOf(rows)).toEqual([{
      kind: 'CASCADE', validFrom: '2026-12-01T00:00:00Z', note: 'from the DCS',
      members: [{ loopId: 'LIC1', role: 'MASTER', outputDrives: 'SLAVE_SP' }, { loopId: 'LIC2', role: 'SLAVE', outputDrives: 'VFD' }],
    }]);
  });

  it('needs the three key columns', () => {
    expect(classifyStructureCsv('a,b\n1,2', loops, []).problem).toMatch(/structure, first_loop and second_loop/);
  });
});

describe('days', () => {
  it('sends today as now and a past day at midnight UTC', () => {
    const now = new Date('2026-12-18T10:00:00Z');
    expect(dayToSend(todayInput(now), now)).toBeNull();
    expect(dayToSend('2026-12-01', now)).toBe('2026-12-01T00:00:00Z');
    expect(dayToSend('', now)).toBeNull();
  });
});
