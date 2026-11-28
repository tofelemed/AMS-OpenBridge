'use client';

/**
 * Gaps in the plant's data (CHG-234 Task 5.4): one section at the end of Pipeline Health. Loop ("All loops" for a source-wide gap),
 * From, To (empty while open), State (its reason in the tooltip). Retry starts a manual backfill, Dismiss closes the gap; both need
 * ingestion.manage and are offered only on a gap not Recalculated or Dismissed. Read with ingestion.view, refreshed every 60 s.
 * One backfill at a time, so a 409 reads "Another backfill is running" (the Backfill panel's text).
 */
import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { DataTable, type Column } from '../../../ui/DataTable';
import { useAuthStore } from '../../../store/authStore';
import { extractApiError } from '../../Administration/dataSourcesApi';
import { PanelHead, TonePill, type CpmTone } from '../shared';
import { stamp } from '../events/eventTime';
import { GAP_WORDS, dismissGap, isActionable, isConflict, listGaps, retryGap, type Gap, type GapState } from './gapsApi';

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
  const query = useQuery<Gap[]>({ queryKey: ['ingestion', 'gaps'], queryFn: () => listGaps(), enabled: canView, refetchInterval: GAP_POLL_MS });
  const act = useMutation({
    mutationFn: async (v: { id: string; kind: 'retry' | 'dismiss' }): Promise<void> => { if (v.kind === 'retry') await retryGap(v.id); else await dismissGap(v.id); },
    onMutate: () => setError(null),
    onError: err => setError(isConflict(err) ? 'Another backfill is running' : extractApiError(err).message),
    onSettled: () => void qc.invalidateQueries({ queryKey: ['ingestion', 'gaps'] }),
  });
  if (!canView) return null;

  const columns: Array<Column<Gap>> = [
    { key: 'loop', header: 'Loop', mono: true, cell: g => g.loopId ?? 'All loops' },
    { key: 'from', header: 'From', cell: g => stamp(g.startUtc) },
    { key: 'to', header: 'To', cell: g => (g.endUtc ? stamp(g.endUtc) : '') },
    {
      key: 'state', header: 'State',
      cell: g => <span title={g.reason ?? undefined}><TonePill tone={TONE[g.state]}>{GAP_WORDS[g.state] ?? g.state}</TonePill></span>,
    },
  ];
  if (canManage) {
    columns.push({
      key: 'actions', header: 'Actions', label: 'Actions', align: 'end',
      cell: g => (isActionable(g.state) ? (
        <>
          <ObcButton variant="flat" disabled={act.isPending} onClick={() => act.mutate({ id: g.gapId, kind: 'retry' })}>Retry</ObcButton>
          <ObcButton variant="flat" disabled={act.isPending} onClick={() => act.mutate({ id: g.gapId, kind: 'dismiss' })}>Dismiss</ObcButton>
        </>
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
