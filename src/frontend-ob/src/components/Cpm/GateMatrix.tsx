'use client';

/**
 * The Performance list (U3): one set of rows, two views. Findings (default) names the checks behind each
 * result; the gate matrix shows all 17 gates as marks. The Findings / Gate matrix toggle rides the URL
 * (`?view=matrix`), so a link opens the view it was copied from.
 *
 * This component owns what both views share: the toolbar's filters, the sort, the 15-row page and the empty states.
 * CHG-156: the view toggle sits in the page's panel head; the symbol key lives in How to read only.
 * It no longer defaults to every loop: "Needs attention" is the first row set, because at fleet scale most rows have
 * no verdict yet. "Not evaluated" stays one choice away, since "why has my loop not been judged?" is a real question.
 * A gate cell opens the gate's dialog; the page owns that dialog and the selected-loop band (`band`, above the table).
 * CHG-377 (loop types): `loopTypeOf` adds the role / normal-mode line, the "Counted on <partner>" result and its Result band; a
 * loop counted on its partner is not in "Needs attention" (the pair's problem shows once).
 */
import React from 'react';
import type { CpmHeatmapLoop } from '../../api/cpmApi';
import { Pagination } from '../../ui/forms/Pagination';
import { useDebounce } from '../../hooks/useDebounce';
import { EmptyState } from './shared';
import { filterCounts, filterRows, isJudged, type MatrixView, type RowFilter } from './gateStatus';
import { GateMatrixChecks } from './GateMatrixChecks';
import { GateMatrixGrid } from './performance/GateMatrixGrid';
import { MatrixToolbar } from './performance/MatrixToolbar';
import { sortLoops, type LoopSort } from './performance/loopSort';
import type { ShownTime } from './storedResult';
import { RESULT_BAND_WORD, resultBandOf, type PerfLoopType, type ResultBand } from './performance/perfLoopTypes';

const PAGE_SIZE = 15;

/** Shareable part of the filter; the free-text box stays local (see below). */
export interface MatrixScope { mode: RowFilter; gate: string | null }

export interface GateMatrixProps {
  loops: CpmHeatmapLoop[];
  orderedGateKeys: string[];
  tierGroups: { label: string; keys: string[] }[];
  filter: MatrixScope;
  onFilterChange: (next: Partial<MatrixScope>) => void;
  page: number;
  onPageChange: (page: number) => void;
  selectedLoopId: string | null;
  onSelectLoop: (loopId: string) => void;
  /** The loop cell: open the loop hub (a route, push). */
  onOpenLoop: (loopId: string) => void;
  onOpenGate: (loopId: string, gate: string) => void;
  windowKind: string;
  /** Fleet total from the summary endpoint, so the footer can name the shortfall. */
  fleetTotal?: number | null;
  /** CHG-066: the loop's effective input flags; a pass judged without one of its inputs reads "Pass on available data". */
  inputFlagsOf?: (loopId: string) => string[];
  view?: MatrixView;
  sort: LoopSort;
  onSortChange: (sort: LoopSort) => void;
  /** The server's ranking, for the control error and priority sorts. */
  rank?: ReadonlyMap<string, number>;
  /** CHG-131: a filter of the page's own, in the same row. */
  toolbarStart?: React.ReactNode;
  /** The selected-loop band, above the table. */
  band?: React.ReactNode;
  /** CHG-377: a loop's role, declared normal mode and whether its problem is counted on its partner (absent: a single loop). */
  loopTypeOf?: (loopId: string) => PerfLoopType | undefined;
  /** CHG-455: the time the page shows beside its switch; a row names its stored time only when it is another one. */
  pageTime?: ShownTime;
}

export const GateMatrix: React.FC<GateMatrixProps> = ({
  loops, orderedGateKeys, tierGroups, filter, onFilterChange, page, onPageChange, selectedLoopId, onSelectLoop,
  onOpenLoop, onOpenGate, windowKind, fleetTotal, inputFlagsOf, view = 'checks', sort, onSortChange, rank,
  toolbarStart, band, loopTypeOf, pageTime,
}) => {
  // The text box and the result filter are deliberately NOT in the URL: the box churns one history entry per keystroke
  // and nobody shares "loops matching FIC-0". Mode and gate are, because "show me everything failing G1" is the link
  // an engineer pastes.
  const [qDraft, setQDraft] = React.useState('');
  const q = useDebounce(qDraft, 250);
  const [result, setResult] = React.useState<ResultBand | ''>('');
  const effective = React.useMemo(() => ({ ...filter, q }), [filter, q]);
  const bandOfRow = React.useCallback((r: CpmHeatmapLoop) => resultBandOf(r, loopTypeOf?.(r.loopId)), [loopTypeOf]);
  // CHG-377: a loop whose problem is counted on its partner is judged, but the pair's problem needs attention once - on the
  // loop it is counted on - so it leaves the "Needs attention" set (and its count); Evaluated and All keep it
  const counted = React.useCallback((r: CpmHeatmapLoop) => !!loopTypeOf?.(r.loopId)?.countedOn, [loopTypeOf]);

  const counts = React.useMemo(() => {
    const c = filterCounts(loops, orderedGateKeys);
    const pairOnce = filterRows(loops.filter(counted), orderedGateKeys, { mode: 'attention', gate: null, q: '' }).length;
    return { ...c, attention: c.attention - pairOnce };
  }, [loops, orderedGateKeys, counted]);
  const bands = React.useMemo(() => {
    const present = new Set(loops.map(bandOfRow));
    return (Object.keys(RESULT_BAND_WORD) as ResultBand[]).filter(b => present.has(b));
  }, [loops, bandOfRow]);
  // a scope change can remove the chosen band from the list: drop the filter, so none stays on unseen
  React.useEffect(() => { if (result && !bands.includes(result)) setResult(''); }, [result, bands]);
  const rows = React.useMemo(() => {
    const filtered = filterRows(loops, orderedGateKeys, effective)
      .filter(r => !result || bandOfRow(r) === result)
      .filter(r => effective.mode !== 'attention' || !counted(r));
    return sortLoops(filtered, sort, rank);
  }, [loops, orderedGateKeys, effective, result, sort, rank, bandOfRow, counted]);

  const pageCount = Math.max(1, Math.ceil(rows.length / PAGE_SIZE));
  const safePage = Math.min(Math.max(1, page), pageCount);
  React.useEffect(() => {
    if (safePage !== page) onPageChange(safePage);
  }, [safePage, page, onPageChange]);

  const start = (safePage - 1) * PAGE_SIZE;
  const visible = rows.slice(start, start + PAGE_SIZE);
  // CHG-156: no "Showing 1–15 of n" line (the row filter and the pager carry it); a short matrix still says so
  const shortfall = fleetTotal != null && fleetTotal > loops.length
    ? `The matrix serves the first ${loops.length} of ${fleetTotal} loops in scope.` : null;

  const judged = React.useMemo(() => loops.some(isJudged), [loops]);   // CHG-455: no all clear when no loop was evaluated

  const back = () => onPageChange(1);   // a new row set invalidates the page number
  const showAll = () => { setQDraft(''); setResult(''); onFilterChange({ mode: 'all', gate: null }); };

  return (
    <>
      <MatrixToolbar mode={filter.mode} counts={counts}
        onModeChange={mode => { onFilterChange({ mode }); }}
        bands={bands} band={result} onBandChange={b => { setResult(b); back(); }}
        conditionFilter={toolbarStart} gate={filter.gate} onClearGate={() => onFilterChange({ gate: null })}
        query={qDraft} onQueryChange={v => { setQDraft(v); back(); }}
        sort={sort} onSortChange={onSortChange} />
      <span className="cpm-sr-only" aria-live="polite">{`${rows.length} ${rows.length === 1 ? 'loop' : 'loops'}`}</span>
      {shortfall && <p className="cpm-op__basis">{shortfall}</p>}

      {band}

      {rows.length === 0 ? (
        <EmptyState
          title={filter.mode !== 'attention' ? 'No loops match' : judged ? 'No loop needs attention' : 'No result to review'}
          copy={
            q && fleetTotal != null && fleetTotal > loops.length
              ? `No match among the ${loops.length} loops loaded — the matrix serves the first ${loops.length} of ${fleetTotal} in scope, so this loop may be beyond them. Narrow the plant scope.`
              : filter.gate || q || result
                ? 'Clear the gate, result or text filter to widen the view.'
                : filter.mode === 'attention' && judged
                  ? 'Every evaluated loop passed its gates in this window.'
                  : undefined
          }
          action={filter.gate || q || result || filter.mode !== 'all' ? { label: 'Show all loops', onClick: showAll } : undefined}
        />
      ) : (
        <>
          {view === 'checks' ? (
            <GateMatrixChecks rows={visible} orderedGateKeys={orderedGateKeys} selectedLoopId={selectedLoopId} windowKind={windowKind}
              onSelectLoop={onSelectLoop} onOpenLoop={onOpenLoop} onOpenGate={onOpenGate} inputFlagsOf={inputFlagsOf} loopTypeOf={loopTypeOf}
              pageTime={pageTime} />
          ) : (
            <GateMatrixGrid rows={visible} start={start} total={rows.length} orderedGateKeys={orderedGateKeys} tierGroups={tierGroups}
              selectedLoopId={selectedLoopId} windowKind={windowKind}
              resetKey={`${safePage}|${filter.mode}|${filter.gate}|${q}|${result}|${sort}`}
              onSelectLoop={onSelectLoop} onOpenLoop={onOpenLoop} onOpenGate={onOpenGate} inputFlagsOf={inputFlagsOf} loopTypeOf={loopTypeOf}
              pageTime={pageTime} />
          )}

          {pageCount > 1 && (
            <div className="cpm-matrix-pager">
              <Pagination page={safePage} pageCount={pageCount} onChange={onPageChange} />
            </div>
          )}
        </>
      )}
    </>
  );
};

export default GateMatrix;
