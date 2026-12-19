// @vitest-environment jsdom
// CHG-378 (loop types Phase 6B round 2a): a cascade pair episode names its cause loop and the loop(s) it affects, once; the list
// filtered by the affected loop says so; the close reason COUNTED_ON_PARTNER reads in plain words naming the partner.
import React from 'react';
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { setActiveZone } from '../../../cpa/activeZone';
import type { CpmEventFrame } from '../../../api/cpmApi';
import { COUNTED_ON_HELP, countedOnWord, episodePair, loopFilterHref, pairRowLine } from './eventPair';
import { availabilityCopy, closeReasonWord, conditionView } from './eventsState';
import { EpisodeList } from './EpisodeList';
import { EpisodePairFacts } from './EventPairLine';

beforeAll(() => setActiveZone('UTC'));
afterEach(cleanup);

const frame = (over: Partial<CpmEventFrame> = {}): CpmEventFrame => ({
  id: 41, loop_id: 'LT_FIC10102', window_kind: '12h', family: 'FINAL_ELEMENT_NONLINEARITY',
  opened_at: '2026-12-19T07:45:00Z', closed_at: null, peak_diagnosis: 'SUSPECTED_FINAL_ELEMENT_NONLINEARITY',
  peak_confidence: 1, last_diagnosis: null, last_confidence: null, severity: null, window_count: 1,
  ack_state: 'UNACKNOWLEDGED', acked_by: null, acked_at: null, shelve_until: null, note: null,
  calculation_version: null, dynamics_profile_version: null, availability_state: 'OBSERVED',
  condition_state: 'OPEN', result_revision: 1, qualified_support_ms: null, close_reason: null,
  shelf_state: 'NONE', shelved_by: null, shelved_at: null, shelve_reason: null, ...over,
} as CpmEventFrame);

const pair = (over: Partial<NonNullable<CpmEventFrame['pair']>> = {}): CpmEventFrame['pair'] => ({
  structureId: 's1', cause: 'SLAVE_VALVE', causeLoopId: 'LT_FIC10102', affectedLoopIds: ['LT_TIC10101'],
  partnerLoopId: 'LT_TIC10101', thisLoopRole: 'CAUSE', ...over,
});

describe('episodePair (pure)', () => {
  it('is null for an episode that is not a pair problem', () => {
    expect(episodePair(frame())).toBeNull();
  });
  it('names the cause in words, the cause loop and the affected loop', () => {
    const v = episodePair(frame({ pair: pair() }))!;
    expect(v).toMatchObject({ cause: 'Slave valve', causeLoop: 'LT_FIC10102', affected: ['LT_TIC10101'], affectedHere: false, countedOn: 'LT_FIC10102' });
    expect(pairRowLine(v)).toBe('Cause LT_FIC10102 · affects LT_TIC10101');
    expect(v.help).toBe('One problem of the cascade with LT_TIC10101. It is listed once, on LT_FIC10102; the other loop shows the same episode.');
  });
  it('a cause of the pair as a whole names no loop', () => {
    const v = episodePair(frame({ pair: pair({ cause: 'TOO_CLOSE_IN_SPEED', causeLoopId: 'LT_TIC10101' }) }))!;
    expect(v.causeLoop).toBeNull();
    expect(pairRowLine(v)).toBe('Master and slave too close in speed · affects LT_TIC10101');
  });
  it('marks a list filtered by the affected loop', () => {
    expect(episodePair(frame({ pair: pair({ thisLoopRole: 'AFFECTED' }) }))!.affectedHere).toBe(true);
  });
  it('keeps the page and its filters when switching the loop filter', () => {
    expect(loopFilterHref('/cpm/events', '?filter=all&loop=LT_TIC10101&event=41', 'LT_FIC10102'))
      .toBe('/cpm/events?filter=all&loop=LT_FIC10102&event=41');
  });
});

describe('close reason COUNTED_ON_PARTNER', () => {
  const closed = (p?: CpmEventFrame['pair']) =>
    frame({ closed_at: '2026-12-19T09:00:00Z', condition_state: 'CLOSED', close_reason: 'COUNTED_ON_PARTNER', pair: p });
  it('names the partner when known, else says the partner loop', () => {
    expect(countedOnWord(closed(pair()))).toBe('Counted on LT_TIC10101');
    expect(closeReasonWord(closed())).toBe('Counted on the partner loop');
    expect(conditionView(closed(pair())).label).toBe('Closed · Counted on LT_TIC10101');
    expect(availabilityCopy(closed())).toBe(COUNTED_ON_HELP);
  });
  it('leaves the other close reasons as they were', () => {
    expect(conditionView(frame({ closed_at: 'x', condition_state: 'CLOSED', close_reason: 'RECOVERED' })).label).toBe('Closed · recovered');
  });
});

describe('Loop Events list and panel', () => {
  it('a pair row gains one line under the episode id; a standalone row gains nothing', () => {
    render(<MemoryRouter><EpisodeList events={[frame({ pair: pair() }), frame({ id: 42, loop_id: 'FIC10301' })]} selectedId={undefined} now={0} onSelect={() => {}} /></MemoryRouter>);
    const lines = screen.getAllByTestId('episode-pair');
    expect(lines.map(l => l.textContent)).toEqual(['Cause LT_FIC10102 · affects LT_TIC10101']);
    expect(lines[0].getAttribute('title')).toContain('Slave valve.');
    expect(screen.getByRole('button', { name: /FIC10301/ }).textContent).not.toContain('Cause');
  });
  it('a row listed for its affected loop says the same: cause and affected loop', () => {
    render(<MemoryRouter><EpisodeList events={[frame({ pair: pair({ thisLoopRole: 'AFFECTED' }) })]} selectedId={undefined} now={0} onSelect={() => {}} /></MemoryRouter>);
    expect(screen.getByTestId('episode-pair').textContent).toBe('Cause LT_FIC10102 · affects LT_TIC10101');
  });
  it('the panel gains Cause and Affected; each loop shows its own episodes on this page', () => {
    const Probe = () => { const l = useLocation(); return <output data-testid="loc">{l.pathname + l.search}</output>; };
    render(<MemoryRouter initialEntries={['/cpm/events?filter=all&loop=LT_TIC10101&event=41']}>
      <EpisodePairFacts event={frame({ pair: pair({ thisLoopRole: 'AFFECTED' }) })} /><Probe />
    </MemoryRouter>);
    const labels = [...document.querySelectorAll('.cpm-kv__label')].map(l => l.textContent?.trim());
    expect(labels).toEqual(['Cause', 'Affected']);
    expect(screen.getByText('Slave valve')).toBeTruthy();
    fireEvent.click(screen.getByRole('link', { name: 'LT_FIC10102' }));
    expect(screen.getByTestId('loc').textContent).toBe('/cpm/events?filter=all&loop=LT_FIC10102&event=41');
  });
  it('the panel shows nothing for a standalone episode', () => {
    const { container } = render(<MemoryRouter><EpisodePairFacts event={frame()} /></MemoryRouter>);
    expect(container.textContent).toBe('');
  });
});
