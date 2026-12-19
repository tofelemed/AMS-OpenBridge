/**
 * CHG-385 (loop types Phase 6B round 2b): the figures of a Phase 5 member's newest result, as rows of label + value (+ the
 * detail for the tooltip), pure so every kind is tested. Read from the engine's `structure` object only (design
 * loop-types-phase5-design.md 5.1); nothing is re-derived. A figure the engine did not send (null / NaN) is left out, so a
 * row never reads "—" beside a real one. Shown by the Explorer's structure view and Window Inspector (one block, one source).
 */
import type { CpmStructureResult } from '../../../api/cpm/looptypes';
import { pct } from './cascadeWords';
import {
  RATIO_ERROR_WORD, RATIO_LINK_WORD, SELECTOR_WORD, SIGNAL_STATE_WORD, SOURCE_WORD, NOT_SELECTED_HELP, NOT_SELECTED_WORD,
  structureFlagWord, structureReasonWord, valveLine, valveStateTone, POSITION_SOURCE_WORD,
} from './structureTypeWords';
import type { LtTone } from './cascadeWords';

export interface FigureRow { key: string; label: string; value: string; title?: string; tone?: LtTone }

const SHOWN_AS_ROW = /^(VALVE_|RATIO_ERROR_HIGH$|RATIO_CHECK_LINK$|RATIO_LOW_WILD_FLOW$|FF_DRIVES_OUTPUT$|SPLIT_POINT_CYCLING$)/;
const num = (v: number | null | undefined): v is number => typeof v === 'number' && Number.isFinite(v);
const share = (v: number | null | undefined) => (num(v) ? pct(v) : null);
const word = (table: Record<string, string>, code: string | null | undefined) => (code ? table[code] ?? code : null);

/** The rows of one result; [] when there is no structure object. */
export function structureFigureRows(s: CpmStructureResult | null | undefined): FigureRow[] {
  if (!s) return [];
  const rows: FigureRow[] = [];
  const add = (key: string, label: string, value: string | null, title?: string, tone?: LtTone) => {
    if (value !== null && value !== '') rows.push({ key, label, value, title, tone });
  };
  if (s.signal_state && s.signal_state !== 'OK') {
    add('signals', 'Signals', SIGNAL_STATE_WORD[s.signal_state] ?? s.signal_state, structureReasonWord(s.reason) ?? undefined,
      s.signal_state === 'PARTIAL' ? 'warn' : 'muted');
  }
  switch (s.kind) {
    case 'RATIO':
      add('wild', 'Wild flow from', word(SOURCE_WORD, s.wild_flow_source));
      add('ratio', 'Ratio from', word(SOURCE_WORD, s.ratio_source), num(s.ratio_setting) ? `Ratio setting ${s.ratio_setting}.` : undefined);
      add('error', 'Ratio error', word(RATIO_ERROR_WORD, s.ratio_error_state),
        share(s.ratio_error_outside_share) ? `Outside the band ${share(s.ratio_error_outside_share)} of the judged time.` : undefined,
        s.ratio_error_state === 'HIGH' ? 'warn' : undefined);
      add('link', 'Set point link', word(RATIO_LINK_WORD, s.ratio_link_state), 'Set point against ratio × wild flow.',
        s.ratio_link_state === 'CHECK_RATIO_LINK' ? 'warn' : undefined);
      add('low', 'Wild flow very low', share(s.low_wild_flow_share), 'Share of the window with no ratio error judged.');
      break;
    case 'SPLIT_RANGE':
      add('sides', 'Time per side', num(s.side_a_share) || num(s.side_b_share)
        ? `Valve A ${pct(s.side_a_share)} · valve B ${pct(s.side_b_share)} · at the split ${pct(s.at_split_share)}` : null);
      add('cross', 'Split point crossed', num(s.crossings_per_hour) ? `${s.crossings_per_hour.toFixed(1)} per hour` : null,
        (s.flags ?? []).includes('SPLIT_POINT_CYCLING') ? 'Crosses the split point often.' : undefined,
        (s.flags ?? []).includes('SPLIT_POINT_CYCLING') ? 'warn' : undefined);
      for (const v of s.valves ?? []) {
        add(`valve-${v.valve}`, `Valve ${v.valve}`, valveLine(v).replace(/^Valve \w+ · /, ''),
          v.position_source ? `Position from: ${word(POSITION_SOURCE_WORD, v.position_source)}.` : undefined,
          valveStateTone(v.state) === 'warn' ? 'warn' : undefined);
      }
      add('shape', 'Valve shape', s.dominant_side ? `Judged on valve ${s.dominant_side}` : s.valves?.length ? 'Not judged: both valves worked' : null);
      break;
    case 'OVERRIDE':
      if (s.own_exclusion === 'NOT_SELECTED') add('sel', 'Selected', NOT_SELECTED_WORD, NOT_SELECTED_HELP, 'muted');
      else add('sel', 'Selected', share(s.selected_share), 'Share of the window the selector took this controller’s output.');
      add('selector', 'Selector takes', word(SELECTOR_WORD, s.selector));
      break;
    case 'FEEDFORWARD':
      add('explained', 'Output from the feedforward', share(s.ff_explained_share), 'Share of the output movement the feedforward part explains.');
      add('quiet', 'Feedforward quiet', share(s.ff_quiet_share), 'Valve shape is judged only while the feedforward part is quiet.');
      add('factor', 'Effort without feedforward', num(s.feedback_effort_factor) ? `× ${s.feedback_effort_factor.toFixed(2)}` : null,
        'Effort is judged on the feedback part: the factor scales the whole-output effort.');
      break;
    default: break;
  }
  // each fact once: a flag whose figure is already a row is not repeated as a note
  const notes = (s.flags ?? []).filter(f => !SHOWN_AS_ROW.test(f)).map(structureFlagWord);
  if (notes.length) add('notes', 'Notes', notes.join(' · '));
  return rows;
}
