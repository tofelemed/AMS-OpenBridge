/**
 * CHG-234: the Connection tab of a plant-history (IOTDB) source: Address, User, Password, Path pattern, Time unit.
 * They are iotdb_history.rest_url / path_template / timestamp_precision and the usual credential fields; the measurement
 * names and page size keep their defaults and have no field.
 */
import React, { useId } from 'react';
import { Toggletip } from '../../../ui/Toggletip';
import { Field, Grid, Part } from '../../Cpm/registry/wizard/editorParts';
import type { QualityWhenAbsent, TimePrecision, WizardForm } from './wizardForm';

type Set = <K extends keyof WizardForm>(key: K, value: WizardForm[K]) => void;
const help = (label: string, text: string) => <Toggletip variant="how-to" label={label}><p>{text}</p></Toggletip>;
const UNITS: { value: TimePrecision; label: string }[] = [
  { value: 'ms', label: 'Milliseconds' }, { value: 'us', label: 'Microseconds' }, { value: 'ns', label: 'Nanoseconds' },
];

export const IotDbConnection: React.FC<{ form: WizardForm; set: Set; isEdit: boolean }> = ({ form, set, isEdit }) => {
  const id = useId();
  return (
    <>
      <Part title="History server">
        <div className="cpm-admin-stack">
          <Field id={`${id}-a`} label="Address *">
            <input id={`${id}-a`} type="text" className="cpm-input cpm-mono" value={form.connectionUrl} placeholder="http://192.168.190.91:18080"
              onChange={e => set('connectionUrl', e.target.value)} />
          </Field>
          <Grid>
            <Field id={`${id}-p`} label="Path pattern *"
              help={help('Path pattern', "Where the loop's data lives on the OT side. ** finds the loop under any unit.")}>
              <input id={`${id}-p`} type="text" className="cpm-input cpm-mono" value={form.pathTemplate} placeholder="root.traverse.ua.cpa.**.{loop}"
                onChange={e => set('pathTemplate', e.target.value)} />
            </Field>
            <Field id={`${id}-u`} label="Time unit" help={help('Time unit', 'The unit of the stored timestamps.')}>
              <select id={`${id}-u`} className="cpm-select" value={form.timePrecision} onChange={e => set('timePrecision', e.target.value as TimePrecision)}>
                {UNITS.map(u => <option key={u.value} value={u.value}>{u.label}</option>)}
              </select>
            </Field>
          </Grid>
          {!form.qualitySet && (
            <Field id={`${id}-q`} label="Quality when missing"
              help={help('Quality when missing', 'Used when the OT side stores no quality. Unknown makes backfilled hours fail the data check.')}>
              <select id={`${id}-q`} className="cpm-select" value={form.qualityWhenAbsent} onChange={e => set('qualityWhenAbsent', e.target.value as QualityWhenAbsent)}>
                <option value="GOOD">Good</option>
                <option value="UNKNOWN">Unknown</option>
              </select>
            </Field>
          )}
        </div>
      </Part>
      <Part title="Sign-in">
        <div className="cpm-reg-form-grid cpm-reg-form-grid--two">
          <Field id={`${id}-n`} label="User">
            <input id={`${id}-n`} type="text" className="cpm-input" value={form.username} autoComplete="off" onChange={e => set('username', e.target.value)} />
          </Field>
          <Field id={`${id}-w`} label={isEdit ? 'Password' : 'Password *'}>
            <input id={`${id}-w`} type="password" className="cpm-input" value={form.password} autoComplete="new-password"
              placeholder={isEdit ? 'Leave blank to keep current password' : ''} onChange={e => set('password', e.target.value)} />
          </Field>
        </div>
      </Part>
    </>
  );
};
