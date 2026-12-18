/**
 * CHG-337 (loop types Phase 6B round 1, plan 5.2): the cascade's model pair on the System Response Models tab, above the loop's
 * model history. Only for a loop in a confirmed cascade (the shared structure list); nothing for any other loop. The newest pair
 * record (GET /structures/{id}/response, latest): the inner (slave) and outer (master) models side by side - family, dead time,
 * time constant, effective time and how it was found, model state, the event's time - then the speed ratio with its band (the
 * record's thresholds, else the role defaults), or "Not resolvable" with the reason and the lower bound when there is one.
 * No record yet, or a server without the read: one muted line. The partner's side links to its own System Response models.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import type { PairModel } from '../../../../api/cpm/looptypes';
import { useCascadeResponse, useLoopMembership, useRoleDefaults } from '../../../../hooks/useLoopRelations';
import { Toggletip } from '../../../../ui/Toggletip';
import { fmtInstantBare } from '../../context/LoopContextBar';
import { LtPill } from '../../registry/looptypes/LtParts';
import { secs, wordOf } from '../../looptypes/cascadeWords';
import { codeLabel } from '../../vocabulary';
import { familyLabel } from '../responseLabels';
import { EFFECTIVE_BASIS_WORD, sideWord, speedBand, speedBandText, speedRatioText } from './cascadeResponseWords';
import '../../registry/looptypes/looptypes.css';
import './responseCascade.css';

const modelsHref = (loopId: string) => `/cpm/response?loop=${encodeURIComponent(loopId)}&tab=models`;

const Side: React.FC<{ side: 'INNER' | 'OUTER'; model: PairModel | null; loopId: string | null; current: string; timeZone: string }> = ({
  side, model, loopId, current, timeZone,
}) => {
  const own = !!loopId && loopId.toUpperCase() === current.toUpperCase();
  return (
    <div className="rc-pair__side" role="group" aria-label={side === 'INNER' ? 'Inner model' : 'Outer model'}>
      <div className="rc-pair__side-head">
        <span className="rc-pair__side-name">{side === 'INNER' ? 'Inner' : 'Outer'} · {sideWord(side)}</span>
        {loopId && (own
          ? <span className="lt-mono">{loopId}</span>
          : <Link className="lt-link lt-mono" to={modelsHref(loopId)} title={`Open ${loopId} on System Response`}>{loopId}</Link>)}
      </div>
      {!model ? <p className="rc-pair__muted">No model yet</p> : (
        <dl className="rc-pair__facts">
          <div><dt>Family</dt><dd>{familyLabel(model.family)}</dd></div>
          <div><dt>Dead time</dt><dd className="cpm-mono">{secs(model.deadTimeS)}</dd></div>
          <div><dt>Time constant</dt><dd className="cpm-mono">{secs(model.timeConstantS)}</dd></div>
          <div>
            <dt>Effective time</dt>
            <dd><span className="cpm-mono">{secs(model.effectiveTimeS)}</span>
              {model.effectiveTimeBasis && <div className="cpm-event-row__sub">{wordOf(EFFECTIVE_BASIS_WORD, model.effectiveTimeBasis)}</div>}
            </dd>
          </div>
          <div><dt>Model state</dt><dd>{model.modelState ? codeLabel(model.modelState) : '—'}</dd></div>
          <div><dt>Event</dt><dd className="cpm-mono">{model.t0Ms ? fmtInstantBare(model.t0Ms, timeZone) : '—'}</dd></div>
        </dl>
      )}
    </div>
  );
};

export const PairModelsCard: React.FC<{ loopId: string; timeZone: string }> = ({ loopId, timeZone }) => {
  const { cascade } = useLoopMembership(loopId);
  const structureId = cascade?.structure.structureId ?? null;
  const pair = useCascadeResponse(structureId);
  const defaults = useRoleDefaults(!!structureId);
  if (!cascade) return null;
  const latest = pair.data?.latest ?? null;
  const head = (
    <div className="rc-pair__head">
      <h3 className="cpm-panel-title">Model pair</h3>
      <Toggletip variant="how-to" label="Model pair">
        <p>The slave’s model (inner) and the master’s model (outer), from their newest response events. The master should be several times slower than the slave.</p>
      </Toggletip>
    </div>
  );
  if (!latest) {
    return (
      <section className="cpm-surface rc-pair" role="region" aria-label="Model pair" aria-busy={pair.isLoading || undefined}>
        {head}
        <p className="rc-pair__muted">{pair.isLoading ? 'Loading the model pair…' : 'No model pair yet'}</p>
      </section>
    );
  }
  const ratio = speedRatioText(latest);
  const band = speedBand(latest, defaults.data);
  return (
    <section className="cpm-surface rc-pair" role="region" aria-label="Model pair">
      {head}
      <div className="rc-pair__sides">
        <Side side="INNER" model={latest.inner} loopId={latest.inner?.loopId ?? latest.slaveLoopId} current={loopId} timeZone={timeZone} />
        <Side side="OUTER" model={latest.outer} loopId={latest.outer?.loopId ?? latest.masterLoopId} current={loopId} timeZone={timeZone} />
      </div>
      <div className="rc-pair__ratio">
        <span className="rc-pair__ratio-label">Speed ratio</span>
        {ratio.value && <span className="cpm-mono rc-pair__ratio-value">{ratio.value}</span>}
        <LtPill tone={ratio.tone} glyph={ratio.tone === 'warn' ? '!' : undefined} title={ratio.basis ?? undefined}>{ratio.state}</LtPill>
        {ratio.reason && <span className="rc-pair__muted">{ratio.reason}</span>}
        {ratio.lowerBound && <span className="cpm-mono">{ratio.lowerBound}</span>}
        {band && <span className="rc-pair__band">{speedBandText(band)}</span>}
        {latest.computedAtMs ? <span className="rc-pair__when">{fmtInstantBare(latest.computedAtMs, timeZone)}</span> : null}
      </div>
    </section>
  );
};

export default PairModelsCard;
