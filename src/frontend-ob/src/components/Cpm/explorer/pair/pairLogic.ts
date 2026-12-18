/**
 * CHG-333 (loop types Phase 6B round 1, plan 5.2 "Loop Explorer"): the pure rules of the Relationships tab's Pair view.
 * - pairMembers: the two loops of a confirmed cascade in the structure's stored order (master first), this loop marked.
 * - whoLeadsLine: "Master leads · 40 s" from the newest result's pair record (who_leads, who_leads_lag_s); null when the
 *   engine wrote nothing (an older engine, or no result yet), so the row is simply not drawn.
 * - waitingLines: one plain sentence per structure that still waits for a second person's confirmation.
 * Words come from looptypes/cascadeWords and registry/structures/structureWords; nothing is re-derived from the modes.
 */
import type { CpmCascade } from '../../../../api/cpm/looptypes';
import type { LoopMembership } from '../../../../hooks/useLoopRelations';
import { WHO_LEADS_WORD, secs, wordOf } from '../../looptypes/cascadeWords';
import { kindWord } from '../../registry/structures/structureWords';

export interface PairMember { loopId: string; role: string; self: boolean }

/** The members of the structure in their stored order; this loop is marked `self`. */
export function pairMembers(m: LoopMembership, loopId: string): PairMember[] {
  const key = loopId.toUpperCase();
  return m.structure.members.map(x => ({ loopId: x.loopId, role: x.role, self: x.loopId.toUpperCase() === key }));
}

export interface WhoLeads { text: string; title: string }

/** Who moves first, in words; the lag only when one loop leads and the engine measured it. */
export function whoLeadsLine(c: Pick<CpmCascade, 'who_leads' | 'who_leads_lag_s'> | null | undefined, when?: string | null): WhoLeads | null {
  if (!c?.who_leads) return null;
  const word = wordOf(WHO_LEADS_WORD, c.who_leads);
  const leads = c.who_leads === 'MASTER' || c.who_leads === 'SLAVE';
  const lag = leads && typeof c.who_leads_lag_s === 'number' && Number.isFinite(c.who_leads_lag_s) && c.who_leads_lag_s > 0
    ? secs(c.who_leads_lag_s) : null;
  const title = [
    leads ? 'The loop whose measurement moves first.' : 'Neither measurement clearly moves first.',
    lag ? `It moves about ${lag} ahead.` : null,
    when ? `From the newest result (${when}).` : null,
  ].filter(Boolean).join(' ');
  return { text: lag ? `${word} · ${lag}` : word, title };
}

/** "Cascade with FIC10102 waits for confirmation. It is not used yet." for every structure still waiting. */
export function waitingLines(memberships: LoopMembership[]): Array<{ key: string; text: string }> {
  return memberships
    .filter(m => m.waiting)
    .map(m => ({
      key: m.structure.structureId,
      text: `${kindWord(m.kind)} with ${m.partners.map(p => p.loopId).join(', ') || 'another loop'} waits for confirmation. It is not used yet.`,
    }));
}
