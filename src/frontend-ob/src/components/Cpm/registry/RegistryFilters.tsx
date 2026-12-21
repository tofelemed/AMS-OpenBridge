/**
 * CHG-168 (owner review, answer 1): the list's one filter row, inside the list card and 32 px high. Search first (it matches the
 * tag, service, site, area, unit and type), then ONE dropdown that merged Show retired and the three configuration-limit counts,
 * then Export CSV (owner answer 3c). "Configuration limits unavailable" with Retry sits beside the dropdown when the fleet
 * summary cannot be read; the limit options then carry no number. CHG-201: the search's hint is the approved mockup's.
 * CHG-317 (loop types, owner Q3): a second dropdown, Loop structure, beside today's (the two cannot be combined into one),
 * each option with its count of loops.
 * CHG-450 (UI cleanup, owner review 21 Dec): the tab's own buttons (Bulk import, Add loop) at the row's end; the search's hint is
 * "Search loop" (it still matches the description, unit and type).
 */
import React from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import type { RegistryView, ViewCounts } from './registryView';
import { viewOptions } from './registryView';
import type { StructureFilter } from './structures/structureWords';
import './looptypes/looptypes.css';

export const RegistryFilters: React.FC<{
  search: string;
  onSearch: (v: string) => void;
  view: RegistryView;
  onView: (v: RegistryView) => void;
  counts: ViewCounts;
  /** The fleet summary failed: its error state, beside the dropdown. */
  limitsError?: { retry: () => void } | null;
  onExport: () => void;
  /** CHG-317: the Loop structure dropdown; absent while the structures are being read. */
  structure?: { value: StructureFilter; options: Array<{ value: StructureFilter; label: string }>; onChange: (v: StructureFilter) => void };
  /** CHG-450: the tab's own buttons, at the row's end. */
  end?: React.ReactNode;
}> = ({ search, onSearch, view, onView, counts, limitsError, onExport, structure, end }) => (
  <div className="cpm-compact cpm-reg-filters" role="group" aria-label="Loop filters">
    <input className="cpm-input" type="search" aria-label="Find loop" placeholder="Search loop"
      value={search} onChange={e => onSearch(e.target.value)} />
    <select className="cpm-select" aria-label="Loops shown" value={view} onChange={e => onView(e.target.value as RegistryView)}>
      {viewOptions(counts).map(o => <option key={o.value} value={o.value}>{o.label}</option>)}
    </select>
    {structure && (
      <select className="cpm-select" aria-label="Loop structure" value={structure.value} onChange={e => structure.onChange(e.target.value as StructureFilter)}>
        {structure.options.map(o => <option key={o.value || 'all'} value={o.value}>{o.label}</option>)}
      </select>
    )}
    {limitsError && (
      <span className="cpm-reg-filters__error" role="status">
        <span className="cpm-field__error">Configuration limits unavailable</span>
        <ObcButton variant="flat" onClick={limitsError.retry}>Retry</ObcButton>
      </span>
    )}
    <ObcButton variant="normal" onClick={onExport}>Export CSV</ObcButton>
    {end && <span className="lt-row-end">{end}</span>}
  </div>
);

export default RegistryFilters;
