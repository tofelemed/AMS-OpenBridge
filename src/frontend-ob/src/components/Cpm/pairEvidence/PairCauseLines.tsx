/**
 * CHG-335 (loop types Phase 6B round 1, plan 5.2 "Investigation: cause names the loop and the instrument"): the lines the result
 * card's Cause cell gains for a loop in a confirmed cascade, from the window's own `cascade` (the engine's, never re-derived):
 * - the pair's cause, naming the loop it sits on (the name opens this page for that loop; "this loop" needs no link);
 * - "Counted on <loop>" when the problem is counted on the partner, with this loop's own finding kept;
 * - why this loop was not judged (waiting for the slave, bypassed, not controlling);
 * - the device when the cause is an instrument (pair cause or a health effect): its tag and NE107 state, from the loop's links.
 * A loop in no cascade, with no instrument cause, gains nothing (the component draws nothing and reads nothing).
 * CHG-430 (loop types R02 screens): an unresolved cause reads "Not decided — possible causes: ..." with what was seen and each
 * candidate's evidence in the tooltip; the partner's second, separate issue is one more line naming its loop.
 */
import React from 'react';
import type { CpmGateMatrix } from '../../../api/cpm/gates';
import { useLoopDevices } from '../../../hooks/useLoopRelations';
import { DeviceChip, PartnerLink } from '../looptypes/LoopTypeParts';
import { QueryGuard } from './PairParts';
import { instrumentCausesOf, pairCauseOf, type InstrumentCause } from './pairWords';
import { healthLanesOf, laneOf } from '../looptypes/r02Read';
import type { CpmHealthLanes } from '../../../api/cpm/looptypes';
import './pairEvidence.css';

type OnLoop = ((loopId: string) => void) | undefined;

/** Another loop's name: a link that opens this page for it, or the name alone where the page has no loop switch. */
const OtherLoop: React.FC<{ self: string; other: string; prefix: string; onLoop: OnLoop }> = ({ self, other, prefix, onLoop }) =>
  onLoop ? <PartnerLink loopId={self} partnerId={other} onOpen={onLoop} prefix={prefix} /> : <span>{prefix} <span className="lt-mono">{other}</span></span>;

const InstrumentLine: React.FC<{ self: string; inst: InstrumentCause; onLoop: OnLoop; lanes?: CpmHealthLanes | null }> = ({ self, inst, onLoop, lanes }) => {
  const { bySignal } = useLoopDevices(inst.loopId);
  const devices = inst.signals.flatMap(sig => (bySignal.get(sig) ?? []).map(d => ({ sig, d })));
  if (devices.length === 0) return null;
  const other = inst.loopId.toUpperCase() !== self.toUpperCase();
  return (
    <li className="pe-line" data-testid="instrument-cause">
      <span className="pe-line__lead">{inst.why}</span>
      {devices.map(({ sig, d }) => {
        // CHG-432: this loop's window names every active condition on the signal (worst first) and the exact device text
        const lane = inst.loopId.toUpperCase() === self.toUpperCase() ? laneOf(lanes, sig) : null;
        return <DeviceChip key={d.link.linkId} label={sig} tag={d.device?.tagName ?? d.link.tagKey} health={d.health} conditions={lane?.conditions} diagnostics={lane?.diagnostics} />;
      })}
      {other && <OtherLoop self={self} other={inst.loopId} prefix="of" onLoop={onLoop} />}
    </li>
  );
};

export const PairCauseLines: React.FC<{ matrix: CpmGateMatrix; onLoop?: (loopId: string) => void }> = ({ matrix, onLoop }) => {
  const self = matrix.loopId;
  const view = pairCauseOf(matrix.cascade, self);
  const instruments = instrumentCausesOf(matrix, self);
  if (!view && instruments.length === 0) return null;
  return (
    <dd className="pe-cause">
      <ul className="pe-lines" aria-label="Cause in the cascade">
        {view?.cause && (
          <li className="pe-line" title={view.reason ?? undefined} data-testid="pair-cause">
            <span className="pe-line__lead">In the cascade: {view.cause}</span>
            {view.causeLoop && (view.causeIsSelf ? <span>on this loop</span> : <OtherLoop self={self} other={view.causeLoop} prefix="on" onLoop={onLoop} />)}
          </li>
        )}
        {view?.countedOn && (
          <li className="pe-line" data-testid="counted-on">
            <OtherLoop self={self} other={view.countedOn} prefix="Counted on" onLoop={onLoop} />
            {view.ownFinding && <span>· this loop’s own finding: {view.ownFinding}</span>}
          </li>
        )}
        {view?.independent && (
          <li className="pe-line" data-testid="independent-issue" title="A separate issue that does not use the signal that was not usable.">
            <span className="pe-line__lead">{view.independent}</span>
            {view.independentLoop && (view.independentLoop.toUpperCase() === self.toUpperCase()
              ? <span>on this loop</span> : <OtherLoop self={self} other={view.independentLoop} prefix="on" onLoop={onLoop} />)}
          </li>
        )}
        {view?.exclusion && <li className="pe-line">Not judged: {view.exclusion}</li>}
        {instruments.length > 0 && (
          <QueryGuard>{instruments.map(i => <InstrumentLine key={i.loopId} self={self} inst={i} onLoop={onLoop} lanes={healthLanesOf(matrix)} />)}</QueryGuard>
        )}
      </ul>
    </dd>
  );
};

export default PairCauseLines;
