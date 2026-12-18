// @vitest-environment jsdom
// CHG-338: a PRM source's live status in the data-source panel - connected or not, received, refused, repeats dropped, the last
// message, counted since the feed started - from the subscriber counters; a source that is off shows nothing, a running source
// not in the counters yet says it is starting, a failed read is one quiet line. Only a PRM source gets the part.
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import type { DataSourceDto, IngestionStatsRow } from './dataSourcesApi';
import { technicalIn } from '../Cpm/governance/plainWordsCheck';

const api = vi.hoisted(() => ({ listIngestionStats: vi.fn() }));
vi.mock('./dataSourcesApi', async () => {
  const real = await vi.importActual<typeof import('./dataSourcesApi')>('./dataSourcesApi');
  return { ...real, ...api };
});
vi.mock('../../cpa/siteTime', async () => {
  const real = await vi.importActual<typeof import('../../cpa/siteTime')>('../../cpa/siteTime');
  return { ...real, siteZone: () => 'UTC' };
});
vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; onClick?: () => void }) => React.createElement('button', { onClick: p.onClick }, p.children),
}));
vi.mock('@oicl/openbridge-webcomponents-react/icons/icon-close-google', () => ({ ObiCloseGoogle: () => null }));
vi.mock('./LoopIngestPanel', () => ({ default: () => <p>loop ingest part</p> }));

import { PrmSourceStatus } from './PrmSourceStatus';
import { DataSourceDetail } from './DataSourceDetail';

const row = (over: Partial<IngestionStatsRow> = {}): IngestionStatsRow => ({
  configId: 'p', name: 'PRM', profileType: 'MQTT_PRM', startedAt: '2026-12-18T06:00:00Z', connected: true, connectionError: null,
  messagesReceived: 1204, deadLettered: 3, lastMessageAt: '2026-12-18T07:00:00Z',
  instrumentalHealth: { received: 1204, forwarded: 1190, duplicates: 11, dlq: 3, conflicts: 0, parked: 0 }, ...over,
});
const source = (over: Partial<DataSourceDto> = {}) => ({
  configId: 'p', name: 'PRM feed', sourceType: 'MQTT', profileType: 'MQTT_PRM', connectionUrl: 'mqtt://broker:1883', username: 'cpa_ro',
  timeoutSeconds: 15, profileConfig: { mqtt: { topics: ['prm/data/+/device_diagnostics'], qos: 1 } }, isActive: true, ...over,
} as unknown as DataSourceDto);

beforeEach(() => { api.listIngestionStats.mockReset().mockResolvedValue([row(), row({ configId: 'other', connected: false })]); });
afterEach(cleanup);

describe('PrmSourceStatus', () => {
  it('shows connected, received, refused, repeats and the last message, in plain words', async () => {
    render(<PrmSourceStatus source={source()} />);
    expect(await screen.findByText('Connected')).toBeTruthy();
    const part = screen.getByRole('region', { name: 'Device states' });
    expect(part.textContent).toContain('Messages received1,204');
    expect(part.textContent).toContain('Refused3');
    expect(part.textContent).toContain('Repeats dropped11');
    expect(part.textContent).toContain('Counted since');
    expect(technicalIn(part.textContent ?? '')).toEqual([]);
  });

  it('says not connected with the reason', async () => {
    api.listIngestionStats.mockResolvedValue([row({ connected: false, connectionError: 'Bad user name or password' })]);
    render(<PrmSourceStatus source={source()} />);
    expect(await screen.findByText('Not connected')).toBeTruthy();
    expect(screen.getByText('Bad user name or password')).toBeTruthy();
  });

  it('says starting when the source runs but has no counts yet, and is quiet on a failed read', async () => {
    api.listIngestionStats.mockResolvedValue([]);
    render(<PrmSourceStatus source={source()} />);
    expect(await screen.findByText('Starting')).toBeTruthy();
    cleanup();
    api.listIngestionStats.mockRejectedValue(new Error('403'));
    render(<PrmSourceStatus source={source()} />);
    expect(await screen.findByText('Live status is not available.')).toBeTruthy();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('shows nothing for a source that is off, and reads nothing', () => {
    render(<PrmSourceStatus source={source({ isActive: false })} />);
    expect(document.body.textContent).toBe('');
    expect(api.listIngestionStats).not.toHaveBeenCalled();
  });

  it('only a PRM source gets the part in the panel', async () => {
    const props = { canManage: false, testing: false, open: true, onClose: vi.fn(), onTest: vi.fn(), onEdit: vi.fn(), onToggle: vi.fn(), onAskDelete: vi.fn(), onSaved: vi.fn() };
    render(<DataSourceDetail source={source()} {...props} />);
    expect(await screen.findByText('Connected')).toBeTruthy();
    cleanup();
    render(<DataSourceDetail source={source({ profileType: 'MQTT_LOOP_SAMPLES' })} {...props} />);
    expect(screen.queryByRole('region', { name: 'Device states' })).toBeNull();
  });
});
