/**
 * CHG-098 (SME review 2 #28): the wizard's review step. It lists the actual signal path per role (not just the role names);
 * for an edit it leads with the changed settings only, before -> after, each with its expected effect.
 * CHG-168 (owner review): Changes (an edit only; "Nothing has changed. Saving re-submits the loop as it is." stays) and All
 * settings open in two columns (the disclosure, the eyebrow, the tag and the READY TO SAVE pill went); a path reads under the
 * plant path ("…/fic10401.pv"), whole on hover; the pipeline windows are behind the All settings ?.
 * CHG-324 (loop types Phase 6A): the normal mode, a new structure and devices linked in this session join the Changes list
 * (a new loop shows Changes too when it has any of them).
 * CHG-451 (owner review 21 Dec 2026): All settings without its "?" (engine internals), in the loop page's words (plant names,
 * type and criticality words); "No changes." when nothing changed.
 */
import React from 'react';
import { SIGNAL_ROLES } from '../../plantLocation';
import { applicabilitySummary } from '../../optionalInputs';
import { shortPath } from '../signalPath';
import { usePlantLocations } from '../../plantLocation';
import { placeOf } from '../loopFacts';
import { criticalityWord, loopTypeWord } from '../loopWords';
import { isExplicit } from './ClassificationStep';
import { diffSettings, locationText, rangeText } from './changeSummary';
import type { WizardState } from './wizardForm';
import { MEMBER_SIGNAL_ROLES } from '../../../../api/cpm/structures';
import { memberSignalWord } from '../../looptypes/structureTypeWords';
import { Part } from './editorParts';
import type { ReviewExtra } from './useLoopTypesEdit';
import './wizard.css';

const Row: React.FC<{ label: string; children: React.ReactNode }> = ({ label, children }) => (
  <div className="cpm-review-row">
    <span className="cpm-review-row__label">{label}</span>
    <span className="cpm-review-row__value">{children}</span>
  </div>
);

const AllSettings: React.FC<{ form: WizardState; isNew: boolean }> = ({ form, isNew }) => {
  const loc = { site: form.site, area: form.area, unit: form.unit };
  const locations = usePlantLocations().data;
  const place = placeOf(locations, form);
  const placeText = locations ? [place.plant, place.area, place.unit].filter(Boolean).join(' · ') : '';
  return (
    <div className="cpm-review-list cpm-review-list--two">
      {isNew && <Row label="Tag">{form.loopId || '—'}</Row>}
      <Row label="Description">{form.displayName}</Row>
      <Row label="Location">{placeText || locationText(form)}</Row>
      <Row label="Type">{loopTypeWord(form.loopType)}</Row>
      <Row label="Criticality">{criticalityWord(form.criticality)}</Row>
      <Row label="Model">{isExplicit(form.model) ? 'Set by a person' : 'Set from the loop type'}</Row>
      <Row label="Gate profile">{form.thresholdProfileId.trim() || 'default'}</Row>
      {SIGNAL_ROLES.map(role => (
        <Row key={role} label={`${role.toUpperCase()} path`}>
          {form[role].trim()
            ? <span className="cpm-mono" title={form[role].trim()}>{shortPath(form[role].trim(), loc)}</span>
            : <span className="cpm-copy">not mapped</span>}
        </Row>
      ))}
      {/* CHG-383: the structure signals the loop has (none for most loops) */}
      {MEMBER_SIGNAL_ROLES.filter(r => form.memberSignals?.[r]?.trim()).map(r => (
        <Row key={r} label={memberSignalWord(r)}>
          <span className="cpm-mono" title={form.memberSignals![r]!.trim()}>{shortPath(form.memberSignals![r]!.trim(), loc)}</span>
        </Row>
      ))}
      <Row label="PV range">{rangeText(form.pvMin, form.pvMax, form.pvUnit)}</Row>
      <Row label="OP range">{rangeText(form.opMin, form.opMax)}</Row>
      <Row label="Optional inputs">{applicabilitySummary(form.vpApplicability, form.peerApplicability)}</Row>
      <Row label="Monitored">{form.enableMonitoring ? 'Yes' : 'No'}</Row>
    </div>
  );
};

export const ReviewStep: React.FC<{
  form: WizardState;
  /** The stored loop as the form first showed it; present only for an edit. */
  original?: WizardState;
  error?: string | null;
  /** CHG-324: the Structure tab's and the devices' changes. */
  extra?: ReviewExtra[];
}> = ({ form, original, error, extra = [] }) => {
  const changes = [...(original ? diffSettings(original, form) : []), ...extra];
  return (
    <>
      {(original || extra.length > 0) && (
        <Part title="Changes">
          {changes.length === 0
            ? <p className="cpm-copy">No changes.</p>
            : (
              <div className="cpm-review-list" data-testid="cpm-review-changes">
                {changes.map(c => (
                  <div key={c.key} className="cpm-review-row">
                    <span className="cpm-review-row__label">{c.label}</span>
                    <span className="cpm-review-row__value">
                      <span className="cpm-review-change__from">{c.before}</span>
                      <span className="cpm-review-change__arrow" aria-label="changes to">→</span>
                      <strong>{c.after}</strong>
                    </span>
                    <span className="cpm-review-change__effect">{c.effect}</span>
                  </div>
                ))}
              </div>
            )}
        </Part>
      )}
      <Part title="All settings">
        <AllSettings form={form} isNew={!original} />
      </Part>
      {error && <p className="cpm-field__error">{error}</p>}
    </>
  );
};

export default ReviewStep;
