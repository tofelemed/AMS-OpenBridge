'use client';

/**
 * One strip that states an app-wide API condition, so a gateway outage reads as
 * one fact instead of eight identical panel errors.
 *
 * It deliberately does NOT replace the per-panel errors. Those name WHICH read
 * failed, which is the thing this product must never hide — a global "something
 * went wrong" page would throw away the panels that did load and tell an
 * engineer nothing about what to go and fix.
 *
 * CHG-455 (owner: plain words): two short lines without technical terms; the raw error is the strip's hover title.
 */
import React from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { getApiHealth, subscribeApiHealth, type ApiHealthKind } from '../../api/apiHealth';

const KEPT = 'The values shown are the last ones received.';

const COPY: Record<Exclude<ApiHealthKind, 'ok'>, { title: string; body: string }> = {
  offline: { title: 'No connection', body: KEPT },
  unreachable: { title: 'No connection', body: KEPT },
  degraded: { title: 'Some values could not be loaded', body: KEPT },
};

export const ConnectivityBanner: React.FC = () => {
  const health = React.useSyncExternalStore(subscribeApiHealth, getApiHealth, getApiHealth);
  const queryClient = useQueryClient();

  if (health.kind === 'ok') return null;
  const copy = COPY[health.kind];

  return (
    <div className={`ams-conn ams-conn--${health.kind}`} role="status" aria-live="polite"
      title={health.lastError ?? undefined}>
      <div className="ams-conn__text">
        <strong>{copy.title}</strong>
        <span>{copy.body}</span>
      </div>
      {/* Retries every ACTIVE query at once — the point of a single strip is a
          single recovery action, rather than hunting eight Retry buttons. */}
      <button
        type="button"
        className="ams-conn__retry"
        onClick={() => void queryClient.refetchQueries({ type: 'active' })}
      >
        Retry now
      </button>
    </div>
  );
};

export default ConnectivityBanner;
