/**
 * CHG-337 (loop types Phase 6B round 1): the selected pair measure in the Calculations page's right column, built as the
 * calculation panel is (CalcPanel: the reference Inspector, the title's ? says what it is). Value and result, then what it came
 * from (Inputs) and the limits it was compared with (Compared with: the read-only role defaults, each limit's meaning in its
 * tooltip). The speed ratio opens System Response, where the pair's two models are. Limits that cannot be read are left out
 * with one muted line; nothing else changes.
 */
import React from 'react';
import { useNavigate } from 'react-router-dom';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmCascade } from '../../../../api/cpm/looptypes';
import { useRoleDefaults } from '../../../../hooks/useLoopRelations';
import { Inspector } from '../../../../ui/Inspector';
import { Toggletip } from '../../../../ui/Toggletip';
import { KvRow } from '../../shared';
import { LtPill } from '../../registry/looptypes/LtParts';
import { pairViews, type PairMeasureId } from './pairMeasures';
import './calcPair.css';

/** System Response on the Models tab, where the pair's inner and outer models are shown. */
export const responseModelsHref = (loopId: string) => `/cpm/response?loop=${encodeURIComponent(loopId)}&tab=models`;

export const PairPanel: React.FC<{
  cascade: CpmCascade;
  id: PairMeasureId;
  loopId: string;
  open: boolean;
  onClose: () => void;
}> = ({ cascade, id, loopId, open, onClose }) => {
  const navigate = useNavigate();
  const defaults = useRoleDefaults();
  const view = pairViews(cascade, defaults.data).find(v => v.id === id);
  if (!view) return null;
  return (
    <Inspector variant="reference" title={view.name} open={open} onClose={onClose}
      titleTip={<Toggletip variant="how-to" label={view.name}><p>{view.help}</p></Toggletip>}
      primaryAction={id === 'pair-speed' ? (
        <ObcButton variant="raised" fullWidth onClick={() => navigate(responseModelsHref(loopId))}>Open System Response {'→'}</ObcButton>
      ) : undefined}>
      <KvRow label="Value">{view.value != null ? <span className="cpm-mono">{view.value}</span> : <span className="cpm-metric-na">—</span>}</KvRow>
      <KvRow label="Result">
        <LtPill tone={view.result.tone} glyph={view.result.tone === 'warn' ? '!' : undefined} title={view.result.help /* CHG-430 */}>{view.result.word}</LtPill>
        {view.note && <p className="cpm-event-row__sub calc-pair-panel__note">{view.note}</p>}
      </KvRow>

      <p className="cpm-eyebrow calc-pair-panel__part">Inputs</p>
      {view.inputs.map(i => <KvRow key={i.label} label={i.label}><span className="cpm-mono">{i.value}</span></KvRow>)}

      <p className="cpm-eyebrow calc-pair-panel__part">Compared with</p>
      {view.limits.length > 0
        ? view.limits.map(l => (
          <div key={l.label} className="cpm-kv">
            <span className="cpm-kv__label" title={l.meaning || undefined}>{l.label}</span>
            <span className="cpm-kv__value cpm-mono" title={l.meaning || undefined}>{l.value}</span>
          </div>
        ))
        : <p className="cpm-event-row__sub">{defaults.isLoading ? 'Loading the limits…' : 'The limits are not available.'}</p>}
    </Inspector>
  );
};

export default PairPanel;
