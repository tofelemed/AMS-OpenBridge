/**
 * The data-source editor's form: its fields and defaults, the checks of each tab and the request it sends. Moved out of
 * DataSourceWizard.tsx in CHG-172 without a change: every default, check and message is word for word, the stored
 * profile_config is carried across a save, and on edit a blank password keeps the stored one.
 */
import {
  CONNECTION_URL_PATTERN, isValidTopicFilter, type DataSourceDto, type IotDbHistoryConfig, type ProfileInfo, type SaveDataSourceRequest,
} from '../dataSourcesApi';

export type TlsMode = 'upload' | 'path' | 'skip';

export interface WizardForm {
  profileType: string;
  name: string;
  description: string;
  connectionUrl: string;
  username: string;
  password: string;
  topics: string[];
  qos: 0 | 1 | 2;
  clientId: string;
  sessionExpirySeconds: number;
  keepaliveSeconds: number;
  cleanSession: boolean;
  timeoutSeconds: number;
  tlsMode: TlsMode;
  caCertPem: string;
  caCertFileName: string;
  caCertPath: string;
  servername: string;
  /** IOTDB_LOOP_HISTORY (CHG-234): iotdb_history.path_template and timestamp_precision. Address and User reuse connectionUrl and username. */
  pathTemplate: string;
  timePrecision: TimePrecision;
  /** Backfill: iotdb_history.quality_when_absent. The field shows only while the source stores no quality series (qualitySet false). */
  qualityWhenAbsent: QualityWhenAbsent;
  qualitySet: boolean;
}

export type QualityWhenAbsent = 'GOOD' | 'UNKNOWN';

export type TimePrecision = 'ms' | 'us' | 'ns';
export const IOTDB_PROFILE = 'IOTDB_LOOP_HISTORY';
export const isIotDb = (form: Pick<WizardForm, 'profileType'>) => form.profileType === IOTDB_PROFILE;

/** The editor's tabs (they were the steps of a full-page wizard). */
export const WIZARD_TABS = [
  { value: 'profile', label: 'Profile' },
  { value: 'name', label: 'Name' },
  { value: 'connection', label: 'Connection' },
  { value: 'advanced', label: 'Advanced' },
] as const;
export type WizardTab = (typeof WIZARD_TABS)[number]['value'];
/** A plant-history source has no topics or TLS, so no Advanced tab. */
export const tabsFor = (form: Pick<WizardForm, 'profileType'>) => (isIotDb(form) ? WIZARD_TABS.slice(0, 3) : WIZARD_TABS);

export function formFrom(profiles: ProfileInfo[], existing?: DataSourceDto): WizardForm {
  const mqtt = existing?.profileConfig?.mqtt;
  const tls = mqtt?.tls;
  const hist = existing?.profileConfig?.iotdb_history as IotDbHistoryConfig | undefined;
  const profileType = existing?.profileType ?? profiles[0]?.profileType ?? 'MQTT_PRM';
  const profileDefaults = profiles.find(p => p.profileType === profileType)?.defaultTopics;
  return {
    profileType,
    name: existing?.name ?? '',
    description: existing?.description ?? '',
    connectionUrl: (profileType === IOTDB_PROFILE ? hist?.rest_url : undefined) ?? existing?.connectionUrl ?? '',
    username: existing?.username ?? '',
    password: '',
    topics: mqtt?.topics?.length ? [...mqtt.topics] : (profileDefaults?.length ? [...profileDefaults] : ['#']),
    qos: (mqtt?.qos ?? 1) as 0 | 1 | 2,
    clientId: mqtt?.client_id ?? '',
    sessionExpirySeconds: mqtt?.session_expiry_seconds ?? 86400,
    keepaliveSeconds: mqtt?.keepalive_seconds ?? 60,
    cleanSession: mqtt?.clean_session ?? false,
    timeoutSeconds: existing?.timeoutSeconds ?? 30,
    tlsMode: existing?.insecureSkipVerify ? 'skip' : (tls?.ca_cert_path ? 'path' : 'upload'),
    caCertPem: tls?.ca_cert_pem ?? '',
    caCertFileName: tls?.ca_cert_pem ? '(stored certificate)' : '',
    caCertPath: tls?.ca_cert_path ?? '',
    servername: tls?.servername ?? '',
    pathTemplate: hist?.path_template ?? '',
    timePrecision: hist?.timestamp_precision ?? 'ms',
    qualityWhenAbsent: hist?.quality_when_absent === 'UNKNOWN' ? 'UNKNOWN' : 'GOOD',
    qualitySet: !!hist?.quality_measurement?.trim(),
  };
}

export const isTlsUrl = (url: string) => /^(mqtts|ssl):\/\//.test(url.trim());
export const cleanTopicsOf = (form: WizardForm) => form.topics.map(t => t.trim()).filter(t => t.length > 0);

/** CHG-228 Task 1.2b: mirrors the backend rule: one ** node, directly before a final {loop}, and no {param}. */
function wildcardProblem(pattern: string): string | null {
  if (!pattern.includes('*')) return null;
  const nodes = pattern.split('.');
  const ok = nodes.filter(n => n.includes('*')).length === 1 && nodes[nodes.length - 2] === '**' && nodes[nodes.length - 1] === '{loop}'
    && !pattern.includes('{param}');
  return ok ? null : 'Use ** only once, directly before {loop}, and without {param}';
}

/** The first problem on one tab (0 Profile, 1 Name, 2 Connection, 3 Advanced), or null. */
export function stepProblem(step: number, form: WizardForm, ctx: { profileKnown: boolean; isEdit: boolean; caError: string | null }): string | null {
  switch (step) {
    case 0:
      return ctx.profileKnown ? null : 'Choose a data source profile';
    case 1:
      return form.name.trim() ? null : 'Name is required';
    case 2: {
      if (isIotDb(form)) {
        if (!/^https?:\/\/\S+$/.test(form.connectionUrl.trim())) return 'Address must look like http://host:18080';
        if (!form.pathTemplate.trim()) return 'Path pattern is required';
        if (wildcardProblem(form.pathTemplate.trim())) return wildcardProblem(form.pathTemplate.trim());
        return !ctx.isEdit && !form.password ? 'Password is required' : null;
      }
      if (!form.connectionUrl.trim()) return 'Broker URL is required';
      if (!CONNECTION_URL_PATTERN.test(form.connectionUrl.trim())) return 'URL must look like mqtt://host:1883 or mqtts://host:8883';
      if (!form.username.trim()) return 'Username is required';
      if (!ctx.isEdit && !form.password) return 'Password is required';
      return null;
    }
    case 3: {
      const topics = cleanTopicsOf(form);
      if (topics.length === 0) return 'At least one topic filter is required';
      const bad = topics.find(t => !isValidTopicFilter(t));
      if (bad) return `Invalid topic filter "${bad}" — '#' must be the last level`;
      if (form.clientId.trim() && !/^[A-Za-z0-9_-]{1,64}$/.test(form.clientId.trim())) return "Client ID may contain letters, digits, '_' and '-' (max 64 chars)";
      if (form.sessionExpirySeconds < 0) return 'Session expiry must be 0 or greater';
      if (form.keepaliveSeconds <= 0) return 'Keepalive must be greater than 0';
      if (form.timeoutSeconds <= 0) return 'Timeout must be greater than 0';
      if (ctx.caError) return ctx.caError;
      return null;
    }
    default:
      return null;
  }
}

export function tlsUnverifiedWarning(form: WizardForm): string | null {
  return isTlsUrl(form.connectionUrl) && form.tlsMode === 'upload' && !form.caCertPem
    ? 'No CA certificate loaded — the test will fail with "self-signed certificate in certificate chain" unless the broker’s certificate chains to a system root. Provide a CA or choose "Do not verify".'
    : null;
}

/** CHG-234: the plant-history source. value_measurement, quality_measurement and page_rows keep their stored or default values. */
function buildIotDbBody(form: WizardForm, existing?: DataSourceDto): SaveDataSourceRequest {
  const stored = (existing?.profileConfig?.iotdb_history ?? {}) as IotDbHistoryConfig;
  const body: SaveDataSourceRequest = {
    sourceType: 'IOTDB',
    profileType: form.profileType,
    name: form.name.trim(),
    description: form.description.trim() || undefined,
    connectionUrl: form.connectionUrl.trim(),
    username: form.username.trim(),
    timeoutSeconds: form.timeoutSeconds,
    insecureSkipVerify: false,
    profileConfig: {
      ...(existing?.profileConfig ?? {}),
      iotdb_history: {
        value_measurement: 'value', quality_measurement: 'quality', page_rows: 10000, ...stored,
        rest_url: form.connectionUrl.trim(), path_template: form.pathTemplate.trim(), timestamp_precision: form.timePrecision,
        quality_when_absent: form.qualityWhenAbsent,
      },
    },
  };
  if (form.password) body.password = form.password;
  return body;
}

export function buildBody(form: WizardForm, existing?: DataSourceDto): SaveDataSourceRequest {
  if (isIotDb(form)) return buildIotDbBody(form, existing);
  const isTls = isTlsUrl(form.connectionUrl);
  const body: SaveDataSourceRequest = {
    sourceType: 'MQTT',
    profileType: form.profileType,
    name: form.name.trim(),
    description: form.description.trim() || undefined,
    connectionUrl: form.connectionUrl.trim(),
    username: form.username.trim(),
    timeoutSeconds: form.timeoutSeconds,
    insecureSkipVerify: isTls && form.tlsMode === 'skip',
    profileConfig: {
      // Carry every stored block across: PUT replaces profile_config wholesale, so a key absent here is DELETED. This editor
      // renders only `mqtt`, and rebuilding the object from scratch silently wiped `loop_ingest` (mode_value_map, param_roles,
      // grid_seconds, topic_template) on any save.
      ...(existing?.profileConfig ?? {}),
      mqtt: {
        topics: cleanTopicsOf(form),
        qos: form.qos,
        client_id: form.clientId.trim() || undefined,
        clean_session: form.cleanSession,
        session_expiry_seconds: form.sessionExpirySeconds,
        keepalive_seconds: form.keepaliveSeconds,
        tls: isTls && form.tlsMode !== 'skip'
          ? {
              ca_cert_pem: form.tlsMode === 'upload' && form.caCertPem ? form.caCertPem : undefined,
              ca_cert_path: form.tlsMode === 'path' && form.caCertPath.trim() ? form.caCertPath.trim() : undefined,
              servername: form.servername.trim() || undefined,
            }
          : undefined,
      },
    },
  };
  // INVARIANT: on edit, a blank password field means "keep the stored password".
  if (form.password) body.password = form.password;
  return body;
}
