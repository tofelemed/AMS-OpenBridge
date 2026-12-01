// CHG-234: the check's answer, one row per loop. Missing = expected minus what we hold; Available = on the plant's side;
// Already here = what we hold. The hour-by-hour counts and the first/last time are in the row's tooltip.
// CHG-247: no table when no loop can be loaded (an empty header read as data); the skipped loops still list their reason.
import React from 'react';
import type { PreviewLoop, PreviewResponse } from './backfillApi';

const sum = (l: PreviewLoop, pick: (h: PreviewLoop['hours'][number]) => number) => l.hours.reduce((a, h) => a + pick(h), 0);
export const missingOf = (l: PreviewLoop) => sum(l, h => Math.max(h.expected - h.inOurs, 0));

const tip = (l: PreviewLoop) => [
  l.firstOtUtc && l.lastOtUtc ? `First ${l.firstOtUtc} · last ${l.lastOtUtc}` : null,
  ...l.hours.map(h => `${h.hourUtc}: expected ${h.expected}, available ${h.onOt}, here ${h.inOurs}, to load ${h.toLoad}`),
].filter(Boolean).join('\n');

export const BackfillPreviewTable: React.FC<{ preview: PreviewResponse }> = ({ preview }) => (
  <>
    {preview.loops.length > 0 && (
      <table className="cpm-table">
        <thead>
          <tr><th>Loop</th><th>Missing</th><th>Available</th><th>Already here</th></tr>
        </thead>
        <tbody>
          {preview.loops.map(l => (
            <tr key={l.loopId} title={tip(l)}>
              <td className="cpm-mono">{l.loopId}</td>
              <td>{missingOf(l)}</td>
              <td>{sum(l, h => h.onOt)}</td>
              <td>{sum(l, h => h.inOurs)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    )}
    {preview.skipped.length > 0 && (
      <ul className="cpm-copy">
        {preview.skipped.map(s => <li key={s.loopId}><span className="cpm-mono">{s.loopId}</span> — {s.reason}</li>)}
      </ul>
    )}
  </>
);

export default BackfillPreviewTable;
