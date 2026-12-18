'use client';

/**
 * CHG-322 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-loop-form.html): the Instrument
 * field under PV, and the Valve positioner under VP (or under OP when no valve position is mapped). A linked device shows with
 * its state and "Linked from"; Change and End link keep the history. Otherwise the suggested device comes first (found from the
 * loop tag), then the fitting devices of the list, then "No device"; Installed from; Confirm links it at once. End link opens
 * the centred End link dialog (CHG-329). Owner Q5: only an
 * Administrator links devices; an Engineer sees the controls disabled with the reason. Nothing is linked by spelling alone.
 */
import React, { useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { InstrumentLink, LinkKind } from '../../../../api/cpm/instruments';
import { useCreateLink, useDeviceOptions, useInstruments, useLoopLinks, useLoopSuggestions } from '../../../../hooks/useLoopTypes';
import { Toggletip } from '../../../../ui/Toggletip';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { DeviceState, LtPill } from '../looptypes/LtParts';
import { dayToSend, fmtDay, todayInput } from '../looptypes/ltTime';
import { deviceLine, LINK_KIND_WORD } from '../instruments/deviceWords';
import { EndLinkDialog } from '../instruments/EndLinkDialog';

export type InstrumentRole = 'PV' | 'OP' | 'VP';
const ONLY_ADMIN = 'Only an administrator can link devices';
const EXTRA_KINDS: LinkKind[] = ['COMPENSATION', 'REDUNDANT', 'DEPENDENCY'];

const isOpenLink = (l: InstrumentLink, now = Date.now()) => new Date(l.validFrom).getTime() <= now && (!l.validTo || new Date(l.validTo).getTime() > now);
const capOf = (kind: LinkKind) => (kind === 'PRIMARY' ? 'Instrument' : LINK_KIND_WORD[kind]);

export const InstrumentField: React.FC<{
  loopId: string;
  role: InstrumentRole;
  admin: boolean;
  onLinked: (role: InstrumentRole, tag: string, day: string) => void;
  onGoStructure: () => void;
}> = ({ loopId, role, admin, onLinked, onGoStructure }) => {
  const mainKind: LinkKind = role === 'PV' ? 'PRIMARY' : 'VALVE_POSITIONER';
  const links = useLoopLinks(loopId);
  const suggestions = useLoopSuggestions(loopId);
  const devices = useInstruments();
  const create = useCreateLink();
  const [ending, setEnding] = useState<InstrumentLink | null>(null);
  const [picking, setPicking] = useState<LinkKind | null>(null);
  const [error, setError] = useState<string | null>(null);
  const open = (links.data ?? []).filter(l => l.signalRole.toUpperCase() === role && isOpenLink(l));
  const showPicker = picking !== null || (!links.isLoading && open.length === 0);
  const kind = picking ?? mainKind;
  const options = useDeviceOptions(loopId, role, kind, showPicker);
  const mine = (suggestions.data ?? []).filter(s => s.signalRole.toUpperCase() === role || (role !== 'PV' && s.kind === 'VALVE_POSITIONER'));
  const suggested = kind === mainKind ? mine : [];
  const twins = mine.filter(s => s.twinValve);
  const [tag, setTag] = useState<string | null>(null);
  const [day, setDay] = useState(todayInput());
  const chosen = tag ?? suggested[0]?.tagName ?? '';
  const stateOf = (key: string) => devices.data?.find(d => d.device.tagKey === key);

  const confirm = () => {
    if (!chosen) return;
    setError(null);
    create.mutate({ loopId, req: { signalRole: role, tagName: chosen, kind, validFrom: dayToSend(day), fromSuggestion: suggested.some(s => s.tagName === chosen) } }, {
      onSuccess: () => { onLinked(role, chosen, day); setPicking(null); setTag(null); },
      onError: e => setError(reasonOf(e)),
    });
  };

  const label = picking && picking !== mainKind ? 'Another device' : capOf(mainKind);
  const others = (options.data ?? []).filter(d => !suggested.some(s => s.tagKey === d.tagKey));
  return (
    <div className="lt-inst">
      {open.map(l => {
        const item = stateOf(l.tagKey);
        return (
          <div className="lt-ilinked" key={l.linkId}>
            <span className="lt-ilinked__cap">{capOf(l.linkKind)}</span>
            <span>
              <strong>{item?.device.tagName ?? l.tagKey}</strong>{item && <span className="lt-muted"> · {deviceLine(item.device)}</span>}
              <span className="lt-sub">Linked from {fmtDay(l.validFrom)}</span>
            </span>
            <span className="lt-ilinked__acts">
              <DeviceState health={item?.health} showSource={false} />
              {admin && <ObcButton variant="normal" onClick={() => { setPicking(l.linkKind); setTag(null); }}>Change</ObcButton>}
              {admin && <ObcButton variant="normal" onClick={() => setEnding(l)}>End link</ObcButton>}
            </span>
          </div>
        );
      })}
      {open.length > 0 && admin && picking === null && (
        <button type="button" className="lt-link" onClick={() => setPicking('COMPENSATION')}>+ Add another device</button>
      )}
      {showPicker && (
        <div className="lt-irow">
          <div className="cpm-field cpm-reg-field">
            <span className="ui-field__label lt-fieldlabel">
              {label}
              {suggested.length > 0 && <LtPill tone="info" glyph="★">Suggested</LtPill>}
              <Toggletip variant="how-to" label={label}>
                <p>Found from the loop tag. Only devices of a fitting type are listed, suggested first. Decommissioned devices are not listed.</p>
              </Toggletip>
            </span>
            {picking && picking !== mainKind && (
              <select className="cpm-select" aria-label="Linked as" value={picking} disabled={!admin} onChange={e => setPicking(e.target.value as LinkKind)}>
                {EXTRA_KINDS.map(k => <option key={k} value={k}>{LINK_KIND_WORD[k]}</option>)}
              </select>
            )}
            <select className="cpm-select" aria-label={label} value={chosen} disabled={!admin} onChange={e => setTag(e.target.value)}>
              {suggested.length > 0 && (
                <optgroup label="Suggested">
                  {suggested.map(s => <option key={s.tagKey} value={s.tagName}>{s.tagName} · {deviceLine(s)}</option>)}
                </optgroup>
              )}
              {others.length > 0 && (
                <optgroup label="Fitting devices">
                  {others.map(d => <option key={d.tagKey} value={d.tagName}>{d.tagName} · {deviceLine(d)}</option>)}
                </optgroup>
              )}
              <option value="">No device</option>
            </select>
          </div>
          <label className="cpm-field cpm-reg-field">
            <span className="ui-field__label">Installed from</span>
            <input className="cpm-input" type="date" value={day} max={todayInput()} disabled={!admin} onChange={e => setDay(e.target.value)} />
          </label>
          <span className="lt-ilinked__acts">
            {picking !== null && <ObcButton variant="flat" onClick={() => { setPicking(null); setTag(null); }}>Cancel</ObcButton>}
            <ReasonedButton variant="normal" disabled={!admin || !chosen || create.isPending} reason={!admin ? ONLY_ADMIN : !chosen ? 'Choose a device' : null} onClick={confirm}>
              Confirm
            </ReasonedButton>
          </span>
        </div>
      )}
      {twins.length > 1 && role !== 'PV' && (
        <p className="lt-note">
          Two valves found, {twins.map(t => t.tagName).join(' and ')}: this loop may be split range.{' '}
          <button type="button" className="lt-link" onClick={onGoStructure}>Structure</button>
        </p>
      )}
      {(links.isError || options.isError) && <p className="lt-note">The device list could not be read.</p>}
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
      {ending && <EndLinkDialog link={ending} tag={stateOf(ending.tagKey)?.device.tagName ?? ending.tagKey} onClose={() => setEnding(null)} />}
    </div>
  );
};

export default InstrumentField;
