/**
 * CHG-338 (loop types Phase 6B round 1): one line on a loop's Gate Configuration page (Values in use) when the loop is a member
 * of a CONFIRMED cascade: its role, its partner, and that the role's settings apply on top of the values below, with a link to
 * the read-only Settings per role. Read from the one shared structure list (useLoopMembership); a loop in no confirmed cascade,
 * a failed or missing read, and the wait show nothing, so such a loop's page looks exactly as before.
 */
import React from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useLoopMembership } from '../../../hooks/useLoopRelations';
import { roleShort } from '../registry/structures/structureWords';
import { rolesPath, scoped } from './configRoutes';
import '../registry/looptypes/looptypes.css';

export const RoleDefaultsLine: React.FC<{ loopId: string }> = ({ loopId }) => {
  const [params] = useSearchParams();
  const { cascade } = useLoopMembership(loopId);
  if (!cascade) return null;
  const role = roleShort(cascade.kind, cascade.role).toLowerCase();
  const partner = cascade.partners[0]?.loopId;
  return (
    <p className="lt-info" role="note">
      <span className="lt-info__mark" aria-hidden>i</span>
      <span>{`Cascade ${role}${partner ? ` with ${partner}` : ''}: the settings for cascade ${role}s also apply.`}</span>
      <Link className="lt-link" to={scoped(rolesPath(), params)}>Settings per role</Link>
    </p>
  );
};

export default RoleDefaultsLine;
