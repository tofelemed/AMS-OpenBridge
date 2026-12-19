/**
 * CHG-320 (loop types Phase 6A, owner-approved sample loop-types-structures.html "Import structures"): the structure list as a
 * CSV, checked before anything is saved. Columns: structure (Cascade, Ratio, Split range, Override, Feedforward, or the code),
 * first_loop (a cascade's master; the kind's first role), second_loop (the slave; the other role), and optional slave_output
 * (valve / vfd), valid_from (YYYY-MM-DD), note. Each row is New, Unchanged (the same loops are already in that structure) or
 * Refused with the reason (an unknown or retired loop, a loop twice, a slave that already has a master).
 * CHG-381 (loop types Phase 6B round 2b): a row is still two loops: the kind's first role and its second (a split range: the
 * controller and valve A; ratio: the ratio loop and the wild flow loop). A third member (valve B, a third competing loop) and the
 * settings are added with Change on the structure's page.
 */
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure, StructureKind } from '../../../../api/cpm/structures';
import { splitCsvLine } from '../../csvImport';
import { todayInput } from '../looptypes/ltTime';
import { requestOf, rolesOf, type StructureDraft } from './structureDraft';
import { KINDS, KIND_WORD, isOpen } from './structureWords';

export const STRUCTURE_CSV_HEADER = 'structure,first_loop,second_loop,slave_output,valid_from,note';

export interface StructureCsvRow {
  line: number;
  outcome: 'NEW' | 'UNCHANGED' | 'REFUSED';
  text: string;
  reason?: string;
  draft?: StructureDraft;
}

const kindOf = (v: string): StructureKind | null => {
  const t = v.trim().toUpperCase().replace(/[\s-]+/g, '_');
  return (KINDS as string[]).includes(t) ? (t as StructureKind)
    : KINDS.find(k => KIND_WORD[k].toUpperCase().replace(/\s+/g, '_') === t) ?? null;
};

const key = (kind: string, a: string, b: string) => `${kind}|${[a, b].map(x => x.toUpperCase()).sort().join('|')}`;

export function classifyStructureCsv(text: string, loops: CpmLoop[], existing: ControlStructure[]): { rows: StructureCsvRow[]; problem: string | null } {
  const lines = text.replace(/^\uFEFF/, '').split(/\r?\n/);
  const head = splitCsvLine(lines[0] ?? '').map(h => h.trim().toLowerCase());
  const col = (name: string) => head.indexOf(name);
  if (col('structure') < 0 || col('first_loop') < 0 || col('second_loop') < 0)
    return { rows: [], problem: 'The file needs the columns structure, first_loop and second_loop.' };
  const byId = new Map(loops.map(l => [l.loopId.toUpperCase(), l]));
  const open = existing.filter(s => isOpen(s));
  const known = new Set(open.filter(s => s.members.length === 2).map(s => key(s.kind, s.members[0].loopId, s.members[1].loopId)));
  const slaves = new Map(open.filter(s => s.kind === 'CASCADE' && s.status === 'CONFIRMED')
    .flatMap(s => s.members.filter(m => m.role === 'SLAVE').map(m => [m.loopId.toUpperCase(), s.members.find(x => x.role === 'MASTER')?.loopId ?? '?'] as const)));
  const seen = new Set<string>();
  const rows: StructureCsvRow[] = [];
  lines.slice(1).forEach((raw, i) => {
    if (!raw.trim()) return;
    const cells = splitCsvLine(raw);
    const get = (name: string) => (col(name) >= 0 ? (cells[col(name)] ?? '').trim() : '');
    const line = i + 2;
    const kind = kindOf(get('structure'));
    const a = get('first_loop'); const b = get('second_loop');
    const text = `${kind ? KIND_WORD[kind] : get('structure') || '?'} · ${a || '?'} → ${b || '?'}`;
    const refuse = (reason: string) => rows.push({ line, outcome: 'REFUSED', text, reason });
    if (!kind) return refuse(`“${get('structure')}” is not a structure`);
    if (!a || !b) return refuse('Both loops are needed');
    if (a.toUpperCase() === b.toUpperCase()) return refuse('The two loops are the same');
    const la = byId.get(a.toUpperCase()); const lb = byId.get(b.toUpperCase());
    if (!la || !lb) return refuse(`${!la ? a : b} is not a registered loop`);
    if (!la.isActive || !lb.isActive) return refuse(`${!la.isActive ? la.loopId : lb.loopId} is retired`);
    const day = get('valid_from') || todayInput();
    if (!/^\d{4}-\d{2}-\d{2}$/.test(day) || day > todayInput()) return refuse(`The start “${day}” is not a past date`);
    const draft: StructureDraft = {
      kind, side: 0, loopA: la.loopId, loopB: lb.loopId, day, note: get('note'),
      slaveDrives: get('slave_output').toUpperCase() === 'VFD' ? 'VFD' : 'VALVE',
    };
    const k = key(kind, la.loopId, lb.loopId);
    if (known.has(k)) return rows.push({ line, outcome: 'UNCHANGED', text });
    if (seen.has(k)) return refuse('The same structure is in the file twice');
    const slave = rolesOf(draft)[1] === 'SLAVE' ? lb.loopId : rolesOf(draft)[0] === 'SLAVE' ? la.loopId : null;
    if (kind === 'CASCADE' && slave && slaves.has(slave.toUpperCase()))
      return refuse(`${slave} is already the slave of ${slaves.get(slave.toUpperCase())}`);
    seen.add(k);
    rows.push({ line, outcome: 'NEW', text: `${KIND_WORD[kind]} · ${la.loopId} → ${lb.loopId}`, draft });
  });
  return { rows, problem: rows.length === 0 ? 'The file has no rows.' : null };
}

export const requestsOf = (rows: StructureCsvRow[]) => rows.filter(r => r.outcome === 'NEW' && r.draft).map(r => requestOf(r.draft!));
