// CHG-335 / CHG-336 (loop types Phase 6B round 1): which words the evidence pages say for a cascade member.
import { describe, expect, it } from 'vitest';
import type { CpmCascade } from '../../../api/cpm/looptypes';
import { instrumentCausesOf, pairCauseOf, roleCheckOf, roleContextOf, shareList, sharesText } from './pairWords';

describe('roleCheckOf, Phase 5 members (CHG-388)', () => {
  it('words the Phase 5 masks from the family reasons, with their own help', () => {
    const sel = roleCheckOf('G5', 'NOT_APPLICABLE', { disqualifiers: ['oscillation:ROLE_MASK_NOT_SELECTED'], role: 'CANDIDATE', kind: 'OVERRIDE' });
    expect(sel).toMatchObject({ code: 'ROLE_MASK_NOT_SELECTED', word: 'Not checked: not selected long enough' });
    expect(sel?.help).toMatch(/not a fault/);
    expect(roleCheckOf('G7', 'NOT_APPLICABLE', { disqualifiers: ['stiction:SPLIT_RANGE_BOTH_SIDES'], role: 'MASTER', kind: 'SPLIT_RANGE' })?.word)
      .toBe('Not checked: both valves worked in the window');
    expect(roleCheckOf('G8', 'NOT_APPLICABLE', { disqualifiers: ['geometry:ROLE_MASK_FF_MOVING'], role: 'SLAVE', kind: 'FEEDFORWARD' })?.word)
      .toBe('Not checked: the feedforward moved');
  });
  it('a ratio loop\'s set point check is not applicable for its role; an override candidate\'s limits are masked', () => {
    const g2 = roleCheckOf('G2', 'NOT_APPLICABLE', { role: 'RATIO_SLAVE', kind: 'RATIO' });
    expect(g2?.code).toBe('NOT_APPLICABLE_FOR_ROLE');
    expect(g2?.help).toMatch(/ratio/);
    expect(roleCheckOf('G10', 'NOT_APPLICABLE', { role: 'CANDIDATE', kind: 'OVERRIDE' })?.code).toBe('ROLE_MASK_NOT_SELECTED');
  });
  it('a split-range controller (role MASTER) is never read as a cascade master', () => {
    expect(roleCheckOf('G14', 'NOT_APPLICABLE', { role: 'MASTER', kind: 'SPLIT_RANGE' })).toBeNull();
    expect(roleCheckOf('G3', 'NOT_APPLICABLE', { role: 'MASTER', kind: 'SPLIT_RANGE' })).toBeNull();
    expect(roleCheckOf('G14', 'NOT_APPLICABLE', { role: 'MASTER', kind: 'CASCADE' })?.code).toBe('NOT_APPLICABLE_FOR_ROLE');
  });
  it('roleContextOf takes the cascade first, then the Phase 5 membership', () => {
    expect(roleContextOf({ cascade: { role: 'SLAVE' }, typed: { role: 'MASTER', kind: 'SPLIT_RANGE' } })).toEqual({ role: 'SLAVE', kind: 'CASCADE' });
    expect(roleContextOf({ cascade: null, typed: { role: 'CANDIDATE', kind: 'OVERRIDE' } })).toEqual({ role: 'CANDIDATE', kind: 'OVERRIDE' });
    expect(roleContextOf({})).toEqual({ role: null, kind: null });
  });
});

describe('roleCheckOf', () => {
  it('says nothing for a check that ran, or one not applicable for another reason', () => {
    expect(roleCheckOf('G7', 'PASS', { disqualifiers: ['stiction:NOT_APPLICABLE_FOR_ROLE'], role: 'MASTER' })).toBeNull();
    expect(roleCheckOf('G7', 'NOT_APPLICABLE', { disqualifiers: ['stiction:NO_VP'] })).toBeNull();
    expect(roleCheckOf('G2', 'NOT_APPLICABLE', {})).toBeNull();
  });
  it('reads the family disqualifier the engine wrote for the gate', () => {
    const rc = roleCheckOf('G8', 'NOT_APPLICABLE', { disqualifiers: ['geometry:NOT_APPLICABLE_FOR_ROLE'], role: 'MASTER' });
    expect(rc?.word).toBe('Not applicable for this role');
    expect(rc?.help).toMatch(/master moves no valve/);
    const mask = roleCheckOf('G5', 'NOT_APPLICABLE', { disqualifiers: ['oscillation:ROLE_MASK_CASCADE_NOT_CLOSED'] });
    expect(mask?.word).toBe('Not checked: the cascade was not closed long enough');
    expect(roleCheckOf('G4', 'NOT_APPLICABLE', { disqualifiers: ['effort:ROLE_MASK_SP_NOT_QUIET'] })?.code).toBe('ROLE_MASK_SP_NOT_QUIET');
  });
  it('uses a stored reason first', () => {
    expect(roleCheckOf('G9', 'NOT_APPLICABLE', { reason: 'NOT_APPLICABLE_FOR_ROLE', role: 'SLAVE' })?.help).toMatch(/slave takes its set point/);
  });
  it('lets the role decide the checks that carry no disqualifier', () => {
    expect(roleCheckOf('G2', 'NOT_APPLICABLE', { role: 'SLAVE' })?.code).toBe('NOT_APPLICABLE_FOR_ROLE');
    expect(roleCheckOf('G2', 'NOT_APPLICABLE', { role: 'MASTER' })).toBeNull();
    expect(roleCheckOf('G14', 'NOT_APPLICABLE', { role: 'MASTER' })?.code).toBe('NOT_APPLICABLE_FOR_ROLE');
    expect(roleCheckOf('G3', 'NOT_APPLICABLE', { role: 'master' })?.code).toBe('ROLE_MASK_CASCADE_NOT_CLOSED');
  });
});

const pair = (o: Partial<CpmCascade>): CpmCascade => ({ role: 'MASTER', partner_loop_id: 'FIC2', ...o });

describe('pairCauseOf', () => {
  it('is null outside a cascade and for a pair with no problem', () => {
    expect(pairCauseOf(null, 'TIC1')).toBeNull();
    expect(pairCauseOf(pair({ cause: 'NO_PAIR_PROBLEM' }), 'TIC1')).toBeNull();
  });
  it('names the loop the cause sits on, and where it is counted', () => {
    const v = pairCauseOf(pair({ cause: 'SLAVE_VALVE', cause_loop_id: 'FIC2', counted_on_loop_id: 'FIC2', cause_reason: 'VP lags OP',
      own_exclusion: 'COUNTED_ON_PARTNER', own_diagnosis: 'DETECTED_OSCILLATION' }), 'TIC1');
    expect(v).toMatchObject({ cause: 'Slave valve', causeLoop: 'FIC2', causeIsSelf: false, reason: 'VP lags OP', countedOn: 'FIC2', exclusion: null });
    expect(v?.ownFinding).toMatch(/Oscillation detected/i);
  });
  it('counted on this loop needs no counted-on line; a pair-wide cause names no loop', () => {
    const v = pairCauseOf(pair({ cause: 'TOO_CLOSE_IN_SPEED', cause_loop_id: 'TIC1', counted_on_loop_id: 'tic1' }), 'TIC1');
    expect(v).toMatchObject({ cause: 'Master and slave too close in speed', causeLoop: null, countedOn: null });
  });
  it('says why a loop was not judged', () => {
    expect(pairCauseOf(pair({ own_exclusion: 'EXCLUDED_WAITING_FOR_SLAVE' }), 'TIC1')?.exclusion).toBe('Waiting for the slave');
  });
});

describe('instrumentCausesOf', () => {
  it('names the bad PV of the cause loop, or its positioner when the reason says so', () => {
    expect(instrumentCausesOf({ cascade: pair({ cause: 'INSTRUMENT', cause_loop_id: 'FIC2' }) }, 'TIC1')).toEqual([{ loopId: 'FIC2', signals: ['PV'], why: 'Device' }]);
    expect(instrumentCausesOf({ cascade: pair({ cause: 'INSTRUMENT', cause_loop_id: 'FIC2', cause_reason: 'slave positioner failed' }) }, 'TIC1')[0].signals).toEqual(['VP']);
  });
  it('reads the health effects on this loop and the partner', () => {
    const out = instrumentCausesOf({
      diagnosis: 'EXCLUDED_INSTRUMENT_HEALTH', observabilityFlags: ['HEALTH_POSITIONER_FAILED', 'HEALTH_LIMITED_BY_PARTNER', 'HEALTH_NO_COMM'],
      cascade: pair({}),
    }, 'TIC1');
    expect(out).toEqual([
      { loopId: 'TIC1', signals: ['PV', 'VP'], why: 'No result: measurement not usable' },
      { loopId: 'FIC2', signals: ['PV', 'VP'], why: 'Limited by the partner’s device' },
    ]);
  });
  it('is empty for a healthy standalone loop', () => {
    expect(instrumentCausesOf({ diagnosis: 'CONFIRMED_OSCILLATION', observabilityFlags: ['HEALTH_MAINTENANCE'] }, 'TIC1')).toEqual([]);
  });
});

describe('shareList', () => {
  it('orders the shares, drops the tiny and the unknown codes', () => {
    const items = shareList({ OPEN: 0.12, CLOSED: 0.85, UNKNOWN: 0.002, BOGUS: 0.03 });
    expect(items.map(i => i.state)).toEqual(['CLOSED', 'OPEN']);
    expect(sharesText(items)).toBe('Cascade closed 85 % · Cascade open 12 %');
    expect(items[1].tone).toBe('warn');
    expect(shareList(undefined)).toEqual([]);
  });
});
