import type { ManagementStatus, SchedulePage, LogPage, HistoryPage } from '../src/managementApi';
export const status: ManagementStatus = { runtimeMode: 'read-only', executionEnabled: false, schedulerEnabled: false, serverSimulationAvailable: true, offlineSimulationToolingOnly: false, historyAvailable: true,
  configurationStatus: 'available', configurationDirectory: 'Private path withheld', applicationDatabaseStatus: 'available', legacyDatabaseStatus: 'available-read-only', unsupportedCapabilities: ['Scheduling', 'Downloads'],
  tasks: [{ name: 'synthetic_task', plugins: ['rss', 'template'], status: 'execution-disabled', lastExecution: null, lastResult: null, nextExecution: null, accepted: null, rejected: null, failed: null }] };
export const history: HistoryPage = { available: true, dataset: 'native-executions', truncated: false,
  items: [
    { id: 'exec-' + 'a'.repeat(32), task: 'synthetic_task', mode: 'execute', startedAt: '2026-10-26T12:00:00Z', finishedAt: '2026-10-26T12:00:05Z', result: 'completed', accepted: 1, rejected: 0, undecided: 0, failed: 0, origin: 'task', title: 'Synthetic Show S01E01 1080p', entries: 1, destinationCategory: null },
    { id: 'exec-' + 'b'.repeat(32), task: 'Manual add', mode: 'execute', startedAt: '2026-10-26T11:00:00Z', finishedAt: '2026-10-26T11:00:03Z', result: 'partial', accepted: 0, rejected: 1, undecided: 0, failed: 1, origin: 'manual', title: 'Synthetic Movie 1999', entries: 1, destinationCategory: 'Movies' },
  ],
  total: 2, page: 1, perPage: 20, diagnostic: 'Native execution ledger. Legacy FlexGet downloads are a separate dataset.' };
export const schedule: SchedulePage = { available: false, schedulerEnabled: false, configurationStatus: 'available', items: [{ task: 'synthetic_task', expression: null, enabled: false, lastExecution: null, nextExecution: null, simulationAvailable: true }], diagnostic: 'Not implemented.' };
export const logComponents = ['HTTP', 'Hosting', 'Worker', 'Simulation', 'filesystem', 'notify', 'rss', 'task', 'transmission'];
export const logs: LogPage = { items: [{ id: 1, timestamp: '2026-10-26T12:00:00Z', severity: 'Information', component: 'HTTP', eventCode: null, message: 'GET tasks returned 200.', task: null, executionId: null }], total: 1, page: 1, perPage: 20, capacity: 500, retained: 1, dropped: 0, contract: 2, dataset: 'safe-operational-events', components: logComponents, persistent: false };
export const execution = 'exec-' + '0123456789abcdef'.repeat(2);
// Operational catalogue events as the server projects them, beside earlier API events.
export const mixedLogs: LogPage = {
  ...logs, total: 4, retained: 4,
  items: [
    { id: 4, timestamp: '2026-10-26T12:03:00Z', severity: 'Information', component: 'task', eventCode: 'Task.Completed', message: `Execution ${execution} completed in 812 ms: 1 submitted of 3 entries`, task: 'series_feed', executionId: execution },
    { id: 3, timestamp: '2026-10-26T12:02:00Z', severity: 'Warning', component: 'filesystem', eventCode: 'Filesystem.DependencyUnavailable', message: 'Filesystem dependency of series_feed unavailable: directory-missing; its candidates stay withheld', task: 'series_feed', executionId: null },
    { id: 2, timestamp: '2026-10-26T12:01:00Z', severity: 'Information', component: 'Simulation', eventCode: null, message: 'RSS simulation completed; effects disabled.', task: null, executionId: null },
    logs.items[0],
  ],
};

// Stage 5B backend projection: hosted scheduling with server-controlled execution.
export const controlledStatus: ManagementStatus = { ...status, runtimeMode: 'controlled-execution', executionEnabled: true, schedulerEnabled: true, requiresStandingAuthorization: true, unsupportedCapabilities: ['General task runtime'] };
export const realSchedule: SchedulePage = { ...schedule, available: true, schedulerEnabled: true, requiresStandingAuthorization: true,
  items: [{ task: 'synthetic_task', expression: '*/5 * * * *', enabled: true, lastExecution: '2026-10-26T12:00:00Z', nextExecution: '2026-10-26T12:05:00Z', simulationAvailable: true,
    grantStatus: 'Active', authorizationEffective: true, authorizationVersion: 1, nextOccurrence: '2026-10-26T12:05:00Z', lastExecutionHistoryTruncated: false }],
  diagnostic: 'Current owned schedule definitions. Enabled schedules still require effective standing consent and execution readiness.' };
