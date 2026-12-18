'use client';

/**
 * CHG-334 (loop types Phase 6B round 1): the Trend page's one-click "Add <partner> signals" for a loop in a CONFIRMED
 * cascade; once added it reads "Remove <partner> signals". Nothing for a single loop or a structure still waiting for
 * confirmation. Reads only the ONE shared structure list (useLoopMembership).
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { useLoopMembership } from '../../../hooks/useLoopRelations';

export const PartnerSignalsButton: React.FC<{
  loopId: string;
  /** The partner whose pens the address draws now, if any. */
  shownPartner: string | null;
  onChange: (partnerId: string | null) => void;
}> = ({ loopId, shownPartner, onChange }) => {
  const { partnerId } = useLoopMembership(loopId);
  if (!partnerId) return null;
  const shown = !!shownPartner && shownPartner.toLowerCase() === partnerId.toLowerCase();
  return (
    <span title={shown ? `Take ${partnerId}'s PV, SP and OP off the chart` : `Draw ${partnerId}'s PV, SP and OP as dotted lines`}>
      <ObcButton variant="flat" onClick={() => onChange(shown ? null : partnerId)}>
        {shown ? `Remove ${partnerId} signals` : `Add ${partnerId} signals`}
      </ObcButton>
    </span>
  );
};

export default PartnerSignalsButton;
