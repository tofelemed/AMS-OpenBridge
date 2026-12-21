'use client';

/**
 * CHG-319 / CHG-329 (loop types Phase 6A, owner-approved sample loop-types-structures.html; owner change of 18 Dec to decision
 * 10: no side drawers): one structure's own page, /cpm/registry/structures/:structureId, a sub-page of Loop Registry built like
 * a loop's page. "‹ Structures" returns to the list at its address (tab, filters, page). Waiting: who proposed it, then Reject
 * and Confirm for a second person (the proposer sees them disabled with the reason; an Administrator decides alone).
 * Confirmed: Change and End structure (owner Q6: an Engineer may end it alone). Reject, End and Change open the centred
 * dialogs. The loops with their role, normal mode (read for these few loops only) and what their output sets; the period; the
 * note; the history, newest first. The structure comes from the list's one shared read (no read per page).
 * CHG-382 (loop types Phase 6B round 2b): a ratio, split range, override or feedforward shows "Ready to confirm" (each item:
 * where it comes from, or what is missing with a link to that loop's signals) and its settings; Confirm says "Not ready: …"
 * until it is ready (cplm-api refuses it with 409 and the same sentences).
 * CHG-436..438 (loop types R02, screens UI-2): the Settings card reads the R02 settings too (a cascade's link, the ratio's basis
 * and limits, a split range's valves) in plain words (settingWords).
 * CHG-452 (UI cleanup Phase 4): the name under the title; "Proposed by X" / "Proposed by you"; "End"; the Output sets column out
 * (the slave's one stored choice is "Slave drives" in Settings); the readiness card ("Signals" once confirmed) lists only what
 * is missing and what comes from a signal, and is hidden for a confirmed structure with nothing missing; History drops the
 * "Proposed" line that a "Saved and confirmed" by the same person in the same minute follows.
 */
import React, { useMemo, useState } from 'react';
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { useQueries } from '@tanstack/react-query';
import { getNormalMode, type StructureHistoryRow } from '../../../../api/cpm/structures';
import { useCpmLoops } from '../../../../hooks/useCpm';
import { LT_KEYS, useDecideStructure, useStructureHistory, useStructureReadiness, useStructures } from '../../../../hooks/useLoopTypes';
import { useAuthStore } from '../../../../store/authStore';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { EmptyState, QueryError } from '../../shared';
import { Section } from '../detail/Section';
import { Kv, SubPage } from '../looptypes/LtParts';
import { fmtDay, fmtWhen } from '../looptypes/ltTime';
import { listPageHref, loopPageHref, structurePageHref } from '../registryUrl';
import { StructureFormDialog } from './StructureFormDialog';
import { StructureReasonDialog } from './StructureReasonDialog';
import { ReadinessList } from './ReadinessList';
import { storedSettings } from './structureSettings';
import { settingLabel, settingText } from './settingWords';
import { STATUS_PILL } from './StructuresTab';
import {
  confirmBlock, isElevated, isMine, kindWord, normalModeWord, outputWord, rejectBlock, roleShort, statusOf, structureTitle,
} from './structureWords';

const ACTION: Record<StructureHistoryRow['action'], string> = {
  PROPOSE: 'Proposed', CONFIRM: 'Confirmed', EDIT: 'Changed', RETIRE: 'Ended', REJECT: 'Rejected',
};
const NEEDS_MANAGE = 'Needs the cpm.manage permission';

/** "Confirmed by admin", "Saved and confirmed by admin", "Ended by admin: “reason”". The server's bracketed marks become words. */
export function historyLine(h: StructureHistoryRow): string {
  const raw = (h.note ?? '').trim();
  const direct = raw.startsWith('[confirmed directly');
  const note = raw.replace(/^\[[^\]]*\]\s*/, '');
  const what = direct ? 'Saved and confirmed' : ACTION[h.action] ?? h.action;
  return `${what} by ${h.actor}${note && !direct && h.action !== 'PROPOSE' ? `: “${note}”` : ''}`;
}

const minuteOf = (at: string) => Math.floor(Date.parse(at) / 60_000);

/** CHG-452: the history without a "Proposed" line that the same person's "Saved and confirmed" follows in the same minute. */
export function shownHistory(rows: StructureHistoryRow[]): StructureHistoryRow[] {
  return rows.filter((h, i) => {
    const next = rows[i + 1];
    return !(h.action === 'PROPOSE' && next && next.actor === h.actor && minuteOf(next.at) === minuteOf(h.at)
      && historyLine(next).startsWith('Saved and confirmed'));
  });
}

export const StructurePage: React.FC = () => {
  const { structureId = '' } = useParams();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const listHref = listPageHref(params);
  const all = useStructures();
  const s = (all.data ?? []).find(x => x.structureId === structureId) ?? null;
  const loopData = useCpmLoops().data;
  const loops = useMemo(() => loopData?.loops ?? [], [loopData]);
  const user = useAuthStore(st => st.user);
  const canManage = useAuthStore(st => st.hasPermission('cpm.manage'));
  const viewer = useMemo(() => (user ? { username: user.username, role: user.role } : null), [user]);
  const history = useStructureHistory(s ? structureId : null);
  const decide = useDecideStructure();
  const [error, setError] = useState<string | null>(null);
  const [dialog, setDialog] = useState<'change' | 'end' | 'reject' | null>(null);
  // CHG-382 (Phase 5): can it be confirmed? Asked for a ratio, split range, override or feedforward in use or waiting.
  const asksReady = !!s && s.kind !== 'CASCADE' && s.status !== 'RETIRED';
  const readiness = useStructureReadiness(s?.structureId, asksReady);
  const modes = useQueries({
    queries: (s?.members ?? []).map(m => ({ queryKey: LT_KEYS.normalMode(m.loopId), queryFn: () => getNormalMode(m.loopId), staleTime: 30_000 })),
  });

  if (!s) {
    return (
      <SubPage backHref={listHref} backLabel="Structures" title="Structure">
        {all.isError && <QueryError title="This structure could not be read" error={all.error} retry={() => void all.refetch()} />}
        {all.isLoading && <EmptyState level={2} title="Loading structure…" />}
        {all.isSuccess && <EmptyState level={2} title="No such structure" copy="It was removed or the link is wrong." />}
      </SubPage>
    );
  }

  const status = statusOf(s);
  const slave = s.members.find(m => m.role === 'SLAVE');
  const proposer = history.data?.find(h => h.action === 'PROPOSE')?.actor ?? s.createdBy;
  const confirmWhy = confirmBlock(s, viewer, canManage, readiness.data);
  const settings = storedSettings(s.kind, s.parameters);
  const rejectWhy = rejectBlock(s, viewer, canManage);
  // CHG-452: a confirmed structure with nothing missing needs no readiness card
  const showReady = asksReady && (status === 'WAIT' || readiness.data?.ready === false);
  const confirm = () => {
    setError(null);
    decide.mutate({ id: s.structureId, decision: 'confirm' }, { onError: e => setError(reasonOf(e)) });
  };

  const actions = status === 'WAIT' ? (
    <>
      <ReasonedButton variant="normal" disabled={!!rejectWhy || decide.isPending} reason={rejectWhy} onClick={() => setDialog('reject')}>Reject</ReasonedButton>
      <ReasonedButton variant="raised" disabled={!!confirmWhy || decide.isPending} reason={confirmWhy} onClick={confirm}>
        {decide.isPending ? 'Confirming…' : 'Confirm'}
      </ReasonedButton>
    </>
  ) : status === 'OK' ? (
    <>
      <ReasonedButton variant="normal" disabled={!canManage} reason={NEEDS_MANAGE} onClick={() => setDialog('end')}>End</ReasonedButton>
      <ReasonedButton variant="raised" disabled={!canManage} reason={NEEDS_MANAGE} onClick={() => setDialog('change')}>Change</ReasonedButton>
    </>
  ) : undefined;

  return (
    <SubPage backHref={listHref} backLabel="Structures" title={structureTitle(s)} lead={s.name ? `${kindWord(s.kind)} · ${s.name}` : kindWord(s.kind)}
      pills={STATUS_PILL[status]} actions={actions}>
      {(status === 'WAIT' || error) && (
        <div className="cpm-reg-section--wide">
          {status === 'WAIT' && (
            <div className="lt-approve">
              {isMine(s, viewer) && !isElevated(viewer) ? 'Proposed by you' : `Proposed by ${proposer}`}
            </div>
          )}
          {error && <p className="cpm-field__error" role="alert">{error}</p>}
        </div>
      )}
      <Section title="Loops" wide>
        <table className="lt-mini">
          <thead><tr><th>Loop</th><th>Role</th><th>Normal mode</th></tr></thead>
          <tbody>
            {s.members.map((m, i) => (
              <tr key={m.loopId}>
                <td><Link className="lt-link" to={loopPageHref(m.loopId, params)}>{m.loopId}</Link></td>
                <td data-label="Role">{roleShort(s.kind, m.role)}</td>
                <td data-label="Normal mode">{modes[i]?.data ? normalModeWord(modes[i].data!.normalMode) : modes[i]?.isError ? '—' : '…'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </Section>
      {showReady && (
        <Section title={status === 'WAIT' ? 'Ready to confirm' : 'Signals'} wide>
          <ReadinessList readiness={readiness.data} loading={readiness.isLoading} inUse={status === 'OK'}
            error={readiness.isError ? 'Whether it can be confirmed could not be read.' : null} linkable />
        </Section>
      )}
      {(settings.length > 0 || slave) && (
        <Section title="Settings">
          {slave && <Kv label="Slave drives">{outputWord(slave.outputDrives)}</Kv>}
          {settings.map(([k, v]) => <Kv key={k} label={settingLabel(k)}>{settingText(k, v)}</Kv>)}
        </Section>
      )}
      <Section title="Period">
        <Kv label="Valid">{fmtDay(s.validFrom)} – {s.validTo ? fmtDay(s.validTo) : 'open'}</Kv>
        {s.note && <Kv label="Note">{s.note}</Kv>}
      </Section>
      <Section title="History">
        {history.isLoading && <p className="lt-note">Loading…</p>}
        {history.isError && <p className="lt-note">The history could not be read.</p>}
        {shownHistory(history.data ?? []).reverse().map(h => (
          <div className="lt-hist" key={h.historyId}><span>{fmtWhen(h.at)}</span><span>{historyLine(h)}</span></div>
        ))}
      </Section>
      {dialog === 'change' && (
        <StructureFormDialog loops={loops} elevated={isElevated(viewer)} change={s} onClose={() => setDialog(null)}
          onDone={n => { setDialog(null); if (n.structureId !== s.structureId) navigate(structurePageHref(n.structureId, params)); }} />
      )}
      {(dialog === 'end' || dialog === 'reject') && (
        <StructureReasonDialog structure={s} mode={dialog} onClose={() => setDialog(null)} onDone={() => setDialog(null)} />
      )}
    </SubPage>
  );
};

export default StructurePage;
