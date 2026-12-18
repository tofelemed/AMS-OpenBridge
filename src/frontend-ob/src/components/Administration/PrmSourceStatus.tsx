'use client';

/**
 * CHG-338 (loop types Phase 6B round 1, plan 5.2 "Data Sources: PRM source entry and its status"; H1 design section 5): the live
 * status of a PRM source (profile "PRM (MQTT Gateway)", MQTT_PRM) as a titled part of the data-source panel, like Loop ingest
 * for a loop-samples source: connected or not, messages received, refused (kept apart for checking), repeats dropped and the
 * last message, counted since the feed started. From the subscriber's counters (GET /stats, read every 30 s while the panel is
 * open). A source that is off has no running feed: nothing is shown (the panel already says Off). A failed read is one muted
 * line, never an error banner. Plain fetch, as the rest of the page (no query cache).
 */
import React, { useEffect, useState } from 'react';
import { KvRow, TonePill } from '../Cpm/shared';
import { listIngestionStats, type DataSourceDto, type IngestionStatsRow } from './dataSourcesApi';
import { stamp, zoneTag } from './adminTime';

export const PRM_PROFILE = 'MQTT_PRM';
const REFRESH_MS = 30_000;

type Read = { kind: 'loading' } | { kind: 'failed' } | { kind: 'ok'; row: IngestionStatsRow | null };

const count = (n: number | null | undefined) => (typeof n === 'number' ? n.toLocaleString('en-GB') : '—');

export const PrmSourceStatus: React.FC<{ source: Pick<DataSourceDto, 'configId' | 'isActive'> }> = ({ source }) => {
  const [read, setRead] = useState<Read>({ kind: 'loading' });

  useEffect(() => {
    if (!source.isActive) return undefined;
    let live = true;
    const load = () => listIngestionStats()
      .then(rows => { if (live) setRead({ kind: 'ok', row: rows.find(r => r.configId === source.configId) ?? null }); })
      .catch(() => { if (live) setRead({ kind: 'failed' }); });
    void load();
    const t = window.setInterval(() => void load(), REFRESH_MS);
    return () => { live = false; window.clearInterval(t); };
  }, [source.configId, source.isActive]);

  if (!source.isActive) return null;
  const zone = zoneTag();
  const head = (pill: React.ReactNode) => (
    <div className="cpm-title-row cpm-admin-part__head">
      <h3 className="cpm-reg-part__title">Device states</h3>
      {pill}
    </div>
  );

  if (read.kind === 'loading') return <section className="cpm-admin-part" aria-label="Device states">{head(null)}<p className="cpm-copy">Loading…</p></section>;
  if (read.kind === 'failed') {
    return <section className="cpm-admin-part" aria-label="Device states">{head(null)}<p className="cpm-copy">Live status is not available.</p></section>;
  }
  const row = read.row;
  if (!row) {
    return (
      <section className="cpm-admin-part" aria-label="Device states">
        {head(<TonePill tone="muted" glyph="○">Starting</TonePill>)}
        <p className="cpm-copy">The feed is starting. Its counts show here within a minute.</p>
      </section>
    );
  }
  const h = row.instrumentalHealth;
  const refused = h?.dlq ?? row.deadLettered;
  return (
    <section className="cpm-admin-part" aria-label="Device states">
      {head(row.connected
        ? <TonePill tone="good" glyph="✓">Connected</TonePill>
        : <span title={row.connectionError ?? undefined}><TonePill tone="bad" glyph="✕">Not connected</TonePill></span>)}
      {!row.connected && row.connectionError && <p className="cpm-field__error">{row.connectionError}</p>}
      <KvRow label="Messages received">{count(h?.received ?? row.messagesReceived)}</KvRow>
      <KvRow label="Refused">
        <span className={refused > 0 ? 'cpm-field__error' : undefined}
          title="Messages that could not be read. They are kept apart for checking.">{count(refused)}</span>
      </KvRow>
      <KvRow label="Repeats dropped"><span title="The same device message received again.">{count(h?.duplicates)}</span></KvRow>
      <KvRow label={`Last message · ${zone}`}>{row.lastMessageAt ? stamp(row.lastMessageAt) : 'None yet'}</KvRow>
      {row.startedAt && <p className="cpm-copy">{`Counted since ${stamp(row.startedAt)} (${zone}).`}</p>}
    </section>
  );
};

export default PrmSourceStatus;
