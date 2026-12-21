/**
 * CHG-168 (owner review): the editor's Signals tab. Signal paths: derived from the location and loop tag and overridable, each
 * with its pen colour; an empty VP field reads "Not mapped" and "+ add VP as …/<tag>.vp" fills it. Ranges (owner question 4):
 * PV range and unit, OP range, beside the paths they scale. Optional inputs: valve position and interacting loops; the VP
 * warning stays on screen where it is true.
 * CHG-383 (loop types Phase 6B round 2b): the structure signals a ratio, split range, override or feedforward needs.
 * CHG-451 (owner review 21 Dec 2026): one clean table, Signal - Path - Range / unit, labels PV / SP / OP / Mode / VP (the DCS tag
 * of a registered loop is the label's hover text). The Copy buttons, the device fields (devices are linked on the loop page)
 * and the "?" icons went, except the Ranges one: the range is part of the check maths.
 */
import React from 'react';
import { Toggletip } from '../../../../ui/Toggletip';
import { OptionalInputFields, hasVpChecked } from '../../OptionalInputFields';
import { deriveSignalPath, type SignalRole } from '../../plantLocation';
import { shortPath } from '../signalPath';
import type { FieldCheck, WizardState } from './wizardForm';
import { SignalPathRow } from './SignalPathField';
import { Part } from './editorParts';
import type { MemberSignalRole } from '../../../../api/cpm/structures';
import type { MemberSignalSpec } from './memberSignals';
import { StructureSignalRows } from './StructureSignalsPart';

type RangeKey = 'pvMin' | 'pvMax' | 'opMin' | 'opMax' | 'pvUnit';

export const PATH_FIELDS: ReadonlyArray<readonly [SignalRole, string]> = [['pv', 'PV *'], ['sp', 'SP *'], ['op', 'OP *'], ['mode', 'Mode *'], ['vp', 'VP']];

const NO_VP = 'No valve position: valve faults stay suspected.';

const RangeInput: React.FC<{ k: RangeKey; label: string; placeholder: string; form: WizardState; error?: string; set: SignalsTabProps['set'] }> =
  ({ k, label, placeholder, form, error, set }) => (
    <input className={`cpm-input cpm-sig-table__num${k === 'pvUnit' ? ' cpm-sig-table__unit' : ''}${error ? ' cpm-input--error' : ''}`} aria-label={label}
      value={form[k]} onChange={set(k)} inputMode={k === 'pvUnit' ? undefined : 'decimal'} maxLength={k === 'pvUnit' ? 24 : undefined}
      aria-invalid={error ? true : undefined} placeholder={placeholder} />
  );

interface SignalsTabProps {
  form: WizardState;
  original?: WizardState;
  paths: Record<SignalRole, FieldCheck>;
  ranges: Partial<Record<RangeKey, string>>;
  set: (k: keyof WizardState) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => void;
  onForm: (change: (f: WizardState) => WizardState) => void;
  /** A registered loop's DCS tag of a role (the label's hover text). */
  dcsTagOf?: (role: string) => string | null;
  /** CHG-383: the extra signals this loop carries for its ratio / split range / override / feedforward, with their checks. */
  structureSignals?: { signals: MemberSignalSpec[]; checks: Partial<Record<MemberSignalRole, FieldCheck>> };
}

export const SignalsTab: React.FC<SignalsTabProps> = ({ form, original, paths, ranges, set, onForm, dcsTagOf, structureSignals }) => {
  const loc = { site: form.site, area: form.area, unit: form.unit };
  const errors = (keys: RangeKey[]) => keys.filter(k => ranges[k]).map(k => <span key={k} className="cpm-field__error">{ranges[k]}</span>);
  const rangeCell = (k: SignalRole) => {
    if (k === 'pv') return (
      <>
        <span className="cpm-sig-table__ranges">
          <RangeInput k="pvMin" label="PV minimum" placeholder="min" form={form} error={ranges.pvMin} set={set} />
          <span aria-hidden>–</span>
          <RangeInput k="pvMax" label="PV maximum" placeholder="max" form={form} error={ranges.pvMax} set={set} />
          <RangeInput k="pvUnit" label="PV unit" placeholder="Unit" form={form} error={ranges.pvUnit} set={set} />
        </span>
        {errors(['pvMin', 'pvMax', 'pvUnit'])}
      </>
    );
    if (k === 'op') return (
      <>
        <span className="cpm-sig-table__ranges">
          <RangeInput k="opMin" label="OP minimum" placeholder="min" form={form} error={ranges.opMin} set={set} />
          <span aria-hidden>–</span>
          <RangeInput k="opMax" label="OP maximum" placeholder="max" form={form} error={ranges.opMax} set={set} />
        </span>
        {errors(['opMin', 'opMax'])}
      </>
    );
    return null;
  };
  return (
    <>
      <table className="cpm-sig-table">
        <thead>
          <tr>
            <th scope="col">Signal</th>
            <th scope="col">Path</th>
            <th scope="col">
              <span className="cpm-title-row">
                Range / unit
                <Toggletip variant="how-to" label="Ranges">
                  <p>PV range sets the size of the control error the checks accept; without it that band is a fixed ±0.5. OP range scales the output to 0–100 %.</p>
                  <p>Give both ends of a range, or neither.</p>
                </Toggletip>
              </span>
            </th>
          </tr>
        </thead>
        <tbody>
          {PATH_FIELDS.map(([k, label]) => {
            const derived = deriveSignalPath(loc, form.loopId, k);
            const placeholder = k === 'vp' && derived ? 'Not mapped' : derived ? `Derived: ${derived}` : 'site/unit/loop.role';
            const dcs = dcsTagOf?.(k);
            return (
              <SignalPathRow key={k} id={`cpm-wizard-path-${k}`} label={label} pen={k} hint={dcs ? `DCS tag ${dcs}` : undefined} value={form[k]}
                placeholder={placeholder} check={paths[k]} onChange={set(k)} range={rangeCell(k)}>
                {k === 'vp' && form.vp.trim() === '' && derived && (
                  <button type="button" className="lt-link cpm-path-field__add" title={derived} onClick={() => onForm(f => ({ ...f, vp: derived }))}>
                    + add VP as {shortPath(derived, loc)}
                  </button>
                )}
              </SignalPathRow>
            );
          })}
          {structureSignals && <StructureSignalRows form={form} signals={structureSignals.signals} checks={structureSignals.checks} onForm={onForm} />}
        </tbody>
      </table>
      <Part title="Optional inputs">
        <OptionalInputFields form={form} storedPeers={original?.peerApplicability} onChange={set} />
        {/* CHG-077: the VP note only where it is true - a VP is declared and none is mapped */}
        {hasVpChecked(form.vpApplicability) && !form.vp.trim() && <p className="cpm-copy cpm-tone-warn">{NO_VP}</p>}
      </Part>
    </>
  );
};

export default SignalsTab;
