/**
 * CHG-338 (loop types Phase 6B round 1, plan 5.2 "Gate Configuration: settings per role; applies to: cascade slaves"):
 * /cpm/config/roles, a READ-ONLY sub-page of Gate Configuration ("‹ Gate Configuration" keeps the header's plant scope). One
 * card per role a confirmed structure uses now (cascade master, cascade slave): who it applies to, its normal mode, how each
 * check counts, and its note; the pair limits with value and unit (meaning on hover; fixed in this release, said in the ?);
 * the roles of the later structure types listed as not used yet. Nothing here is a Gate Configuration setting: these values
 * come from one fixed file shared with the engine. A cplm-api without the read answers 404: one muted line.
 */
import React, { useMemo } from 'react';
import { useSearchParams } from 'react-router-dom';
import { useRoleDefaults } from '../../../hooks/useLoopRelations';
import { Toggletip } from '../../../ui/Toggletip';
import { QueryError } from '../shared';
import { Section, Note } from '../registry/detail/Section';
import { Kv, LtPill } from '../registry/looptypes/LtParts';
import { normalModeWord } from '../registry/structures/structureWords';
import { CONFIG_BASE, scoped } from './configRoutes';
import { SubPageHead } from './SubPageHead';
import { checkWord, pairMeaning, pairValue, pairWord, roleViews, RULE_HELP, ruleWord, type RoleView } from './roleWords';
import '../registry/looptypes/looptypes.css';

export const ROLE_PAGE_TITLE = 'Settings per role';
const modeText = (m: string | null) => (m ? normalModeWord(m) : '—');

const RoleCard: React.FC<{ r: RoleView }> = ({ r }) => (
  <Section title={r.title}>
    <Kv label="Applies to">{r.appliesTo}</Kv>
    <Kv label="Normal mode">{modeText(r.normalMode)}</Kv>
    {r.checks.map(c => (
      <Kv key={c.check} label={checkWord(c.check)}>
        <span title={RULE_HELP[c.rule]} className={c.rule === 'OFF' ? 'lt-muted' : undefined}>{ruleWord(c.rule)}</span>
      </Kv>
    ))}
    {r.note && <Note>{r.note}</Note>}
  </Section>
);

/** A later role in one row: who, its normal mode, and the checks that will be off for it once it can be confirmed. */
const laterOff = (r: RoleView): string => {
  const off = r.checks.filter(c => c.rule === 'OFF').map(c => checkWord(c.check));
  return off.length ? off.join(', ') : 'None decided yet';
};

export const RoleSettingsPage: React.FC = () => {
  const [params] = useSearchParams();
  const q = useRoleDefaults();
  const views = useMemo(() => roleViews(q.data?.roles), [q.data]);
  const now = views.filter(v => v.inUse);
  const later = views.filter(v => !v.inUse);
  const pair = Object.entries(q.data?.pair ?? {});
  const missing = (q.error as { status?: number } | null)?.status === 404;

  return (
    <div className="cpm-screen cpm-config-workspace">
      <SubPageHead backHref={scoped(CONFIG_BASE, params)} backLabel="Gate Configuration" title={ROLE_PAGE_TITLE}
        lead="For loops in a confirmed control structure. A loop in no structure is judged as before."
        pills={<LtPill tone="muted" title="These values are fixed in this release. They cannot be changed here.">Read only</LtPill>} />
      {q.isLoading && <p className="cpm-copy">Loading…</p>}
      {q.isError && (missing
        ? <p className="lt-note" role="status">Settings per role are not available yet.</p>
        : <QueryError title="Settings per role unavailable" error={q.error} retry={() => void q.refetch()} />)}
      {q.data && (
        <div className="cpm-reg-detail">
          {now.map(r => <RoleCard key={r.key} r={r} />)}
          {pair.length > 0 && (
            <Section title="Pair limits" wide help={(
              <Toggletip variant="how-to" label="Pair limits">
                <p>The limits used to judge the two loops of a cascade together. Fixed in this release: they cannot be edited.</p>
                <p>Hover a limit to read what it means.</p>
              </Toggletip>
            )}>
              <table className="lt-mini">
                <thead><tr><th>Limit</th><th>Value</th></tr></thead>
                <tbody>
                  {pair.map(([k, v]) => (
                    <tr key={k}>
                      <td title={pairMeaning(v.meaning) || undefined}>{pairWord(k)}</td>
                      <td data-label="Value" className="cpm-nowrap">{pairValue(v)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </Section>
          )}
          {later.length > 0 && (
            <Section title="Other structure types" wide end={<LtPill tone="muted">Not used yet</LtPill>}>
              <Note>These structures cannot be confirmed in this release, so their loops are judged as single loops.</Note>
              <table className="lt-mini">
                <thead><tr><th>Applies to</th><th>Normal mode</th><th>Checks off when used</th></tr></thead>
                <tbody>
                  {later.map(r => (
                    <tr key={r.key}>
                      <td>{r.appliesTo}</td>
                      <td data-label="Normal mode">{modeText(r.normalMode)}</td>
                      <td data-label="Checks off when used">{laterOff(r)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </Section>
          )}
        </div>
      )}
    </div>
  );
};

export default RoleSettingsPage;
