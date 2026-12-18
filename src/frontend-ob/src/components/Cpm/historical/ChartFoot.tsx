'use client';

/**
 * CHG-139: under the chart: how many results the range holds, and the Result key. The key is what the colours of the
 * Mode and Result lanes mean; it opens as a dialog so the lanes stay free of legends. CHG-159 (owner's design): the zoom
 * buttons moved up into the chart's head row, so this is the panel's foot strip.
 * CHG-334 (loop types Phase 6B): when the chart draws the Cascade or device lanes, the key names their colours too.
 */
import React, { useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import { Dialog } from '../../../ui/Dialog';
import { TonePill, type CpmTone } from '../shared';
import { BAND_WORD } from '../vocabulary';
import { NE107_WORD } from '../registry/instruments/deviceWords';

const RESULT_KEY: Array<{ tone: CpmTone; words: string }> = [
  { tone: 'good', words: BAND_WORD.NO_FAULT },
  { tone: 'warn', words: `${BAND_WORD.DETECTED}, ${BAND_WORD.CLASSIFIED} or ${BAND_WORD.SUSPECTED}` },
  { tone: 'bad', words: BAND_WORD.CONFIRMED },
  { tone: 'muted', words: `${BAND_WORD.NOT_EVALUATED} or ${BAND_WORD.NO_DATA.toLowerCase()}` },
];
const MODE_KEY: Array<{ tone: CpmTone; words: string }> = [
  { tone: 'good', words: 'Automatic, cascade' },
  { tone: 'warn', words: 'Manual' },
  { tone: 'muted', words: 'Any other mode' },
];

// CHG-334: the tones of looptypes/stateSegments (closed is neutral, never green; a missing state never looks healthy)
const CASCADE_KEY: Array<{ tone: CpmTone; words: string }> = [
  { tone: 'muted', words: 'Cascade closed, or state unknown' },
  { tone: 'warn', words: 'Cascade open, a loop in manual, or not controlling' },
];
const DEVICE_KEY: Array<{ tone: CpmTone; words: string }> = [
  { tone: 'bad', words: `F ${NE107_WORD.F}` },
  { tone: 'warn', words: `C ${NE107_WORD.C}, S ${NE107_WORD.S}, or No comm` },
  { tone: 'muted', words: `OK, M ${NE107_WORD.M}, or not checked` },
];

export const ChartFoot: React.FC<{
  results: number;
  windowKind: string;
  /** More windows exist than were read. */
  capped: boolean;
  cap: number;
  /** CHG-334: which extra lanes the chart draws, so the key names them; absent = none. */
  lanes?: { cascade?: boolean; devices?: boolean };
}> = ({ results, windowKind, capped, cap, lanes }) => {
  const [keyOpen, setKeyOpen] = useState(false);
  return (
    <div className="cpm-hist-foot" role="status">
      <span className="cpm-copy">
        {results} results · {windowKind} rolling windows{capped ? ` · newest ${cap} read` : ''}
      </span>
      <ObcButton variant="flat" onClick={() => setKeyOpen(true)}>Result key</ObcButton>
      <Dialog open={keyOpen} title="Result key" onClose={() => setKeyOpen(false)}
        footer={<ObcButton variant="normal" onClick={() => setKeyOpen(false)}>Close</ObcButton>}>
        <dl className="cpm-hist-key">
          <dt>Result lane</dt>
          {RESULT_KEY.map(k => <dd key={k.words}><TonePill tone={k.tone}>{k.words}</TonePill></dd>)}
          <dt>Mode lane</dt>
          {MODE_KEY.map(k => <dd key={k.words}><TonePill tone={k.tone}>{k.words}</TonePill></dd>)}
          {lanes?.cascade && <dt>Cascade lane</dt>}
          {lanes?.cascade && CASCADE_KEY.map(k => <dd key={k.words}><TonePill tone={k.tone}>{k.words}</TonePill></dd>)}
          {lanes?.devices && <dt>Device lanes</dt>}
          {lanes?.devices && DEVICE_KEY.map(k => <dd key={k.words}><TonePill tone={k.tone}>{k.words}</TonePill></dd>)}
        </dl>
        <p className="cpm-copy">Each result is marked where its window ends.</p>
      </Dialog>
    </div>
  );
};

export default ChartFoot;
