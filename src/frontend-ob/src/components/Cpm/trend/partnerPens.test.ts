/** CHG-334 (loop types Phase 6B round 1): the partner's pens on the Trend page and how the legend's × edits the address. */
import { describe, expect, it } from 'vitest';
import { partnerPens, partnerRolesOf, withoutPartnerPen } from './partnerPens';

const SLAVE = { loopId: 'FIC2', tags: { PV: 'r.fic2.pv', SP: 'r.tic1.op', OP: 'r.fic2.op', VP: 'r.fic2.vp' } };

describe('partnerPens', () => {
  it('draws PV, SP and OP (never VP) dotted, in the signal colours, named with the partner', () => {
    const pens = partnerPens(SLAVE, partnerRolesOf(null), new Set());
    expect(pens.map(p => p.spec.label)).toEqual(['FIC2 PV', 'FIC2 SP', 'FIC2 OP']);
    expect(pens.every(p => p.spec.lineStyle === 'dotted' && p.spec.needsModelBinding)).toBe(true);
    expect(pens[2].spec.color).toBe('var(--signal-op)');
  });

  it('skips a tag the page already draws (the master output that is the slave set point)', () => {
    expect(partnerPens(SLAVE, ['PV', 'SP', 'OP'], new Set(['r.tic1.op'])).map(p => p.role)).toEqual(['PV', 'OP']);
  });

  it('reads the roles the address keeps, all three when none is valid', () => {
    expect(partnerRolesOf('op,pv')).toEqual(['PV', 'OP']);
    expect(partnerRolesOf('VP')).toEqual(['PV', 'SP', 'OP']);
  });

  it('removes one pen from the address, and the partner with its last pen', () => {
    const pens = partnerPens(SLAVE, ['PV', 'OP'], new Set());
    const q = withoutPartnerPen(new URLSearchParams('loop=TIC1&partner=FIC2&partnerRoles=PV,OP'), pens, 'r.fic2.pv');
    expect(q.get('partnerRoles')).toBe('OP');
    const last = withoutPartnerPen(q, pens.slice(1), 'r.fic2.op');
    expect(last.get('partner')).toBeNull();
    expect(last.get('partnerRoles')).toBeNull();
    expect(last.get('loop')).toBe('TIC1');
  });
});
