/**
 * CHG-331 (loop types Phase 6B round 1): a labelled band of state runs across a time range, for pages whose chart has no lane
 * of its own (the Replay and the Window Inspector). One row per band: its name at the start, then the runs placed by time;
 * each run names its state (inside when it fits, always in the tooltip and the screen-reader text). Tones are the app's lane
 * tones (muted / warn / bad); a gap stays empty, never filled.
 */
import React from 'react';
import { fmtInstantBare } from '../context/LoopContextBar';
import type { StateSegment } from './stateSegments';
import './looptypes6b.css';

export interface StateBandRow { key: string; name: string; segments: StateSegment[]; empty?: string }

export const StateBand: React.FC<{ rows: StateBandRow[]; from: number; to: number; label?: string }> = ({ rows, from, to, label = 'States over time' }) => {
  const span = Math.max(1, to - from);
  return (
    <div className="lt6-band" role="group" aria-label={label}>
      {rows.map(r => (
        <div key={r.key} className="lt6-band__row">
          <span className="lt6-band__name" title={r.name}>{r.name}</span>
          <div className="lt6-band__track">
            {r.segments.length === 0 && <span className="lt6-band__empty">{r.empty ?? 'No data in this range'}</span>}
            {r.segments.map(s => {
              const left = ((Math.max(s.startMs, from) - from) / span) * 100;
              const width = ((Math.min(s.endMs, to) - Math.max(s.startMs, from)) / span) * 100;
              if (width <= 0) return null;
              const when = `${fmtInstantBare(s.startMs)} – ${fmtInstantBare(s.endMs)}`;
              const tip = [s.label, when, s.detail].filter(Boolean).join('\n');
              return (
                <span key={`${s.startMs}-${s.label}`} className={`lt6-band__seg lt6-band__seg--${s.tone}`}
                  style={{ left: `${left}%`, width: `${width}%` }} title={tip}>
                  <span className="lt6-band__text">{s.label}</span>
                </span>
              );
            })}
          </div>
        </div>
      ))}
    </div>
  );
};

export default StateBand;
