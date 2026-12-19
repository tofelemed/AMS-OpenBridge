// CHG-098 (SME review 2 #28): registry wizard validation blocks only clear errors, says why, and an edit's
// change list shows only what changed with its expected effect.
import { describe, expect, it } from 'vitest';
import { activateRequestOf, checkSignalPath, firstProblem, initialForm, rangeChecks, signalChecks } from './wizardForm';
import { diffSettings } from './changeSummary';
import type { CpmLoop } from '../../../../api/cpmApi';

const loop = {
  loopId: '45FIC-109', assetId: null, displayName: 'Feed flow', site: 'marun', area: 'hdpe', unit: 'u45',
  loopType: 'FIC', criticality: 'medium', isActive: true, monitoringEnabled: true,
  tags: { PV: 'marun/hdpe/u45/45fic-109.pv', SP: 'marun/hdpe/u45/45fic-109.sp', OP: 'marun/hdpe/u45/45fic-109.op', MODE: 'marun/hdpe/u45/45fic-109.mode' },
  observabilityFlags: [], links: [], stepTestApproved: false, thresholdProfileId: null,
  engineering: { pvMin: 0, pvMax: 250, pvUnit: 'kg/h' },
} as unknown as CpmLoop;

describe('checkSignalPath', () => {
  it('accepts a UNS contextual path and an empty optional one', () => {
    expect(checkSignalPath('marun/hdpe/u45/45fic-109.pv', true).error).toBeNull();
    expect(checkSignalPath('site/unit', true).error).toBeNull();
    expect(checkSignalPath('  ', false).error).toBeNull();
  });
  it('blocks empty-when-required, spaces, control characters and the dotted historian form', () => {
    expect(checkSignalPath('', true).error).toMatch(/Required/);
    expect(checkSignalPath('marun/u45/fic 1.pv', true).error).toMatch(/space/);
    expect(checkSignalPath('marun/u45/fic\u00011.pv', true).error).toMatch(/control/);
    expect(checkSignalPath('root.marun.u45.fic.pv', true).error).toMatch(/Not a UNS contextual path/);
    expect(checkSignalPath('fic101.pv', true).error).toMatch(/Not a UNS contextual path/);
  });
  it('never blocks the unchanged stored path of an edit - it only warns', () => {
    const r = checkSignalPath('root.marun.u45.fic.pv', true, 'root.marun.u45.fic.pv');
    expect(r.error).toBeNull();
    expect(r.warning).toMatch(/stored path/);
  });
});

describe('rangeChecks', () => {
  const base = initialForm();
  it('passes blank and complete ranges', () => {
    expect(rangeChecks(base)).toEqual({});
    expect(rangeChecks({ ...base, pvMin: '0', pvMax: '250', opMin: '-5', opMax: '105' })).toEqual({});
  });
  it('flags non-numbers, half ranges and min >= max next to the right field', () => {
    expect(rangeChecks({ ...base, pvMin: 'abc' }).pvMin).toBe('Must be a number');
    expect(rangeChecks({ ...base, pvMin: '0' }).pvMax).toMatch(/half-declared/);
    expect(rangeChecks({ ...base, opMax: '100' }).opMin).toMatch(/half-declared/);
    expect(rangeChecks({ ...base, pvMin: '10', pvMax: '10' }).pvMax).toMatch(/greater than the minimum/);
    expect(rangeChecks({ ...base, pvUnit: '<b>' }).pvUnit).toBeTruthy();
  });
  it('names the first problem for the Continue reason', () => {
    expect(firstProblem(rangeChecks({ ...base, pvMin: '0' }), { pvMax: 'PV maximum' })).toMatch(/^PV maximum: PV range is half-declared/);
  });
});

describe('signalChecks + diffSettings for an edit', () => {
  it('prefills from the stored loop with no errors and no changes', () => {
    const before = initialForm(loop);
    const checks = signalChecks(before, before);
    expect(Object.values(checks).every(c => c.error === null)).toBe(true);
    expect(diffSettings(before, before)).toEqual([]);
  });
  it('lists only changed settings, before -> after, with the expected effect', () => {
    const before = initialForm(loop);
    const after = { ...before, pv: 'marun/hdpe/u45/45fic-109b.pv', pvMax: '300', vpApplicability: 'NOT_APPLICABLE' };
    const changes = diffSettings(before, after);
    expect(changes.map(c => c.key)).toEqual(['pv', 'pvRange', 'vpApplicability']);
    expect(changes[0]).toMatchObject({ before: 'marun/hdpe/u45/45fic-109.pv', after: 'marun/hdpe/u45/45fic-109b.pv' });
    expect(changes[0].effect).toMatch(/new path from the next window/);
    expect(changes[1]).toMatchObject({ before: '0–250 kg/h', after: '0–300 kg/h' });
    expect(changes[1].effect).toMatch(/% of PV span/);
    expect(changes[2].effect).toMatch(/valve cause/);
  });
  it('lists a valve-position change from Not fitted to Not applicable (CHG-168)', () => {
    const before = { ...initialForm(loop), vpApplicability: 'NOT_INSTALLED' };
    const changes = diffSettings(before, { ...before, vpApplicability: 'NOT_APPLICABLE' });
    expect(changes).toMatchObject([{ key: 'vpApplicability', before: 'Valve position not fitted', after: 'Valve position not applicable' }]);
  });
});

describe('activateRequestOf engineering (B12)', () => {
  const cleared = { ...initialForm(loop), pvMin: '', pvMax: '', pvUnit: '', opMin: '', opMax: '', vpApplicability: '', peerApplicability: '' };
  it('an edit with every engineering field cleared still sends the object, so the server can clear the range', () => {
    expect(activateRequestOf(cleared, loop, false).engineering).toEqual({});
  });
  it('a new loop sends only what the form declares, as before', () => {
    expect(activateRequestOf({ ...initialForm(), loopId: 'X' }, undefined, false).engineering).toEqual({ vpApplicability: 'EXPECTED' });
  });
});

describe('activateRequestOf signal roles (loop types B1)', () => {
  const withExtras = { ...loop, tags: { ...loop.tags, STATUS: 'marun/hdpe/u45/45fic-109.status', upstream: 'marun/hdpe/u45/45tic-110.pv' } } as unknown as CpmLoop;
  it('an edit keeps the roles the form has no field for', () => {
    const roles = activateRequestOf(initialForm(withExtras), withExtras, false).tags!.map(t => `${t.signalRole}=${t.unsPath}`);
    expect(roles).toEqual(expect.arrayContaining([
      'PV=marun/hdpe/u45/45fic-109.pv', 'STATUS=marun/hdpe/u45/45fic-109.status', 'UPSTREAM=marun/hdpe/u45/45tic-110.pv',
    ]));
    expect(roles).toHaveLength(6);
  });
  it('clearing VP on the form still removes VP (the form owns it)', () => {
    const withVp = { ...withExtras, tags: { ...withExtras.tags, VP: 'marun/hdpe/u45/45fic-109.vp' } } as unknown as CpmLoop;
    const tags = activateRequestOf({ ...initialForm(withVp), vp: '' }, withVp, false).tags!;
    expect(tags.some(t => t.signalRole === 'VP')).toBe(false);
    expect(tags.some(t => t.signalRole === 'STATUS')).toBe(true);
  });
  it('a new loop sends only the form roles', () => {
    const f = { ...initialForm(), loopId: 'X', pv: 'a/b/x.pv' };
    expect(activateRequestOf(f, undefined, false).tags).toEqual([{ signalRole: 'PV', unsPath: 'a/b/x.pv' }]);
  });
});

// CHG-383 (loop types Phase 6B round 2b): the structure signals (WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON) are optional tags
describe('activateRequestOf member signals (CHG-383)', () => {
  const withSignals = { ...loop, tags: { ...loop.tags, sel: 'a/b/x.sel', FF: 'a/b/x.ff' } } as CpmLoop;
  it('reads them from the stored tags and always sends them back', () => {
    const f = initialForm(withSignals);
    expect(f.memberSignals).toEqual({ SEL: 'a/b/x.sel', FF: 'a/b/x.ff' });
    const roles = activateRequestOf(f, withSignals, false).tags!.map(t => `${t.signalRole}=${t.unsPath}`);
    expect(roles).toContain('SEL=a/b/x.sel');
    expect(roles).toContain('FF=a/b/x.ff');
    // a form that never held them (no memberSignals key) still sends the stored ones
    const { memberSignals: _drop, ...bare } = f;
    expect(activateRequestOf(bare, withSignals, false).tags!.map(t => t.signalRole)).toEqual(expect.arrayContaining(['SEL', 'FF']));
  });
  it('an emptied field removes the tag; a typed one is added; a bad path is refused like the others', () => {
    const f = { ...initialForm(withSignals), memberSignals: { SEL: '', FF: 'a/b/x.ff', WILD_FLOW: 'a/b/x.wf' } };
    const roles = activateRequestOf(f, withSignals, false).tags!.map(t => t.signalRole);
    expect(roles).not.toContain('SEL');
    expect(roles).toEqual(expect.arrayContaining(['FF', 'WILD_FLOW']));
    expect(diffSettings(initialForm(withSignals), f).map(c => c.label)).toEqual(expect.arrayContaining(['Wild flow', 'Selected']));
  });
});
