/**
 * CHG-435 (loop types R02 SME fixes, D10 / M5): when a loop must be in its normal mode, in plain words, and the dialog's draft as
 * pure data. Not set = the normal mode time is shown without a judgement; Always; or Always except in approved modes (at least one,
 * cplm-api RequiredDuties.ToJson). The mode words follow the Normal mode field's words.
 */
import { DUTY_MODES, type DutyKind, type RequiredDuty, type RequiredDutyRequest } from '../../../../api/cpm/looptypeSettings';

export const DUTY_MODE_WORD: Record<string, string> = {
  OS: 'Out of service', IMAN: 'Initialization manual', TRK: 'Tracking', MAN: 'Manual', AUT: 'Automatic', CAS: 'Cascade',
  PRD: 'Primary direct', RCAS: 'Remote cascade', ROUT: 'Remote output', SUP: 'Supervisory',
};
export const dutyModeWord = (m: string): string => DUTY_MODE_WORD[m.toUpperCase()] ?? m;

export const DUTY_CHOICES: Array<[DutyKind | '', string]> = [['', 'Not set'], ['ALWAYS', 'Always'], ['EXCEPT_MODES', 'Always, except in approved modes']];

/** "Not set" · "Always" · "Always, except in Automatic, Manual". */
export function dutyWord(d: Pick<RequiredDuty, 'kind' | 'exceptModes'> | null | undefined): string {
  if (!d?.kind) return 'Not set';
  if (d.kind === 'ALWAYS') return 'Always';
  const modes = (d.exceptModes ?? []).map(dutyModeWord);
  return modes.length ? `Always, except in ${modes.join(', ')}` : 'Always';
}

export interface DutyDraft { kind: DutyKind | ''; modes: string[] }

export const dutyDraftOf = (d: RequiredDuty | null | undefined): DutyDraft => ({
  kind: d?.kind ?? '',
  modes: (d?.exceptModes ?? []).map(m => m.toUpperCase()).filter(m => (DUTY_MODES as readonly string[]).includes(m)),
});

/** Why the draft cannot be saved, or null. */
export const dutyProblem = (d: DutyDraft): string | null =>
  (d.kind === 'EXCEPT_MODES' && d.modes.length === 0 ? 'Choose at least one approved mode' : null);

/** The PUT body: only an exception list carries modes, in the list's order. */
export function dutyRequestOf(d: DutyDraft): RequiredDutyRequest {
  if (d.kind === 'EXCEPT_MODES') return { kind: d.kind, exceptModes: DUTY_MODES.filter(m => d.modes.includes(m)) };
  return { kind: d.kind || null, exceptModes: null };
}
