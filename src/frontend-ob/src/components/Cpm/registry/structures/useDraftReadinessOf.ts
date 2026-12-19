/**
 * CHG-381 (loop types Phase 6B round 2b): the readiness of the structure being added or changed, asked of cplm-api (POST
 * structures/readiness, nothing saved) only when the draft could be sent and is not a cascade (a cascade is always ready). The
 * body leaves the note out, so typing a note does not ask again. The dialog, the loop form's Structure tab and the save words
 * share the one cached answer.
 */
import { useDraftReadiness } from '../../../../hooks/useLoopTypes';
import { reasonOf } from '../../ActionReceipt';
import { draftProblem, readinessRequestOf, type StructureDraft } from './structureDraft';

export function useDraftReadinessOf(draft: StructureDraft | null, enabled = true) {
  const ask = !!draft && enabled && draft.kind !== 'CASCADE' && !draftProblem(draft);
  const q = useDraftReadiness(ask ? readinessRequestOf(draft!) : null);
  return {
    asked: ask,
    readiness: ask ? q.data ?? null : null,
    loading: ask && q.isLoading,
    error: ask && q.isError ? reasonOf(q.error) : null,
    /** Known not ready (a cascade, an unasked or an unanswered draft is not "not ready"). */
    notReady: ask && q.data ? !q.data.ready : false,
  };
}
