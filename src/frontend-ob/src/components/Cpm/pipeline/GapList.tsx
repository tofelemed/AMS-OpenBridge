'use client';

/**
 * Gaps in the plant's data (CHG-234 Task 5.4): one section at the end of Pipeline Health. Loop ("All loops" for a source-wide gap),
 * From, To (empty while open), State (its reason in the tooltip). Retry starts a manual backfill, Dismiss closes the gap; both need
 * ingestion.manage and are offered only on a gap not Recalculated or Dismissed. Read with ingestion.view, refreshed every 60 s.
 * CHG-246 (v2.10.2): a refused Retry or Dismiss shows the server's own words ("This gap changed just now…"), the Backfill
 * panel's "Another backfill is running" only when the server sent none; From and To name the plant zone in their headings.
 * Plant defect (v2.10.2): Retry and Dismiss drew over each other (two bare buttons in the cell, no layout): they sit in one row
 * with the standard gap (cpm-pipeline.css).
 * CHG-251 (Backfill tab design, 1 Dec, sample panel 5): after Retry the row follows its run (useGapRuns): "Loading · N samples
 * loaded" with Retry / Dismiss off, then the gap's new state once the list is read again. A refusal and a failed run ("✕ Failed:
 * <reason>") are the row's own message line, under it ("Backfill started" went: the Loading state says it).
 * Review I-1: the server keeps a closed gap LOADING with the run's id until its scheduler's next check (and an open gap OPEN), so
 * until the list shows it moved on the row shows the ended run's result: "Done · N samples loaded", or no pill above "✕ Failed:
 * <reason>". Retry / Dismiss are off while the gap is LOADING (the server refuses a second Retry then). M-3: "1 sample". M-8: a
 * run whose status cannot be read is no longer read after READ_TRIES tries: "Status not available".
 */
import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { DataTable, type Column } from '../../../ui/DataTable';
import { useAuthStore } from '../../../store/authStore';
import { PanelHead, TonePill, type CpmTone } from '../shared';
import { stamp, zoneTag } from '../events/eventTime';
import { GAPS_KEY, GAP_WORDS, dismissGap, errorText, isActionable, listGaps, retryGap, type Gap, type GapState } from './gapsApi';
import { plural } from '../../Administration/backfill/stepParts';
import { useGapRuns } from './useGapRuns';

export const GAP_POLL_MS = 60_000;
const TONE: Record<GapState, CpmTone> = {
  OPEN: 'bad', CLOSED: 'warn', WAITING: 'warn', LOADING: 'warn', RECALCULATED: 'good', NOT_ON_OT: 'muted', TOO_OLD: 'muted', DISMISSED: 'muted',
};

export const GapList: React.FC = () => {
  const has = useAuthStore(s => s.hasPermission);
  const canView = has('ingestion.view');
  const canManage = has('ingestion.manage');
  const qc = useQueryClient();
  /** The gap whose Retry or Dismiss was refused, with the server's words: its message line until the next action. */
  const [refused, setRefused] = useState<{ gapId: string; text: string } | null>(null);
  const runs = useGapRuns(GAPS_KEY);
  const query = useQuery<Gap[]>({ queryKey: GAPS_KEY, queryFn: () => listGaps(), enabled: canView, refetchInterval: GAP_POLL_MS });
  const act = useMutation({
    /** A Retry answers with the backfill it started (the row follows it); a Dismiss with nothing. */
    mutationFn: async (v: { id: string; kind: 'retry' | 'dismiss' }): Promise<string | undefined> => {
      if (v.kind === 'retry') return (await retryGap(v.id))?.backfillId;
      await dismissGap(v.id);
      return undefined;
    },
    onMutate: v => { setRefused(null); runs.drop(v.id); },
    onSuccess: (backfillId, v) => { if (backfillId) runs.follow(v.id, backfillId); },
    onError: (err, v) => setRefused({ gapId: v.id, text: errorText(err) }),
    onSettled: () => void qc.invalidateQueries({ queryKey: GAPS_KEY }),
  });
  if (!canView) return null;

  const zone = zoneTag();
  /** A pill with the run's samples beside it: the run moving ("Loading") or its DONE result. */
  const progress = (word: string, tone: CpmTone, published?: number) => (
    <span role="status">
      <TonePill tone={tone}>{word}</TonePill>
      {published != null && <span className="cpm-pipeline-gaps__progress">{` · ${plural(published, 'sample', 'samples')} loaded`}</span>}
    </span>
  );
  const stateCell = (g: Gap) => {
    const run = runs.of(g.gapId);
    if (run?.moving) return progress(GAP_WORDS.LOADING, TONE.LOADING, run.published);
    // The list has not moved the gap on from the run yet: a closed gap is still LOADING with its id, an open one stays OPEN.
    const behind = !!run && (g.state === 'OPEN' || (g.state === 'LOADING' && (!g.backfillId || g.backfillId === run.backfillId)));
    if (behind && run?.ended === 'DONE') return progress('Done', TONE.RECALCULATED, run.published);
    if (behind && run?.ended === 'FAILED' && g.state === 'LOADING') return null;   // "✕ Failed: <reason>" is the message line
    return <span title={g.reason ?? undefined}><TonePill tone={TONE[g.state]}>{GAP_WORDS[g.state] ?? g.state}</TonePill></span>;
  };
  const message = (g: Gap): React.ReactNode => {
    if (refused?.gapId === g.gapId) return refused.text;
    const run = runs.of(g.gapId);
    if (run?.ended === 'FAILED') return <><strong><span aria-hidden="true">✕ </span>Failed:</strong> {run.reason}</>;
    return run?.lost ? 'Status not available' : null;
  };
  const columns: Array<Column<Gap>> = [
    { key: 'loop', header: 'Loop', mono: true, cell: g => g.loopId ?? 'All loops' },
    { key: 'from', header: `From · ${zone}`, cell: g => stamp(g.startUtc) },
    { key: 'to', header: `To · ${zone}`, cell: g => (g.endUtc ? stamp(g.endUtc) : '') },
    { key: 'state', header: 'State', cell: stateCell },
  ];
  if (canManage) {
    columns.push({
      key: 'actions', header: 'Actions', label: 'Actions', align: 'end',
      cell: g => {
        if (!isActionable(g.state)) return null;
        const off = act.isPending || g.state === 'LOADING' || !!runs.of(g.gapId)?.moving;
        return (
          <span className="cpm-pipeline-gaps__actions">
            <ObcButton variant="flat" disabled={off} onClick={() => act.mutate({ id: g.gapId, kind: 'retry' })}>Retry</ObcButton>
            <ObcButton variant="flat" disabled={off} onClick={() => act.mutate({ id: g.gapId, kind: 'dismiss' })}>Dismiss</ObcButton>
          </span>
        );
      },
    });
  }

  return (
    <section className="cpm-pipeline-gaps" aria-label="Gaps">
      <PanelHead title="Gaps" />
      <DataTable<Gap> caption="Gaps in the data" columns={columns} rows={query.data ?? []} rowKey={g => g.gapId}
        rowDetail={g => { const line = message(g); return line ? <span className="cpm-field__error" role="alert">{line}</span> : null; }}
        loading={query.isLoading} error={query.isError && !query.data ? query.error : undefined} onRetry={() => void query.refetch()}
        emptyTitle="No gaps" />
    </section>
  );
};

export default GapList;
