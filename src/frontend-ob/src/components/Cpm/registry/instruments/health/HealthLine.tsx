/**
 * CHG-339 (loop types Phase 6B round 1, H2 design section 6): one line under the Instruments tab's three to-do tiles (a fourth
 * tile would wrap alone at 1000 px and the tiles switch views in place, while these open sub-pages). Left: how device health is
 * used now (the site's mode, how many units use their own) and a link to the settings and their history. Right: what health
 * would change over the last 7 days (windows and loops), a link to the list. A cplm-api without the switch answers 404: one
 * muted line, never an error banner.
 */
import React, { useMemo } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useHealthEffects, useHealthMode } from '../../../../../hooks/useLoopRelations';
import { Toggletip } from '../../../../../ui/Toggletip';
import { healthEffectsHref, healthModeHref, isMissing, MODE_HELP, modeWord, periodFrom } from './healthWords';
import './health.css';

export const HealthLine: React.FC = () => {
  const [params] = useSearchParams();
  const mode = useHealthMode();
  const from = useMemo(() => periodFrom('7d'), []);
  const effects = useHealthEffects({ from, limit: 1 }, mode.isSuccess);

  if (mode.isLoading) return null;
  if (mode.isError || !mode.data) {
    return (
      <p className="hl-line hl-line--quiet" role="status">
        {isMissing(mode.error) ? 'Device health use is not available yet.' : 'Device health use could not be loaded.'}
        {!isMissing(mode.error) && <button type="button" className="lt-link" onClick={() => void mode.refetch()}>Retry</button>}
      </p>
    );
  }

  const { site, units } = mode.data;
  const own = units.filter(u => u.override).length;
  const anyEnforced = site.mode === 'ENFORCE' || units.some(u => u.effective === 'ENFORCE');
  const sum = effects.data?.summary;
  return (
    <div className="hl-line" role="group" aria-label="Device health">
      <span className="hl-line__part">
        <span>Device health in results:</span>
        <strong title={MODE_HELP[site.mode]}>{modeWord(site.mode)}</strong>
        {own > 0 && <span className="lt-muted">{`· ${own} unit${own === 1 ? '' : 's'} with their own setting`}</span>}
        <Link className="lt-link" to={healthModeHref(params)}>Settings and history</Link>
        <Toggletip variant="how-to" label="Device health in results">
          <p>{MODE_HELP.WATCH}</p>
          <p>{`“${modeWord('ENFORCE')}”: ${MODE_HELP.ENFORCE.charAt(0).toLowerCase()}${MODE_HELP.ENFORCE.slice(1)}`}</p>
        </Toggletip>
      </span>
      {sum && (
        <span className="hl-line__part">
          <span>{anyEnforced ? 'What health changed' : 'What health would change'}</span>
          <Link className="lt-link" to={healthEffectsHref(params)} title="Last 7 days. Open the windows and loops behind it.">
            <span className="hl-num">{sum.windows}</span>{` window${sum.windows === 1 ? '' : 's'} on `}
            <span className="hl-num">{sum.loops}</span>{` loop${sum.loops === 1 ? '' : 's'}`}
          </Link>
          <span className="lt-muted">last 7 days</span>
        </span>
      )}
    </div>
  );
};

export default HealthLine;
