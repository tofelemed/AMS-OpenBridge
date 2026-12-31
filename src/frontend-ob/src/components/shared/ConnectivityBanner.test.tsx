// @vitest-environment jsdom
// CHG-455 (owner: plain words, no technical text): the strip says what the reader sees; the raw error is on hover only.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const health = vi.hoisted(() => ({ state: { kind: 'ok', since: null, lastError: null } as { kind: string; since: null; lastError: string | null } }));
vi.mock('../../api/apiHealth', () => ({ subscribeApiHealth: () => () => undefined, getApiHealth: () => health.state }));

import { ConnectivityBanner } from './ConnectivityBanner';

afterEach(cleanup);
const show = (kind: string, lastError: string | null = null) => {
  health.state = { kind, since: null, lastError };
  const client = new QueryClient();
  const refetch = vi.spyOn(client, 'refetchQueries').mockResolvedValue();
  render(<QueryClientProvider client={client}><ConnectivityBanner /></QueryClientProvider>);
  return refetch;
};

describe('ConnectivityBanner', () => {
  it('shows nothing while everything answers', () => {
    show('ok');
    expect(screen.queryByRole('status')).toBeNull();
  });

  it.each(['offline', 'unreachable'])('says No connection when %s', kind => {
    show(kind, 'Failed to fetch');
    const strip = screen.getByRole('status');
    expect(strip.textContent).toBe('No connectionThe values shown are the last ones received.Retry now');
    expect(strip.getAttribute('title')).toBe('Failed to fetch');
  });

  it('says which kind of failure a degraded service is, in the same plain words', () => {
    show('degraded', '502 Bad Gateway');
    const strip = screen.getByRole('status');
    expect(strip.textContent).toBe('Some values could not be loadedThe values shown are the last ones received.Retry now');
    expect(strip.getAttribute('title')).toBe('502 Bad Gateway');
    expect(strip.textContent).not.toMatch(/API|gateway|service|request/i);
  });

  it('has no hover text without an error message, and retries every active read', () => {
    const refetch = show('offline');
    expect(screen.getByRole('status').hasAttribute('title')).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Retry now' }));
    expect(refetch).toHaveBeenCalledWith({ type: 'active' });
  });
});
