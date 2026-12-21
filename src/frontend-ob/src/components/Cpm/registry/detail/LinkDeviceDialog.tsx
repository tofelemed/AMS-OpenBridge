'use client';

/**
 * CHG-451 (owner review 21 Dec 2026: instrument mapping only on the loop page): Link device, the small centred dialog behind a
 * Signals row's "Link device" / "Change" / "Add another". It holds what the loop form's Instrument field held (CHG-322): the
 * suggested device first (found from the loop tag), then the fitting devices, Installed from, the twin-valve hint; Save links
 * it (Change links the new device of the same kind; the server keeps the history). Administrators only (owner Q5).
 */
import React, { useId, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { InstrumentLink, LinkKind } from '../../../../api/cpm/instruments';
import { useCreateLink, useDeviceOptions, useLoopSuggestions } from '../../../../hooks/useLoopTypes';
import { Dialog } from '../../../../ui/Dialog';
import { reasonOf } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { dayToSend, todayInput } from '../looptypes/ltTime';
import { deviceLine, LINK_KIND_WORD } from '../instruments/deviceWords';

const EXTRA_KINDS: LinkKind[] = ['COMPENSATION', 'REDUNDANT', 'DEPENDENCY'];

/** PV carries the main device (the transmitter); OP, VP and a second valve (VP_B) the valve positioner. */
export const mainKindOf = (role: string): LinkKind => (/^(OP|VP)/.test(role.toUpperCase()) ? 'VALVE_POSITIONER' : 'PRIMARY');

/** link: the row's main device; change: replace this link's device; another: one more device of another kind. */
export type LinkMode = { mode: 'link' } | { mode: 'change'; link: InstrumentLink } | { mode: 'another' };

const TITLE: Record<LinkMode['mode'], string> = { link: 'Link device', change: 'Change device', another: 'Add device' };

export const LinkDeviceDialog: React.FC<{
  loopId: string;
  role: string;
  ask: LinkMode;
  onClose: () => void;
}> = ({ loopId, role, ask, onClose }) => {
  const id = useId();
  const mainKind = mainKindOf(role);
  const [kind, setKind] = useState<LinkKind>(ask.mode === 'change' ? ask.link.linkKind : ask.mode === 'another' ? 'COMPENSATION' : mainKind);
  const suggestions = useLoopSuggestions(loopId);
  const options = useDeviceOptions(loopId, role, kind, true);
  const create = useCreateLink();
  const mine = (suggestions.data ?? []).filter(s => s.signalRole.toUpperCase() === role || (role !== 'PV' && s.kind === 'VALVE_POSITIONER'));
  const suggested = kind === mainKind ? mine.filter(s => ask.mode !== 'change' || s.tagKey !== ask.link.tagKey) : [];
  const twins = mine.filter(s => s.twinValve);
  const others = (options.data ?? []).filter(d => !suggested.some(s => s.tagKey === d.tagKey) && (ask.mode !== 'change' || d.tagKey !== ask.link.tagKey));
  const [tag, setTag] = useState<string | null>(null);
  const [day, setDay] = useState(todayInput());
  const [error, setError] = useState<string | null>(null);
  const chosen = tag ?? suggested[0]?.tagName ?? '';

  const save = () => {
    if (!chosen) return;
    setError(null);
    create.mutate({ loopId, req: { signalRole: role, tagName: chosen, kind, validFrom: dayToSend(day), fromSuggestion: suggested.some(s => s.tagName === chosen) } }, {
      onSuccess: onClose,
      onError: e => setError(reasonOf(e)),
    });
  };

  return (
    <Dialog open title={TITLE[ask.mode]} subtitle={`${loopId} · ${role}`} onClose={() => { if (!create.isPending) onClose(); }}
      footer={(
        <>
          <ObcButton variant="normal" disabled={create.isPending} onClick={onClose}>Cancel</ObcButton>
          <ReasonedButton variant="raised" disabled={!chosen || create.isPending} reason={chosen ? null : 'Choose a device'} onClick={save}>
            {create.isPending ? 'Saving…' : 'Save'}
          </ReasonedButton>
        </>
      )}>
      <div className="cpm-reg-form-grid cpm-reg-form-grid--two">
        {ask.mode === 'another' && (
          <label className="cpm-field cpm-reg-field">
            <span className="ui-field__label">Linked as</span>
            <select className="cpm-select" value={kind} onChange={e => { setKind(e.target.value as LinkKind); setTag(null); }}>
              {EXTRA_KINDS.map(k => <option key={k} value={k}>{LINK_KIND_WORD[k]}</option>)}
            </select>
          </label>
        )}
        <div className="cpm-field cpm-reg-field">
          <label className="ui-field__label" htmlFor={`${id}-dev`}>Device</label>
          <select id={`${id}-dev`} className="cpm-select" value={chosen} onChange={e => setTag(e.target.value)}>
            <option value="">Choose a device</option>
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
          </select>
        </div>
        <label className="cpm-field cpm-reg-field">
          <span className="ui-field__label">Installed from</span>
          <input className="cpm-input" type="date" value={day} max={todayInput()} onChange={e => setDay(e.target.value)} />
        </label>
      </div>
      {twins.length > 1 && role !== 'PV' && (
        <p className="lt-note">Two valves found, {twins.map(t => t.tagName).join(' and ')}: this loop may be split range.</p>
      )}
      {(suggestions.isError || options.isError) && <p className="lt-note">The device list could not be read.</p>}
      {error && <p className="cpm-field__error" role="alert">{error}</p>}
    </Dialog>
  );
};

export default LinkDeviceDialog;
