// CHG-085: what each Overview KPI carries. CHG-155: the change since 24 h ago is no longer shown, so it is not computed.
import { describe, expect, it } from 'vitest';
import { KPI_META, kpiIconTone } from './kpiMeta';
import { KPI_WHY } from './kpiProof';
import { KPI_GROUPS } from './fleetKpiView';

describe('Overview KPI metadata (CHG-085)', () => {
  it('every Overview KPI has an icon, a formula and a threshold', () => {
    for (const key of KPI_GROUPS.flatMap(g => g.keys)) {
      const m = KPI_META[key];
      expect(m, key).toBeDefined();
      expect(m!.formula.length, key).toBeGreaterThan(10);
    }
  });

  // CHG-456: the lists behind "+N detected"
  it('gives a detected list the icon of its card, and its own rule', () => {
    for (const [detected, card] of [['oscillating-detected', 'oscillating'], ['valve-detected', 'valve'], ['effort-detected', 'effort']] as const) {
      expect(KPI_META[detected]!.Icon).toBe(KPI_META[card]!.Icon);
      expect(KPI_META[detected]!.threshold({} as never)).toBe('Detected: score 35 to 74, or found in one window so far');
      expect(KPI_META[detected]!.formula).toBe(KPI_META[card]!.formula.replace('{SUSPECTED, CONFIRMED}', '{DETECTED, CLASSIFIED}'));
      expect(kpiIconTone({ key: detected, count: 1 })).toBe(kpiIconTone({ key: card, count: 1 }));
      expect(KPI_WHY[detected]).toBe('An early sign: not counted on the card until it becomes a finding.');
    }
  });

  it('states the effort limit on the scaled movement', () => {
    expect(KPI_META.effort!.threshold({} as never)).toBe('Suspected or confirmed: valve movement ≥ 6 × the PV movement, in % of range');
  });
});
