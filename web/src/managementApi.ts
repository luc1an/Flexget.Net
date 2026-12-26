import { get } from './api';

export type ManagedTask = {
  name: string;
  plugins: string[];
  status: 'execution-disabled';
  lastExecution: null;
  lastResult: null;
  nextExecution: null;
  accepted: null;
  rejected: null;
  failed: null;
};
export type ReadinessDiagnostic = {
  code: string;
  severity: 'error' | 'warning' | 'info';
  impact: 'blocked' | 'unavailable' | 'none';
  explanation: string;
  context: string | null;
  action: string | null;
  requiresConnectivity: boolean;
};
export type ReadinessState = {
  state: 'ready' | 'blocked' | 'unavailable';
  diagnostics: ReadinessDiagnostic[];
};
// What the states do not say. A static assessment is never "ready".
export type ReadinessAssessment = {
  overall: 'blocked' | 'limited' | 'runtime-validation-required';
  configuration: string;
  dependencies: string;
  execution: string;
  history: string;
  limitations: string[];
  series?: {
    configured: number;
    usable: number;
    new: number;
    withheld: number;
    repeatedDownloads: boolean;
  };
};
export type TaskReadiness = {
  name: string;
  simulation: ReadinessState;
  execution: ReadinessState;
  assessment?: ReadinessAssessment;
};
export type ReadinessReport = {
  tasks: TaskReadiness[];
  server: { state: 'ready' | 'blocked' | 'unavailable'; diagnostics: ReadinessDiagnostic[] };
};
export type ManagementStatus = {
  runtimeMode: 'read-only' | 'controlled-execution';
  executionEnabled: boolean;
  schedulerEnabled: boolean;
  requiresStandingAuthorization?: boolean;
  serverSimulationAvailable: true;
  offlineSimulationToolingOnly: false;
  historyAvailable: boolean;
  configurationStatus: string;
  configurationDirectory: string;
  applicationDatabaseStatus: string;
  legacyDatabaseStatus: string;
  installationAuthority?: string;
  nativeHistoryStatus?: string;
  tasks: ManagedTask[];
  unsupportedCapabilities: string[];
};
export type Execution = {
  id: string;
  task: string;
  mode: 'dry-run' | 'execute';
  startedAt: string;
  finishedAt: string | null;
  result: string;
  accepted: number;
  rejected: number;
  undecided: number;
  failed: number;
  origin: 'task' | 'manual';
  title: string | null;
  entries: number;
  destinationCategory: string | null;
};
export type ExecutionDetail = {
  execution: Execution;
  entries: {
    id: string;
    decision: string;
    reasons: string[];
    trace: string[];
  }[];
};
export type HistoryPage = {
  available: boolean;
  dataset: 'native-executions';
  items: Execution[];
  total: number;
  page: number;
  perPage: number;
  truncated: boolean;
  diagnostic: string;
};
export type SchedulePage = {
  available: boolean;
  schedulerEnabled: boolean;
  requiresStandingAuthorization?: boolean;
  configurationStatus: string;
  items: {
    task: string;
    expression: string | null;
    enabled: boolean;
    lastExecution: string | null;
    nextExecution: string | null;
    simulationAvailable: boolean;
    grantStatus?: 'Absent' | 'Active' | 'Stale' | 'Revoked' | 'Invalidated';
    authorizationEffective?: boolean;
    authorizationVersion?: number;
    nextOccurrence?: string | null;
    lastExecutionHistoryTruncated?: boolean;
  }[];
  diagnostic: string;
};
export type LogEntry = {
  id: number;
  timestamp: string;
  severity: string;
  component: string;
  /** The operational event code (Task.Completed), or null for an event that predates the catalogue. */
  eventCode: string | null;
  message: string;
  task: string | null;
  executionId: string | null;
};
/** Version 2 of the log contract: sanitized events of the API and of the operational catalogue. */
export type LogPage = {
  items: LogEntry[];
  total: number;
  page: number;
  perPage: number;
  capacity: number;
  retained: number;
  dropped: number;
  contract: 2;
  dataset: 'safe-operational-events';
  components: string[];
  persistent: false;
};

/**
 * The server answered, but not in the contract this page understands. It is not a connection
 * or sign-in failure, and it is reported as what it is.
 */
export class ContractError extends Error {
  constructor(what: string) {
    super(`The server's ${what} response does not match the contract this page expects.`);
    this.name = 'ContractError';
  }
}
export type HistoryFilters = {
  task: string;
  from: string;
  to: string;
  decision: string;
  status: string;
  origin: string;
  page: number;
  perPage: number;
};
export type LogFilters = {
  search: string;
  severity: string;
  component: string;
  page: number;
  perPage: number;
};

function requireValue(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid management response.');
}
const statuses = [
  'available',
  'available-read-only',
  'missing',
  'invalid',
  'unavailable',
  'not-configured',
  'incompatible',
];
const nullableDate = (v: unknown): v is string | null =>
  v === null || (typeof v === 'string' && Number.isFinite(Date.parse(v)));
const strings = (values: unknown): values is string[] =>
  Array.isArray(values) && values.every((v) => typeof v === 'string');
const pageValid = (p: { total: number; page: number; perPage: number }) =>
  Number.isSafeInteger(p.total) &&
  p.total >= 0 &&
  Number.isSafeInteger(p.page) &&
  p.page > 0 &&
  Number.isSafeInteger(p.perPage) &&
  p.perPage > 0 &&
  p.perPage <= 100;
const params = (values: object) =>
  new URLSearchParams(
    Object.entries(values)
      .filter(([, v]) => v !== '')
      .map(([k, v]) => [k, String(v)]),
  ).toString();

const executionStates = [
  'planned',
  'running',
  'completed',
  'partial',
  'failed',
  'reconciliation-required',
];
const count = (n: number) => Number.isSafeInteger(n) && n >= 0 && n <= 10000;
// Allowlist one native ledger record. Unknown properties are dropped, never rendered.
const execution = (v: unknown): Execution => {
  const value = v as Execution;
  requireValue(
    value &&
      typeof value === 'object' &&
      /^exec-[a-f0-9]{32}$/.test(value.id) &&
      typeof value.task === 'string' &&
      value.task.length <= 256 &&
      ['dry-run', 'execute'].includes(value.mode) &&
      Number.isFinite(Date.parse(value.startedAt)) &&
      (value.finishedAt === null || Number.isFinite(Date.parse(value.finishedAt))) &&
      typeof value.result === 'string' &&
      executionStates.includes(value.result) &&
      count(value.accepted) &&
      count(value.rejected) &&
      count(value.undecided) &&
      count(value.failed) &&
      ['task', 'manual'].includes(value.origin) &&
      (value.title === null || (typeof value.title === 'string' && value.title.length <= 16384)) &&
      Number.isSafeInteger(value.entries) &&
      value.entries >= 0 &&
      (value.destinationCategory === null ||
        ['Series', 'Movies', 'Other'].includes(value.destinationCategory)),
  );
  return {
    id: value.id,
    task: value.task,
    mode: value.mode,
    startedAt: value.startedAt,
    finishedAt: value.finishedAt,
    result: value.result,
    accepted: value.accepted,
    rejected: value.rejected,
    undecided: value.undecided,
    failed: value.failed,
    origin: value.origin,
    title: value.title,
    entries: value.entries,
    destinationCategory: value.destinationCategory,
  };
};

const readinessStates = ['ready', 'blocked', 'unavailable'];
const readinessSeverities = ['error', 'warning', 'info'];
const readinessImpacts = ['blocked', 'unavailable', 'none'];
// Allowlist one readiness diagnostic. Unknown properties are dropped, never rendered.
const diagnostic = (v: unknown): ReadinessDiagnostic => {
  const value = v as ReadinessDiagnostic;
  requireValue(
    value &&
      typeof value === 'object' &&
      typeof value.code === 'string' &&
      /^[a-z0-9-]{1,64}$/.test(value.code) &&
      readinessSeverities.includes(value.severity) &&
      readinessImpacts.includes(value.impact) &&
      typeof value.explanation === 'string' &&
      value.explanation.length > 0 &&
      value.explanation.length <= 512 &&
      (value.context === null ||
        (typeof value.context === 'string' && value.context.length <= 256)) &&
      (value.action === null || (typeof value.action === 'string' && value.action.length <= 512)) &&
      typeof value.requiresConnectivity === 'boolean',
  );
  return {
    code: value.code,
    severity: value.severity,
    impact: value.impact,
    explanation: value.explanation,
    context: value.context,
    action: value.action,
    requiresConnectivity: value.requiresConnectivity,
  };
};
const word = (v: unknown): v is string => typeof v === 'string' && /^[a-z0-9-]{1,80}$/.test(v);
const readinessAssessment = (v: ReadinessAssessment): ReadinessAssessment => {
  requireValue(
    v &&
      ['blocked', 'limited', 'runtime-validation-required'].includes(v.overall) &&
      [v.configuration, v.dependencies, v.execution, v.history].every(word) &&
      Array.isArray(v.limitations) &&
      v.limitations.length <= 16 &&
      v.limitations.every(word),
  );
  const series = v.series;
  if (series)
    requireValue(
      [series.configured, series.usable, series.new, series.withheld].every(count) &&
        typeof series.repeatedDownloads === 'boolean',
    );
  return {
    overall: v.overall,
    configuration: v.configuration,
    dependencies: v.dependencies,
    execution: v.execution,
    history: v.history,
    limitations: v.limitations,
    ...(series
      ? {
          series: {
            configured: series.configured,
            usable: series.usable,
            new: series.new,
            withheld: series.withheld,
            repeatedDownloads: series.repeatedDownloads,
          },
        }
      : {}),
  };
};
const readinessState = (v: unknown): ReadinessState => {
  const value = v as ReadinessState;
  requireValue(
    value &&
      typeof value === 'object' &&
      readinessStates.includes(value.state) &&
      Array.isArray(value.diagnostics) &&
      value.diagnostics.length <= 64,
  );
  return { state: value.state, diagnostics: value.diagnostics.map(diagnostic) };
};

export const managementApi = {
  status: async (signal?: AbortSignal): Promise<ManagementStatus> => {
    const v = await get<ManagementStatus>('/api/management/status', signal);
    requireValue(
      v &&
        ['read-only', 'controlled-execution'].includes(v.runtimeMode) &&
        typeof v.executionEnabled === 'boolean' &&
        v.executionEnabled === (v.runtimeMode === 'controlled-execution') &&
        typeof v.schedulerEnabled === 'boolean' &&
        (v.requiresStandingAuthorization === undefined ||
          typeof v.requiresStandingAuthorization === 'boolean') &&
        v.serverSimulationAvailable === true &&
        v.offlineSimulationToolingOnly === false &&
        typeof v.historyAvailable === 'boolean' &&
        (v.installationAuthority === undefined ||
          ['legacy', 'native', 'activating'].includes(v.installationAuthority)) &&
        (v.nativeHistoryStatus === undefined ||
          ['not-active', 'available', 'unavailable', 'owner-restricted', 'suspended'].includes(
            v.nativeHistoryStatus,
          )) &&
        (statuses.includes(v.legacyDatabaseStatus) || v.legacyDatabaseStatus === 'not-required') &&
        [v.configurationStatus, v.applicationDatabaseStatus].every((s) => statuses.includes(s)) &&
        Array.isArray(v.tasks) &&
        strings(v.unsupportedCapabilities),
    );
    const tasks = v.tasks.map((t) => {
      requireValue(
        t &&
          typeof t.name === 'string' &&
          strings(t.plugins) &&
          t.plugins.every((p) => /^[a-z][a-z0-9_]{0,127}$/.test(p)) &&
          t.status === 'execution-disabled' &&
          [t.lastExecution, t.lastResult, t.nextExecution, t.accepted, t.rejected, t.failed].every(
            (x) => x === null,
          ),
      );
      return {
        name: t.name,
        plugins: t.plugins,
        status: t.status,
        lastExecution: null,
        lastResult: null,
        nextExecution: null,
        accepted: null,
        rejected: null,
        failed: null,
      } as ManagedTask;
    });
    return {
      runtimeMode: v.runtimeMode,
      executionEnabled: v.executionEnabled,
      schedulerEnabled: v.schedulerEnabled,
      ...(v.requiresStandingAuthorization === undefined
        ? {}
        : { requiresStandingAuthorization: v.requiresStandingAuthorization }),
      serverSimulationAvailable: true,
      offlineSimulationToolingOnly: false,
      historyAvailable: v.historyAvailable,
      configurationStatus: v.configurationStatus,
      configurationDirectory: 'Private path withheld',
      applicationDatabaseStatus: v.applicationDatabaseStatus,
      legacyDatabaseStatus: v.legacyDatabaseStatus,
      ...(v.installationAuthority === undefined
        ? {}
        : { installationAuthority: v.installationAuthority }),
      ...(v.nativeHistoryStatus === undefined
        ? {}
        : { nativeHistoryStatus: v.nativeHistoryStatus }),
      tasks,
      unsupportedCapabilities: v.unsupportedCapabilities,
    };
  },
  history: async (filters: HistoryFilters, signal?: AbortSignal): Promise<HistoryPage> => {
    const v = await get<HistoryPage>('/api/management/history?' + params(filters), signal);
    requireValue(
      v &&
        typeof v.available === 'boolean' &&
        v.dataset === 'native-executions' &&
        Array.isArray(v.items) &&
        v.items.length <= 100 &&
        Number.isSafeInteger(v.total) &&
        v.total >= 0 &&
        pageValid(v) &&
        v.page === filters.page &&
        v.perPage === Math.min(filters.perPage, 100) &&
        typeof v.diagnostic === 'string',
    );
    return {
      available: v.available,
      dataset: 'native-executions',
      items: v.items.map(execution),
      total: v.total,
      page: v.page,
      perPage: v.perPage,
      truncated: v.truncated === true,
      diagnostic: v.diagnostic,
    };
  },
  readiness: async (signal?: AbortSignal): Promise<ReadinessReport> => {
    const v = await get<ReadinessReport>('/api/management/readiness', signal);
    requireValue(
      v &&
        typeof v === 'object' &&
        Array.isArray(v.tasks) &&
        v.tasks.length <= 50 &&
        v.server &&
        typeof v.server === 'object',
    );
    return {
      tasks: v.tasks.map((task) => {
        requireValue(task && typeof task.name === 'string' && task.name.length <= 256);
        return {
          name: task.name,
          simulation: readinessState(task.simulation),
          execution: readinessState(task.execution),
          ...(task.assessment ? { assessment: readinessAssessment(task.assessment) } : {}),
        };
      }),
      server: {
        state: readinessState({ state: v.server.state, diagnostics: v.server.diagnostics }).state,
        diagnostics: v.server.diagnostics.map(diagnostic),
      },
    };
  },
  execution: async (id: string, signal?: AbortSignal): Promise<ExecutionDetail> => {
    const v = await get<ExecutionDetail>(
      '/api/management/history/' + encodeURIComponent(id),
      signal,
    );
    requireValue(v && v.execution && Array.isArray(v.entries) && v.entries.length <= 500);
    return {
      execution: execution(v.execution),
      entries: v.entries.map((e) => {
        requireValue(
          e &&
            typeof e.id === 'string' &&
            e.id.length <= 64 &&
            typeof e.decision === 'string' &&
            Array.isArray(e.reasons) &&
            e.reasons.every((r) => typeof r === 'string') &&
            Array.isArray(e.trace) &&
            e.trace.every((t) => typeof t === 'string'),
        );
        return { id: e.id, decision: e.decision, reasons: e.reasons, trace: e.trace };
      }),
    };
  },
  schedule: async (signal?: AbortSignal, afterId?: string): Promise<SchedulePage> => {
    if (afterId !== undefined)
      requireValue(typeof afterId === 'string' && afterId.length > 0 && afterId.length <= 256);
    const v = await get<SchedulePage>(
      '/api/management/schedule' + (afterId === undefined ? '' : '?' + params({ afterId })),
      signal,
    );
    requireValue(
      v &&
        typeof v.available === 'boolean' &&
        typeof v.schedulerEnabled === 'boolean' &&
        (v.requiresStandingAuthorization === undefined ||
          typeof v.requiresStandingAuthorization === 'boolean') &&
        statuses.includes(v.configurationStatus) &&
        Array.isArray(v.items) &&
        v.items.length <= 150 &&
        typeof v.diagnostic === 'string',
    );
    const items = v.items.map((t) => {
      requireValue(
        t &&
          typeof t.task === 'string' &&
          t.task.length <= 256 &&
          (t.expression === null ||
            (typeof t.expression === 'string' && t.expression.length <= 256)) &&
          typeof t.enabled === 'boolean' &&
          nullableDate(t.lastExecution) &&
          nullableDate(t.nextExecution) &&
          typeof t.simulationAvailable === 'boolean' &&
          (t.grantStatus === undefined ||
            ['Absent', 'Active', 'Stale', 'Revoked', 'Invalidated'].includes(t.grantStatus)) &&
          (t.authorizationEffective === undefined ||
            typeof t.authorizationEffective === 'boolean') &&
          (t.authorizationVersion === undefined ||
            (Number.isSafeInteger(t.authorizationVersion) && t.authorizationVersion >= 0)) &&
          (t.nextOccurrence === undefined || nullableDate(t.nextOccurrence)) &&
          (t.authorizationEffective !== true ||
            (t.enabled === true && t.grantStatus === 'Active')) &&
          (t.nextExecution === null ||
            (t.enabled &&
              v.available &&
              v.schedulerEnabled &&
              t.authorizationEffective === true)) &&
          (t.lastExecutionHistoryTruncated === undefined ||
            typeof t.lastExecutionHistoryTruncated === 'boolean'),
      );
      return {
        task: t.task,
        expression: t.expression,
        enabled: t.enabled,
        lastExecution: t.lastExecution,
        nextExecution: t.nextExecution,
        simulationAvailable: t.simulationAvailable,
        ...(t.grantStatus === undefined ? {} : { grantStatus: t.grantStatus }),
        ...(t.authorizationEffective === undefined
          ? {}
          : { authorizationEffective: t.authorizationEffective }),
        ...(t.authorizationVersion === undefined
          ? {}
          : { authorizationVersion: t.authorizationVersion }),
        ...(t.nextOccurrence === undefined ? {} : { nextOccurrence: t.nextOccurrence }),
        ...(t.lastExecutionHistoryTruncated === undefined
          ? {}
          : { lastExecutionHistoryTruncated: t.lastExecutionHistoryTruncated }),
      } as SchedulePage['items'][number];
    });
    return {
      available: v.available,
      schedulerEnabled: v.schedulerEnabled,
      ...(v.requiresStandingAuthorization === undefined
        ? {}
        : { requiresStandingAuthorization: v.requiresStandingAuthorization }),
      configurationStatus: v.configurationStatus,
      items,
      diagnostic: v.diagnostic,
    };
  },
  logs: async (filters: LogFilters, signal?: AbortSignal): Promise<LogPage> => {
    const v = await get<LogPage>('/api/management/logs?' + params(filters), signal);
    // Structure, types, lengths and limits; never the wording of a message, which the server
    // projects from fixed templates and redacts.
    const valid = (ok: unknown) => {
      if (!ok) throw new ContractError('log');
    };
    const name = /^[A-Za-z][A-Za-z-]{0,31}$/;
    const plain = (s: unknown, max: number) =>
      typeof s === 'string' && s.length > 0 && s.length <= max && !/[\u0000-\u001f\u007f]/.test(s);
    valid(
      v &&
        v.contract === 2 &&
        v.dataset === 'safe-operational-events' &&
        v.persistent === false &&
        v.capacity === 500 &&
        Number.isSafeInteger(v.retained) &&
        v.retained >= 0 &&
        v.retained <= 500 &&
        Number.isSafeInteger(v.dropped) &&
        v.dropped >= 0 &&
        Array.isArray(v.components) &&
        v.components.length <= 64 &&
        v.components.every((c) => typeof c === 'string' && name.test(c)) &&
        pageValid(v) &&
        v.page === filters.page &&
        v.perPage === Math.min(filters.perPage, 100) &&
        v.total <= v.retained &&
        Array.isArray(v.items) &&
        v.items.length <= v.perPage,
    );
    const items = v.items.map((e) => {
      valid(
        e &&
          Number.isSafeInteger(e.id) &&
          e.id > 0 &&
          typeof e.timestamp === 'string' &&
          Number.isFinite(Date.parse(e.timestamp)) &&
          ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'].includes(e.severity) &&
          v.components.includes(e.component) &&
          (e.eventCode === null ||
            (typeof e.eventCode === 'string' &&
              /^[A-Z][A-Za-z]{0,31}\.[A-Z][A-Za-z]{0,63}$/.test(e.eventCode))) &&
          plain(e.message, 1024) &&
          (e.task === null || plain(e.task, 256)) &&
          (e.executionId === null ||
            (typeof e.executionId === 'string' && /^exec-[0-9a-f]{32}$/.test(e.executionId))),
      );
      return {
        id: e.id,
        timestamp: e.timestamp,
        severity: e.severity,
        component: e.component,
        eventCode: e.eventCode,
        message: e.message,
        task: e.task,
        executionId: e.executionId,
      };
    });
    return {
      items,
      total: v.total,
      page: v.page,
      perPage: v.perPage,
      capacity: v.capacity,
      retained: v.retained,
      dropped: v.dropped,
      contract: 2,
      dataset: v.dataset,
      components: [...v.components],
      persistent: false,
    };
  },
};
