/**
 * CHG-314 (loop types Phase 6A, owner-approved samples docs/theme/redesign/samples/loop-types-*.html): the one place the
 * structure screens turn the registry's codes into words, and the pure rules they share: which structures are in use, each
 * loop's memberships (the Structure column, built from ONE read of every structure, never a read per row), the Loop structure
 * filter and its counts, a structure's title ("TIC10101 → TIC10102") and who may decide on it.
 */
import type { ControlStructure, MemberRole, NormalMode, OutputDrives, StructureKind, StructureReadiness } from '../../../../api/cpm/structures';

export const KINDS: StructureKind[] = ['CASCADE', 'RATIO', 'SPLIT_RANGE', 'OVERRIDE', 'FEEDFORWARD'];

export const KIND_WORD: Record<StructureKind, string> = {
  CASCADE: 'Cascade', RATIO: 'Ratio', SPLIT_RANGE: 'Split range', OVERRIDE: 'Override', FEEDFORWARD: 'Feedforward',
};
export const kindWord = (k: string): string => KIND_WORD[k as StructureKind] ?? k;

/** The two roles of a two-loop structure: the first is "this loop" by default, the second its partner. */
export const PAIR: Record<StructureKind, [MemberRole, MemberRole]> = {
  CASCADE: ['MASTER', 'SLAVE'],
  RATIO: ['RATIO_SLAVE', 'WILD_FLOW'],
  SPLIT_RANGE: ['MASTER', 'VALVE_A'],
  OVERRIDE: ['CANDIDATE', 'CANDIDATE'],
  FEEDFORWARD: ['SLAVE', 'FF_INPUT'],
};

const ROLE_FORM: Record<MemberRole, string> = {
  MASTER: 'Master (outer loop)', SLAVE: 'Slave (inner loop)', RATIO_SLAVE: 'Ratio loop', WILD_FLOW: 'Wild flow',
  VALVE_A: 'Valve A', VALVE_B: 'Valve B', CANDIDATE: 'Competing loop', FF_INPUT: 'Feedforward input',
};

/** A role as the form names it ("Master (outer loop)"); a feedforward's slave is the loop it corrects. */
export function roleWord(kind: string, role: string): string {
  if (kind === 'FEEDFORWARD' && role === 'SLAVE') return 'Corrected loop';
  // CHG-381 (Phase 5): a split range's MASTER is its controller (one output, two valves), not a cascade's outer loop
  if (kind === 'SPLIT_RANGE' && role === 'MASTER') return 'Controller';
  return ROLE_FORM[role as MemberRole] ?? role;
}

/** A role short, as the list and the structure page name it ("Master", "Slave"). */
export function roleShort(kind: string, role: string): string {
  return roleWord(kind, role).replace(/ \(.*\)$/, '');
}

/** The role inside a sentence: "master", "valve A" (only the first word lower-cased). */
export const roleInLine = (kind: string, role: string): string => roleShort(kind, role).replace(/^\p{Lu}(?=\p{Ll})/u, c => c.toLowerCase());

export const NORMAL_MODES: Array<[NormalMode | '', string]> = [['', 'Not set'], ['AUT', 'Automatic'], ['CAS', 'Cascade'], ['RCAS', 'Remote cascade'], ['MAN', 'Manual']];
export const normalModeWord = (m: string | null | undefined): string => NORMAL_MODES.find(([k]) => k === (m ?? ''))?.[1] ?? (m ?? 'Not set');

/** What a member's output sets: a cascade master's sets the slave's set point. */
export function outputWord(drives: OutputDrives | string | null | undefined, slave?: string | null): string {
  if (drives === 'SLAVE_SP') return slave ? `Set point of ${slave}` : 'Set point of the slave';
  if (drives === 'VFD') return 'Variable-speed drive';
  if (drives === 'VALVE') return 'Control valve';
  return '—';
}

export type StatusKey = 'WAIT' | 'OK' | 'END' | 'REJ';

/** Waiting, Confirmed, Ended (it was in use) or Rejected (ended without ever being confirmed). */
export function statusOf(s: Pick<ControlStructure, 'status' | 'confirmedAt'>): StatusKey {
  if (s.status === 'PROPOSED') return 'WAIT';
  if (s.status === 'CONFIRMED') return 'OK';
  return s.confirmedAt ? 'END' : 'REJ';
}
export const STATUS_WORD: Record<StatusKey, string> = { WAIT: 'Waiting for confirmation', OK: 'Confirmed', END: 'Ended', REJ: 'Rejected' };

/** In use or waiting: a proposal, or a confirmed structure whose period has not ended. */
export function isOpen(s: Pick<ControlStructure, 'status' | 'validTo'>, now: number = Date.now()): boolean {
  if (s.status === 'PROPOSED') return true;
  return s.status === 'CONFIRMED' && (!s.validTo || new Date(s.validTo).getTime() > now);
}

const byRole = (s: ControlStructure, role: MemberRole) => s.members.filter(m => m.role === role).map(m => m.loopId);

const inputsTo = (inputs: string[], target: string | undefined) =>
  inputs.length ? `${inputs.join(', ')} → ${target ?? '?'}` : target ?? '?';

/** The structure's title: "TIC10101 → TIC10102" for a cascade (master → slave), the inputs → the corrected loop for the others. */
export function structureTitle(s: Pick<ControlStructure, 'kind' | 'members'>): string {
  const st = s as ControlStructure;
  switch (s.kind) {
    case 'CASCADE': return `${byRole(st, 'MASTER')[0] ?? '?'} → ${byRole(st, 'SLAVE')[0] ?? '?'}`;
    // CHG-381 (Phase 5): the wild flow / feedforward input may be a signal of the loop, not a loop of its own
    case 'RATIO': return inputsTo(byRole(st, 'WILD_FLOW'), byRole(st, 'RATIO_SLAVE')[0]);
    case 'FEEDFORWARD': return inputsTo(byRole(st, 'FF_INPUT'), byRole(st, 'SLAVE')[0]);
    case 'SPLIT_RANGE': {
      const head = byRole(st, 'MASTER')[0];
      const valves = [...byRole(st, 'VALVE_A'), ...byRole(st, 'VALVE_B')].join(' / ');
      return head && valves ? `${head} · ${valves}` : head ?? valves;
    }
    default: return s.members.map(m => m.loopId).join(' / ');
  }
}

export interface Membership {
  structureId: string;
  kind: StructureKind;
  role: MemberRole;
  waiting: boolean;
  partners: string[];
}

/** Each loop's open memberships, keyed by the upper-case loop id (one pass over every structure). */
export function membershipsByLoop(structures: ControlStructure[], now: number = Date.now()): Map<string, Membership[]> {
  const out = new Map<string, Membership[]>();
  for (const s of structures) {
    if (!isOpen(s, now)) continue;
    for (const m of s.members) {
      const key = m.loopId.toUpperCase();
      const list = out.get(key) ?? [];
      list.push({
        structureId: s.structureId, kind: s.kind, role: m.role, waiting: s.status === 'PROPOSED',
        partners: s.members.filter(o => o.loopId.toUpperCase() !== key).map(o => o.loopId),
      });
      out.set(key, list);
    }
  }
  return out;
}

export type StructureFilter = '' | 'SINGLE' | StructureKind | 'WAIT';
const FILTERS: StructureFilter[] = ['', 'SINGLE', ...KINDS, 'WAIT'];

export function parseStructureFilter(v: string | null): StructureFilter {
  const u = (v ?? '').toUpperCase();
  return (FILTERS as string[]).includes(u) ? (u as StructureFilter) : '';
}

export function matchesStructure(ms: Membership[] | undefined, f: StructureFilter): boolean {
  if (f === '') return true;
  if (f === 'SINGLE') return !ms || ms.length === 0;
  if (f === 'WAIT') return !!ms?.some(m => m.waiting);
  return !!ms?.some(m => m.kind === f);
}

/** The Loop structure dropdown with its counts (loops, within what the first dropdown and the plant scope show). */
export function structureOptions(loopIds: string[], byLoop: Map<string, Membership[]>): Array<{ value: StructureFilter; label: string }> {
  const count = (f: StructureFilter) => loopIds.filter(id => matchesStructure(byLoop.get(id.toUpperCase()), f)).length;
  return FILTERS.map(f => ({
    value: f,
    label: f === '' ? 'All loop structures'
      : `${f === 'SINGLE' ? 'Single loop' : f === 'WAIT' ? 'Waiting for confirmation' : KIND_WORD[f]} (${count(f)})`,
  }));
}

export interface Viewer { username?: string | null; role?: string | null }
const ELEVATED = ['admin', 'superadmin'];
export const isElevated = (v: Viewer | null | undefined): boolean => !!v?.role && ELEVATED.includes(v.role.toLowerCase());

/** Whether the viewer proposed or last changed it (a different person decides, unless an Admin / SuperAdmin). */
export function isMine(s: Pick<ControlStructure, 'createdBy' | 'updatedBy'>, v: Viewer | null | undefined): boolean {
  const me = v?.username?.toLowerCase();
  return !!me && [s.createdBy, s.updatedBy].some(a => a?.toLowerCase() === me);
}

/**
 * CHG-382: "Not ready: 2 missing" when a structure cannot be confirmed yet, null when it can or it is not known. The missing
 * sentences themselves are shown once, in the readiness list beside the button (and in the list's tooltip).
 */
export function notReadyText(r: Pick<StructureReadiness, 'ready' | 'items'> | null | undefined): string | null {
  if (!r || r.ready) return null;
  const n = r.items.filter(i => i.state === 'MISSING' && !i.optional).length;
  return `Not ready: ${n || 'something'} missing`;
}

/**
 * Why Confirm is unavailable, or null when the viewer may confirm (server rules: ControlStructureRules.EnsureCanDecide and,
 * CHG-382 (Phase 5), EnsureReady: a structure whose signals or settings are missing is refused; a cascade is always ready).
 */
export function confirmBlock(s: ControlStructure, v: Viewer | null | undefined, canManage: boolean,
  readiness?: Pick<StructureReadiness, 'ready' | 'items'> | null): string | null {
  if (!canManage) return 'Needs the cpm.manage permission';
  if (isMine(s, v) && !isElevated(v)) return 'Another person must confirm it';
  return s.kind === 'CASCADE' ? null : notReadyText(readiness);
}

export function rejectBlock(s: ControlStructure, v: Viewer | null | undefined, canManage: boolean): string | null {
  if (!canManage) return 'Needs the cpm.manage permission';
  if (isMine(s, v) && !isElevated(v)) return 'Another person must reject it';
  return null;
}
