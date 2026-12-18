// Test-only (CHG-337): a cascade member's pair assessment and the role defaults the pair tests read.
import type { CpmCascade, RoleDefaults } from '../../../../api/cpm/looptypes';

export const CASCADE: CpmCascade = {
  role: 'MASTER', partner_loop_id: 'LT_FIC10102', dominant_state: 'CLOSED', closed_share: 0.96, samples: 4320,
  state_shares: { CLOSED: 0.96, OPEN: 0.03, UNKNOWN: 0.01, MASTER_MANUAL: 0 },
  link_state: 'OK', link_mismatch_share: 0.02, follow_state: 'NOT_FOLLOWING', follow_outside_share: 0.14, follow_lag_s: 12,
  speed_ratio_state: 'POOR', speed_ratio: 2.4, speed_ratio_basis: 'INTEGRAL_TIME',
  speed_ratio_model_state: 'NOT_RESOLVABLE', speed_ratio_model_reason: 'SAMPLES_TOO_SLOW',
  slave_limited: false, slave_limited_share: 0.01, master_period_s: 300, slave_period_s: null, slave_cycles_alone: 'FALSE',
  who_leads: 'MASTER', who_leads_lag_s: 30, slave_vp_state: 'NO_VP', slave_vp_mismatch_share: null,
  slave_shape_state: 'NOT_EVALUATED', sp_quiet_share: 0.4,
};

export const DEFAULTS: RoleDefaults = {
  contract: 'loop-roles', version: 1, roles: {},
  pair: {
    closed_target_share: { value: 0.95, unit: 'fraction', meaning: 'Cascade closed: the share of the window (SME default, as for normal mode)' },
    cause_min_closed_share: { value: 0.9, unit: 'fraction', meaning: 'Below this no pair cause is claimed (cause rule 2: cascade not closed)' },
    follow_band_pct_of_span: { value: 3, unit: '% of slave span', meaning: 'Slave follows' },
    follow_outside_max_share: { value: 0.1, unit: 'fraction', meaning: 'Most outside' },
    follow_max_lag_s: { value: 600, unit: 's', meaning: 'Longest lag' },
    speed_ratio_good: { value: 4, unit: 'ratio', meaning: 'Good' },
    speed_ratio_preferred: { value: 10, unit: 'ratio', meaning: 'Preferred' },
    speed_ratio_poor_max: { value: 3, unit: 'ratio', meaning: 'Too close' },
  },
};
