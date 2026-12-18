/**
 * CHG-334 (loop types Phase 6B round 1, plan 5.2 "Trend: add partner loop signals with one click"): the cascade partner's
 * PV, SP and OP as extra pens on the Trend page. They are kept in the address like the loop's own pens: `partner=<loop>`
 * adds them, `partnerRoles=PV,OP` narrows them (absent = all three; the legend's × on a partner pen writes it). A partner
 * pen keeps its signal's colour (--signal-*, through the same penSpecsOf as the loop's own pens), is drawn DOTTED and is
 * named "<loop> PV", so it never reads as the loop's own. A tag the loop already draws is not drawn twice.
 */
import type { CpmLoop } from '../../../api/cpmApi';
import { loopPens, penSpecsOf, type PenRole } from '../../Designer/trend/loopPens';
import type { PenSpec } from '../../Designer/trend/trendSupport';

export const PARTNER_ROLES: readonly PenRole[] = ['PV', 'SP', 'OP'];

/** `partnerRoles=` as the legend writes it; none given, or none valid, means all three. */
export function partnerRolesOf(param: string | null): PenRole[] {
  const asked = (param ?? '').split(',').map(r => r.trim().toUpperCase());
  const roles = PARTNER_ROLES.filter(r => asked.includes(r));
  return roles.length > 0 ? roles : [...PARTNER_ROLES];
}

export interface PartnerPen { spec: PenSpec; role: PenRole }

/** The partner's pens: its colour by signal, dotted, named with the partner loop; tags the page already draws are skipped. */
export function partnerPens(partner: Pick<CpmLoop, 'loopId' | 'tags'>, roles: readonly PenRole[], ownPaths: ReadonlySet<string>): PartnerPen[] {
  const pens = loopPens(partner, roles).filter(p => !ownPaths.has(p.tag));
  const specs = penSpecsOf(pens);
  return pens.map((p, i) => ({ role: p.role, spec: { ...specs[i], label: `${partner.loopId} ${p.role}`, lineStyle: 'dotted' as const } }));
}

/** The address after the partner pen with `path` is removed: the roles left, or no partner at all when none is left. */
export function withoutPartnerPen(params: URLSearchParams, pens: PartnerPen[], path: string): URLSearchParams {
  const q = new URLSearchParams(params);
  const left = pens.filter(p => p.spec.path !== path).map(p => p.role);
  if (left.length === 0) { q.delete('partner'); q.delete('partnerRoles'); } else q.set('partnerRoles', left.join(','));
  return q;
}
