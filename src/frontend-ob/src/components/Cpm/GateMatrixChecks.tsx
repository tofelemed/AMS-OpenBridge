'use client';

/**
 * The Performance list, Findings view (CHG-098 #24, reshaped in CHG-135).
 *
 * One row per loop: its result, the checks behind that result ("G5 Symptom seen"), its evidence score and a link
 * to review it. Only gates that move the result are named; all 17 stay one toggle away in the gate matrix. A check is
 * a native button that opens the gate's dialog. The row set, paging and filters are the matrix's (GateMatrix owns
 * them), so switching views never changes which loops are shown.
 * CHG-226: a loop kept at its last stored result says so under its result, once per row ("Last stored result · 23 Nov · 10:15").
 * CHG-377 (loop types): the role / normal-mode line under the loop, and "Counted on <partner>" as the result of a loop whose
 * problem is counted on its partner.
 */
import React from 'react';
import { useNavigate } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { serviceName } from './loopName';
import type { CpmHeatmapLoop } from '../../api/cpmApi';
import { TonePill, toneFor } from './shared';
import { gateMark, gateName, resultGates } from './gateStatus';
import { diagnosisLabel } from './vocabulary';
import { evidenceScore } from './evidenceScore';
import { hasVerdict } from './metricAvailability';
import { investigationHref } from './cpaHref';
import { storedUnlessShown, type ShownTime } from './storedResult';
import type { PerfLoopType } from './performance/perfLoopTypes';
import { CountedResult, LoopTypeSub } from './performance/PerfLoopTypeParts';

/** The verdict: the diagnosis pill. An older verdict is named in the band and the dialog, not per row; a stored result is named here. */
export const ResultCell: React.FC<{ row: CpmHeatmapLoop; pageTime?: ShownTime }> = ({ row, pageTime }) => {
  const stored = storedUnlessShown(row, pageTime);
  return (
    <>
      <TonePill tone={toneFor(row.diagnosis)}>{diagnosisLabel(row.diagnosis)}</TonePill>
      {stored && <span className="cpm-event-row__sub cpm-matrix__stored">{stored}</span>}
    </>
  );
};

export interface GateMatrixChecksProps {
  rows: CpmHeatmapLoop[];
  orderedGateKeys: string[];
  selectedLoopId: string | null;
  windowKind: string;
  onSelectLoop: (loopId: string) => void;
  onOpenLoop: (loopId: string) => void;
  onOpenGate: (loopId: string, gate: string) => void;
  inputFlagsOf?: (loopId: string) => string[];
  /** CHG-377: role / normal-mode line and "Counted on <partner>" (absent: a single loop). */
  loopTypeOf?: (loopId: string) => PerfLoopType | undefined;
  /** CHG-455: the time the page shows beside its switch. */
  pageTime?: ShownTime;
}

export const GateMatrixChecks: React.FC<GateMatrixChecksProps> = ({
  rows, orderedGateKeys, selectedLoopId, windowKind, onSelectLoop, onOpenLoop, onOpenGate, inputFlagsOf, loopTypeOf, pageTime,
}) => {
  const navigate = useNavigate();
  return (
    <div className="cpm-matrix-scroll cpm-matrix-scroll--list">
      <table className="cpm-matrix cpm-checks" aria-label="Findings by loop">
        <thead>
          <tr>
            <th scope="col" className="cpm-matrix__loop">Loop</th>
            <th scope="col" className="cpm-matrix__result">Result</th>
            <th scope="col" className="cpm-checks__head">Checks behind the result</th>
            <th scope="col">Evidence</th>
            <th scope="col">Review</th>
          </tr>
        </thead>
        <tbody>
          {rows.map(row => {
            const selected = selectedLoopId?.toLowerCase() === row.loopId.toLowerCase();
            const flags = inputFlagsOf?.(row.loopId);
            // G15 is the verdict itself, and the Result column already says it
            const gates = resultGates(row, orderedGateKeys, flags).filter(k => k !== 'G15');
            const score = hasVerdict(row.diagnosis) ? evidenceScore(row.confidence) : null;
            const lt = loopTypeOf?.(row.loopId);
            return (
              <tr key={row.loopId} className={selected ? 'cpm-matrix__row--selected' : undefined}>
                <th scope="row" className="cpm-matrix__loop">
                  <button type="button" className="cpm-matrix__loop-btn" title="Open in the Loop Explorer"
                    onClick={() => onOpenLoop(row.loopId)}>
                    <strong>{row.loopId}</strong>
                    <span className="cpm-event-row__sub">{serviceName(row)}</span>
                    <LoopTypeSub t={lt} />
                  </button>
                </th>
                <td className="cpm-matrix__result" data-label="Result">
                  {lt?.countedOn ? <CountedResult t={lt} windowKind={windowKind} /> : <ResultCell row={row} pageTime={pageTime} />}
                </td>
                <td className="cpm-checks__cell" data-label="Checks behind the result">
                  <div className="cpm-checks__list">
                    {gates.map(k => {
                      const g = gateMark(row.gates[k], k, flags);
                      return (
                        <button key={k} type="button"
                          className={`cpm-gate-chip cpm-checks__chip cpm-matrix__cell--${g.tone}`}
                          data-gate={k}
                          title={`${k} ${gateName(k)}: ${g.label}`}
                          aria-label={`${k} ${g.word}, ${gateName(k)}: ${g.label}. ${row.loopId}. Open the evidence.`}
                          onClick={() => { onSelectLoop(row.loopId); onOpenGate(row.loopId, k); }}>
                          <span className="cpm-gate-chip__glyph" aria-hidden data-mark={g.meaning}>{g.glyph}</span>
                          <span aria-hidden><span className="cpm-mono">{k}</span> {g.word}</span>
                        </button>
                      );
                    })}
                  </div>
                </td>
                <td className="cpm-checks__score" data-label="Evidence">{score ?? '—'}</td>
                <td>
                  <ObcButton className="ui-link" variant="flat" title={`Review ${row.loopId} in Investigation`}
                    onClick={() => navigate(investigationHref(row.loopId, { kind: windowKind }))}>
                    Review ↗
                  </ObcButton>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};

export default GateMatrixChecks;
