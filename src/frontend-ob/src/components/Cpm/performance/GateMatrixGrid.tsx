'use client';

/**
 * The gate matrix: one ARIA grid, one tab stop, arrow-key navigation (cpa-ui-fix-plan Phase 2, CHG-135).
 *
 * The head carries gate codes only, under their tier headings; a code's name is its tooltip and the gate's dialog
 * says the rest. Each row ends in its result as a one-line link to Investigation, the last cell of the row's arrow-key
 * model. The loop, gate and result cells are native buttons on purpose: the roving tabindex moves focus with
 * `element.focus()`, and `obc-button` keeps its <button> in a shadow root without delegatesFocus, so it can neither
 * take that focus nor give up its own tab stop.
 * CHG-226: a loop kept at its last stored result says so under its result link, once per row, as in the Findings view.
 * CHG-377 (loop types): the role / normal-mode line under the loop; "Counted on <partner>" as the result link's text.
 */
import React from 'react';
import { useNavigate } from 'react-router-dom';
import { serviceName } from '../loopName';
import type { CpmHeatmapLoop } from '../../../api/cpmApi';
import { gateMark, gateName } from '../gateStatus';
import { diagnosisLabel } from '../vocabulary';
import { investigationHref } from '../cpaHref';
import { storedUnlessShown, type ShownTime } from '../storedResult';
import type { PerfLoopType } from './perfLoopTypes';
import { CountedResult, LoopTypeSub } from './PerfLoopTypeParts';

const NAV_KEYS = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'];

export const GateMatrixGrid: React.FC<{
  rows: CpmHeatmapLoop[];
  /** Position of the first row in the whole list, for aria-rowindex. */
  start: number;
  total: number;
  orderedGateKeys: string[];
  tierGroups: { label: string; keys: string[] }[];
  selectedLoopId: string | null;
  windowKind: string;
  /** Changes when the rows change, so the cursor goes back to the first cell. */
  resetKey: string;
  onSelectLoop: (loopId: string) => void;
  onOpenLoop: (loopId: string) => void;
  onOpenGate: (loopId: string, gate: string) => void;
  inputFlagsOf?: (loopId: string) => string[];
  /** CHG-377: role / normal-mode line and "Counted on <partner>" (absent: a single loop). */
  loopTypeOf?: (loopId: string) => PerfLoopType | undefined;
  /** CHG-455: the time the page shows beside its switch. */
  pageTime?: ShownTime;
}> = ({
  rows, start, total, orderedGateKeys, tierGroups, selectedLoopId, windowKind, resetKey,
  onSelectLoop, onOpenLoop, onOpenGate, inputFlagsOf, loopTypeOf, pageTime,
}) => {
  const navigate = useNavigate();
  const gridRef = React.useRef<HTMLTableElement>(null);
  const [cursor, setCursor] = React.useState({ r: 0, c: 0 });
  const movedByKey = React.useRef(false);
  const colCount = orderedGateKeys.length + 2; // column 0 is the loop cell, the last one the result link

  React.useEffect(() => { setCursor({ r: 0, c: 0 }); }, [resetKey]);

  React.useEffect(() => {
    if (!movedByKey.current) return;
    movedByKey.current = false;
    gridRef.current?.querySelector<HTMLElement>(`[data-r="${cursor.r}"][data-c="${cursor.c}"]`)?.focus();
  }, [cursor]);

  const onKeyDown = (e: React.KeyboardEvent<HTMLTableSectionElement>) => {
    if (!NAV_KEYS.includes(e.key)) return;
    e.preventDefault();
    movedByKey.current = true;
    setCursor(cur => {
      let { r, c } = cur;
      if (e.key === 'ArrowLeft') c = Math.max(0, c - 1);
      if (e.key === 'ArrowRight') c = Math.min(colCount - 1, c + 1);
      if (e.key === 'ArrowUp') r = Math.max(0, r - 1);
      if (e.key === 'ArrowDown') r = Math.min(rows.length - 1, r + 1);
      if (e.key === 'Home') c = 0;
      if (e.key === 'End') c = colCount - 1;
      return { r, c };
    });
  };

  const tabIndexOf = (r: number, c: number) => (r === cursor.r && c === cursor.c ? 0 : -1);

  return (
    <div className="cpm-matrix-scroll cpm-matrix-scroll--list">
      <table ref={gridRef} className="cpm-matrix" role="grid" aria-label="Gates by loop" aria-rowcount={total + 2}>
        <thead>
          <tr aria-rowindex={1}>
            <th rowSpan={2} scope="col" className="cpm-matrix__loop">Loop</th>
            {tierGroups.map(g => (
              <th key={g.label} colSpan={g.keys.length} scope="colgroup" className="cpm-matrix__tier">{g.label}</th>
            ))}
            <th rowSpan={2} scope="col" className="cpm-matrix__result">Result</th>
          </tr>
          <tr aria-rowindex={2}>
            {orderedGateKeys.map(k => (
              <th key={k} scope="col" className="cpm-matrix__gate"><abbr title={gateName(k)}>{k}</abbr></th>
            ))}
          </tr>
        </thead>
        <tbody onKeyDown={onKeyDown}>
          {rows.map((row, r) => {
            const selected = selectedLoopId?.toLowerCase() === row.loopId.toLowerCase();
            const stored = storedUnlessShown(row, pageTime);
            const lt = loopTypeOf?.(row.loopId);
            return (
              <tr key={row.loopId} aria-rowindex={start + r + 3} aria-selected={selected}
                className={selected ? 'cpm-matrix__row--selected' : undefined}>
                <th scope="row" className="cpm-matrix__loop">
                  <button type="button" className="cpm-matrix__loop-btn" data-r={r} data-c={0} tabIndex={tabIndexOf(r, 0)}
                    title="Open in the Loop Explorer"
                    onFocus={() => setCursor({ r, c: 0 })} onClick={() => onOpenLoop(row.loopId)}>
                    <strong>{row.loopId}</strong>
                    <span className="cpm-event-row__sub">{serviceName(row)}</span>
                    <LoopTypeSub t={lt} />
                  </button>
                </th>
                {orderedGateKeys.map((k, gi) => {
                  const g = gateMark(row.gates[k], k, inputFlagsOf?.(row.loopId));
                  const c = gi + 1;
                  return (
                    <td key={k} role="gridcell" className="cpm-matrix__cell-td">
                      <button type="button" className={`cpm-matrix__cell cpm-matrix__cell--${g.tone}`}
                        data-r={r} data-c={c} tabIndex={tabIndexOf(r, c)}
                        aria-label={`${row.loopId}, gate ${k} ${gateName(k)}: ${g.label}`}
                        title={`${k} ${gateName(k)}: ${g.word}`}
                        onFocus={() => setCursor({ r, c })}
                        onClick={() => { onSelectLoop(row.loopId); onOpenGate(row.loopId, k); }}>
                        <span aria-hidden data-mark={g.meaning}>{g.glyph}</span>
                      </button>
                    </td>
                  );
                })}
                <td role="gridcell" className="cpm-matrix__result cpm-matrix__result-link">
                  <button type="button" className="cpm-matrix__result-btn" data-r={r} data-c={colCount - 1}
                    tabIndex={tabIndexOf(r, colCount - 1)} title={`Review ${row.loopId} in Investigation`}
                    onFocus={() => setCursor({ r, c: colCount - 1 })}
                    onClick={() => navigate(investigationHref(row.loopId, { kind: windowKind }))}>
                    {lt?.countedOn ? <CountedResult t={lt} windowKind={windowKind} asText /> : diagnosisLabel(row.diagnosis)}
                  </button>
                  {stored && <span className="cpm-event-row__sub cpm-matrix__stored">{stored}</span>}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
};

export default GateMatrixGrid;
