/**
 * CHG-384 (loop types Phase 6B round 2b): the one place the screens turn the Phase 5 codes (ratio, split range, override,
 * feedforward; design loop-types-phase5-design.md) into plain words, beside cascadeWords (which stays cascade-only, as
 * cascadeClosure does). Owner rules: no backend terms on screen, the detail in tooltips, a normal state is neutral (never
 * green), a state that needs a look is amber. "Not selected" on an override is NEVER a fault: it reads as not judged, muted.
 * Unknown codes fall back to the code itself, so a newer engine never blanks a cell.
 * CHG-431 (loop types R02 screens, R02 workstream B): the R02 codes - a valve's position feedback fault ("not a sticking
 * valve"), an unconfirmed branch, a ratio with no declared basis or not judgeable at low / reverse wild flow, the selector's
 * chatter and unknown choice, a clipped feedforward output, an unusable feedforward input, and "not enough data to judge this
 * structure" (context_status).
 */
import type { CpmSplitValve, CpmStructureResult } from '../../../api/cpm/looptypes';
import type { MemberSignalRole } from '../../../api/cpm/structures';
import { pct, type LtTone } from './cascadeWords';

export const PHASE5_KINDS = ['RATIO', 'SPLIT_RANGE', 'OVERRIDE', 'FEEDFORWARD'] as const;
export type Phase5Kind = typeof PHASE5_KINDS[number];
export const isPhase5Kind = (k: string | null | undefined): k is Phase5Kind => !!k && (PHASE5_KINDS as readonly string[]).includes(k);

/** The extra signals as the Loop Registry form names them. */
export const MEMBER_SIGNAL_WORD: Record<MemberSignalRole, string> = {
  WILD_FLOW: 'Wild flow',
  RATIO_SP: 'Ratio set point',
  VP_B: 'Valve B position',
  SEL: 'Selected',
  FF: 'Feedforward part',
  FF_ON: 'Feedforward on / off',
};
/** One sentence per signal, for the tooltip. */
export const MEMBER_SIGNAL_HELP: Record<MemberSignalRole, string> = {
  WILD_FLOW: 'The flow the ratio follows. Not needed when the wild flow has its own loop in the structure.',
  RATIO_SP: 'The live ratio from the control system. Not needed when the ratio is entered in the structure.',
  VP_B: 'Where valve B is. Valve A is this loop’s valve position. Not needed when valve B has its own loop.',
  SEL: '1 while this controller’s output is the one the selector takes, else 0.',
  FF: 'The feedforward part of the output, in % of the output.',
  FF_ON: 'Optional. 1 while the feedforward is switched on; without it the feedforward counts as on.',
};
export const memberSignalWord = (r: string): string => MEMBER_SIGNAL_WORD[r as MemberSignalRole] ?? r;

/** The structure settings (cplm-api StructureSettings keys). */
export const SETTING_WORD: Record<string, string> = {
  ratio: 'Ratio',
  ratioLowWildFlow: 'Very low wild flow',
  aClosedAt: 'Valve A closed at',
  aOpenAt: 'Valve A fully open at',
  bClosedAt: 'Valve B closed at',
  bOpenAt: 'Valve B fully open at',
  splitDeadBand: 'Band at the split',
  selector: 'Selector takes',
};
export const SETTING_HELP: Record<string, string> = {
  ratio: 'Used when no ratio set point signal arrives.',
  ratioLowWildFlow: 'Below this wild flow no ratio error is judged. Empty: 5 % of the wild flow range.',
  aClosedAt: 'Controller output (%) where valve A is closed.',
  aOpenAt: 'Controller output (%) where valve A is fully open.',
  bClosedAt: 'Controller output (%) where valve B is closed.',
  bOpenAt: 'Controller output (%) where valve B is fully open.',
  splitDeadBand: 'An output this close to the split point (pp) is on neither side. Empty: 2.',
  selector: 'Which output the selector takes. Recorded only.',
};
export const SELECTOR_WORD: Record<string, string> = { LOW: 'The lower output', HIGH: 'The higher output' };
export const settingWord = (k: string): string => SETTING_WORD[k] ?? k;

/** A setting's value for reading: points and bands with their unit, the selector in words. */
export function settingValue(key: string, v: unknown): string {
  if (v === null || v === undefined || v === '') return '—';
  if (key === 'selector') return SELECTOR_WORD[String(v).toUpperCase()] ?? String(v);
  const n = typeof v === 'number' ? v : Number(v);
  if (!Number.isFinite(n)) return String(v);
  if (key === 'splitDeadBand') return `${n} pp`;
  if (/^[ab](Closed|Open)At$/.test(key)) return `${n} %`;
  return String(n);
}

/** Whether the engine had the signals it needs (signal_state). */
export const SIGNAL_STATE_WORD: Record<string, string> = {
  OK: 'Signals in',
  PARTIAL: 'Some signals missing',
  MISSING: 'Signals missing: judged as a single loop',
  NOT_CONFIGURED: 'Not set up: judged as a single loop',
};
export const signalStateTone = (s: string | null | undefined): LtTone => (s === 'OK' ? 'plain' : s === 'PARTIAL' ? 'warn' : 'muted');

/** Why a Phase 5 rule did not act, or why an override candidate was not judged. */
export function structureReasonWord(reason: string | null | undefined): string | null {
  if (!reason) return null;
  if (reason.startsWith('SELECTED:')) return `The selector chose ${reason.slice('SELECTED:'.length)}`;
  return ({
    WILD_FLOW_OR_RATIO_MISSING: 'No wild flow or no ratio',
    SPLIT_POINTS_MISSING: 'Split points not entered',
    FEEDFORWARD_SIGNAL_MISSING: 'No feedforward signal',
    SELECTED_SIGNAL_MISSING: 'No selected signal',
    OTHER_CONTROLLER_SELECTED: 'The selector chose the other controller',
    SELECTION_UNKNOWN: 'The selector’s choice is not known',   // CHG-431
  } as Record<string, string>)[reason] ?? reason;
}

export const VALVE_STATE_WORD: Record<string, string> = {
  VP_FOLLOWS: 'Follows its demand',
  VP_NOT_FOLLOWING: 'Does not follow its demand',
  STUCK: 'Stuck',
  NO_VP: 'No position signal',
  NOT_RESOLVABLE: 'Not resolvable',
  // CHG-431 (R02 H2 / H3 / M10)
  FEEDBACK_FAULT: 'Position feedback not usable — not a sticking valve',
  NO_BRANCH_CONFIRMED: 'Position not confirmed for this valve',
  VP_BRANCH_UNCONFIRMED: 'Position not confirmed for this valve',
  UNAVAILABLE: 'Taken out of the split',
  COMMAND_UNKNOWN: 'Command not known',
};
/** CHG-431: a feedback fault needs a look (an instrument issue of its own), never a sticking valve. */
export const valveStateTone = (s: string | null | undefined): LtTone =>
  s === 'STUCK' || s === 'VP_NOT_FOLLOWING' || s === 'FEEDBACK_FAULT' ? 'warn' : s === 'VP_FOLLOWS' ? 'plain' : 'muted';
export const POSITION_SOURCE_WORD: Record<string, string> = {
  OWN_VP: 'The controller’s valve position', VP_B: 'The valve B position signal', MEMBER_LOOP: 'The valve’s own loop', NONE: 'None',
};
export const SOURCE_WORD: Record<string, string> = {
  PARTNER_LOOP: 'The wild flow loop', SIGNAL: 'A signal of this loop', SETTING: 'The structure setting', NONE: 'None',
};
/** CHG-431 (R02 M4): the states a ratio is not judged in. */
const RATIO_NOT_JUDGED: Record<string, string> = {
  NOT_DECLARED: 'Ratio basis not set',
  RATIO_NOT_EVALUABLE_LOW_WILD_FLOW: 'Not judged: wild flow very low',
  RATIO_NOT_EVALUABLE_REVERSE_FLOW: 'Not judged: wild flow reversed',
};
export const RATIO_ERROR_WORD: Record<string, string> = { OK: 'Within the band', HIGH: 'Ratio error high', NOT_RESOLVABLE: 'Not resolvable', ...RATIO_NOT_JUDGED };
export const RATIO_LINK_WORD: Record<string, string> = { OK: 'Linked', CHECK_RATIO_LINK: 'Check the ratio link', NOT_RESOLVABLE: 'Not resolvable', ...RATIO_NOT_JUDGED };
export const RATIO_BASIS_HELP = 'The ratio basis and bias are not set in the structure, so no ratio error is judged. The loop’s own tracking still counts.';

/** CHG-431 (R02 M8): the structure's context state. */
export const CONTEXT_WORD: Record<string, string> = { INSUFFICIENT_STRUCTURE_CONTEXT: 'Not enough data to judge this structure' };
export const CONTEXT_HELP = 'Signals or settings this structure needs did not arrive. The loop’s own figures still count.';

/** The engine's notes (flags) on a Phase 5 result. VALVE_<A|B>_<STATE> and VALVE_SHAPE_ON_VALVE_<A|B> are built here. */
export function structureFlagWord(flag: string): string {
  const shape = /^VALVE_SHAPE_ON_VALVE_([AB])$/.exec(flag);
  if (shape) return `Valve shape judged on valve ${shape[1]}`;
  const valve = /^VALVE_([AB])_(.+)$/.exec(flag);
  if (valve) return `Valve ${valve[1]}: ${(VALVE_STATE_WORD[valve[2]] ?? valve[2]).toLowerCase()}`;
  return ({
    RATIO_ERROR_HIGH: 'Ratio error high',
    RATIO_CHECK_LINK: 'Check the ratio link',
    RATIO_LOW_WILD_FLOW: 'Wild flow very low for much of the time',
    SPLIT_POINT_CYCLING: 'Crosses the split point often',
    SPLIT_VALVE_FINDING: 'Valve finding from the split range',
    OVERRIDE_SWITCHED: 'The selector switched',
    FF_DRIVES_OUTPUT: 'The feedforward drives much of the output',
    // CHG-431 (R02 workstream B)
    RATIO_BASIS_NOT_DECLARED: 'Ratio basis not set',
    RATIO_REVERSE_WILD_FLOW: 'Wild flow reversed for part of the time',
    RATIO_LIMIT_ACTIVE: 'The ratio set point limit was active',
    SPLIT_CAPACITY_LIMITED: 'Capacity limited at the split',
    OVERRIDE_ACTUATOR_FEEDBACK_FAULT: 'Shared valve: position feedback not usable',
    OVERRIDE_UNSELECTED_PV_INVALID: 'An unselected controller’s measurement is not usable',
    OVERRIDE_SELECTOR_CHATTER: 'The selector switches too often',
    FF_OUTPUT_CLIPPED: 'Output at a limit for part of the time',
    FF_INPUT_INVALID_WHILE_ACTIVE: 'Feedforward measurement not usable while it acts',
    POSITION_FEEDBACK_FAULT: 'Position feedback not usable — not a sticking valve',
  } as Record<string, string>)[flag] ?? flag;
}

/** Checks that do not count for the role (gate disqualifiers of the Phase 5 rules). */
export const PHASE5_MASK_WORD: Record<string, string> = {
  ROLE_MASK_NOT_SELECTED: 'Not checked: not selected long enough',
  ROLE_MASK_FF_MOVING: 'Not checked: the feedforward moved',
  SPLIT_RANGE_BOTH_SIDES: 'Not checked: both valves worked in the window',
  FEEDFORWARD_PART: 'Judged without the feedforward part',
};
/** Why a check does not apply, per Phase 5 role (the tooltip of "Not applicable for this role"). */
export function phase5NotApplicableHelp(kind: string | null | undefined, role: string | null | undefined): string | null {
  if (kind === 'RATIO' && role === 'RATIO_SLAVE') return 'A ratio loop takes its set point from the ratio: set point checks are off.';
  if (kind === 'SPLIT_RANGE') return 'One output drives two valves: each valve is checked on its own side.';
  if (kind === 'OVERRIDE') return 'A competing controller is judged only while the selector takes its output.';
  if (kind === 'FEEDFORWARD') return 'The feedforward moves the output on purpose: its part is removed first.';
  return null;
}

/** The exclusion EXCLUDED_NOT_SELECTED: judged while selected, never a fault. */
export const NOT_SELECTED_WORD = 'Not selected: judged while selected';
export const NOT_SELECTED_HELP = 'The selector took the other controller’s output for most of the window. This is not a fault: the controller is judged while it is selected.';

/** System Response: the Phase 5 censor reasons and the event inputs in plain words; null for any other code. */
export function responseTypeWord(code: string | null | undefined): string | null {
  const c = (code ?? '').trim().toUpperCase();
  return ({
    SPLIT_POINT_CROSSED: 'Crossed the split point',
    AT_SPLIT_POINT: 'At the split point',
    NOT_SELECTED: 'Not selected',
    FEEDFORWARD_MOVED: 'The feedforward moved',
    CONTROLLER_OUTPUT: 'Controller output, per valve side',
    SPLIT_OVERLAP: 'Both valves open together',   // CHG-431 (R02 M10)
    SPLIT_MORE_THAN_TWO_VALVES: 'More than two valves',
  } as Record<string, string>)[c] ?? null;
}

/** The newest-result chip of a Phase 5 member: one word and a tone, the figures in the tooltip. Null when nothing to say. */
export function structureHeadline(s: CpmStructureResult | null | undefined): { word: string; tone: LtTone; help: string } | null {
  if (!s) return null;
  // CHG-431 (R02 M8): no structure claim without its context
  if (s.context_status && CONTEXT_WORD[s.context_status]) return { word: CONTEXT_WORD[s.context_status], tone: 'muted', help: CONTEXT_HELP };
  if (s.signal_state === 'MISSING' || s.signal_state === 'NOT_CONFIGURED') {
    const why = structureReasonWord(s.reason);
    return { word: SIGNAL_STATE_WORD[s.signal_state], tone: 'muted', help: why ? `${why}.` : 'The extra signals did not arrive.' };
  }
  switch (s.kind) {
    case 'OVERRIDE':
      if (s.actuator_state === 'FEEDBACK_FAULT') return { word: 'Shared valve: feedback not usable', tone: 'warn', help: VALVE_STATE_WORD.FEEDBACK_FAULT };
      if (s.own_exclusion === 'NOT_SELECTED') return { word: 'Not selected', tone: 'muted', help: NOT_SELECTED_HELP };
      return { word: `Selected ${pct(s.selected_share)}`, tone: 'plain', help: 'Share of the window the selector took this controller’s output.' };
    case 'SPLIT_RANGE': {
      const bad = (s.valves ?? []).find(v => valveStateTone(v.state) === 'warn');
      if (bad) return { word: `Valve ${bad.valve}: ${(VALVE_STATE_WORD[bad.state ?? ''] ?? bad.state ?? '').toLowerCase()}`, tone: 'warn', help: splitHelp(s) };
      return { word: s.dominant_side ? `Valve ${s.dominant_side} worked` : 'Both valves worked', tone: 'plain', help: splitHelp(s) };
    }
    case 'RATIO':
      if (s.ratio_error_state && RATIO_NOT_JUDGED[s.ratio_error_state])   // CHG-431: never a ratio claim then
        return { word: RATIO_NOT_JUDGED[s.ratio_error_state], tone: 'muted', help: s.ratio_error_state === 'NOT_DECLARED' ? RATIO_BASIS_HELP
          : s.ratio_error_state.endsWith('REVERSE_FLOW') ? 'The wild flow ran backwards for part of the window.' : `Wild flow very low ${pct(s.low_wild_flow_share)} of the window.` };
      if (s.ratio_error_state === 'HIGH') return { word: 'Ratio error high', tone: 'warn', help: `Outside the band ${pct(s.ratio_error_outside_share)} of the judged time.` };
      if (s.ratio_link_state === 'CHECK_RATIO_LINK') return { word: 'Check the ratio link', tone: 'warn', help: 'The set point does not match ratio × wild flow.' };
      return { word: 'Ratio held', tone: 'plain', help: `Wild flow very low ${pct(s.low_wild_flow_share)} of the window.` };
    case 'FEEDFORWARD':
      if ((s.flags ?? []).includes('FF_INPUT_INVALID_WHILE_ACTIVE'))   // CHG-431 (R02 M11): stays visible
        return { word: 'Feedforward measurement not usable', tone: 'warn', help: 'The feedforward measurement was not usable while the feedforward was on.' };
      return { word: `Feedforward ${pct(s.ff_explained_share)} of the output`, tone: 'plain', help: 'Share of the output movement the feedforward part explains. Effort is judged without it.' };
    default: return null;
  }
}

const splitHelp = (s: CpmStructureResult): string =>
  `Valve A side ${pct(s.side_a_share)}, valve B side ${pct(s.side_b_share)}, at the split ${pct(s.at_split_share)}.`;

/** A valve line for a table: "Valve B · Stuck · travel 0.3 pp · asked 4.1 pp" (CHG-431: the demanded travel when sent). */
export const valveLine = (v: CpmSplitValve): string =>
  [`Valve ${v.valve}`, VALVE_STATE_WORD[v.state ?? ''] ?? v.state ?? '—',
    typeof v.travel_pp === 'number' && Number.isFinite(v.travel_pp) ? `travel ${v.travel_pp.toFixed(1)} pp` : null,
    typeof v.demanded_travel_pp === 'number' && Number.isFinite(v.demanded_travel_pp) ? `asked ${v.demanded_travel_pp.toFixed(1)} pp` : null,
  ].filter(Boolean).join(' · ');

/** The `structure` object of a stored result, or null (no structure, an older engine, a malformed value). */
export function structureResultOf(result: Record<string, unknown> | undefined | null): CpmStructureResult | null {
  const s = result?.structure;
  return s && typeof s === 'object' && !Array.isArray(s) ? (s as CpmStructureResult) : null;
}
