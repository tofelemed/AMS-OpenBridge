/**
 * SME review #23 (CHG-059): optional inputs (valve position VP, peer links for G13) read by their applicability —
 * the same rule as cplm-api's OptionalInputs (registry `engineering.vpApplicability` / `peerApplicability`, else VP
 * from the command path: a drive or a direct action on PV has no valve). It turns the engine's one `NO_VP` /
 * `NO_UPSTREAM_LINKS` flag into the sentence that is true for THIS loop: a configuration gap only where the input is
 * expected; otherwise the plant fact and the diagnosis it limits.
 */
import type { CpmLoop } from '../../api/cpmApi';

export type Applicability = 'EXPECTED' | 'NOT_INSTALLED' | 'NOT_APPLICABLE';

export interface InputContext {
  vp: Applicability;
  /** A VP tag is mapped in the registry. */
  vpMapped: boolean;
  peers: Applicability;
}

const norm = (v: unknown): Applicability | null => {
  const s = typeof v === 'string' ? v.trim().toUpperCase() : '';
  return s === 'EXPECTED' || s === 'NOT_INSTALLED' || s === 'NOT_APPLICABLE' ? s : null;
};

/** Command paths with no valve of their own: a drive, a direct action on PV, and (loop types B3) an output that drives
 * another loop's set point (a cascade master). Same list as cplm-api OptionalInputs.NoValveCommandPaths. */
const NO_VALVE_PATHS = new Set(['OP_TO_VFD', 'OP_TO_PV', 'OP_TO_SLAVE_SP']);

export function vpApplicabilityOf(loop: Pick<CpmLoop, 'engineering' | 'model'> | undefined | null): Applicability {
  const declared = norm(loop?.engineering?.vpApplicability);
  if (declared) return declared;
  const path = (loop?.model?.commandPath ?? '').trim().toUpperCase();
  return NO_VALVE_PATHS.has(path) ? 'NOT_APPLICABLE' : 'EXPECTED';
}

export function peerApplicabilityOf(loop: Pick<CpmLoop, 'engineering'> | undefined | null): Applicability {
  return norm(loop?.engineering?.peerApplicability) ?? 'EXPECTED';
}

export function inputContextOf(loop: (Pick<CpmLoop, 'engineering' | 'model'> & { tags?: Record<string, string> }) | undefined | null): InputContext | undefined {
  if (!loop) return undefined;
  const tags = loop.tags ?? {};
  return {
    vp: vpApplicabilityOf(loop),
    vpMapped: Object.keys(tags).some(k => k.toUpperCase() === 'VP' && !!tags[k]),
    peers: peerApplicabilityOf(loop),
  };
}

/** The limitation a flag means on this loop; null = not an optional-input flag (the caller keeps its own text). */
export function optionalInputLimitation(flag: string, ctx: InputContext | undefined): string | null {
  if (!ctx) return null;
  if (flag === 'NO_VP') {
    // CHG-077: a loop declared without a valve position (not installed / not applicable) is not missing it
    if (ctx.vp !== 'EXPECTED') return NO_VP_ON_LOOP;
    if (ctx.vpMapped) return 'Valve position mapped but no samples in this window: a valve cause cannot be confirmed until it returns';
    return 'Valve position expected but not mapped: map its tag so a valve (stiction) cause can be confirmed';
  }
  if ((flag === 'NO_UPSTREAM_LINKS' || flag === 'NO_PEER_LINKS') && ctx.peers !== 'EXPECTED')
    return 'No interacting loops: peer interaction (G13) does not apply';
  return null;
}

/** CHG-077: the one sentence for a loop declared without a valve position — a fact, not a gap. */
export const NO_VP_ON_LOOP = 'This loop has no valve position: valve-position confirmation (G14) does not apply';

/** CHG-077: the loop is declared without a valve position (unknown context = has one, the previous behaviour). */
export const vpAbsent = (ctx: InputContext | undefined): boolean => !!ctx && ctx.vp !== 'EXPECTED';

/**
 * CHG-077: the window's flags minus the ones for inputs this loop does not have (NO_VP on a loop without a valve
 * position, a peer flag on a loop without interacting loops) — for raw flag pills, so they never read as a gap.
 */
export function flagsForLoop(flags: readonly string[] | null | undefined, ctx: InputContext | undefined): string[] {
  return (flags ?? []).filter(f => !optionalInputLimitation(f, ctx)?.includes('does not apply'));
}

/** CHG-201: NOT_INSTALLED reads "Not fitted", the Loop Registry list's and the loop page's word for a valve with no position signal. */
export const APPLICABILITY_OPTIONS: Array<{ value: '' | Applicability; label: string }> = [
  { value: '', label: 'Derive (from the command path)' },
  { value: 'EXPECTED', label: 'Expected' },
  { value: 'NOT_INSTALLED', label: 'Not fitted' },
  { value: 'NOT_APPLICABLE', label: 'Not applicable' },
];

type LoopLike = Pick<CpmLoop, 'engineering' | 'model'> & { tags?: Record<string, string> };

/** Registry table cell: one word per state, so "not mapped" is the gap and the facts read as facts. */
export function vpCellLabel(loop: LoopLike): string {
  const c = inputContextOf(loop)!;
  if (c.vpMapped) return 'Mapped';
  return c.vp === 'EXPECTED' ? 'Not mapped' : 'No VP';
}

/** Registry detail row for an unmapped VP: what it means on this loop. */
export function vpDetail(loop: LoopLike): string {
  const c = inputContextOf(loop)!;
  if (c.vp !== 'EXPECTED') return 'None on this loop — G14 does not apply';
  return 'Expected but not mapped — G14 cannot confirm a final-element fault';
}

/** Registry detail row when a loop has no peer links. */
export const peerDetail = (loop: Pick<CpmLoop, 'engineering'>): string =>
  peerApplicabilityOf(loop) === 'EXPECTED' ? 'None — expected; G13 not evaluated' : 'None — no interacting loops (G13 does not apply)';

/** Readiness check pill for an optional input that is fine because it does not apply here (no action needed). */
export function factStateLabel(state: string | undefined): string | null {
  return state === 'NOT_APPLICABLE' ? 'Not applicable' : state === 'NOT_INSTALLED' ? 'Not fitted' : null;
}

/**
 * Wizard review line for the declared applicability; blank selects read "derived". CHG-168 (owner answer 3b): the valve
 * position by its choice's name (expected / not installed / not applicable), so a change between the last two is listed.
 */
export function applicabilitySummary(vp: string, peers: string): string {
  const word = (v: string) => APPLICABILITY_OPTIONS.find(o => o.value === v && v)?.label.toLowerCase() ?? 'derived';
  return `Valve position ${word(vp)} · peers ${word(peers)}`;
}
