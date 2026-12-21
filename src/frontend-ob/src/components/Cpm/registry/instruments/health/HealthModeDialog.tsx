'use client';

/**
 * CHG-339 (loop types Phase 6B round 1, H2 design section 6; owner decision 10: short actions in centred dialogs): change how
 * device health is used, for the whole site or one unit. Where (the site, or a unit), the mode ("Watch only" / "Use in results",
 * and for a unit "Follow the site", sent as mode null), an optional note. The 14-day guard: when the chosen place has been watched
 * for less than 14 days (or not at all), "Use in results" needs the "I confirm the shorter watch" tick, sent as
 * acknowledgeShortWatch. A refusal stays in the dialog in the server's own words. Admin / SuperAdmin only (the page disables the
 * buttons for others).
 * CHG-450 (UI cleanup, owner review 21 Dec): no subtitle (Where says it); the two modes are told apart by the one ? beside
 * "Device health" instead of a line under each choice; a shorter confirmation tick.
 */
import React, { useId, useMemo, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../../../ui/Dialog';
import { Button } from '../../../../../ui/Button';
import { Toggletip } from '../../../../../ui/Toggletip';
import type { HealthMode, HealthModeOverview, HealthModeResult } from '../../../../../api/cpm/looptypes';
import { useSetHealthMode } from '../../../../../hooks/useLoopRelations';
import { reasonOf } from '../../../ActionReceipt';
import { REASON_LIMIT } from '../../RetireLoopDialog';
import { FOLLOW_SITE, MODE_HELP, MODE_WORD, needsShortWatchAck, SHORT_WATCH_DAYS, watchedWord } from './healthWords';

/** '' = the whole site; otherwise a unit. */
export type HealthScope = string;
type Choice = HealthMode | 'FOLLOW';

export const HealthModeDialog: React.FC<{
  overview: HealthModeOverview;
  /** The place the dialog opens on: '' for the site, else a unit. */
  initial: HealthScope;
  unitName: (unit: string) => string;
  onClose: () => void;
  onDone: (r: HealthModeResult, where: string) => void;
}> = ({ overview, initial, unitName, onClose, onDone }) => {
  const id = useId();
  const save = useSetHealthMode();
  const [where, setWhere] = useState<HealthScope>(initial);
  const unit = where ? overview.units.find(u => u.unit === where) ?? null : null;
  const current: Choice = unit ? (unit.override ?? 'FOLLOW') : overview.site.mode;
  const [choice, setChoice] = useState<Choice>(current);
  const [note, setNote] = useState('');
  const [ack, setAck] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const watchDays = unit ? unit.watchDays : overview.site.watchDays;
  const mode: HealthMode | null = choice === 'FOLLOW' ? null : choice;
  const guard = needsShortWatchAck(mode, watchDays);
  const place = unit ? unitName(unit.unit) : 'The whole site';
  const choices = useMemo<Array<[Choice, string]>>(() => [
    ['WATCH', MODE_WORD.WATCH],
    ['ENFORCE', MODE_WORD.ENFORCE],
    ...(unit ? [['FOLLOW', `Follow the site (${MODE_WORD[overview.site.mode].toLowerCase()})`] as [Choice, string]] : []),
  ], [unit, overview.site.mode]);

  const pick = (w: HealthScope) => {
    setWhere(w); setAck(false); setError(null);
    const u = w ? overview.units.find(x => x.unit === w) : null;
    setChoice(u ? (u.override ?? 'FOLLOW') : overview.site.mode);
  };
  const same = choice === current;
  const blocked = same ? 'Choose a different setting first' : guard && !ack ? 'Confirm the shorter watch first' : undefined;
  const go = () => {
    setError(null);
    save.mutate({ scope: unit ? 'UNIT' : 'SITE', unit: unit?.unit ?? null, mode, note: note.trim() || null, acknowledgeShortWatch: guard ? ack : undefined }, {
      onSuccess: r => { onDone(r, place); onClose(); },
      onError: e => setError(reasonOf(e)),
    });
  };

  return (
    <Dialog open onClose={() => { if (!save.isPending) onClose(); }} title="Device health in results"
      description="From the next results on. Earlier results stay as they are."
      footer={(
        <>
          <ObcButton variant="normal" disabled={save.isPending} onClick={onClose}>Cancel</ObcButton>
          <Button variant="primary" disabled={save.isPending || !!blocked} reason={save.isPending ? undefined : blocked} onClick={go}>
            {save.isPending ? 'Saving…' : 'Save'}
          </Button>
        </>
      )}>
      <div className="cpm-reg-form-grid">
        <label className="cpm-field cpm-reg-field">
          <span className="ui-field__label">Where</span>
          <select className="cpm-select" value={where} onChange={e => pick(e.target.value)}>
            <option value="">The whole site</option>
            {overview.units.map(u => <option key={u.unit} value={u.unit}>{unitName(u.unit)}</option>)}
          </select>
        </label>
        <div className="cpm-field cpm-reg-field">
          <span className="ui-field__label">Watched for</span>
          <span>{watchedWord(watchDays)}</span>
        </div>
      </div>
      <fieldset className="hl-choices hl-part">
        <legend className="ui-field__label hl-legend">
          Device health
          <Toggletip variant="how-to" label="Device health">
            <p>{`${MODE_WORD.WATCH}: ${MODE_HELP.WATCH.charAt(0).toLowerCase()}${MODE_HELP.WATCH.slice(1)}`}</p>
            <p>{`${MODE_WORD.ENFORCE}: ${MODE_HELP.ENFORCE.charAt(0).toLowerCase()}${MODE_HELP.ENFORCE.slice(1)}`}</p>
          </Toggletip>
        </legend>
        {choices.map(([value, label]) => (
          <label key={value} className="hl-choice">
            <input type="radio" name={`${id}-mode`} value={value} checked={choice === value} onChange={() => { setChoice(value); setError(null); }} />
            <span>{label}{value === current && <span className="lt-muted"> (now)</span>}</span>
          </label>
        ))}
      </fieldset>
      {guard && (
        <label className="hl-ack">
          <input type="checkbox" checked={ack} onChange={e => setAck(e.target.checked)} />
          <span>{`I confirm the shorter watch (under ${SHORT_WATCH_DAYS} days)`}</span>
        </label>
      )}
      {unit && choice === 'FOLLOW' && unit.override && <p className="lt-note">{`${FOLLOW_SITE}: the unit’s own setting is removed.`}</p>}
      <div className="cpm-field hl-part">
        <label className="ui-field__label" htmlFor={`${id}-note`}>Note</label>
        <textarea id={`${id}-note`} className="cpm-textarea" rows={2} maxLength={REASON_LIMIT} value={note} onChange={e => setNote(e.target.value)} />
        {error && <p className="cpm-field__error" role="alert">{error}</p>}
      </div>
    </Dialog>
  );
};

export default HealthModeDialog;
