// CHG-260: the frontend's mode vocabulary is contracts/mode-vocabulary/v1.json, and no input recognised before v1 changes its
// automatic answer (RCAS is the one designed change). Both former frontend copies are checked: utils classifyMode and the
// mode track's classifyMode (Cpm/shared.tsx, now modeTrackClass re-exported).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { classifyMode, MODE_CLASS_AUTOMATIC, MODE_WORDS, modeTrackClass, modeWordClass, type ModeWordClass } from './modeVocabulary';

interface Contract {
  version: number;
  classes: Record<string, { automatic: boolean }>;
  words: Record<string, string>;
  fallback: { contains: Array<{ text: string; class: string }> };
}

// src/frontend-ob/src/utils -> repo root
const contract = JSON.parse(readFileSync(join(__dirname, '..', '..', '..', '..', 'contracts', 'mode-vocabulary', 'v1.json'), 'utf8')) as Contract;

// The v2.10.3 copies, verbatim.
const OLD_AUTO = new Set(['AUTO', 'AUT', 'A', 'AUTOMATIC', 'NORMAL', 'NORM', 'CAS', 'CASC', 'CASCADE', 'RSP', 'DDC', 'SUP', 'SUPERVISORY']);
const OLD_MANUAL = new Set(['MAN', 'MANUAL', 'M', 'IMAN', 'ROUT', 'LO', 'LOCAL', 'OFF', 'TRACK']);

function oldUtilsClassify(token: string): 'auto' | 'manual' | 'unrecognised' {
  const m = token.trim().toUpperCase();
  if (!m || m === 'UNKNOWN') return 'unrecognised';
  if (OLD_MANUAL.has(m)) return 'manual';
  if (OLD_AUTO.has(m)) return 'auto';
  if (m.includes('AUTO') || m.includes('CASCADE')) return 'auto';
  return 'unrecognised';
}

function oldTrackClassify(mode: string | null | undefined): 'auto' | 'manual' | 'unknown' {
  if (mode == null) return 'unknown';
  const m = mode.trim().toUpperCase();
  if (m === '' || m === 'UNKNOWN') return 'unknown';
  if (OLD_MANUAL.has(m)) return 'manual';
  if (OLD_AUTO.has(m)) return 'auto';
  if (m.includes('AUTO') || m.includes('CASCADE')) return 'auto';
  if (m.includes('MAN')) return 'manual';
  return 'unknown';
}

const TRICKY = ['', ' ', 'UNKNOWN', 'unknown', ' Unknown ', 'AUT IMAN', 'IMAN AUT', 'AUTO-CAS', 'Auto-Cas', 'AUTO CAS',
  'CASCADE-SLAVE', 'MAN-AUTO', 'IMAN-TRACK', 'AUTOMANUAL', 'NOT AUTO', 'NO-AUTO', 'LOCAL AUTO', 'OFFAUTO', 'CASCADED',
  'XCASCADEX', 'R-CAS', 'RCAS1', 'CAS2', 'AUT/MAN', 'MAN/AUT', 'O/S AUTO', 'OOS-CAS', 'TRACKING', 'PRIMARY', 'OUT OF SERVICE',
  '0', '1', '2', '3', '4', '5', '-1', 'AU', 'AUTOM', 'NOR', 'SUPV', '﻿AUT', ' AUT', 'AUT ', 'ＡＵＴ', 'auto\n',
  'Cascade Slave', 'constructor', '__proto__', 'toString', 'HASOWNPROPERTY'];

function probes(): string[] {
  const words = new Set<string>([...OLD_AUTO, ...OLD_MANUAL, ...Object.keys(contract.words)]);
  const out = new Set<string>();
  for (const w of words) [w, w.toLowerCase(), ` ${w} `, `${w}\t`].forEach(p => out.add(p));
  TRICKY.forEach(t => out.add(t));
  return [...out];
}

const RCAS_VARIANTS = ['RCAS', 'rcas', ' RCAS ', 'RCAS\t'];

describe('mode vocabulary contract', () => {
  it('is the contract file', () => {
    expect(contract.version).toBe(1);
    expect({ ...MODE_WORDS }).toEqual(contract.words);
    expect(Object.keys(MODE_CLASS_AUTOMATIC).sort()).toEqual(Object.keys(contract.classes).sort());
    for (const [cls, declared] of Object.entries(contract.classes)) {
      expect(MODE_CLASS_AUTOMATIC[cls as ModeWordClass]).toBe(declared.automatic);
    }
    for (const f of contract.fallback.contains) expect(modeWordClass(`X-${f.text}-Y`)).toBe(f.class);
    expect(modeWordClass('AUTO-CASCADE')).toBe('AUTOMATIC');
  });

  it('keeps every automatic answer of before (RCAS is the designed change)', () => {
    const all = probes();
    expect(all.length).toBeGreaterThan(100);
    const changed = all.filter(p => (classifyMode(p) === 'auto') !== (oldUtilsClassify(p) === 'auto'));
    expect(changed.sort()).toEqual([...RCAS_VARIANTS].sort());
    // a word recognised before keeps its exact class (auto / manual), not only its automatic answer
    for (const p of all) {
      if (oldUtilsClassify(p) !== 'unrecognised') expect(classifyMode(p)).toBe(oldUtilsClassify(p));
    }
  });

  it('keeps the mode track of before (RCAS auto; the other new words now read manual, as not automatic)', () => {
    const all: Array<string | null | undefined> = [...probes(), null, undefined];
    const changedAuto = all.filter(p => (modeTrackClass(p) === 'auto') !== (oldTrackClassify(p) === 'auto'));
    expect(changedAuto.sort()).toEqual([...RCAS_VARIANTS].sort());
    for (const p of all) {
      if (oldTrackClassify(p) !== 'unknown') expect(modeTrackClass(p)).toBe(oldTrackClassify(p));
    }
  });
});
