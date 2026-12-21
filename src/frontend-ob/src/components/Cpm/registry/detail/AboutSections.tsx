/**
 * CHG-201 (owner-approved mockup, 15 Nov 2026): the Loop detail page's fact cards, each fact once, in plain words.
 * Where it is: Plant, Area, Unit by the asset model's names (never the slugs), the control station when the description names
 * one, the zone times are shown in. How it is controlled: the loop type and the model dimensions in the editor's words
 * (loopWords), where they came from in one muted line. Analysis settings: the assessment settings ("Standard", else the name a
 * person gave them) with Gate Configuration ↗, step tests, how data arrives, monitoring. Changes: added and last changed in the
 * app's day style (owner Q5: no time format change), and a retired loop's open episode (UI-131); left out when there is none.
 * CHG-451 (owner review 21 Dec 2026): the control station is said once, in the head; the old "Control structure" (the loop
 * model's topology) and the where-it-came-from line went (the Structure card shows the real structures); monitoring is said
 * once, in the head's pill. Each card's Edit opens Edit loop on its tab.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import type { CpmEventFrame, CpmLoop } from '../../../../api/cpmApi';
import { dayStamp } from '../../../Administration/adminTime';
import { configHref } from '../../cpaHref';
import { codeLabel } from '../../vocabulary';
import type { Place } from '../loopFacts';
import {
  acquisitionWord, criticalityWord, loopTypeWord, MODEL_FIELDS, modelWord, profileWord, type ModelDim,
} from '../loopWords';
import { EditButton, Fact, Section } from './Section';

const DASH = '—';

type OnEdit = (() => void) | undefined;
const edit = (onEdit: OnEdit) => onEdit && <EditButton onClick={onEdit} />;

export const WhereSection: React.FC<{ loop: CpmLoop; place: Place; onEdit?: () => void }> = ({ loop, place, onEdit }) => (
  <Section title="Where it is" end={edit(onEdit)}>
    <Fact label="Plant">{place.plant ?? DASH}</Fact>
    <Fact label="Area">{place.area ?? DASH}</Fact>
    <Fact label="Unit">{place.unit ?? DASH}</Fact>
    <Fact label="Times shown in">{loop.timezone?.trim() || 'UTC'}</Fact>
  </Section>
);

const DIMENSIONS: ModelDim[] = ['commandPath', 'objectiveType', 'dynamicClass'];

export const ControlSection: React.FC<{ loop: CpmLoop; onEdit?: () => void }> = ({ loop, onEdit }) => {
  const m = loop.model;
  const type = loopTypeWord(loop.loopType);
  // The service is the loop type's own unless a person declared another.
  const service = m?.serviceFamily && m.classificationSource?.toUpperCase() === 'EXPLICIT' ? modelWord('serviceFamily', m.serviceFamily) : null;
  return (
    <Section title="How it is controlled" end={edit(onEdit)}>
      <Fact label="Type">{type}</Fact>
      {service && service !== type && <Fact label={MODEL_FIELDS.serviceFamily}>{service}</Fact>}
      {m && DIMENSIONS.map(d => <Fact key={d} label={MODEL_FIELDS[d]}>{modelWord(d, m[d])}</Fact>)}
      <Fact label="Criticality">{criticalityWord(loop.criticality)}</Fact>
    </Section>
  );
};

export const AnalysisSection: React.FC<{ loop: CpmLoop; canReadConfig: boolean; onEdit?: () => void }> = ({ loop, canReadConfig, onEdit }) => (
  <Section title="Analysis settings" end={edit(onEdit)}>
    <Fact label="Assessment settings">
      {profileWord(loop.thresholdProfileId)}
      {canReadConfig && <>{' '}<Link className="cpm-link cpm-reg-kv__link" to={configHref({ loop: loop.loopId })}>Gate Configuration ↗</Link></>}
    </Fact>
    <Fact label="Step tests">{loop.stepTestApproved ? 'Allowed' : 'Not allowed'}</Fact>
    <Fact label="Data arrives">{acquisitionWord(loop.model?.acquisition?.mode)}</Fact>
  </Section>
);

export const ChangesSection: React.FC<{ loop: CpmLoop; openEpisode?: Pick<CpmEventFrame, 'family' | 'opened_at'> | null }> = ({ loop, openEpisode }) => {
  if (!loop.createdAt && !loop.updatedAt && !openEpisode) return null;
  return (
    <Section title="Changes">
      {loop.createdAt && <Fact label="Added">{dayStamp(loop.createdAt)}</Fact>}
      {loop.updatedAt && <Fact label="Last changed">{dayStamp(loop.updatedAt)}</Fact>}
      {openEpisode && <Fact label="Open episode">{`${codeLabel(openEpisode.family)}, open since ${dayStamp(openEpisode.opened_at)}`}</Fact>}
    </Section>
  );
};
