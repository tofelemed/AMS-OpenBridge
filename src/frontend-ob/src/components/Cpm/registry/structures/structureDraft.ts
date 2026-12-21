/**
 * CHG-319 (loop types Phase 6A): the Add / Change structure form as pure data, shared by the Structures tab's dialog and the
 * loop form's Structure tab. The first loop takes the kind's first role ("this loop" in the loop form may take another), the
 * other fields the remaining roles. A cascade master's output always sets the slave's set point; a slave's output drives a
 * valve or a variable-speed drive. The request carries exactly the members cplm-api's shape rules expect (ControlStructureRules).
 * CHG-381 (loop types Phase 6B round 2b, cplm-api CHG-357 shapes): ratio = the ratio loop + an optional wild flow loop (the
 * wild flow may be a signal of the ratio loop); split range = the controller + optional valve A / valve B loops (the controller,
 * or both valve loops); override = two or more competing loops; feedforward = the corrected loop + an optional input loop. The
 * structure settings (structureSettings.ts) ride as `parameters`, only the filled keys. A cascade's request is unchanged.
 * CHG-437 (loop types R02, screens UI-2): a split range's list of valves rides beside the settings (`branches`; absent = the
 * valve A / B points), and is sent inside `parameters`. CHG-438: a cascade now has settings too (link bias, link rate limit).
 * CHG-452 (UI cleanup Phase 4): the fields are named by the role only ("Master", "Wild flow (optional)"), and a missing field's
 * reason names that field ("Choose the master").
 */
import type { ControlStructure, MemberRole, OutputDrives, StructureKind, StructureRequest } from '../../../../api/cpm/structures';
import { dayToSend, todayInput } from '../looptypes/ltTime';
import { draftSettingsOf, settingsOf, settingsProblem, type SettingsDraft } from './structureSettings';
import { draftBranchesOf, type BranchDraft } from './structureSettingsR02';

export interface StructureDraft {
  kind: StructureKind;
  /** Which of the kind's roles the first loop takes (an index into ROLES[kind]). */
  side: number;
  loopA: string;
  loopB: string;
  /** CHG-381: the third role's loop (split range: the remaining valve or the controller). */
  loopC?: string;
  /** CHG-381: more competing loops of an override (the third and further). */
  extra?: string[];
  slaveDrives: 'VALVE' | 'VFD';
  day: string;
  note: string;
  /** CHG-381: the structure settings as typed. */
  settings?: SettingsDraft;
  /** CHG-437: a split range's list of valves; absent = given as the valve A / B points. */
  branches?: BranchDraft[];
}

/** CHG-381: every role slot of a kind, in form order (an override's further loops are `extra`). */
export const ROLES: Record<StructureKind, MemberRole[]> = {
  CASCADE: ['MASTER', 'SLAVE'],
  RATIO: ['RATIO_SLAVE', 'WILD_FLOW'],
  SPLIT_RANGE: ['MASTER', 'VALVE_A', 'VALVE_B'],
  OVERRIDE: ['CANDIDATE', 'CANDIDATE'],
  FEEDFORWARD: ['SLAVE', 'FF_INPUT'],
};

/** CHG-381: the roles a structure may leave empty (cplm-api shapes: 0..n). A split range needs its controller or both valves. */
const OPTIONAL: Partial<Record<StructureKind, MemberRole[]>> = {
  RATIO: ['WILD_FLOW'],
  SPLIT_RANGE: ['VALVE_A', 'VALVE_B'],
  FEEDFORWARD: ['FF_INPUT'],
};
export const isOptionalRole = (kind: StructureKind, role: MemberRole): boolean => !!OPTIONAL[kind]?.includes(role);

export const emptyDraft = (loopA = ''): StructureDraft =>
  ({ kind: 'CASCADE', side: 0, loopA, loopB: '', loopC: '', extra: [], slaveDrives: 'VALVE', day: todayInput(), note: '', settings: {} });

/** The roles in field order: the first loop's role first, then the others in the kind's order. */
export const rolesOf = (d: Pick<StructureDraft, 'kind' | 'side'>): MemberRole[] => {
  const all = ROLES[d.kind];
  const side = Math.min(Math.max(0, d.side), all.length - 1);
  return [all[side], ...all.filter((_, i) => i !== side)];
};

const SLOT_WORD: Record<MemberRole, string> = {
  MASTER: 'Master', SLAVE: 'Slave', RATIO_SLAVE: 'Controlled flow', WILD_FLOW: 'Wild flow', VALVE_A: 'Valve A', VALVE_B: 'Valve B',
  CANDIDATE: 'Competing', FF_INPUT: 'Feedforward input',
};

/** CHG-452: a role as the form's field names it: "Master", "Controller" (split range), "Corrected" (feedforward), ... */
export function slotWord(kind: StructureKind, role: MemberRole): string {
  if (kind === 'FEEDFORWARD' && role === 'SLAVE') return 'Corrected';
  if (kind === 'SPLIT_RANGE' && role === 'MASTER') return 'Controller';
  return SLOT_WORD[role] ?? role;
}

/** A role slot's field label: "Slave", "Master", "Wild flow (optional)", ... */
export function partnerLabel(d: Pick<StructureDraft, 'kind' | 'side'>, slot = 1): string {
  const role = rolesOf(d)[slot];
  if (!role) return '';
  const word = slotWord(d.kind, role);
  return isOptionalRole(d.kind, role) ? `${word} (optional)` : word;
}

/** "Choose the master", "Choose the valve A", "Choose both competing loops". */
function chooseText(d: Pick<StructureDraft, 'kind' | 'side'>, slot: number): string {
  const role = rolesOf(d)[slot];
  if (role === 'CANDIDATE') return 'Choose both competing loops';
  return `Choose the ${slotWord(d.kind, role).replace(/^\p{Lu}(?=\p{Ll})/u, c => c.toLowerCase())}`;
}

const drivesOf = (kind: StructureKind, role: MemberRole, slave: StructureDraft['slaveDrives']): OutputDrives | null => {
  if (kind === 'CASCADE' && role === 'MASTER') return 'SLAVE_SP';
  if (role === 'SLAVE') return slave;
  return null;
};

/** The draft's chosen members with their roles, in field order (an empty field is left out). */
export function membersOf(d: StructureDraft): Array<{ loopId: string; role: MemberRole }> {
  const loops = [d.loopA, d.loopB, d.loopC ?? ''];
  const out = rolesOf(d).map((role, i) => ({ loopId: (loops[i] ?? '').trim(), role }));
  if (d.kind === 'OVERRIDE') for (const x of d.extra ?? []) out.push({ loopId: x.trim(), role: 'CANDIDATE' });
  return out.filter(m => m.loopId !== '');
}

/** Why the draft cannot be sent yet, or null. */
export function draftProblem(d: StructureDraft): string | null {
  if (!d.loopA) return chooseText(d, 0);
  const roles = rolesOf(d);
  const loops = [d.loopA, d.loopB, d.loopC ?? ''];
  // a split range may leave out its controller when both valve loops are given (cplm-api SplitRangeProblem)
  for (let i = 1; i < roles.length; i++)
    if (!loops[i] && !isOptionalRole(d.kind, roles[i]) && d.kind !== 'SPLIT_RANGE') return chooseText(d, i);
  if (d.kind === 'SPLIT_RANGE') {
    const has = (r: MemberRole) => roles.some((role, i) => role === r && !!loops[i]);
    if (!has('MASTER') && !(has('VALVE_A') && has('VALVE_B'))) return 'Choose the controller, or both valve loops';
  }
  if (d.kind === 'OVERRIDE' && (d.extra ?? []).some(x => !x.trim())) return 'Choose the added competing loop, or remove it';
  const ids = membersOf(d).map(m => m.loopId.toUpperCase());
  if (new Set(ids).size !== ids.length) return ids.length === 2 ? 'Choose two different loops' : 'Choose a different loop for each role';
  if (d.day > todayInput()) return 'The start cannot be in the future';
  return settingsProblem(d.kind, d.settings ?? {}, d.branches);
}

export function requestOf(d: StructureDraft): StructureRequest {
  const parameters = settingsOf(d.kind, d.settings ?? {}, d.branches);
  return {
    kind: d.kind,
    validFrom: dayToSend(d.day),
    note: d.note.trim() || null,
    ...(parameters ? { parameters } : {}),
    members: membersOf(d).map(m => ({ loopId: m.loopId, role: m.role, outputDrives: drivesOf(d.kind, m.role, d.slaveDrives) })),
  };
}

/** CHG-381: the body the readiness check is asked with: the request without its note, so typing a note does not ask again. */
export const readinessRequestOf = (d: StructureDraft): StructureRequest => ({ ...requestOf(d), note: null });

/** A stored structure as a draft (Change); null when the form cannot show its shape (two wild flow loops, ...). */
export function draftOf(s: ControlStructure, firstLoop?: string): StructureDraft | null {
  const roles = ROLES[s.kind];
  const slave = s.members.find(m => m.role === 'SLAVE');
  const base = {
    kind: s.kind, slaveDrives: (slave?.outputDrives === 'VFD' ? 'VFD' : 'VALVE') as StructureDraft['slaveDrives'],
    day: todayInput(), note: '', settings: draftSettingsOf(s.kind, s.parameters),
    ...(s.kind === 'SPLIT_RANGE' && draftBranchesOf(s.parameters) ? { branches: draftBranchesOf(s.parameters) } : {}),
  };
  const isFirst = (loopId: string) => !!firstLoop && loopId.toUpperCase() === firstLoop.toUpperCase();
  if (s.kind === 'OVERRIDE') {
    if (s.members.length < 2 || s.members.some(m => m.role !== 'CANDIDATE')) return null;
    const first = s.members.find(m => isFirst(m.loopId)) ?? s.members[0];
    const rest = s.members.filter(m => m !== first).map(m => m.loopId);
    return { ...base, side: 0, loopA: first.loopId, loopB: rest[0], loopC: '', extra: rest.slice(1) };
  }
  // the form has one field per role: every member needs its own role of the kind
  if (s.members.length === 0 || s.members.some(m => !roles.includes(m.role)) || new Set(s.members.map(m => m.role)).size !== s.members.length) return null;
  const first = s.members.find(m => (firstLoop ? isFirst(m.loopId) : m.role === roles[0])) ?? s.members.find(m => m.role === roles[0]) ?? s.members[0];
  const side = Math.max(0, roles.indexOf(first.role));
  const order = rolesOf({ kind: s.kind, side });
  const loopFor = (role: MemberRole | undefined) => (role ? s.members.find(m => m.role === role)?.loopId ?? '' : '');
  return { ...base, side, loopA: first.loopId, loopB: loopFor(order[1]), loopC: loopFor(order[2]), extra: [] };
}
