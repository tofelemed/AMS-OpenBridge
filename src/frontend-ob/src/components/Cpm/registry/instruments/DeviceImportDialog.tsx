/**
 * CHG-328 (loop types Phase 6A, owner-approved sample docs/theme/redesign/samples/loop-types-instruments.html, showImp): Import
 * device list, a dialog with File · Review · Apply (forward only through Next, back any time; after the apply only the result).
 * File: choose or drop the Instrumental export (5 MB at most). Review: the server's dry run (nothing changes), the outcome counts
 * as pills that filter the rows (Unchanged hidden unless its pill is pressed), each row's change in plain words. Apply: the one
 * apply request, then what was done. Administrators only (owner Q5): the page gates the button, and this dialog says so too.
 */
import React, { useMemo, useRef, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObiFileUploadGoogle } from '@oicl/openbridge-webcomponents-react/icons/icon-file-upload-google';
import { ApiError } from '../../../../api/apiFetch';
import type { ImportCounts, ImportOutcome, ImportPlan } from '../../../../api/cpm/instruments';
import { useImportDevices } from '../../../../hooks/useLoopTypes';
import { useAuthStore } from '../../../../store/authStore';
import { Dialog } from '../../../../ui/Dialog';
import { Tabs, tabPanelProps } from '../../../../ui/Tabs';
import { Toggletip } from '../../../../ui/Toggletip';
import ReasonedButton from '../../ReasonedButton';
import { queryErrorCopy } from '../../queryErrorCopy';
import { isElevated } from '../structures/structureWords';
import { LtPill } from '../looptypes/LtParts';
import { changeText, OUTCOMES } from './deviceWords';
import './instruments.css';

export const MAX_DEVICE_FILE_BYTES = 5 * 1024 * 1024;
const TABS = [{ value: 'file', label: 'File' }, { value: 'review', label: 'Review' }, { value: 'apply', label: 'Apply' }] as const;
type Step = typeof TABS[number]['value'];
const ID = 'lt-device-import';

const COUNT_OF: Record<ImportOutcome, keyof ImportCounts> = {
  NEW: 'new', CHANGED: 'changed', UNCHANGED: 'unchanged', DECOMMISSIONED: 'decommissioned', REJECTED: 'rejected',
};
const changesOf = (c: ImportCounts) => c.new + c.changed + c.decommissioned;
const n = (count: number, one: string, many: string) => `${count} ${count === 1 ? one : many}`;
const summary = (c: ImportCounts) => `${c.new} new, ${c.changed} changed, ${c.decommissioned} decommissioned.`;

/** A refusal the server explains in a sentence (4xx) is shown as sent; anything else in plain words. */
const errorText = (e: unknown): string => (e instanceof ApiError && e.status < 500 && e.message ? e.message : queryErrorCopy(e));

const readText = (file: File): Promise<string> => (typeof file.text === 'function'
  ? file.text()
  : new Promise((resolve, reject) => {
    const r = new FileReader();
    r.onload = () => resolve(String(r.result ?? ''));
    r.onerror = () => reject(r.error);
    r.readAsText(file);
  }));

const dataRows = (text: string) => Math.max(0, text.split(/\r?\n/).filter(l => l.trim() !== '').length - 1);

interface Chosen { name: string; text: string; rows: number }

const FileStep: React.FC<{ chosen: Chosen | null; fileError: string | null; onFile: (f: File | undefined) => void }> = ({ chosen, fileError, onFile }) => {
  const input = useRef<HTMLInputElement>(null);
  const [over, setOver] = useState(false);
  return (
    <>
      <div className={`lt-drop${over ? ' in-drop--over' : ''}`}
        onDragOver={e => { e.preventDefault(); setOver(true); }}
        onDragLeave={() => setOver(false)}
        onDrop={e => { e.preventDefault(); setOver(false); onFile(e.dataTransfer.files?.[0]); }}>
        <input ref={input} type="file" accept=".csv,text/csv" hidden aria-hidden="true" tabIndex={-1} data-testid="device-file"
          onChange={e => { onFile(e.target.files?.[0]); e.target.value = ''; }} />
        <ObcButton variant="raised" showLeadingIcon onClick={() => input.current?.click()}>
          <ObiFileUploadGoogle slot="leading-icon" />
          Choose CSV file
        </ObcButton>
        <span className="lt-muted">or drop the device list exported from Instrumental</span>
        {chosen && <span className="lt-drop__file">{`${chosen.name} · ${n(chosen.rows, 'row', 'rows')}`}</span>}
      </div>
      {fileError && <p className="lt-error" role="alert">{fileError}</p>}
      <p className="lt-note in-note">
        The file is read as Instrumental exports it.
        <Toggletip variant="how-to" label="Device list file">
          <p>Only the columns CPA uses are read: tag, device id, type, manufacturer, model, protocol, area, unit, lifecycle, health and its time. The other columns are ignored. Nothing is changed until you apply.</p>
        </Toggletip>
      </p>
    </>
  );
};

const ReviewStep: React.FC<{ plan: ImportPlan }> = ({ plan }) => {
  const [show, setShow] = useState<ImportOutcome | ''>('');
  const rows = useMemo(() => plan.rows.filter(r => (show ? r.outcome === show : r.outcome !== 'UNCHANGED')), [plan.rows, show]);
  const c = plan.counts;
  return (
    <>
      <div className="lt-counts" role="group" aria-label="Results">
        {OUTCOMES.map(o => (
          <button key={o.key} type="button" className={`cpm-pill cpm-pill--${o.tone}`} aria-pressed={show === o.key}
            onClick={() => setShow(show === o.key ? '' : o.key)}>
            <span className="cpm-pill__glyph" aria-hidden>{o.glyph}</span>{`${o.word} ${c[COUNT_OF[o.key]] ?? 0}`}
          </button>
        ))}
      </div>
      {plan.missingColumns.length > 0 && <p className="lt-error">{`The file has no column for: ${plan.missingColumns.join(', ')}.`}</p>}
      <div className="in-review">
        <table className="lt-mini">
          <thead><tr><th>Tag</th><th>Result</th><th>What changes</th></tr></thead>
          <tbody>
            {rows.length === 0
              ? <tr><td colSpan={3} className="lt-muted">{`${n(c.unchanged, 'device is', 'devices are')} the same as in the list.`}</td></tr>
              : rows.map(r => {
                const o = OUTCOMES.find(x => x.key === r.outcome);
                return (
                  <tr key={`${r.line}-${r.tagKey ?? r.tagName ?? ''}`}>
                    <td><strong>{r.tagName || r.tagKey || '—'}</strong></td>
                    <td>{o ? <LtPill tone={o.tone} glyph={o.glyph}>{o.word}</LtPill> : r.outcome}</td>
                    <td>{changeText(r)}</td>
                  </tr>
                );
              })}
          </tbody>
        </table>
      </div>
      {c.notInFile > 0 && <p className="lt-note">{`${n(c.notInFile, 'device', 'devices')} in the list ${c.notInFile === 1 ? 'is' : 'are'} not in this file. They stay in the list.`}</p>}
    </>
  );
};

export const DeviceImportDialog: React.FC<{ onClose: () => void }> = ({ onClose }) => {
  const elevated = isElevated(useAuthStore(s => s.user));
  const run = useImportDevices();
  const [step, setStep] = useState<Step>('file');
  const [chosen, setChosen] = useState<Chosen | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [plan, setPlan] = useState<ImportPlan | null>(null);
  const [applied, setApplied] = useState<ImportPlan | null>(null);
  const [error, setError] = useState<string | null>(null);
  const busy = run.isPending;

  const onFile = async (file: File | undefined) => {
    setFileError(null);
    setError(null);
    if (!file) return;
    if (!/\.csv$/i.test(file.name)) { setFileError(`${file.name} is not a CSV file.`); return; }
    if (file.size > MAX_DEVICE_FILE_BYTES) { setFileError('The file is larger than 5 MB, the most one import takes.'); return; }
    try {
      const text = await readText(file);
      setChosen({ name: file.name, text, rows: dataRows(text) });
      setPlan(null);
    } catch {
      setFileError('The file could not be read.');
    }
  };

  const send = (apply: boolean) => {
    if (!chosen) return;
    setError(null);
    run.mutate({ csv: chosen.text, fileName: chosen.name, apply }, {
      onSuccess: r => {
        if (apply) setApplied(r.plan);
        else { setPlan(r.plan); setStep('review'); }
      },
      onError: e => setError(errorText(e)),
    });
  };

  const at = TABS.findIndex(t => t.value === step);
  const counts = (applied ?? plan)?.counts;
  const changes = counts ? changesOf(counts) : 0;
  const close = () => { if (!busy) onClose(); };

  if (!elevated) {
    return (
      <Dialog open size="wide" title="Import device list" onClose={onClose}
        footer={<ObcButton variant="raised" onClick={onClose}>Close</ObcButton>}>
        <p>Needs an administrator</p>
      </Dialog>
    );
  }

  const footer = applied
    ? <ObcButton variant="raised" onClick={onClose}>Close</ObcButton>
    : (
      <>
        <ObcButton variant="flat" disabled={busy} onClick={onClose}>Cancel</ObcButton>
        {at > 0 && <ObcButton variant="normal" disabled={busy} onClick={() => setStep(TABS[at - 1].value)}>Back</ObcButton>}
        {step === 'file' && (
          <ReasonedButton variant="raised" disabled={!chosen || busy} reason={!chosen ? 'Choose the device list file first' : null}
            onClick={() => send(false)}>
            {busy ? 'Checking the file…' : 'Next: Review →'}
          </ReasonedButton>
        )}
        {step === 'review' && <ObcButton variant="raised" onClick={() => setStep('apply')}>Next: Apply →</ObcButton>}
        {step === 'apply' && (
          <ReasonedButton variant="raised" disabled={changes === 0 || busy} reason={changes === 0 ? 'Nothing to change' : null}
            onClick={() => send(true)}>
            {busy ? 'Applying…' : `Apply ${n(changes, 'change', 'changes')}`}
          </ReasonedButton>
        )}
      </>
    );

  return (
    <Dialog open size="wide" title="Import device list" onClose={close} footer={footer}>
      <Tabs idBase={ID} label="Import device list" value={step}
        options={TABS.map((t, i) => ({ value: t.value, label: t.label, disabled: busy || i > at || (!!applied && t.value !== 'apply') }))}
        onChange={v => setStep(v)} />
      <div {...tabPanelProps(ID, step)}>
        {step === 'file' && <FileStep chosen={chosen} fileError={fileError} onFile={f => { void onFile(f); }} />}
        {step === 'review' && plan && <ReviewStep plan={plan} />}
        {step === 'apply' && counts && (applied
          ? (
            <>
              <p className="in-applied"><LtPill>Applied</LtPill>{`${summary(counts)} ${n(counts.rejected, 'row', 'rows')} refused.`}</p>
              <p className="lt-note">Refused rows are not imported. Fix them in Instrumental and import again.</p>
            </>
          )
          : (
            <p>
              <b>{`${n(changes, 'change', 'changes')} to apply:`}</b>
              {` ${summary(counts)} ${n(counts.rejected, 'refused row is', 'refused rows are')} skipped.`}
            </p>
          ))}
        {error && <p className="lt-error" role="alert">{error}</p>}
      </div>
    </Dialog>
  );
};

export default DeviceImportDialog;
