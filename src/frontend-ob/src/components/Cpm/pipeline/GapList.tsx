'use client';

/**
 * Gaps in the plant's data (CHG-234 Task 5.4): one section at the end of Pipeline Health. Loop ("All loops" for a source-wide gap),
 * From, To (empty while open), State (its reason in the tooltip). Retry starts a manual backfill, Dismiss closes the gap; both need
 * ingestion.manage and are offered only on a gap not Recalculated or Dismissed. Read with ingestion.view, refreshed every 60 s.
 * CHG-246 (v2.10.2): a refused Retry or Dismiss shows the server's own words ("This gap changed just now…"), the Backfill
 * panel's "Another backfill is running" only when the server sent none; From and To name the plant zone in their headings.
 * Plant defect (v2.10.2): Retry and Dismiss drew over each other (two bare buttons in the cell, no layout): they sit in one row
 * with the standard gap (cpm-pipeline.css); a Retry that started a backfill says so in its row ("Backfill started").
 */
import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { DataTable, type Column } from '../../../ui/DataTable';
import { useAuthStore } from '../../../store/authStore';
import { PanelHead, TonePill, type CpmTone } from '../shared';
import { stamp, zoneTag } from '../events/eventTime';
import { GAP_WORDS, dismissGap, errorText, isActionable, listGaps, retryGap, type Gap, type GapState } from './gapsApi';

export const GAP_POLL_MS = 60_000;
const TONE: Record<GapState, CpmTone> = {
  OPEN: 'bad', CLOSED: 'warn', WAITING: 'warn', LOADING: 'warn', RECALCULATED: 'good', NOT_ON_OT: 'muted', TOO_OLD: 'muted', DISMISSED: 'muted',
};

export const GapList: React.FC = () => {
  const has = useAuthStore(s => s.hasPermission);
  const canView = has('ingestion.view');
  const canManage = has('ingestion.manage');
  const qc = useQueryClient();
  const [error, setError] = useState<string | null>(null);
  /** The gap whose Retry started a backfill: its row says so until the next action. */
  const [started, setStarted] = useState<string | null>(null);
  const query = useQuery<Gap[]>({ queryKey: ['ingestion', 'gaps'], queryFn: () => listGaps(), enabled: canView, refetchInterval: GAP_POLL_MS });
  const act = useMutation({
    mutationFn: async (v: { id: string; kind: 'retry' | 'dismiss' }): Promise<void> => { if (v.kind === 'retry') await retryGap(v.id); else await dismissGap(v.id); },
    onMutate: () => { setError(null); setStarted(null); },
    onSuccess: (_done, v) => { if (v.kind === 'retry') setStarted(v.id); },
    onError: err => setError(errorText(err)),
    onSettled: () => void qc.invalidateQueries({ queryKey: ['ingestion', 'gaps'] }),
  });
  if (!canView) return null;

  const zone = zoneTag();
  const columns: Array<Column<Gap>> = [
    { key: 'loop', header: 'Loop', mono: true, cell: g => g.loopId ?? 'All loops' },
    { key: 'from', header: `From · ${zone}`, cell: g => stamp(g.startUtc) },
    { key: 'to', header: `To · ${zone}`, cell: g => (g.endUtc ? stamp(g.endUtc) : '') },
    {
      key: 'state', header: 'State',
      cell: g => <span title={g.reason ?? undefined}><TonePill tone={TONE[g.state]}>{GAP_WORDS[g.state] ?? g.state}</TonePill></span>,
    },
  ];
  if (canManage) {
    columns.push({
      key: 'actions', header: 'Actions', label: 'Actions', align: 'end',
      cell: g => (isActionable(g.state) ? (
        <span className="cpm-pipeline-gaps__actions">
          {started === g.gapId && <span role="status" className="cpm-admin-good">Backfill started</span>}
          <ObcButton variant="flat" disabled={act.isPending} onClick={() => act.mutate({ id: g.gapId, kind: 'retry' })}>Retry</ObcButton>
          <ObcButton variant="flat" disabled={act.isPending} onClick={() => act.mutate({ id: g.gapId, kind: 'dismiss' })}>Dismiss</ObcButton>
        </span>
      ) : null),
    });
  }

  return (
    <section className="cpm-pipeline-gaps" aria-label="Gaps">
      <PanelHead title="Gaps" />
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
      <DataTable<Gap> caption="Gaps in the data" columns={columns} rows={query.data ?? []} rowKey={g => g.gapId}
        loading={query.isLoading} error={query.isError && !query.data ? query.error : undefined} onRetry={() => void query.refetch()}
        emptyTitle="No gaps" />
    </section>
  );
};

export default GapList;
