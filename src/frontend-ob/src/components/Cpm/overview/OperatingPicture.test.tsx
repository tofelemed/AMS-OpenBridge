// @vitest-environment jsdom
// CHG-155 (owner review of Overview): the count of monitored loops is a small note with no ?, the cards carry no change since
// 24 h ago, and the loop state breakdown bar is gone.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { useFleetKpis } from '../kpi/useFleetKpis';
import { OperatingPicture } from './OperatingPicture';

vi.mock('../kpi/useFleetKpis', () => ({ useFleetKpis: vi.fn() }));

const figure = (key: string, label: string, count: number) =>
  ({ key, label, count, denominator: 241, denominatorLabel: 'monitored loops', rule: 'Rule' });
const kpis = {
  monitored: 241, computedAt: '2026-11-08T06:00:00Z',
  kpis: [figure('stale', 'Stale', 165), figure('never-evaluated', 'Never evaluated', 76)],
  segments: [{ key: 'bar-stale', label: 'Stale', count: 165, denominator: 241, denominatorLabel: 'monitored loops', rule: 'r' }],
  states: { assessed: 0, notAssessable: 0, stale: 165, neverEvaluated: 76 },
  notAssessableByReason: [],
  assessed: { acceptable: 0, noFaultLimited: 0, finding: 0, symptomOnly: 0, unrecognised: 0 },
};

beforeEach(() => { vi.mocked(useFleetKpis).mockReturnValue({ data: kpis, isError: false } as never); });
afterEach(cleanup);

const show = () => render(<MemoryRouter><OperatingPicture /></MemoryRouter>);

describe('OperatingPicture', () => {
  it('names the monitored count as a small note, with no ?', () => {
    const { container } = show();
    const note = container.querySelector('.cpm-op__count');
    expect(note?.textContent).toBe('241 loops monitored');
    expect(note?.tagName).not.toMatch(/^H\d$/);
    expect(screen.queryByRole('button', { name: 'Last updated' })).toBeNull();
  });

  it('shows no change since 24 h ago on any card', () => {
    const { container } = show();
    expect(container.textContent).not.toMatch(/\bpp\b/);
    expect(container.querySelector('.cpm-kpicard__delta')).toBeNull();
  });

  it('has no loop state breakdown', () => {
    const { container } = show();
    expect(screen.queryByText('Loop state breakdown')).toBeNull();
    expect(container.querySelector('.cpm-state')).toBeNull();
  });

  it('keeps every card as a link to its drill-down', () => {
    show();
    expect(screen.getAllByRole('link').map(l => new URLSearchParams(l.getAttribute('href')!.split('?')[1]).get('review')))
      .toEqual(['stale', 'never-evaluated']);
  });

  // CHG-455 (owner, 31 Dec 2026: "like showing 0 on the dashboard … it's not good")
  describe('when no loop was judged, or the last picture is old', () => {
    const hour = 3_600_000;
    const full = (over: object = {}) => ({
      ...kpis, basis: { freshSeconds: 3600, windowKind: '12h' }, states: { assessed: 0, notAssessable: 0, stale: 241, neverEvaluated: 0 },
      kpis: [
        { ...figure('acceptable', 'Performing acceptably', 0) }, { ...figure('normal-mode', 'In auto mode', 0), denominator: 0, denominatorLabel: 'loops with a measured mode' },
        { ...figure('oscillating', 'Oscillating', 0), denominator: 0, denominatorLabel: 'assessed loops' }, figure('not-assessable', 'Not assessable', 0), figure('stale', 'Stale', 241),
      ], ...over,
    });
    const card = (label: string) => screen.getByText(label).closest('a')!;
    const valueOf = (label: string) => card(label).querySelector('.cpm-kpicard__value')!.textContent;
    const give = (data: object) => vi.mocked(useFleetKpis).mockReturnValue({ data, isError: false } as never);

    it('shows — on the performance cards, never 0, and keeps the coverage counts', () => {
      give(full({ pictureAt: null }));
      show();
      for (const label of ['Performing acceptably', 'In auto mode', 'Oscillating']) {
        expect(valueOf(label)).toBe('—');
        expect(card(label).textContent).not.toMatch(/0 %/);
        expect(card(label).className).toContain('cpm-kpicard--muted');
        expect(card(label).querySelector('.cpm-kpicard__icon--none')).toBeTruthy();
      }
      expect(valueOf('Not assessable')).toBe('0');
      expect(valueOf('Stale')).toBe('241');
    });

    const lastPicture = (ageMs: number) => full({
      pictureAt: new Date(Date.now() - ageMs).toISOString(), lastPicture: true, performance: { assessed: 200 },
      kpis: [{ ...figure('acceptable', 'Performing acceptably', 150) }, { ...figure('oscillating', 'Oscillating', 9), denominator: 200, denominatorLabel: 'assessed loops' }, figure('stale', 'Stale', 241)],
    });

    it('keeps the numbers and colours of the last picture up to one window length', () => {
      give(lastPicture(3 * hour));
      show();
      expect(valueOf('Oscillating')).toBe('9');
      expect(card('Oscillating').className).toContain('cpm-kpicard--warn');
      expect(card('Performing acceptably').className).toContain('cpm-kpicard--good');
    });

    it('keeps the numbers but drops their colours after it; Stale stays amber', () => {
      give(lastPicture(13 * hour));
      show();
      expect(valueOf('Performing acceptably')).toBe('150');
      for (const label of ['Performing acceptably', 'Oscillating']) {
        expect(card(label).className).toContain('cpm-kpicard--muted');
        expect(card(label).querySelector('.cpm-kpicard__icon--none')).toBeTruthy();
      }
      expect(card('Stale').className).toContain('cpm-kpicard--warn');
      expect(card('Stale').querySelector('.cpm-kpicard__icon--warn')).toBeTruthy();
    });
  });

  // CHG-455: the time beside the 12h / 24h switch and the connection strip already say the service is gone.
  it('keeps the cards alone when a refresh fails, with no error panel above them', () => {
    vi.mocked(useFleetKpis).mockReturnValue({ data: kpis, isError: true, error: new Error('Failed to fetch') } as never);
    const { container } = show();
    expect(screen.queryByText('Operating picture unavailable')).toBeNull();
    expect(container.querySelector('.cpm-op__count')?.textContent).toBe('241 loops monitored');
    expect(screen.getByText('Stale')).toBeTruthy();
  });

  it('shows the error, and not Loading, when there is nothing to keep', () => {
    vi.mocked(useFleetKpis).mockReturnValue({ data: undefined, isError: true, error: new Error('Failed to fetch') } as never);
    const { container } = show();
    expect(screen.getByText('Operating picture unavailable')).toBeTruthy();
    expect(container.textContent).not.toContain('Loading');
  });

  // CHG-456 (owner, 31 Dec 2026): loops with a weaker sign are named beside the number, and open their own list
  describe('+N detected', () => {
    const three = (detected: number | undefined, over: object = {}) => ({
      ...kpis, basis: { freshSeconds: 3600, windowKind: '12h' }, performance: { assessed: 200 }, pictureAt: new Date().toISOString(),
      kpis: [
        { ...figure('oscillating', 'Oscillating', 0), detected }, { ...figure('valve', 'Suspected valve problem', 2), detected },
        { ...figure('effort', 'Excessive actuator effort', 1), detected }, figure('saturated', 'Saturated / at limit', 5),
      ], ...over,
    });
    const give = (data: object) => vi.mocked(useFleetKpis).mockReturnValue({ data, isError: false } as never);
    const root = (label: string) => screen.getByText(label).closest('.cpm-kpicard') as HTMLElement;
    const review = (el: Element | null) => new URLSearchParams(el!.getAttribute('href')!.split('?')[1]).get('review');

    it('stands beside the number of the three cards, each opening its own list', () => {
      give(three(16));
      show();
      const links = screen.getAllByRole('link', { name: /^\+16 detected/ });
      expect(links.map(l => l.textContent)).toEqual(['+16 detected', '+16 detected', '+16 detected']);
      expect(links.map(review)).toEqual(['oscillating-detected', 'valve-detected', 'effort-detected']);
      expect(links[0].getAttribute('aria-label')).toBe('+16 detected: Oscillating');
      expect(links[0].previousElementSibling?.className).toBe('cpm-kpicard__value');
      expect(root('Saturated / at limit').tagName).toBe('A');
    });

    it('keeps the card one link to its own list, never a link in a link, and reached first', () => {
      give(three(16));
      const { container } = show();
      expect(container.querySelector('a a')).toBeNull();
      const [card, detected] = within(root('Oscillating')).getAllByRole('link');
      expect(review(card)).toBe('oscillating');
      expect(review(detected)).toBe('oscillating-detected');
      expect(screen.getByRole('link', { name: 'Oscillating 0' })).toBe(card);
      expect(document.getElementById(card.getAttribute('aria-describedby')!)!.textContent).toContain('0 % of 241');
    });

    it('leaves the tone alone: a 0 card stays muted', () => {
      give(three(16));
      show();
      expect(root('Oscillating').className).toContain('cpm-kpicard--muted');
      expect(root('Suspected valve problem').className).toContain('cpm-kpicard--warn');
      expect(root('Oscillating').querySelector('.cpm-kpicard__also--past')).toBeNull();
    });

    it('is not there with none detected, or from a server that does not send it', () => {
      for (const none of [0, undefined]) {
        give(three(none));
        show();
        expect(screen.queryByText(/detected/)).toBeNull();
        expect(root('Oscillating').tagName).toBe('A');
        cleanup();
      }
    });

    it('is not there beside —, and is grey with the rest when the picture is old', () => {
      give(three(16, { performance: { assessed: 0 } }));
      show();
      expect(screen.queryByText(/detected/)).toBeNull();
      cleanup();
      give(three(16, { pictureAt: new Date(Date.now() - 13 * 3_600_000).toISOString(), lastPicture: true }));
      show();
      expect(root('Suspected valve problem').className).toContain('cpm-kpicard--muted');
      expect(document.querySelectorAll('.cpm-kpicard__also--past')).toHaveLength(3);
    });
  });

  // CHG-177 (owner review, Overview v2): the note and the cards sit on the page grid, with no card around them.
  it('has no card around the note and the cards', () => {
    const { container } = show();
    expect(container.querySelector('.cpm-surface')).toBeNull();
    const cards = container.querySelector('[role="list"][aria-label="Loop KPIs"]')!;
    expect(cards.className).toContain('cpm-ov-cards');
    expect(container.querySelector('.cpm-op__count')!.nextElementSibling).toBe(cards);
  });
});
