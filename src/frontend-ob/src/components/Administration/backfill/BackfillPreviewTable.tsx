'use client';

// CHG-234: the check's answer, one row per loop. CHG-247: no table when no loop can be loaded (an empty header read as data);
// the skipped loops still list their reason.
// CHG-251 (the owner-approved sample backfill-tab-proposal.html): the totals line's sums; the columns Loop · Missing · Available
// · Hours with gaps (hours where we hold fewer slots than the grid owns), counts written "1,643"; each hour in the row's hint in
// plant time ("29 Nov 21:30 · 86 missing · 2,420 available"); the first rows, the rest behind "+ N more"; each loop that cannot be
// loaded once under the table ("Not loaded: PIC51208 — <reason>").
import React, { useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { stamp } from '../adminTime';
import type { PreviewHour, PreviewLoop, PreviewResponse } from './backfillApi';
import { count } from './stepParts';

/** The rows shown before "+ N more" (the sample's). */
const FIRST_ROWS = 6;

const missingIn = (h: PreviewHour) => Math.max(h.expected - h.inOurs, 0);
const sum = (l: PreviewLoop, pick: (h: PreviewHour) => number) => l.hours.reduce((a, h) => a + pick(h), 0);
export const missingOf = (l: PreviewLoop) => sum(l, missingIn);
const gapHours = (l: PreviewLoop) => l.hours.filter(h => missingIn(h) > 0).length;
const tip = (l: PreviewLoop) => l.hours.map(h => `${stamp(h.hourUtc)} · ${count(missingIn(h))} missing · ${count(h.onOt)} available`).join('\n');

/** The totals line: loops checked, hours in the range, slots missing, samples on the plant history. */
export const previewTotals = (p: PreviewResponse) => ({
  loops: p.loops.length,
  hours: new Set(p.loops.flatMap(l => l.hours.map(h => h.hourUtc))).size,
  missing: p.loops.reduce((a, l) => a + missingOf(l), 0),
  onOt: p.loops.reduce((a, l) => a + sum(l, h => h.onOt), 0),
});

export const BackfillPreviewTable: React.FC<{ preview: PreviewResponse }> = ({ preview }) => {
  const [all, setAll] = useState(false);
  const rows = all ? preview.loops : preview.loops.slice(0, FIRST_ROWS);
  const more = preview.loops.length - rows.length;
  return (
    <>
      {preview.loops.length > 0 && (
        <table className="cpm-table cpm-admin-preview" data-table="backfill-preview">
          <thead>
            <tr><th>Loop</th><th className="cpm-num">Missing</th><th className="cpm-num">Available</th><th className="cpm-num">Hours with gaps</th></tr>
          </thead>
          <tbody>
            {rows.map(l => (
              <tr key={l.loopId} title={tip(l)}>
                <td className="cpm-mono">{l.loopId}</td>
                <td className="cpm-num">{count(missingOf(l))}</td>
                <td className="cpm-num">{count(sum(l, h => h.onOt))}</td>
                <td className="cpm-num">{count(gapHours(l))}</td>
              </tr>
            ))}
            {more > 0 && (
              <tr className="cpm-admin-preview__more">
                <td colSpan={4}><ObcButton variant="flat" onClick={() => setAll(true)}>{`+ ${more} more`}</ObcButton></td>
              </tr>
            )}
          </tbody>
        </table>
      )}
      {preview.skipped.length > 0 && (
        <ul className="cpm-admin-notes">
          {preview.skipped.map(s => <li key={s.loopId}>Not loaded: <span className="cpm-mono">{s.loopId}</span> — {s.reason}</li>)}
        </ul>
      )}
    </>
  );
};

export default BackfillPreviewTable;
