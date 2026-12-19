/**
 * CHG-385 (loop types Phase 6B round 2b): the figures of a Phase 5 member's newest result, as rows of label + value (+ the
 * detail for the tooltip), pure so every kind is tested. Read from the engine's `structure` object only (design
 * loop-types-phase5-design.md 5.1); nothing is re-derived. A figure the engine did not send (null / NaN) is left out, so a
 * row never reads "—" beside a real one. Shown by the Explorer's structure view and Window Inspector (one block, one source).
 * CHG-431 (loop types R02 screens, R02 workstream B): "Not enough data to judge this structure" first when the context is
 * missing; ratio basis, expected set point, route residual, tracking error, achieved ratio, limit time; split overlap and
 * capacity-limited time, each valve's demanded travel and its feedback / positioner state; selector switches, dwell, the shared
 * valve's state and an unselected controller's unusable measurement; feedforward clipped time and output travel; and every
 * further structure the loop is in ("Also in"). Each only when the engine sent it.
 */
import type { CpmStructureResult } from '../../../api/cpm/looptypes';
import { pct } from './cascadeWords';
import {
  RATIO_ERROR_WORD, RATIO_LINK_WORD, SELECTOR_WORD, SIGNAL_STATE_WORD, SOURCE_WORD, NOT_SELECTED_HELP, NOT_SELECTED_WORD,
  structureFlagWord, structureReasonWord, valveLine, valveStateTone, POSITION_SOURCE_WORD,
  CONTEXT_HELP, CONTEXT_WORD, RATIO_BASIS_HELP, VALVE_STATE_WORD, structureHeadline,
} from './structureTypeWords';
import { secs } from './cascadeWords';
import { kindWord, roleInLine } from '../registry/structures/structureWords';
import type { LtTone } from './cascadeWords';

export interface FigureRow { key: string; label: string; value: string; title?: string; tone?: LtTone }

const SHOWN_AS_ROW = /^(VALVE_|RATIO_ERROR_HIGH$|RATIO_CHECK_LINK$|RATIO_LOW_WILD_FLOW$|FF_DRIVES_OUTPUT$|SPLIT_POINT_CYCLING$|RATIO_BASIS_NOT_DECLARED$|RATIO_LIMIT_ACTIVE$|SPLIT_CAPACITY_LIMITED$|OVERRIDE_ACTUATOR_FEEDBACK_FAULT$|OVERRIDE_UNSELECTED_PV_INVALID$|OVERRIDE_SELECTOR_CHATTER$|FF_OUTPUT_CLIPPED$)/;
/** CHG-431: an engineering value as the engine sent it, three significant figures. */
const value3 = (v: number | null | undefined) => (num(v) ? String(Number(v.toPrecision(3))) : null);
const pp = (v: number | null | undefined) => (num(v) ? `${v.toFixed(1)} pp` : null);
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
  // CHG-431 (R02 M8): no structure claim without its context; the loop's own figures below still count
  if (s.context_status) add('context', 'Structure', CONTEXT_WORD[s.context_status] ?? s.context_status, CONTEXT_HELP, 'muted');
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
      // CHG-431 (R02 M4): the basis, the three separate checks and the set point limit
      if (s.basis_state === 'NOT_DECLARED') add('basis', 'Ratio basis', 'Not set', RATIO_BASIS_HELP, 'muted');
      add('expected', 'Expected set point', value3(s.expected_sp_mean), 'Ratio × converted wild flow + bias, mean over the judged time.');
      add('route', 'Set point off the expected', value3(s.route_residual_mean), 'Mean of working set point − expected set point.');
      add('tracking', 'Tracking error', value3(s.tracking_error_mean), 'Mean of working set point − PV.');
      add('achieved', 'Achieved ratio', value3(s.achieved_ratio_median), 'Median of controlled flow ÷ converted wild flow.');
      add('limit', 'Set point limit active', share(s.limit_active_share), 'Share of the window the declared set point limit held the set point.');
      add('reverse', 'Wild flow reversed', num(s.reverse_flow_share) && s.reverse_flow_share > 0 ? pct(s.reverse_flow_share) : null);
      break;
    case 'SPLIT_RANGE':
      add('sides', 'Time per side', num(s.side_a_share) || num(s.side_b_share)
        ? `Valve A ${pct(s.side_a_share)} · valve B ${pct(s.side_b_share)} · at the split ${pct(s.at_split_share)}` : null);
      add('cross', 'Split point crossed', num(s.crossings_per_hour) ? `${s.crossings_per_hour.toFixed(1)} per hour` : null,
        (s.flags ?? []).includes('SPLIT_POINT_CYCLING') ? 'Crosses the split point often.' : undefined,
        (s.flags ?? []).includes('SPLIT_POINT_CYCLING') ? 'warn' : undefined);
      // CHG-431 (R02 M10): overlap is its own regime; a capacity limit only when a valve was taken out
      add('overlap', 'Both valves open', num(s.overlap_share) && s.overlap_share > 0 ? pct(s.overlap_share) : null, 'No single valve is blamed while both are open.');
      add('capacity', 'Capacity limited', num(s.capacity_limited_share) && s.capacity_limited_share > 0 ? pct(s.capacity_limited_share) : null,
        'A valve taken out of the split was asked for while the others could give no more.', 'warn');
      for (const v of s.valves ?? []) {
        const tip = [
          v.position_source ? `Position from: ${word(POSITION_SOURCE_WORD, v.position_source)}.` : null,
          v.state === 'FEEDBACK_FAULT' ? `${VALVE_STATE_WORD.FEEDBACK_FAULT}.` : null,
          v.positioner_health === 'INVALID' ? 'Positioner not usable.' : null,
        ].filter(Boolean).join(' ');
        add(`valve-${v.valve}`, `Valve ${v.valve}`, valveLine(v).replace(/^Valve \w+ · /, ''), tip || undefined,
          valveStateTone(v.state) === 'warn' ? 'warn' : undefined);
      }
      add('shape', 'Valve shape', s.dominant_side ? `Judged on valve ${s.dominant_side}` : s.valves?.length ? 'Not judged: both valves worked' : null);
      break;
    case 'OVERRIDE':
      if (s.own_exclusion === 'NOT_SELECTED') add('sel', 'Selected', NOT_SELECTED_WORD, NOT_SELECTED_HELP, 'muted');
      else add('sel', 'Selected', share(s.selected_share), 'Share of the window the selector took this controller’s output.');
      add('selector', 'Selector takes', word(SELECTOR_WORD, s.selector));
      // CHG-431 (R02 H7 / L4): the selector's switching and the shared valve, judged once
      add('switches', 'Selector switches', num(s.selector_switches)
        ? `${s.selector_switches}${num(s.switches_per_hour) ? ` · ${s.switches_per_hour.toFixed(1)} per hour` : ''}` : null,
        num(s.min_dwell_s) ? `Shortest stay ${secs(s.min_dwell_s)}.` : undefined,
        (s.flags ?? []).includes('OVERRIDE_SELECTOR_CHATTER') ? 'warn' : undefined);
      add('actuator', 'Shared valve', s.actuator_state ? word(VALVE_STATE_WORD, s.actuator_state) : null,
        [s.actuator_owner_loop_id ? `Judged once, on ${s.actuator_owner_loop_id}.` : null,
          num(s.actuator_residual_mean_pp) ? `Mean offset ${s.actuator_residual_mean_pp.toFixed(1)} pp.` : null].filter(Boolean).join(' ') || undefined,
        valveStateTone(s.actuator_state) === 'warn' ? 'warn' : undefined);
      if ((s.flags ?? []).includes('OVERRIDE_UNSELECTED_PV_INVALID'))
        add('unselected', 'Unselected controller', 'Measurement not usable', 'Not a tuning issue: its transmitter needs a look before it can take over.', 'warn');
      break;
    case 'FEEDFORWARD':
      add('explained', 'Output from the feedforward', share(s.ff_explained_share), 'Share of the output movement the feedforward part explains.');
      add('quiet', 'Feedforward quiet', share(s.ff_quiet_share), 'Valve shape is judged only while the feedforward part is quiet.');
      add('factor', 'Effort without feedforward', num(s.feedback_effort_factor) ? `× ${s.feedback_effort_factor.toFixed(2)}` : null,
        'Effort is judged on the feedback part: the factor scales the whole-output effort.');
      // CHG-431 (R02 M11): clipped output left out of the split; output travel apart
      add('clipped', 'Output at a limit', num(s.clipped_share) && s.clipped_share > 0 ? pct(s.clipped_share) : null,
        'Left out of the feedforward split: at a limit the output is not the controller’s own.');
      add('travel', 'Output travel', pp(s.op_travel_pp), num(s.feedback_travel_pp) ? `Of which feedback part ${pp(s.feedback_travel_pp)}.` : undefined);
      break;
    default: break;
  }
  // each fact once: a flag whose figure is already a row is not repeated as a note
  const notes = (s.flags ?? []).filter(f => !SHOWN_AS_ROW.test(f)).map(structureFlagWord);
  if (notes.length) add('notes', 'Notes', notes.join(' · '));
  // CHG-431 (R02 M8): every further structure the loop is in, its kind, role and newest headline
  for (const [i, o] of (s.others ?? []).entries()) {
    const h = structureHeadline(o);
    add(`other-${i}`, 'Also in', [o.kind ? `${kindWord(o.kind)}${o.role ? ` · ${roleInLine(o.kind, o.role)}` : ''}` : null, h?.word].filter(Boolean).join(' · '),
      h?.help, h?.tone === 'warn' ? 'warn' : undefined);
  }
  return rows;
}
