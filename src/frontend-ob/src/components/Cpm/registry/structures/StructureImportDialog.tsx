'use client';

/**
 * CHG-320 (loop types Phase 6A, owner-approved sample loop-types-structures.html): Import structures. The same steps as the
 * device import: choose the file, review each row (New, Unchanged, Refused with the reason; the counts filter the rows), then
 * import the new ones. Each is saved as Add structure saves it (an Administrator's cascade confirmed, an Engineer's waiting for
 * a second person); a row the server still refuses is listed with its sentence, the others are kept.
 */
import React, { useMemo, useRef, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { ObiFileUploadGoogle } from '@oicl/openbridge-webcomponents-react/icons/icon-file-upload-google';
import { Dialog } from '../../../../ui/Dialog';
import { Toggletip } from '../../../../ui/Toggletip';
import type { CpmLoop } from '../../../../api/cpmApi';
import type { ControlStructure } from '../../../../api/cpm/structures';
import { useCreateStructure } from '../../../../hooks/useLoopTypes';
import { downloadTextFile } from '../../../../utils/csv';
import { reasonOf } from '../../ActionReceipt';
import { LtPill } from '../looptypes/LtParts';
import { classifyStructureCsv, STRUCTURE_CSV_HEADER, type StructureCsvRow } from './structureCsv';
import { requestOf } from './structureDraft';

const MAX_BYTES = 1024 * 1024;
const OUT = [
  { key: 'NEW', word: 'New', glyph: '+', tone: 'info' },
  { key: 'UNCHANGED', word: 'Unchanged', glyph: '=', tone: 'muted' },
  { key: 'REFUSED', word: 'Refused', glyph: '✕', tone: 'warn' },
] as const;

export const StructureImportDialog: React.FC<{
  loops: CpmLoop[];
  existing: ControlStructure[];
  elevated: boolean;
  onClose: () => void;
}> = ({ loops, existing, elevated, onClose }) => {
  const input = useRef<HTMLInputElement>(null);
  const create = useCreateStructure();
  const [file, setFile] = useState<{ name: string; text: string } | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [show, setShow] = useState<string>('');
  const [running, setRunning] = useState(false);
  const [done, setDone] = useState<{ saved: number; failed: Array<{ row: StructureCsvRow; why: string }> } | null>(null);
  const checked = useMemo(() => (file ? classifyStructureCsv(file.text, loops, existing) : null), [file, loops, existing]);
  const rows = checked?.rows ?? [];
  const count = (k: string) => rows.filter(r => r.outcome === k).length;
  const fresh = rows.filter(r => r.outcome === 'NEW');

  const pick = async (f: File | undefined) => {
    setFileError(null); setShow(''); setDone(null);
    if (!f) return;
    if (f.size > MAX_BYTES) { setFileError('The file is larger than 1 MB.'); return; }
    setFile({ name: f.name, text: await f.text() });
  };
  const run = async () => {
    setRunning(true);
    const failed: Array<{ row: StructureCsvRow; why: string }> = [];
    let saved = 0;
    for (const row of fresh) {
      try { await create.mutateAsync(requestOf(row.draft!)); saved++; } catch (e) { failed.push({ row, why: reasonOf(e) }); }
    }
    setRunning(false);
    setDone({ saved, failed });
  };

  const footer = done
    ? <ObcButton variant="raised" onClick={onClose}>Close</ObcButton>
    : (
      <>
        <ObcButton variant="normal" disabled={running} onClick={onClose}>Cancel</ObcButton>
        <ObcButton variant="raised" disabled={running || fresh.length === 0} onClick={() => void run()}>
          {running ? 'Importing…' : `Import ${fresh.length} structure${fresh.length === 1 ? '' : 's'}`}
        </ObcButton>
      </>
    );

  return (
    <Dialog open size="wide" title="Import structures" onClose={() => { if (!running) onClose(); }} footer={footer}
      subtitle={file ? `${file.name} · ${rows.length} row${rows.length === 1 ? '' : 's'}` : undefined}>
      <div className="lt-drop">
        <input ref={input} type="file" accept=".csv,text/csv" hidden aria-hidden="true" tabIndex={-1} data-testid="structure-file"
          onChange={e => void pick(e.target.files?.[0])} />
        <ObcButton variant="raised" showLeadingIcon onClick={() => input.current?.click()}>
          <ObiFileUploadGoogle slot="leading-icon" />Choose CSV file
        </ObcButton>
        <Toggletip variant="how-to" label="Structure file">
          <p>Columns: {STRUCTURE_CSV_HEADER.replace(/,/g, ', ')}.</p>
          <p>The first loop is a cascade’s master, the second its slave. Nothing is saved until you import.</p>
          <p>Other structures: the first loop is the ratio loop, the controller, a competing loop or the corrected loop; the second the wild flow, valve A, the other competing loop or the input loop. Settings are entered with Change on the structure’s page.</p>
        </Toggletip>
        <ObcButton variant="flat" onClick={() => downloadTextFile('structures-template.csv', `${STRUCTURE_CSV_HEADER}\nCascade,TIC10101,TIC10102,valve,,\n`)}>Download template</ObcButton>
      </div>
      {fileError && <p className="lt-error" role="alert">{fileError}</p>}
      {checked?.problem && <p className="lt-error" role="alert">{checked.problem}</p>}
      {rows.length > 0 && !done && (
        <>
          <div className="lt-counts lt-part">
            {OUT.map(o => (
              <button key={o.key} type="button" className={`cpm-pill cpm-pill--${o.tone}`} aria-pressed={show === o.key}
                onClick={() => setShow(s => (s === o.key ? '' : o.key))}>
                <span className="cpm-pill__glyph" aria-hidden>{o.glyph}</span>{o.word} {count(o.key)}
              </button>
            ))}
          </div>
          <table className="lt-mini">
            <thead><tr><th>Row</th><th>Structure</th><th>Result</th></tr></thead>
            <tbody>
              {rows.filter(r => !show || r.outcome === show).map(r => (
                <tr key={r.line}>
                  <td>{r.line}</td><td>{r.text}</td>
                  <td>{r.outcome === 'REFUSED' ? `Refused: ${r.reason}` : r.outcome === 'NEW' ? 'New' : 'Unchanged'}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <p className="lt-note">{elevated ? 'Imported cascades are saved as confirmed.' : 'Imported structures wait for a second person to confirm them.'}</p>
        </>
      )}
      {done && (
        <div className="lt-part">
          <p><LtPill>Imported</LtPill> {done.saved} saved{done.failed.length ? `, ${done.failed.length} not saved` : ''}.</p>
          {done.failed.map(f => <p key={f.row.line} className="lt-error">Row {f.row.line}: {f.why}</p>)}
        </div>
      )}
    </Dialog>
  );
};

export default StructureImportDialog;
