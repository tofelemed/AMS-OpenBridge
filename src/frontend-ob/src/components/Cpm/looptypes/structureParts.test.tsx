// @vitest-environment jsdom
/**
 * CHG-384 / CHG-385 (loop types Phase 6B round 2b): the Phase 5 words, the result figures and the loop header for a ratio,
 * split range, override and feedforward member (badge + partner links from the structure list, the state chip from the
 * newest result's `structure` object, nothing when the object is absent).
 */
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ControlStructure } from '../../../api/cpm/structures';
import type { CpmStructureResult } from '../../../api/cpm/looptypes';
import { LoopStructureHeader } from './LoopStructureHeader';
import { structureFigureRows } from './structureFigures';
import { structureFlagWord, structureHeadline, structureReasonWord } from './structureTypeWords';

const S = (id: string, kind: string, members: Array<[string, string]>): ControlStructure => ({
  structureId: id, kind, name: id, status: 'CONFIRMED', validFrom: '2026-12-01T00:00:00Z', createdBy: 'admin',
  createdAt: '2026-12-01T00:00:00Z', updatedAt: '2026-12-01T00:00:00Z',
  members: members.map(([loopId, role]) => ({ loopId, role })),
} as ControlStructure);

const structures = [
  S('r', 'RATIO', [['LT_FIC20101', 'RATIO_SLAVE'], ['LT_FIC20102', 'WILD_FLOW']]),
  S('s', 'SPLIT_RANGE', [['LT_PIC30101', 'MASTER']]),
  S('o', 'OVERRIDE', [['LT_PIC40101', 'CANDIDATE'], ['LT_FIC40102', 'CANDIDATE']]),
  S('f', 'FEEDFORWARD', [['LT_TIC50101', 'SLAVE'], ['LT_FIC50102', 'FF_INPUT']]),
];
const results = vi.hoisted(() => ({ byLoop: {} as Record<string, unknown> }));

vi.mock('../../../api/cpm/structures', () => ({ listStructures: () => Promise.resolve(structures) }));
vi.mock('../../../api/cpm/gates', () => ({
  getLatestGates: (loopId: string) => Promise.resolve({ windowEnd: '2026-12-19T06:00:00Z', structure: results.byLoop[loopId] ?? null }),
}));

afterEach(() => { cleanup(); results.byLoop = {}; });

const renderIt = (loopId: string) => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <MemoryRouter initialEntries={[`/cpm/explorer?loop=${loopId}`]}><LoopStructureHeader loopId={loopId} onLoop={() => {}} /></MemoryRouter>
  </QueryClientProvider>,
);

describe('LoopStructureHeader, Phase 5 kinds', () => {
  it.each([
    ['LT_FIC20101', 'Ratio · ratio loop', 'LT_FIC20102', { kind: 'RATIO', signal_state: 'OK', ratio_error_state: 'HIGH', ratio_error_outside_share: 0.3 }, 'Ratio error high'],
    ['LT_PIC40101', 'Override · competing loop', 'LT_FIC40102', { kind: 'OVERRIDE', signal_state: 'OK', selected_share: 0.82 }, 'Selected 82 %'],
    ['LT_TIC50101', 'Feedforward · corrected loop', 'LT_FIC50102', { kind: 'FEEDFORWARD', signal_state: 'OK', ff_explained_share: 0.4 }, 'Feedforward 40 % of the output'],
  ])('%s: badge, partner link and the state chip', async (loopId, badge, partner, structure, chip) => {
    results.byLoop[loopId] = structure;
    renderIt(loopId);
    expect(await screen.findByText(badge)).toBeTruthy();
    expect(screen.getByRole('link', { name: partner })).toBeTruthy();
    expect(await screen.findByText(chip)).toBeTruthy();
  });

  it('a split-range controller alone: badge with no partner; a stuck valve is the chip', async () => {
    results.byLoop.LT_PIC30101 = { kind: 'SPLIT_RANGE', signal_state: 'OK', valves: [{ valve: 'A', state: 'VP_FOLLOWS' }, { valve: 'B', state: 'STUCK' }] };
    renderIt('LT_PIC30101');
    expect(await screen.findByText('Split range · controller')).toBeTruthy();
    expect(screen.queryByRole('link')).toBeNull();
    expect(await screen.findByText('Valve B: stuck')).toBeTruthy();
  });

  it('no chip when the newest result carries no structure object', async () => {
    renderIt('LT_FIC20101');
    expect(await screen.findByText('Ratio · ratio loop')).toBeTruthy();
    await new Promise(r => setTimeout(r, 30));
    expect(screen.queryByTestId('structure-state')).toBeNull();
  });
});

describe('Phase 5 words and figures', () => {
  it('heads a result in one word: not selected is muted, missing signals say so', () => {
    expect(structureHeadline({ kind: 'OVERRIDE', signal_state: 'OK', own_exclusion: 'NOT_SELECTED' })).toMatchObject({ word: 'Not selected', tone: 'muted' });
    expect(structureHeadline({ kind: 'RATIO', signal_state: 'NOT_CONFIGURED', reason: 'WILD_FLOW_OR_RATIO_MISSING' }))
      .toMatchObject({ word: 'Not set up: judged as a single loop', tone: 'muted', help: 'No wild flow or no ratio.' });
    expect(structureHeadline({ kind: 'SPLIT_RANGE', signal_state: 'OK', dominant_side: 'A', valves: [] })?.word).toBe('Valve A worked');
    expect(structureHeadline(null)).toBeNull();
  });

  it('words reasons and flags, falling back to the code', () => {
    expect(structureReasonWord('SELECTED:LT_FIC40102')).toBe('The selector chose LT_FIC40102');
    expect(structureFlagWord('VALVE_B_VP_NOT_FOLLOWING')).toBe('Valve B: does not follow its demand');
    expect(structureFlagWord('VALVE_SHAPE_ON_VALVE_A')).toBe('Valve shape judged on valve A');
    expect(structureFlagWord('NEW_CODE')).toBe('NEW_CODE');
  });

  it('lists the ratio and feedforward figures, leaving out what the engine did not send', () => {
    const ratio: CpmStructureResult = {
      kind: 'RATIO', signal_state: 'PARTIAL', wild_flow_source: 'PARTNER_LOOP', ratio_source: 'SETTING', ratio_setting: 1.8,
      ratio_error_state: 'OK', ratio_link_state: 'CHECK_RATIO_LINK', low_wild_flow_share: 0.12, flags: ['RATIO_CHECK_LINK', 'OVERRIDE_SWITCHED'],
    };
    expect(structureFigureRows(ratio).map(r => [r.label, r.value])).toEqual([
      ['Signals', 'Some signals missing'], ['Wild flow from', 'The wild flow loop'], ['Ratio from', 'The structure setting'],
      ['Ratio error', 'Within the band'], ['Set point link', 'Check the ratio link'], ['Wild flow very low', '12 %'],
      ['Notes', 'The selector switched'],
    ]);
    const ff: CpmStructureResult = { kind: 'FEEDFORWARD', signal_state: 'OK', ff_explained_share: 0.45, ff_quiet_share: null, feedback_effort_factor: 0.62 };
    expect(structureFigureRows(ff).map(r => [r.label, r.value])).toEqual([
      ['Output from the feedforward', '45 %'], ['Effort without feedforward', '× 0.62'],
    ]);
    expect(structureFigureRows(undefined)).toEqual([]);
  });
});
