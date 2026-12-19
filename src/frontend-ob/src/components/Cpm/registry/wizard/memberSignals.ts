/**
 * CHG-383 (loop types Phase 6B round 2b, cplm-api CHG-357 MemberSignals): the extra signals a ratio, split range, override or
 * feedforward needs, declared on the loop that carries them (cpm.loop_tag_map roles WILD_FLOW, RATIO_SP, VP_B, SEL, FF, FF_ON),
 * as the loop form's Signals tab holds them. Which ones a loop carries follows from its role (contract member_signals
 * carried_by): a ratio loop the wild flow and the ratio set point, a split-range controller valve B's position, a competing
 * loop its selected flag, a feedforward's corrected loop the feedforward part and its on / off. They are optional tags: never
 * required, and an edit always sends the stored ones back (the server replaces the whole mapping).
 */
import { useMemo } from 'react';
import { MEMBER_SIGNAL_ROLES, type MemberSignalCatalogue, type MemberSignalRole, type StructureKind } from '../../../../api/cpm/structures';
import { useMemberSignals, useStructures } from '../../../../hooks/useLoopTypes';
import { rolesOf, type StructureDraft } from '../structures/structureDraft';
import { membershipsByLoop } from '../structures/structureWords';
import { checkSignalPath, type FieldCheck } from './wizardForm';

export { memberSignalsOfTags } from './wizardForm';

export interface MemberSignalSpec { registryRole: MemberSignalRole; kind: StructureKind; carriedBy: string; required?: string | null; unit?: string | null }

/** The contract's rows, used when GET structures/member-signals is not answered (an older cplm-api, a time-out). */
export const FALLBACK_SIGNALS: MemberSignalSpec[] = [
  { registryRole: 'WILD_FLOW', kind: 'RATIO', carriedBy: 'RATIO_SLAVE', required: 'unless a WILD_FLOW member loop is registered (its PV is used)' },
  { registryRole: 'RATIO_SP', kind: 'RATIO', carriedBy: 'RATIO_SLAVE', required: 'unless the structure setting ratio is given' },
  { registryRole: 'VP_B', kind: 'SPLIT_RANGE', carriedBy: 'MASTER', required: 'unless a VALVE_B member loop is registered (its PV is the position)' },
  { registryRole: 'SEL', kind: 'OVERRIDE', carriedBy: 'CANDIDATE', required: 'always' },
  { registryRole: 'FF', kind: 'FEEDFORWARD', carriedBy: 'SLAVE', required: 'always' },
  { registryRole: 'FF_ON', kind: 'FEEDFORWARD', carriedBy: 'SLAVE', required: 'optional (absent = on)' },
];

/** The catalogue as one row per (signal, kind). */
export function specsOf(catalogue: MemberSignalCatalogue | null | undefined): MemberSignalSpec[] {
  const rows = (catalogue?.signals ?? []).flatMap(s => (s.kinds ?? []).map(kind => ({
    registryRole: s.registryRole, kind, carriedBy: s.carriedBy, required: s.required, unit: s.unit,
  })));
  return rows.length ? rows : FALLBACK_SIGNALS;
}

/** The plain "needed" line of a signal (the contract's required text without its codes). */
export function neededWord(required: string | null | undefined): string | null {
  const r = (required ?? '').trim().toLowerCase();
  if (!r) return null;
  if (r === 'always') return 'Needed.';
  if (r.startsWith('optional')) return 'Optional.';
  if (r.includes('wild_flow member loop')) return 'Needed unless the wild flow has its own loop in the structure.';
  if (r.includes('setting ratio')) return 'Needed unless the ratio is entered in the structure.';
  if (r.includes('valve_b member loop')) return 'Needed unless valve B has its own loop in the structure.';
  return null;
}

/** The signals a loop carries for its roles (kind + member role), in contract order, each once. */
export function carriedSignals(roles: Array<{ kind: string; role: string }>, specs: MemberSignalSpec[]): MemberSignalSpec[] {
  const out: MemberSignalSpec[] = [];
  for (const r of MEMBER_SIGNAL_ROLES)
    for (const s of specs)
      if (s.registryRole === r && roles.some(m => m.kind === s.kind && m.role === s.carriedBy) && !out.some(o => o.registryRole === r)) out.push(s);
  return out;
}

/** Path checks of the member signals (never required; a stored path unchanged only warns). */
export function memberSignalChecks(values: Partial<Record<MemberSignalRole, string>> | undefined,
  stored?: Partial<Record<MemberSignalRole, string>>): Partial<Record<MemberSignalRole, FieldCheck>> {
  const out: Partial<Record<MemberSignalRole, FieldCheck>> = {};
  for (const r of MEMBER_SIGNAL_ROLES) out[r] = checkSignalPath(values?.[r] ?? '', false, stored?.[r]);
  return out;
}

/**
 * The member signals the Signals tab shows for a loop: those its open structures (in use or waiting) and the Structure tab's
 * draft make it carry, plus any it already has stored (so a stored one can be seen and cleared). Empty for a loop in no
 * ratio, split range, override or feedforward: the part then does not show.
 */
export function useStructureSignals(loopId: string, draft: StructureDraft | null, stored: Partial<Record<MemberSignalRole, string>>) {
  const structures = useStructures().data;
  const roles = useMemo(() => {
    const mine = (membershipsByLoop(structures ?? []).get(loopId.toUpperCase()) ?? []).map(m => ({ kind: m.kind as string, role: m.role as string }));
    if (draft && draft.kind !== 'CASCADE') mine.push({ kind: draft.kind, role: rolesOf(draft)[0] });
    return mine.filter(m => m.kind !== 'CASCADE');
  }, [structures, loopId, draft]);
  const catalogue = useMemberSignals(roles.length > 0 || Object.keys(stored).length > 0);
  return useMemo(() => {
    const specs = specsOf(catalogue.data);
    const shown = carriedSignals(roles, specs);
    for (const r of MEMBER_SIGNAL_ROLES)
      if (stored[r] && !shown.some(s => s.registryRole === r)) shown.push(specs.find(s => s.registryRole === r) ?? FALLBACK_SIGNALS.find(s => s.registryRole === r)!);
    return shown.sort((a, b) => MEMBER_SIGNAL_ROLES.indexOf(a.registryRole) - MEMBER_SIGNAL_ROLES.indexOf(b.registryRole));
  }, [catalogue.data, roles, stored]);
}
