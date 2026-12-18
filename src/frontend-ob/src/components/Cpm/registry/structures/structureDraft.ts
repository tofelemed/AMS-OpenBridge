/**
 * CHG-319 (loop types Phase 6A): the Add / Change structure form as pure data, shared by the Structures tab's dialog and the
 * loop form's Structure tab. Two loops: the first takes the kind's first role ("this loop" in the loop form may take either),
 * the partner the other. A cascade master's output always sets the slave's set point; a slave's output drives a valve or a
 * variable-speed drive. The request carries exactly the members cplm-api's shape rules expect (ControlStructureRules).
 */
import type { ControlStructure, MemberRole, OutputDrives, StructureKind, StructureRequest } from '../../../../api/cpm/structures';
import { dayToSend, todayInput } from '../looptypes/ltTime';
import { PAIR, roleWord } from './structureWords';

export interface StructureDraft {
  kind: StructureKind;
  /** Which of the kind's two roles the first loop takes (0 or 1). */
  side: 0 | 1;
  loopA: string;
  loopB: string;
  slaveDrives: 'VALVE' | 'VFD';
  day: string;
  note: string;
}

export const emptyDraft = (loopA = ''): StructureDraft =>
  ({ kind: 'CASCADE', side: 0, loopA, loopB: '', slaveDrives: 'VALVE', day: todayInput(), note: '' });

export const rolesOf = (d: Pick<StructureDraft, 'kind' | 'side'>): [MemberRole, MemberRole] => {
  const [a, b] = PAIR[d.kind];
  return d.side === 0 ? [a, b] : [b, a];
};

/** The partner field's label: "Slave loop", "Master loop", "Wild flow", ... */
export function partnerLabel(d: Pick<StructureDraft, 'kind' | 'side'>): string {
  const role = rolesOf(d)[1];
  if (role === 'MASTER') return 'Master loop';
  if (role === 'SLAVE') return d.kind === 'FEEDFORWARD' ? 'Corrected loop' : 'Slave loop';
  return roleWord(d.kind, role);
}

const drivesOf = (kind: StructureKind, role: MemberRole, slave: StructureDraft['slaveDrives']): OutputDrives | null => {
  if (kind === 'CASCADE' && role === 'MASTER') return 'SLAVE_SP';
  if (role === 'SLAVE') return slave;
  return null;
};

/** Why the draft cannot be sent yet, or null. */
export function draftProblem(d: StructureDraft): string | null {
  if (!d.loopA) return 'Choose the first loop';
  if (!d.loopB) return `Choose the ${partnerLabel(d).toLowerCase()}`;
  if (d.loopA.toUpperCase() === d.loopB.toUpperCase()) return 'Choose two different loops';
  if (d.day > todayInput()) return 'The start cannot be in the future';
  return null;
}

export function requestOf(d: StructureDraft): StructureRequest {
  const [ra, rb] = rolesOf(d);
  return {
    kind: d.kind,
    validFrom: dayToSend(d.day),
    note: d.note.trim() || null,
    members: [
      { loopId: d.loopA, role: ra, outputDrives: drivesOf(d.kind, ra, d.slaveDrives) },
      { loopId: d.loopB, role: rb, outputDrives: drivesOf(d.kind, rb, d.slaveDrives) },
    ],
  };
}

/** A stored two-loop structure as a draft (Change); null when it has another shape (three members, ...). */
export function draftOf(s: ControlStructure, firstLoop?: string): StructureDraft | null {
  if (s.members.length !== 2) return null;
  const [a, b] = PAIR[s.kind];
  const first = s.members.find(m => firstLoop ? m.loopId.toUpperCase() === firstLoop.toUpperCase() : m.role === a) ?? s.members[0];
  const other = s.members.find(m => m !== first)!;
  const side: 0 | 1 = first.role === a && (other.role === b) ? 0 : 1;
  const slave = s.members.find(m => m.role === 'SLAVE');
  return {
    kind: s.kind, side, loopA: first.loopId, loopB: other.loopId,
    slaveDrives: slave?.outputDrives === 'VFD' ? 'VFD' : 'VALVE', day: todayInput(), note: '',
  };
}
