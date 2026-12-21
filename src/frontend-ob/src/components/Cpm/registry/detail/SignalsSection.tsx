/**
 * CHG-201 (owner-approved mockup, 15 Nov 2026): the Loop detail page's Signals card, full width. Each role with its pen (the one
 * signal colour source, --signal-*), its plain name, its DCS tag (never the path), its range with the unit and whether data
 * arrives (from the loop's readiness, read once by the page). A readiness that cannot be read leaves the rest of the table and
 * says so, with Retry.
 * CHG-451 (owner review 21 Dec 2026): the one place to map an instrument. A Device column shows each signal's linked device
 * (Loop Explorer's SignalDevices: the tag links to the device page, with its state) or, on the PV and valve rows, the suggested
 * one. An administrator gets Link device / Change / End link on the row; `ask` (the page's ?link=<SIGNAL>) opens Link device
 * (?link=VP: the valve row, VP or OP when no VP is connected).
 */
import React, { useEffect, useState } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { CpmLoop, CpmReadiness } from '../../../../api/cpmApi';
import type { InstrumentLink } from '../../../../api/cpm/instruments';
import { useLoopDevices } from '../../../../hooks/useLoopRelations';
import { useLoopSuggestions } from '../../../../hooks/useLoopTypes';
import { DataTable, type Column } from '../../../../ui/DataTable';
import { SignalDevices } from '../../looptypes/LoopTypeParts';
import { EndLinkDialog } from '../instruments/EndLinkDialog';
import { WordPill, type PillWord } from '../WordPill';
import { LinkDeviceDialog, mainKindOf, type LinkMode } from './LinkDeviceDialog';
import { DATA_WORD, signalRows, type DataState, type SignalRow } from './signalRows';
import { EditButton, Section } from './Section';

const PILL: Partial<Record<DataState, PillWord['tone']>> = { receiving: 'plain', none: 'warn', expected: 'warn' };

const DataCell: React.FC<{ state: DataState }> = ({ state }) => {
  const tone = PILL[state];
  return tone ? <WordPill word={{ label: DATA_WORD[state], tone, glyph: tone === 'warn' ? '!' : undefined }} /> : <>{DATA_WORD[state]}</>;
};

const DASH = '—';
/** "0 – 2,500 kg/h", "0 – 100 %", or a dash. */
const rangeOf = (r: SignalRow) => (r.range !== DASH && r.unit !== DASH ? `${r.range} ${r.unit}` : r.range !== DASH ? r.range : r.unit);

/** The rows that carry a device: PV its transmitter, VP the valve positioner (OP when no VP is connected), a second valve. */
function deviceKeys(rows: SignalRow[]): Set<string> {
  const vpConnected = rows.some(r => r.key === 'VP' && r.sourceTag);
  return new Set(rows.filter(r => r.key === 'PV' || (r.key === 'VP' && vpConnected) || (r.key === 'OP' && !vpConnected) || /^VP_/.test(r.key)).map(r => r.key));
}

interface ReadinessQuery {
  data?: Pick<CpmReadiness, 'checks'> & Partial<Pick<CpmReadiness, 'evidence'>>;
  isError?: boolean;
  refetch?: () => unknown;
}

export const SignalsSection: React.FC<{
  loop: CpmLoop;
  readiness: ReadinessQuery;
  /** Administrator: may link, change and end devices. */
  admin: boolean;
  /** The page's ?link=<SIGNAL>: opens Link device for that signal once. */
  ask?: string | null;
  onEdit?: () => void;
}> = ({ loop, readiness, admin, ask, onEdit }) => {
  const { bySignal } = useLoopDevices(loop.loopId);
  const suggestions = useLoopSuggestions(loop.loopId).data ?? [];
  const [linking, setLinking] = useState<{ role: string; ask: LinkMode } | null>(null);
  const [ending, setEnding] = useState<InstrumentLink | null>(null);
  const rows = signalRows(loop, readiness.data);
  const withDevice = deviceKeys(rows);

  useEffect(() => {
    if (!ask || !admin) return;
    // ?link=VP names the valve row: VP, or OP when the loop has no valve position connected.
    const asked = ask.toUpperCase();
    const role = asked === 'VP' && !withDevice.has('VP') ? 'OP' : asked;
    const main = bySignal.get(role)?.find(d => d.link.linkKind === mainKindOf(role));
    setLinking({ role, ask: main ? { mode: 'change', link: main.link } : { mode: 'link' } });
    // only the ask opens it; the links read later must not reopen a closed dialog
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ask, admin]);

  const suggestedFor = (key: string) => suggestions.find(s => s.signalRole.toUpperCase() === key || (key !== 'PV' && s.kind === 'VALVE_POSITIONER'))?.tagName;
  const deviceCell = (r: SignalRow) => {
    const devices = bySignal.get(r.key);
    if (devices?.length) return <SignalDevices devices={devices} />;
    if (!withDevice.has(r.key)) return <span className="cpm-reg-muted">{DASH}</span>;
    const suggested = suggestedFor(r.key);
    return suggested ? <span className="cpm-reg-muted">Suggested: {suggested}</span> : <SignalDevices devices={undefined} />;
  };
  const actions = (r: SignalRow) => {
    const devices = bySignal.get(r.key) ?? [];
    if (!devices.length && !withDevice.has(r.key)) return null;
    if (!devices.length) return <ObcButton variant="normal" onClick={() => setLinking({ role: r.key, ask: { mode: 'link' } })}>Link device</ObcButton>;
    return (
      <span className="cpm-reg-devacts">
        {devices.map(d => (
          <React.Fragment key={d.link.linkId}>
            <ObcButton variant="normal" onClick={() => setLinking({ role: r.key, ask: { mode: 'change', link: d.link } })}>Change</ObcButton>
            <ObcButton variant="normal" onClick={() => setEnding(d.link)}>End link</ObcButton>
          </React.Fragment>
        ))}
        <ObcButton variant="flat" onClick={() => setLinking({ role: r.key, ask: { mode: 'another' } })}>Add another</ObcButton>
      </span>
    );
  };

  const columns: Array<Column<SignalRow>> = [
    {
      key: 'signal', header: 'Signal',
      cell: r => (
        <span className="cpm-reg-sig">
          <span className="cpm-reg-swatch" data-pen={r.pen ?? undefined} aria-hidden />
          <span className="cpm-reg-sig__text"><strong>{r.role}</strong><span className="cpm-reg-desc">{r.name}</span></span>
        </span>
      ),
    },
    { key: 'tag', header: 'DCS tag', cell: r => r.sourceTag ?? <span className="cpm-reg-muted">{r.missing}</span> },
    { key: 'range', header: 'Range', cell: rangeOf },
    { key: 'data', header: 'Data', cell: r => <DataCell state={r.data} /> },
    { key: 'device', header: 'Device', cell: deviceCell },
    ...(admin ? [{ key: 'act', header: <span className="ui-sr">Device actions</span>, label: 'Device actions', align: 'end' as const, cell: actions }] : []),
  ];
  const endTag = ending ? bySignal.get(ending.signalRole.toUpperCase())?.find(d => d.link.linkId === ending.linkId)?.device?.tagName ?? ending.tagKey : '';

  return (
    <Section title="Signals" wide end={onEdit && <EditButton onClick={onEdit} />}>
      <div className="cpm-reg-signals">
        <DataTable caption="The loop’s signals" columns={columns} rows={rows} rowKey={r => r.key} />
      </div>
      {readiness.isError && (
        <p className="cpm-reg-note cpm-reg-retry">
          Whether data arrives could not be read.{' '}
          <ObcButton variant="flat" onClick={() => void readiness.refetch?.()}>Retry</ObcButton>
        </p>
      )}
      {linking && <LinkDeviceDialog loopId={loop.loopId} role={linking.role} ask={linking.ask} onClose={() => setLinking(null)} />}
      {ending && <EndLinkDialog link={ending} tag={endTag} onClose={() => setEnding(null)} />}
    </Section>
  );
};

export default SignalsSection;
