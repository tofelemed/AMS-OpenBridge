/**
 * CHG-335 / CHG-336 (loop types Phase 6B round 1): what the evidence pages (Investigation, Evidence Workbench, Window Inspector,
 * Evidence Replay) say about a loop in a cascade, from the engine's own fields. Pure, so each phrase is tested. The words
 * themselves come from looptypes/cascadeWords (one source); this file only decides which apply.
 * - roleCheckOf: a check (gate) the engine set NOT_APPLICABLE because of the loop's role or a role mask. The engine writes the
 *   reason as a family disqualifier (`effort:` / `oscillation:` / `stiction:` / `geometry:` + the code); G2 (slave) and G14
 *   (master) carry none, so their role decides (Flink structure/RoleVerdict.finish).
 * - pairCauseOf: the pair's cause naming the loop it sits on, where the problem is counted, this loop's own finding kept.
 * - instrumentCausesOf: which device to name when the cause is an instrument (pair cause or a health effect flag).
 * - shareList: the cascade state shares of a window, largest first, in words.
 */
import type { CpmCascade, CpmCascadeCompact } from '../../../api/cpm/looptypes';
import {
  CASCADE_STATE_WORD, HEALTH_EFFECT_WORD, NOT_APPLICABLE_FOR_ROLE, ROLE_MASK_WORD, cascadeStateTone, cascadeStateWord, causeWords,
  NOT_CLOSED_CAUSE_HELP, exclusionWord, notApplicableHelp, pct, type LtTone,
} from '../looptypes/cascadeWords';
import { diagnosisLabel } from '../vocabulary';

// ── checks that do not apply to the role ─────────────────────────────────────

export type RoleCode = 'NOT_APPLICABLE_FOR_ROLE' | 'ROLE_MASK_CASCADE_NOT_CLOSED' | 'ROLE_MASK_SP_NOT_QUIET';
export interface RoleCheck { code: RoleCode; word: string; help: string }

const ROLE_CODES: readonly RoleCode[] = ['NOT_APPLICABLE_FOR_ROLE', 'ROLE_MASK_CASCADE_NOT_CLOSED', 'ROLE_MASK_SP_NOT_QUIET'];
const isRoleCode = (v: string | null | undefined): v is RoleCode => !!v && (ROLE_CODES as readonly string[]).includes(v);

/** The families whose disqualifier carries a gate's role reason (RoleVerdict.restrict). */
const GATE_FAMILIES: Record<string, string[]> = {
  G4: ['effort'], G5: ['oscillation'], G6: ['oscillation'],
  G7: ['stiction', 'geometry'], G8: ['stiction', 'geometry'], G9: ['stiction', 'geometry'], G14: ['stiction', 'geometry'],
};

const MASK_HELP: Record<string, string> = {
  ROLE_MASK_CASCADE_NOT_CLOSED: 'This check counts for the loop’s role only while the cascade is closed, and it was not closed for most of this window.',
  ROLE_MASK_SP_NOT_QUIET: 'This check counts for a cascade slave only while its set point is steady, and it moved for much of this window.',
};

function wordsOf(code: RoleCode, role: string | null | undefined): RoleCheck {
  return code === 'NOT_APPLICABLE_FOR_ROLE'
    ? { code, word: NOT_APPLICABLE_FOR_ROLE, help: notApplicableHelp(role) }
    : { code, word: ROLE_MASK_WORD[code], help: MASK_HELP[code] };
}

/**
 * The role reason of a check the engine did not apply, or null (any other status, or a NOT_APPLICABLE with another cause).
 * `role` is the loop's role in its confirmed cascade (MASTER / SLAVE); without it only a stored reason can say so.
 */
export function roleCheckOf(gate: string, status: string | null | undefined, ctx: {
  reason?: string | null; disqualifiers?: readonly string[] | null; role?: string | null;
}): RoleCheck | null {
  if ((status ?? '').toUpperCase() !== 'NOT_APPLICABLE') return null;
  const role = ctx.role ? ctx.role.toUpperCase() : null;
  if (isRoleCode(ctx.reason)) return wordsOf(ctx.reason, role);
  for (const family of GATE_FAMILIES[gate] ?? []) {
    const hit = (ctx.disqualifiers ?? []).map(d => d.split(':')).find(([f, code]) => f === family && isRoleCode(code));
    if (hit) return wordsOf(hit[1] as RoleCode, role);
  }
  if (gate === 'G2' && role === 'SLAVE') return wordsOf('NOT_APPLICABLE_FOR_ROLE', role);
  if (gate === 'G14' && role === 'MASTER') return wordsOf('NOT_APPLICABLE_FOR_ROLE', role);
  // a master's control error counts only on its closed periods: NOT_APPLICABLE when they were too few
  if (gate === 'G3' && role === 'MASTER') return wordsOf('ROLE_MASK_CASCADE_NOT_CLOSED', role);
  return null;
}

// ── the pair's cause ─────────────────────────────────────────────────────────

export interface PairCauseView {
  /** The cause in words, without the loop (the page links the loop); null when there is no pair cause to name. */
  cause: string | null;
  /** The loop the cause sits on; null when the cause names none. */
  causeLoop: string | null;
  causeIsSelf: boolean;
  /** The engine's reason, for the tooltip. */
  reason: string | null;
  /** The partner the problem is counted on; null when it is counted on this loop or nowhere. */
  countedOn: string | null;
  /** This loop's own finding, kept while the problem is counted on the partner. */
  ownFinding: string | null;
  /** Why this loop was not judged (waiting for the slave, bypassed, not controlling); null otherwise. */
  exclusion: string | null;
}

const same = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && a.toUpperCase() === b.toUpperCase();
/** Causes the result card does not name: no pair problem, or none recorded. */
const SILENT_CAUSES = new Set(['NO_PAIR_PROBLEM']);
/** Causes that sit on no single loop (the words say the pair). */
const PAIR_WIDE = new Set(['CASCADE_NOT_CLOSED', 'TOO_CLOSE_IN_SPEED', 'NOT_DECIDED']);

export function pairCauseOf(c: CpmCascade | CpmCascadeCompact | null | undefined, loopId: string): PairCauseView | null {
  if (!c) return null;
  const code = c.cause ?? null;
  const cause = code && !SILENT_CAUSES.has(code) ? causeWords(code) : null;
  const causeLoop = cause && code && !PAIR_WIDE.has(code) ? c.cause_loop_id ?? null : null;
  const countedOn = c.counted_on_loop_id && !same(c.counted_on_loop_id, loopId) ? c.counted_on_loop_id : null;
  const full = c as CpmCascade;
  const ownFinding = countedOn && full.own_diagnosis ? diagnosisLabel(full.own_diagnosis) : null;
  const ex = c.own_exclusion ? c.own_exclusion.replace(/^EXCLUDED_/, '') : null;
  // "counted on the partner" is said by its own line, with the partner's name
  const exclusion = ex && ex !== 'COUNTED_ON_PARTNER' ? exclusionWord(ex) : null;
  if (!cause && !countedOn && !exclusion) return null;
  return {
    cause, causeLoop, causeIsSelf: same(causeLoop, loopId),
    // CHG-376: "closed too little" names the 90 % rule, so it cannot be read against the closed share the header shows
    reason: code === 'CASCADE_NOT_CLOSED' ? NOT_CLOSED_CAUSE_HELP : cause ? full.cause_reason ?? null : null,
    countedOn, ownFinding, exclusion,
  };
}

// ── the instrument behind a cause ────────────────────────────────────────────

export type DeviceSignal = 'PV' | 'VP';
export interface InstrumentCause { loopId: string; signals: DeviceSignal[]; why: string }

/**
 * The devices to name when the cause is an instrument: the pair cause INSTRUMENT (the bad PV, or the slave's positioner when the
 * engine's reason says so), a measurement failure that left the window without a result, a failed positioner, a transmitter in
 * function check, or the partner's device limiting the result. Health notes (maintenance, no comm, not checked) are no cause.
 */
export function instrumentCausesOf(m: {
  diagnosis?: string | null; observabilityFlags?: readonly string[] | null; cascade?: CpmCascade | null;
}, loopId: string): InstrumentCause[] {
  const out: InstrumentCause[] = [];
  const add = (loop: string | null | undefined, signals: DeviceSignal[], why: string) => {
    if (!loop) return;
    const at = out.find(o => same(o.loopId, loop));
    if (at) { for (const s of signals) if (!at.signals.includes(s)) at.signals.push(s); return; }
    out.push({ loopId: loop, signals: [...signals], why });
  };
  const flags = new Set(m.observabilityFlags ?? []);
  const c = m.cascade;
  if (c?.cause === 'INSTRUMENT') {
    const valve = /positioner|valve|\bVP\b/i.test(c.cause_reason ?? '');
    // the cause line already says "Instrument fault": the device line only names the device
    add(c.cause_loop_id ?? loopId, valve ? ['VP'] : ['PV'], 'Device');
  }
  if ((m.diagnosis ?? '').toUpperCase() === 'EXCLUDED_INSTRUMENT_HEALTH') add(loopId, ['PV'], HEALTH_EFFECT_WORD.WINDOW_EXCLUDED);
  if (flags.has('HEALTH_POSITIONER_FAILED')) add(loopId, ['VP'], HEALTH_EFFECT_WORD.POSITIONER_FAILED);
  if (flags.has('HEALTH_FUNCTION_CHECK')) add(loopId, ['PV'], HEALTH_EFFECT_WORD.FUNCTION_CHECK);
  if (flags.has('HEALTH_LIMITED_BY_PARTNER') && c?.partner_loop_id) add(c.partner_loop_id, ['PV', 'VP'], HEALTH_EFFECT_WORD.LIMITED_BY_PARTNER);
  return out;
}

// ── state shares ─────────────────────────────────────────────────────────────

export interface ShareItem { state: string; word: string; share: number; tone: LtTone }

/** The window's state shares, largest first; shares under half a percent are left out (they would round to 0 %). */
export function shareList(shares: Partial<Record<string, number>> | null | undefined): ShareItem[] {
  return Object.entries(shares ?? {})
    .flatMap(([state, v]) => (typeof v === 'number' && Number.isFinite(v) && v >= 0.005 && state in CASCADE_STATE_WORD
      ? [{ state, word: cascadeStateWord(state), share: v, tone: cascadeStateTone(state) }] : []))
    .sort((a, b) => b.share - a.share);
}

/** "Cascade closed 82 % · Slave in manual 12 %" (the screen-reader text and tooltip of the bar). */
export const sharesText = (items: ShareItem[]): string => items.map(i => `${i.word} ${pct(i.share)}`).join(' · ');
