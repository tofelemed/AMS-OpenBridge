/**
 * CHG-098 (SME review 2 #28): one signal path, monospace, the whole path in the hover title, its validation message beside it.
 * CHG-168 (owner review): the role's pen colour beside its label (the one signal colour source).
 * CHG-451 (owner review 21 Dec 2026): one row of the Signals tab's table (Signal - Path - Range / unit); the Copy button and its
 * status went. Anything about the signal (its DCS tag, when it is needed) is the label's hover text.
 */
import React from 'react';
import type { FieldCheck } from './wizardForm';
import './wizard.css';

export const SignalPathRow: React.FC<{
  id: string;
  label: string;
  /** The role, for its pen colour (pv, sp, op, mode, vp). */
  pen?: string;
  /** The label's hover text. */
  hint?: string;
  value: string;
  placeholder: string;
  check: FieldCheck;
  onChange: (e: React.ChangeEvent<HTMLInputElement>) => void;
  /** Under the path: the "+ add as ..." link. */
  children?: React.ReactNode;
  /** The Range / unit cell. */
  range?: React.ReactNode;
}> = ({ id, label, pen, hint, value, placeholder, check, onChange, children, range }) => {
  const msgId = `${id}-msg`;
  const message = check.error ?? check.warning;
  return (
    <tr>
      <th scope="row" className="cpm-sig-table__signal">
        <label className="ui-field__label cpm-path-field__label" htmlFor={id} title={hint}>
          {pen ? <span className="cpm-reg-swatch" data-pen={pen} aria-hidden /> : <span className="cpm-reg-swatch" aria-hidden />}{label}
        </label>
      </th>
      <td className="cpm-sig-table__path">
        <input id={id} className={`cpm-input ui-wide cpm-mono cpm-path-field__input${check.error ? ' cpm-input--error' : ''}`}
          value={value} onChange={onChange} placeholder={placeholder} title={value.trim() || undefined}
          spellCheck={false} autoComplete="off" aria-invalid={check.error ? true : undefined}
          aria-describedby={message ? msgId : undefined} />
        {message && <span id={msgId} className={check.error ? 'cpm-field__error' : 'cpm-copy cpm-path-field__warn'}>{message}</span>}
        {children}
      </td>
      <td className="cpm-sig-table__range">{range}</td>
    </tr>
  );
};

export default SignalPathRow;
