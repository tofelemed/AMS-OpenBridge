// Typed API layer for /api/ingestion (ingestion-service, gateway-routed).
// Permissions: reads need ingestion.view, writes ingestion.manage (Admin-only).
import axios from 'axios';
import { authedAxios } from '../../api/http';

const BASE = '/api/ingestion';

/** profile_config.mqtt wire contract — snake_case keys, shared with the phase-2 subscriber. */
export interface MqttTlsConfig {
  ca_cert_pem?: string;
  ca_cert_path?: string;
  servername?: string;
}

export interface MqttConfig {
  topics?: string[];
  qos?: 0 | 1 | 2;
  client_id?: string;
  clean_session?: boolean;
  session_expiry_seconds?: number;
  keepalive_seconds?: number;
  tls?: MqttTlsConfig;
}

/**
 * profile_config.loop_ingest — owned by ingestion-service (LoopIngestConfig.cs).
 * Only `mode_value_map` is editable in this UI; `param_roles` has overlay semantics
 * and a server-side guard, so it stays an API operation.
 */
export interface LoopIngestConfig {
  /** Source MODE value → engine token (AUT/MAN/CAS/IMAN). Absent = raw pass-through. */
  mode_value_map?: Record<string, string>;
  /** Overlay on the built-in map; a null value removes a built-in entry. */
  param_roles?: Record<string, string | null>;
  grid_seconds?: number;
  topic_template?: string;
  registry_refresh_seconds?: number;
  future_skew_max_seconds?: number;
  /** v2.5 (R04): how this source encodes quality. STRING_ENUM (GOOD|UNCERTAIN|BAD tokens, default),
   *  OPC_DA, OPC_UA, SPARKPLUG or NONE. Decoded only under the declared protocol; anything else is UNKNOWN. */
  quality_protocol?: 'STRING_ENUM' | 'OPC_DA' | 'OPC_UA' | 'SPARKPLUG' | 'NONE';
}

/** profile_config.iotdb_history (IOTDB source, CHG-234). The screen edits rest_url, path_template and timestamp_precision. */
export interface IotDbHistoryConfig {
  rest_url?: string;
  path_template?: string;
  timestamp_precision?: 'ms' | 'us' | 'ns';
  value_measurement?: string;
  quality_measurement?: string;
  /** CHG-234 backfill: the quality of samples when the source has no quality series. */
  quality_when_absent?: 'GOOD' | 'UNKNOWN';
  page_rows?: number;
}

export interface ProfileConfig {
  mqtt?: MqttConfig;
  iotdb_history?: IotDbHistoryConfig;
  loop_ingest?: LoopIngestConfig;
  /**
   * Blocks this UI does not render — today `loop_ingest` (mode_value_map,
   * param_roles, grid_seconds, topic_template), owned by ingestion-service.
   * PUT /data-sources/{id} REPLACES profile_config wholesale, so anything missing
   * from the body is deleted. Every writer must spread the stored config and
   * override only its own block; dropping loop_ingest un-maps MODE, which
   * excludes the whole fleet at G1 with no error anywhere.
   */
  [block: string]: unknown;
}

export interface DataSourceDto {
  configId: string;
  sourceType: string;
  profileType?: string | null;
  name: string;
  description?: string | null;
  connectionUrl: string;
  username: string;
  hasPassword: boolean;
  timeoutSeconds: number;
  insecureSkipVerify: boolean;
  profileConfig: ProfileConfig;
  isActive: boolean;
  lastConnectionTest?: string | null;
  lastConnectionStatus?: 'SUCCESS' | 'FAILED' | 'PENDING' | null;
  lastConnectionError?: string | null;
  lastDataReceived?: string | null;
  effectiveClientId: string;
  createdAt: string;
  createdBy: string;
  updatedAt: string;
  updatedBy?: string | null;
  version: number;
}

export interface ProfileInfo {
  profileType: string;
  displayName: string;
  /** Which consolidated-app module this profile's data feeds. */
  module: string;
  transport: string;
  description: string;
  /** Pipeline destination the parsed data lands on (informational until the phase-2 subscriber). */
  destination: string;
  /** Suggested MQTT topic filters pre-filled into the wizard for this module. */
  defaultTopics: string[];
}

export interface SaveDataSourceRequest {
  sourceType?: string;
  profileType?: string;
  name?: string;
  description?: string;
  connectionUrl?: string;
  username?: string;
  /** Create: required. Update: omit or "" keeps the stored password. */
  password?: string;
  timeoutSeconds?: number;
  insecureSkipVerify?: boolean;
  profileConfig?: ProfileConfig;
}

export interface TestResult {
  ok: boolean;
  error?: string | null;
  latencyMs: number;
  status: 'SUCCESS' | 'FAILED';
}

export const listDataSources = async (): Promise<DataSourceDto[]> =>
  (await authedAxios.get<DataSourceDto[]>(`${BASE}/data-sources`, { skipActivity: true })).data;

export const listProfiles = async (): Promise<ProfileInfo[]> =>
  (await authedAxios.get<ProfileInfo[]>(`${BASE}/profiles`, { skipActivity: true })).data;

export const createDataSource = async (body: SaveDataSourceRequest): Promise<DataSourceDto> =>
  (await authedAxios.post<DataSourceDto>(`${BASE}/data-sources`, body)).data;

export const updateDataSource = async (id: string, body: SaveDataSourceRequest): Promise<DataSourceDto> =>
  (await authedAxios.put<DataSourceDto>(`${BASE}/data-sources/${id}`, body)).data;

export const deleteDataSource = async (id: string): Promise<void> => {
  await authedAxios.delete(`${BASE}/data-sources/${id}`);
};

export const testDataSource = async (id: string): Promise<TestResult> =>
  (await authedAxios.post<TestResult>(`${BASE}/data-sources/${id}/test`)).data;

export const setDataSourceActive = async (id: string, active: boolean): Promise<DataSourceDto> =>
  (await authedAxios.post<DataSourceDto>(`${BASE}/data-sources/${id}/${active ? 'activate' : 'deactivate'}`)).data;

/**
 * CHG-338 (loop types Phase 6B round 1): one running subscriber's live counters (GET /stats). Counted since the subscriber
 * started (`startedAt`); a source that is off has no row. `instrumentalHealth` is set for the device-health feeds
 * (INSTRUMENTAL_HEALTH and the PRM source MQTT_PRM): received / forwarded / duplicates / dlq (refused) / conflicts / parked.
 */
export interface IngestionStatsRow {
  configId: string;
  name: string;
  profileType?: string | null;
  startedAt?: string | null;
  connected: boolean;
  connectionError?: string | null;
  messagesReceived: number;
  deadLettered: number;
  lastMessageAt?: string | null;
  instrumentalHealth?: {
    received: number; forwarded: number; duplicates: number; dlq: number; conflicts: number; parked: number;
  } | null;
}

export const listIngestionStats = async (): Promise<IngestionStatsRow[]> =>
  (await authedAxios.get<IngestionStatsRow[]>(`${BASE}/stats`, { skipActivity: true })).data;

/** Server 400s carry { error, field } so the wizard can route focus to the owning step. */
export function extractApiError(err: unknown): { message: string; field?: string } {
  if (axios.isAxiosError(err)) {
    const data = err.response?.data as { error?: string; field?: string } | undefined;
    if (data?.error) return { message: data.error, field: data.field };
    return { message: err.message };
  }
  return { message: err instanceof Error ? err.message : 'Request failed' };
}

/** Mirror of the server-side topic-filter rule ('#' only as the whole last level, '+' a whole level). */
export function isValidTopicFilter(filter: string): boolean {
  if (!filter.trim()) return false;
  const levels = filter.split('/');
  for (let i = 0; i < levels.length; i++) {
    const level = levels[i];
    if (level === '#') {
      if (i !== levels.length - 1) return false;
    } else if (level.includes('#')) {
      return false;
    } else if (level.includes('+') && level !== '+') {
      return false;
    }
  }
  return true;
}

export const CONNECTION_URL_PATTERN = /^(mqtt|mqtts):\/\/[^\s/:]+(:\d{1,5})?$/;
