/**
 * api/cpm/gates — the gate matrix (gates/latest, gate history). Split out of ../cpmApi.ts in
 * v2.5 (1E.2) for the file-size rule; ../cpmApi.ts re-exports everything here, so existing
 * imports keep working. New code imports from './cpm'.
 */
import { apiJson } from '../apiFetch';
import { CPM_BASE as BASE } from './base';
import type { CpmVerdictV2 } from './verdict';
import type { CpmStoredResult } from './storedResult';
import type { CpmCascade, CpmCascadeCompact, CpmHealthLanes, CpmStructureResult, GateEligibility, NormalModeDetailRaw } from './looptypes';
import { g15StatusFor } from '../../components/Cpm/vocabulary';

// ── Gates & KPIs (U1/U3/U5/U8) ──────────────────────────────────────────────

export interface CpmGateCell {
  key: string;
  name: string;
  tier: 'short' | 'long' | 'fusion';
  status: string;
  reason: string | null;
  /** v2.5 (2E.3, R13): the immutable method run this cell IS; null on pre-v2.5 rows (nothing immutable to open). */
  methodRunId?: string | null;
}

/** 2026-09-17 audit F4: a companion window named beside a served matrix (the last verdict, or the newest window). */
export interface CpmWindowReference {
  windowKind: string;
  windowStart: string | null;
  windowEnd: string | null;
  diagnosis: string | null;
  severity: string | null;
  confidence: number | null;
  ageMs: number | null;
  insufficientEvidenceReason: string | null;
  methodRunIds: Record<string, string>;
  computedAt: string;
}

/** CHG-226: gates/latest may serve the loop's last stored result (`lastStored`, `resultAt`, `updatingSince`; absent = not stored). */
export interface CpmGateMatrix extends CpmStoredResult {
  /** 'newest' (default: the loop's newest evaluated window) or 'verdict' (?prefer=verdict). */
  served?: 'newest' | 'verdict';
  /** The newest OLDER real verdict when the served row is a newer window without one; null otherwise. */
  lastVerdict?: CpmWindowReference | null;
  /** With ?prefer=verdict: the newer window the verdict row is not. */
  newestWindow?: CpmWindowReference | null;
  loopId: string;
  windowKind: string;
  windowStart: string | null;
  windowEnd: string | null;
  /** CHG-234: when a backfill recalculated this result (ISO); absent or null otherwise. */
  recalculatedAt?: string | null;
  sampleCount: number | null;
  diagnosis: string | null;
  severity: string | null;
  confidence: number | null;
  gates: CpmGateCell[];
  /** v2.5 (2E.3): gate -> method run id of this row (sibling runs of the same window); empty on pre-v2.5 rows. */
  methodRunIds?: Record<string, string>;
  bundleHash?: string | null;
  resultRevision?: number | null;
  observabilityFlags: string[];
  familyDisqualifiers: string[];
  hasPeerLinks: boolean;
  insufficientEvidenceReason: string | null;
  /** v2.5 (2G.1, NR-016): {G5|G6|G12: {state, reason, detail}} - what the acquisition grid lets each method claim (served, typed here for the workbench). */
  methodEligibility?: Record<string, { state: string; reason: string | null; detail: string | null }> | null;
  /** All numeric payload fields (family scores, freeze index, shape metrics, …). */
  metrics: Record<string, number>;
  narrative: {
    selectedFamily: string | null;
    statusReason: string | null;
    recommendation: string | null;
  };
  /** v2.5 (1E.2): observations / hypotheses / fault-scoped confirmation; `legacy` on pre-v2.5 rows. */
  verdictV2: CpmVerdictV2;
  /** CHG-330 (loop types): the pair assessment of a confirmed cascade member; null / absent on every other loop. */
  cascade?: CpmCascade | null;
  /** CHG-384 (Phase 5): the engine's structure object of a ratio / split range / override / feedforward member; absent until
   * cplm-api passes it through (as it does `cascade`), and on every other loop. */
  structure?: CpmStructureResult | null;
  /** CHG-330: the declared normal mode the window was judged against (normal_mode_pct is in metrics); null when none. */
  normalMode?: string | null;
  /**
   * CHG-433 (R02 workstream D): per-gate eligibility, the normal-mode detail, the statistics basis (TIME for irregular updates,
   * observed_time_s in metrics), a cascade master's OP travel meaning and (CHG-432) the window's health lanes. Absent until
   * cplm-api passes them through (as it does `cascade`); the screens read them through looptypes/r02Read, which also takes the
   * snake-case payload names.
   */
  eligibility?: GateEligibility | null;
  normalModeDetail?: NormalModeDetailRaw | null;
  statBasis?: string | null;
  opTravelMeaning?: string | null;
  healthLanes?: CpmHealthLanes | null;
  metadata: {
    schemaVersion: number | null;
    calculationVersion: string | null;
    dynamicsProfileVersion: string | null;
    dynamicsClass: string | null;
    profileSource: string | null;
    calculationSource: string | null;
    replayId: string | null;
    sourceCommit: string | null;
    jarSha256: string | null;
    contractVersion: string | null;
    computedAt: string;
  };
}

/** CHG-092 (SME 2 #6): G15 shows the diagnosis band (rows before the engine's CHG-094 said SUSPECTED for every band). */
export function withBandG15<T extends { diagnosis?: string | null; gates?: Array<{ key: string; status: string | null }> }>(m: T): T {
  if (!m?.gates) return m;
  return { ...m, gates: m.gates.map(g => (g.key === 'G15' ? { ...g, status: g15StatusFor(m.diagnosis, g.status) } : g)) };
}

export const getLatestGates = (loopId: string, windowKind = '12h', signal?: AbortSignal) =>
  apiJson<CpmGateMatrix>(
    `${BASE}/loops/${encodeURIComponent(loopId)}/gates/latest?windowKind=${windowKind}`, { signal }).then(withBandG15);

/**
 * v2.5 workbench: one evaluated window as the picker sees it - the identity, the verdict, the 17
 * statuses / reasons / run ids and the flags (~0.5 KB; `GET …/gates?projection=summary`). A window
 * without run ids predates v2.5 and cannot be opened in the workbench.
 */
export interface CpmWindowSummary {
  /** CHG-102 Phase 3: where the row was read: `postgres`, or `historian` beyond the Postgres window (a summary, no run ids). */
  source?: string | null;
  loopId: string;
  windowKind: string;
  windowStart: string | null;
  windowEnd: string;
  sampleCount: number | null;
  diagnosis: string | null;
  severity: string | null;
  confidence: number | null;
  gates: Array<{ key: string; status: string | null; reason: string | null; methodRunId: string | null }>;
  methodRunIds: Record<string, string>;
  bundleHash: string | null;
  resultRevision: number | null;
  observabilityFlags: string[];
  familyDisqualifiers: string[];
  insufficientEvidenceReason: string | null;
  methodEligibility: Record<string, { state: string; reason: string | null; detail: string | null }> | null;
  /** CHG-139: good_error_pct, auto_pct, mae and saturation_pct, only those the window stored (older windows keep them too). */
  metrics?: Record<string, number>;
  /** CHG-330 (loop types): the window's cascade state, role, partner and cause; null / absent outside a confirmed cascade. */
  cascade?: CpmCascadeCompact | null;
  /** CHG-433 (R02 M9): per-gate eligibility, once cplm-api passes it on the summary; absent otherwise. */
  eligibility?: GateEligibility | null;
  computedAt: string;
  jarSha256: string | null;
}

/** `from` and `to` bound the window END, so a range reaches back past the 14 days of full rows (CHG-139). */
export interface WindowSummaryOptions { from?: string; to?: string; limit?: number; includeInsufficient?: boolean }

/** Every evaluated window of the loop, newest first; `to` pages backwards from the oldest loaded window. */
export const getWindowSummaries = (loopId: string, windowKind = '12h', opts: WindowSummaryOptions = {}, signal?: AbortSignal) => {
  const params = new URLSearchParams({ windowKind, limit: String(opts.limit ?? 100), projection: 'summary', includeInsufficient: String(opts.includeInsufficient ?? true) });
  if (opts.from) params.set('from', opts.from);
  if (opts.to) params.set('to', opts.to);
  return apiJson<{ loopId: string; windowKind: string; count: number; projection: string; windows: CpmWindowSummary[] }>(
    `${BASE}/loops/${encodeURIComponent(loopId)}/gates?${params.toString()}`, { signal })
    .then(r => ({ ...r, windows: r.windows.map(withBandG15) }));
};

export const getGateHistory = (
  loopId: string, windowKind = '12h', from?: string, to?: string, limit = 100, signal?: AbortSignal, includeInsufficient = false,
  /** CHG-066: LIVE results only (server default); 'ANY' also returns REPLAY / SHADOW rows (the Replay page). */
  purpose: 'LIVE' | 'ANY' = 'LIVE',
) => {
  const params = new URLSearchParams({ windowKind, limit: String(limit) });
  if (purpose !== 'LIVE') params.set('purpose', purpose);
  if (includeInsufficient) params.set('includeInsufficient', 'true');
  if (from) params.set('from', from);
  if (to) params.set('to', to);
  return apiJson<{ loopId: string; windowKind: string; count: number; windows: CpmGateMatrix[] }>(
    `${BASE}/loops/${encodeURIComponent(loopId)}/gates?${params.toString()}`, { signal })
    .then(r => ({ ...r, windows: r.windows.map(withBandG15) }));
};
