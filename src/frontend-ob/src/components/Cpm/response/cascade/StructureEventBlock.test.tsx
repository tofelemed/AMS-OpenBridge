// @vitest-environment jsdom
// CHG-389 (loop types Phase 6B round 2b): the structure block of a System Response event of a ratio, split range, override or
// feedforward member, and the Phase 5 censor words (split point crossed, not selected, the feedforward moved).
import React from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { StructureEventBlock, structureEventFacts } from './StructureEventBlock';
import { cascadeCodeWord } from './cascadeResponseWords';
import { typeLabel } from '../responseLabels';

afterEach(cleanup);

const facts = (s: Parameters<typeof structureEventFacts>[0]) => structureEventFacts(s).map(f => [f.label, f.value]);

describe('StructureEventBlock', () => {
  it('shows nothing for an event with no structure stamp', () => {
    const { container } = render(<StructureEventBlock result={{ event_id: 'e', cascade: { model: 'INNER' } }} />);
    expect(container.textContent).toBe('');
  });

  it('a split-range event names its valve side, its input and the mode', () => {
    render(<StructureEventBlock result={{ structure: {
      kind: 'SPLIT_RANGE', role: 'MASTER', input: 'CONTROLLER_OUTPUT', side: 'B', own_mode_at_start: 'AUT', own_mode_at_end: 'AUT',
      split_points: { a_closed_at: 50, a_open_at: 100, b_closed_at: 50, b_open_at: 0, dead_band: 2 },
    } }} />);
    expect(screen.getByRole('region', { name: 'Split range' })).toBeTruthy();
    expect(screen.getByText('Controller')).toBeTruthy();
    expect(screen.getByText('Valve B').getAttribute('title')).toMatch(/own model.*Valve A 50–100 % · valve B 50–0 %/);
    expect(screen.getByText('Controller output, per valve side')).toBeTruthy();
    expect(screen.getByText('Automatic → Automatic')).toBeTruthy();
  });

  it('words the other kinds and a missing signal', () => {
    expect(facts({ kind: 'RATIO', role: 'RATIO_SLAVE', model: 'INNER', reference: 'REMOTE', input: 'OWN_OUTPUT' }))
      .toEqual([['Model', 'Inner model · Set point from the ratio'], ['Input', 'Own output']]);
    expect(facts({ kind: 'OVERRIDE', role: 'CANDIDATE', selected_share: 0.6, selector: 'HIGH' }))
      .toEqual([['Selected', '60 % of the event'], ['Selector takes', 'The higher output']]);
    expect(facts({ kind: 'FEEDFORWARD', role: 'SLAVE', ff_moved: true, ff_range_pp: 1.4, ff_band_pp: 0.5 }))
      .toEqual([['Feedforward', 'Moved (1.4 pp)']]);
    expect(facts({ kind: 'OVERRIDE', role: 'CANDIDATE', selected_share: null, reason: 'SELECTED_SIGNAL_MISSING' }))
      .toEqual([['Signals', 'No selected signal']]);
    expect(facts({ kind: 'SPLIT_RANGE', role: 'MASTER', side: null, reason: 'SPLIT_POINTS_MISSING' }))
      .toEqual([['Signals', 'Split points not entered']]);
  });

  it('the Phase 5 censor reasons read in words where the cascade ones do', () => {
    expect(cascadeCodeWord('SPLIT_POINT_CROSSED')).toBe('Crossed the split point');
    expect(cascadeCodeWord('feedforward_moved')).toBe('The feedforward moved');
    expect(cascadeCodeWord('NOT_SELECTED')).toBe('Not selected');
    expect(cascadeCodeWord('CASCADE_NOT_CLOSED')).toBe('Cascade opened');
    expect(cascadeCodeWord('SP_STEP')).toBeNull();
    expect(typeLabel('AT_SPLIT_POINT')).toBe('At the split point');
  });
});
