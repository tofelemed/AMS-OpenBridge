/**
 * CHG-428 (loop types R02, SME review 13 / 18, #42 deferred): the loop class in plain words and the dialog's draft as pure data.
 * The measurement kind (one transmitter, or a voted / median-selected / compensated measurement) and the operation class
 * (continuous, or batch / recipe). Anything but the defaults is shown as "Not supported yet" in the checks this release.
 */
import { MEASUREMENT_KINDS, OPERATION_CLASSES, type LoopClass, type LoopClassRequest } from '../../../../api/cpm/looptypeSettings';

/** The dialog's choices. */
export const MEASUREMENT_WORD: Record<string, string> = {
  DIRECT: 'Standard', VOTED_2OO3: 'Voted (2 of 3)', MEDIAN_SELECTED: 'Median-selected', COMPENSATED: 'Compensated',
};
export const OPERATION_WORD: Record<string, string> = { CONTINUOUS: 'Continuous', BATCH_RECIPE: 'Batch / recipe' };

/** The field's words for a declared measurement kind. */
const MEASUREMENT_FIELD_WORD: Record<string, string> = {
  VOTED_2OO3: 'Voted measurement (2 of 3)', MEDIAN_SELECTED: 'Median-selected measurement', COMPENSATED: 'Compensated measurement',
};

export const CLASS_HELP = 'Standard: one transmitter on a continuous loop.';
export const MEASUREMENT_HELP = 'Loops with a voted, median-selected or compensated measurement are shown as "Not supported yet" in the checks.';
export const OPERATION_HELP = 'Batch / recipe loops are shown as "Not supported yet" in the checks.';

export interface ClassDraft { measurementKind: string; operationClass: string }

const known = (v: string | null | undefined, words: readonly string[]): string => {
  const w = (v ?? '').trim().toUpperCase();
  return words.includes(w) ? w : words[0];
};

export const classDraftOf = (c: Pick<LoopClass, 'measurementKind' | 'operationClass'> | null | undefined): ClassDraft => ({
  measurementKind: known(c?.measurementKind, MEASUREMENT_KINDS),
  operationClass: known(c?.operationClass, OPERATION_CLASSES),
});

/** "Standard" · "Compensated measurement" · "Batch / recipe" · "Voted measurement (2 of 3), Batch / recipe". */
export function loopClassWord(c: Pick<LoopClass, 'measurementKind' | 'operationClass'> | null | undefined): string {
  const d = classDraftOf(c);
  const parts = [MEASUREMENT_FIELD_WORD[d.measurementKind], d.operationClass === 'BATCH_RECIPE' ? OPERATION_WORD.BATCH_RECIPE : undefined]
    .filter((p): p is string => !!p);
  return parts.length ? parts.join(', ') : 'Standard';
}

/** The PUT body: the chosen words (the defaults clear the declaration on the server). */
export const classRequestOf = (d: ClassDraft): LoopClassRequest => ({ measurementKind: d.measurementKind, operationClass: d.operationClass });
