// CHG-430..434 (loop types R02 screens): the plain words and readers for the R02 engine results - the cascade cause and its
// evidence, the pair measures, the Phase 5 structure figures, instrument health, gate eligibility, the normal-mode detail,
// time-weighted figures, a cascade master's slave demand, and the episode close reasons. A record from before R02 reads as before.
import { describe, expect, it } from 'vitest';
import type { CpmCascade, CpmStructureResult } from '../../../api/cpm/looptypes';
import type { LoopKpis } from '../../../api/cpm/loopKpis';
import type { FleetKpiRow } from '../../../api/cpm/fleetKpis';
import type { CpmEventFrame } from '../../../api/cpmApi';
import { CASCADE, DEFAULTS } from '../calc/pair/pairFixtures';
import { pairViews } from '../calc/pair/pairMeasures';
import { pairCauseOf } from '../pairEvidence/pairWords';
import { pvMaskRow } from '../pairEvidence/usePvMaskRow';
import { loopKpiCards } from '../kpi/loopKpiView';
import { contextText } from '../kpi/kpiProof';
import { availabilityCopy, conditionView } from '../events/eventsState';
import { episodePair } from '../events/eventPair';
import { contextOfMatrix, metricAvailability } from '../metricAvailability';
import { codeLabel } from '../vocabulary';
import { loopKpiR02 } from '../explorer/summary/LoopKpiCards';
import { eligibleTimeText, excludedTimeRows, independentIssueText, pairCauseText, pairCauseTip, speedEvidenceTip, speedUnavailableWord } from './cascadeEvidenceWords';
import {
  conditionsText, eligibilityText, healthCensorWord, isNotSupported, isSlaveDemand, maskSpanDetail, normalModeDetailTip, statBasisNote,
} from './r02Words';
import { eligibilityMapOf, laneOf, normalModeDetailRawOf, observedTimeOf, opTravelMeaningOf, pvMaskSpansOf, statBasisOf } from './r02Read';
import { maskSegments } from './stateSegments';
import { structureFigureRows } from './structureFigures';
import { structureHeadline } from './structureTypeWords';

const unresolved: CpmCascade = {
  ...CASCADE, cause: 'SLAVE_LIMITED_OR_NOT_FOLLOWING', cause_loop_id: 'LT_FIC10102', unresolved: true,
  observations: ['SLAVE_NOT_FOLLOWING', 'SLAVE_AT_LIMIT'],
  hypotheses: [
    { cause: 'SUPPLY_OR_CAPACITY', loop_id: 'LT_FIC10102', status: 'CANDIDATE', supporting: ['SLAVE_AT_LIMIT'], contradicting: [] },
    { cause: 'SLAVE_VALVE', loop_id: 'LT_FIC10102', status: 'CANDIDATE', supporting: ['VALVE_SHAPE_ONLY'], contradicting: ['NO_VALID_VP'] },
  ],
};

describe('cascade cause and evidence (CHG-430)', () => {
  it('an unresolved cause lists its candidates and names no loop; the tooltip says what was seen and each candidate', () => {
    expect(pairCauseText(unresolved)).toBe('Not decided — possible causes: supply or capacity, slave valve');
    const v = pairCauseOf(unresolved, 'LT_TIC10101')!;
    expect(v.cause).toBe('Not decided — possible causes: supply or capacity, slave valve');
    expect(v.causeLoop).toBeNull();
    expect(v.reason).toContain('Seen: Slave not following; Slave at a limit.');
    expect(v.reason).toContain('Slave valve on LT_FIC10102 (possible): valve shape only; against: no usable valve position.');
    expect(pairCauseTip({ ...CASCADE }, 'Because.')).toBe('Because.');
  });

  it('without hypotheses (a compact copy) the at-a-limit observation still reads "not decided"', () => {
    expect(pairCauseText({ cause: 'SLAVE_LIMITED_OR_NOT_FOLLOWING', unresolved: null, hypotheses: null, cause_loop_id: 'X' } as never))
      .toMatch(/^Not decided — slave at a limit or not following/);
  });

  it('a firm cause keeps its loop, and a second, separate issue is said once with its loop', () => {
    const v = pairCauseOf({ ...CASCADE, cause: 'SLAVE_VALVE', cause_loop_id: 'LT_FIC10102', independent_cause: 'SLAVE_TUNING', independent_cause_loop_id: 'LT_TIC10101' } as CpmCascade, 'LT_TIC10101')!;
    expect(v.causeLoop).toBe('LT_FIC10102');
    expect(v.independent).toMatch(/^Also: /);
    expect(v.independent).not.toContain('LT_TIC10101');
    expect(v.independentLoop).toBe('LT_TIC10101');
    expect(independentIssueText({ independent_cause: null })).toBeNull();
  });

  it('speed: method and authority in words; unavailable says why and is never a fault', () => {
    expect(speedUnavailableWord('MASTER_TI_MISSING_OR_ZERO')).toBe('Master: integral time missing or zero');
    expect(speedUnavailableWord('NO_ELIGIBLE_TIME')).toBe('No usable time in the window');
    expect(speedEvidenceTip({ speed_estimation_method: 'TI_PROXY', speed_evidence_authority: 'PROVISIONAL', speed_model_quality: null, speed_unavailable_reason: null }))
      .toBe('Estimated from the integral times. An indication only: it cannot confirm a cause.');
    expect(speedEvidenceTip({ speed_estimation_method: null } as never)).toBeNull();
  });

  it('eligible time and the time left out by reason, largest first', () => {
    expect(eligibleTimeText({ eligible_duration_s: 11520, eligible_segments: 2 })).toBe('3.2 h in 2 pieces');
    expect(eligibleTimeText({ eligible_duration_s: null } as never)).toBeNull();
    expect(excludedTimeRows({ excluded_durations_s: { DATA_GAP: 60, SLAVE_INPUT_INVALID: 900, STATE_OPEN: 0 } }))
      .toEqual([{ label: 'Left out: slave measurement not usable', value: '15.0 min' }, { label: 'Left out: data gap', value: '60 s' }]);
  });
});

describe('pair measures with R02 fields (CHG-430)', () => {
  const view = (id: string, c: CpmCascade) => pairViews(c, DEFAULTS).find(v => v.id === id)!;

  it('a link mismatch counts as bad', () => {
    expect(view('pair-link', { ...CASCADE, link_state: 'UNEXPLAINED_DEMAND_MISMATCH' }).result).toMatchObject({ word: 'Demand does not match', tone: 'warn' });
  });

  it('a valve shape alone is muted; sticking confirmed by several checks is a warning', () => {
    expect(view('pair-shape', { ...CASCADE, slave_shape_state: 'SHAPE_FOUND' }).result).toMatchObject({ word: 'Valve shape seen, not confirmed', tone: 'muted' });
    expect(view('pair-shape', { ...CASCADE, slave_shape_state: 'STICTION_QUALIFIED' }).result.tone).toBe('warn');
  });

  it('speed from the integral times only reads "possibly too close", and unavailable is a note, not a fault', () => {
    const prov = view('pair-speed', { ...CASCADE, speed_estimation_method: 'TI_PROXY', speed_evidence_authority: 'PROVISIONAL' });
    expect(prov.result).toMatchObject({ word: 'Possibly too close', tone: 'muted' });
    expect(prov.inputs).toContainEqual({ label: 'Method', value: 'Estimated from the integral times' });
    expect(prov.inputs.find(i => i.label === 'Basis')).toBeUndefined();
    const none = view('pair-speed', { ...CASCADE, speed_estimation_method: 'UNAVAILABLE', speed_unavailable_reason: 'SLAVE_TI_DISABLED' });
    expect(none.result).toMatchObject({ word: 'Unavailable', tone: 'muted' });
    expect(none.note).toBe('Slave: integral action switched off. Not a fault.');
  });

  it('a check a bad signal stopped says so; the dynamics list the usable time', () => {
    const c: CpmCascade = { ...CASCADE, inhibited_checks: ['SLAVE_FOLLOW'], eligible_duration_s: 3600, eligible_segments: 1 };
    expect(view('pair-follow', c).result).toMatchObject({ word: 'Not checked: measurement not usable', tone: 'muted' });
    expect(view('pair-follow', c).inputs).toContainEqual({ label: 'Usable time', value: '60.0 min' });
    expect(view('pair-cycles', c).result.word).not.toBe('Not checked: measurement not usable');
  });

  it('a record from before R02 reads as before', () => {
    expect(view('pair-speed', CASCADE).result).toEqual({ word: 'Too close', tone: 'warn' });
    expect(view('pair-follow', CASCADE).inputs.find(i => i.label === 'Usable time')).toBeUndefined();
  });
});

describe('structure figures with R02 fields (CHG-431)', () => {
  const base = (over: Partial<CpmStructureResult>): CpmStructureResult => ({ kind: 'SPLIT_RANGE', role: 'SPLIT_CONTROLLER', ...over } as CpmStructureResult);

  it('missing structure context is said first; a valve feedback fault is a warning, not a sticking valve', () => {
    const rows = structureFigureRows(base({ context_status: 'INSUFFICIENT_STRUCTURE_CONTEXT',
      valves: [{ valve: 'A', state: 'FEEDBACK_FAULT', feedback_fault: true } as never] }));
    expect(rows[0]).toMatchObject({ key: 'context', value: 'Not enough data to judge this structure', tone: 'muted' });
    const a = rows.find(r => r.key === 'valve-A')!;
    expect(a.tone).toBe('warn');
    expect(a.title).toContain('not a sticking valve');
    expect(structureHeadline(base({ context_status: 'INSUFFICIENT_STRUCTURE_CONTEXT' }))).toMatchObject({ tone: 'muted' });
  });

  it('a ratio without a declared basis is not judged; each further membership is listed', () => {
    const rows = structureFigureRows({ kind: 'RATIO', role: 'RATIO_CONTROLLER', basis_state: 'NOT_DECLARED',
      others: [{ kind: 'OVERRIDE', role: 'OVERRIDE_CONTROLLER' } as CpmStructureResult] } as CpmStructureResult);
    expect(rows.find(r => r.key === 'basis')).toMatchObject({ value: 'Not set', tone: 'muted' });
    expect(rows.find(r => r.key === 'other-0')?.label).toBe('Also in');
  });

  it('no structure object, no rows', () => {
    expect(structureFigureRows(null)).toEqual([]);
  });
});

describe('instrument health (CHG-432)', () => {
  const span = { from_ms: 1000, to_ms: 5000, condition: 'INVALID', reason: 'PV_INVALID', device_id: 'LT_TT10101',
    conditions: ['F_AFFECTS_SIGNAL', 'MAINTENANCE'], diagnostics: ['F-112 (F): sensor break'] };
  const row = { health_lanes: { simulation_coverage: 'NOT_VERIFIED', pv_mask: { excluded: [span, { ...span, from_ms: 6000, to_ms: 7000, condition: 'FUNCTION_CHECK' }] },
    lanes: { PV: { fail_share: 0.1, conditions: ['F_AFFECTS_SIGNAL'] }, 'VP#POSITIONER#LT_FV10102': { fail_share: 0 } } } };

  it('censor reasons and device conditions in plain words, worst first', () => {
    expect(healthCensorWord('PV_FUNCTION_CHECK:LT_TT10101')).toBe('PV transmitter in function check (LT_TT10101)');
    expect(healthCensorWord('SOMETHING_ELSE')).toBeNull();
    expect(conditionsText(['F_AFFECTS_SIGNAL', 'MAINTENANCE', 'F_AFFECTS_SIGNAL'])).toBe('Failure on this signal · Maintenance request');
  });

  it('the excluded PV spans become band segments with the exact device text; simulation only as a tooltip note', () => {
    expect(pvMaskSpansOf(row)).toHaveLength(2);
    const segs = maskSegments(pvMaskSpansOf(row), { from: 0, to: 6500 }, 'NOT_VERIFIED');
    expect(segs.map(s => [s.label, s.tone, s.startMs, s.endMs])).toEqual([['PV not usable', 'bad', 1000, 5000], ['PV in function check', 'warn', 6000, 6500]]);
    expect(segs[0].detail).toContain('F-112 (F): sensor break.');
    expect(segs[0].detail).toContain('Simulation not verified');
    expect(maskSpanDetail(span as never, null)).not.toContain('Simulation');
    expect(pvMaskRow(row, { from: 0, to: 10_000 })).toMatchObject({ key: 'pv-mask', name: 'PV left out' });
    expect(pvMaskRow({}, { from: 0, to: 10_000 })).toBeNull();
  });

  it('lanes are found by signal, the primary key or a role#kind#device key', () => {
    expect(laneOf(row.health_lanes as never, 'PV')?.fail_share).toBe(0.1);
    expect(laneOf(row.health_lanes as never, 'vp')?.fail_share).toBe(0);
    expect(laneOf(null, 'PV')).toBeNull();
  });
});

describe('gate eligibility, normal mode, time weighting, slave demand (CHG-433)', () => {
  it('a not-evaluated metric is "—" with the reason, never 0; not supported reads so', () => {
    const ctx = contextOfMatrix({ diagnosis: 'NO_CALL', gates: [], observabilityFlags: [], familyDisqualifiers: [],
      eligibility: { G7: { status: 'INSUFFICIENT_DATA', reason: 'NO_VP' } } } as never);
    expect(metricAvailability(ctx, 'stiction_score', null)).toMatchObject({ short: '—', reason: 'Not enough data: no valve position mapped' });
    expect(isNotSupported('LOOP_CLASS_NOT_SUPPORTED')).toBe(true);
    expect(isNotSupported('NOT_SUPPORTED_BY_RECALCULATION')).toBe(false);
    expect(codeLabel('NOT_SUPPORTED')).toBe('Not supported yet');
    expect(eligibilityText({ status: 'NOT_APPLICABLE', reason: 'NOT_APPLICABLE' })).toBe('Not applicable');
  });

  it('reads the R02 gate fields under either name', () => {
    const snake = { eligibility: { G4: { status: 'NOT_APPLICABLE' } }, normal_mode_detail: { basis: 'TIME' }, stat_basis: 'TIME',
      op_travel_meaning: 'SLAVE_DEMAND_MOVEMENT', metrics: { observed_time_s: 7200 } };
    const camel = { normalModeDetail: { basis: 'SAMPLES' }, statBasis: 'SAMPLES', opTravelMeaning: null };
    expect(eligibilityMapOf(snake)).toEqual({ G4: { status: 'NOT_APPLICABLE' } });
    expect(normalModeDetailRawOf(snake)?.basis).toBe('TIME');
    expect(normalModeDetailRawOf(camel)?.basis).toBe('SAMPLES');
    expect([statBasisOf(snake), opTravelMeaningOf(snake), observedTimeOf(snake)]).toEqual(['TIME', 'SLAVE_DEMAND_MOVEMENT', 7200]);
    expect([statBasisOf(null), opTravelMeaningOf(camel), observedTimeOf({})]).toEqual([null, null, null]);
  });

  it('the normal-mode tooltip says required, known and unknown time; no duty means no verdict', () => {
    expect(normalModeDetailTip({ known_pct: 0.92, unknown_pct: 0.1, residence: { AUTO: 0.82, UNKNOWN: 0.1, MAN: 0.08 }, required_duty: null } as never))
      .toBe('No required duty is set for this loop, so there is no verdict. Normal mode 92 % of the time with a known mode. Mode unknown for 10 % of the window. Time per mode: AUTO 82 %, unknown 10 %, MAN 8 %.');
    expect(normalModeDetailTip({ requiredDuty: 'CONTINUOUS', requiredPct: 0.97, knownPct: null, basis: 'TIME' } as never))
      .toBe('Normal mode 97 % of the required time with a known mode. Weighted by time: the values arrive irregularly, so each holds until the next one.');
    expect(normalModeDetailTip({ basis: 'TIME' } as never, { basisNote: false })).not.toContain('Weighted');
    expect(normalModeDetailTip(null)).toBeNull();
  });

  it('the time-weighted note only for irregular data; slave demand for a cascade master', () => {
    expect(statBasisNote('SAMPLES', 100)).toBeNull();
    expect(statBasisNote('TIME', 11520)).toBe('Weighted by time: the values arrive irregularly, so each holds until the next one. Observed 3.2 h.');
    expect(isSlaveDemand('SLAVE_DEMAND_MOVEMENT')).toBe(true);
    expect(isSlaveDemand(null, 'MASTER')).toBe(true);
    expect(isSlaveDemand(null, 'SLAVE')).toBe(false);
  });

  const K = {
    loopId: 'LT_TIC10101', windowKind: '12h', computedAt: '', reference: '', span: { pvMin: 0, pvMax: 200, pvUnit: 'C' },
    current: { windowEnd: '2026-12-18T12:00:00Z', diagnosis: 'NO_CALL', limitSource: 'REGISTRY',
      values: { auto_pct: 0.98, good_error_pct: 0.7, mae: 4, travel_per_day: 300 }, gates: { G1: 'PASS', G4: 'PASS' } },
    previous: null,
  } as unknown as LoopKpis;

  it('loop KPI cards: a cascade master names its travel "Slave demand movement"; the notes join the tooltips of the same window', () => {
    const matrix = { windowEnd: '2026-12-18T12:00:00Z', cascade: { role: 'MASTER' }, stat_basis: 'TIME', metrics: { observed_time_s: 3600 },
      normal_mode_detail: { basis: 'TIME', known_pct: 0.98, required_duty: null } } as never;
    const extras = loopKpiR02(matrix, K.current!.windowEnd);
    const cards = Object.fromEntries(loopKpiCards(K, extras).map(c => [c.key, c]));
    expect(cards.travel.label).toBe('Slave demand movement');
    expect(cards.travel.title).toContain('not valve movement');
    expect(cards.service.title).toContain('Normal mode 98 %');
    expect(cards.service.title?.match(/Weighted by time/g)).toHaveLength(1);
    expect(cards['good-error'].title).toContain('Observed 60.0 min');
    // another window: the role still holds, the window-bound notes do not
    expect(loopKpiR02(matrix, '2026-12-18T00:00:00Z')).toEqual({ normalModeTip: null, statNote: null, slaveDemand: true });
  });

  it('a standalone loop: the cards are exactly as before', () => {
    expect(loopKpiCards(K, loopKpiR02(null, K.current!.windowEnd))).toEqual(loopKpiCards(K));
    expect(loopKpiCards(K).find(c => c.key === 'travel')?.label).toBe('OP travel');
  });

  it('KPI drill-down: a cascade master says slave demand movement', () => {
    const row = (role: string | null): FleetKpiRow => ({ loopId: 'X', state: 'Assessed', outcome: 'Finding', windowKind: '12h',
      deciding: { label: '', value: null, threshold: null, unit: '', comparator: '', measured: false },
      inputs: { travelPerDay: 300 }, pair: role ? { role } : null } as FleetKpiRow);
    expect(contextText(row('MASTER'), 'effort')).toBe('slave demand movement 300 %/day');
    expect(contextText(row(null), 'effort')).toBe('OP travel 300 %/day');
  });
});

describe('episodes (CHG-434)', () => {
  const frame = (over: Partial<CpmEventFrame>): CpmEventFrame => ({
    id: 1, loop_id: 'LT_FIC10102', window_kind: '12h', family: 'OSCILLATION', opened_at: '2026-12-15T00:00:00Z', closed_at: '2026-12-16T00:00:00Z',
    peak_diagnosis: 'SUSPECTED_OSCILLATION', peak_confidence: 0.8, last_diagnosis: null, last_confidence: null, severity: 'HIGH', window_count: 2,
    ack_state: 'UNACKNOWLEDGED', acked_by: null, acked_at: null, shelve_until: null, note: null, calculation_version: null,
    dynamics_profile_version: null, availability_state: 'OBSERVED', condition_state: 'CLOSED', result_revision: 1, qualified_support_ms: 0,
    close_reason: null, shelf_state: 'NONE', shelved_by: null, shelved_at: null, shelve_reason: null, ...over,
  } as CpmEventFrame);

  it('the new close reasons in plain words, each saying it is not a recovery', () => {
    expect(conditionView(frame({ close_reason: 'DEVICE_REPLACED' })).label).toBe('Closed · device replaced');
    expect(availabilityCopy(frame({ close_reason: 'DIAGNOSIS_CORRECTED' }))).toMatch(/Not a recovery/);
    expect(availabilityCopy(frame({ close_reason: 'DEVICE_DECOMMISSIONED' }))).toMatch(/taken out of service/);
  });

  it('a valve episode recovers only with the valve moving; any other family reads as before', () => {
    expect(availabilityCopy(frame({ close_reason: 'RECOVERED', family: 'STICTION' }))).toMatch(/valve moved/);
    expect(availabilityCopy(frame({ close_reason: 'RECOVERED' }))).toBe('Closed by an evaluable, fault-free result with enough qualified support.');
  });

  it('"slave at a limit or not following" names no cause loop', () => {
    const v = episodePair({ loop_id: 'LT_TIC10101', pair: { cause: 'SLAVE_LIMITED_OR_NOT_FOLLOWING', causeLoopId: 'LT_FIC10102', affectedLoopIds: ['LT_FIC10102'] } } as never)!;
    expect(v.causeLoop).toBeNull();
    expect(v.affected).toEqual(['LT_FIC10102']);
  });
});
