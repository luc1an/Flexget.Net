import { afterEach, expect, it, vi } from 'vitest';
import { ContractError, managementApi } from '../src/managementApi';
import { status, history, schedule, logs, mixedLogs, execution, controlledStatus, realSchedule } from './management-fixtures';
afterEach(() => vi.unstubAllGlobals());
const respond = (value: unknown) => vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
it('allowlists metadata and withholds paths and extra credential properties', async () => {
  respond({ ...status, configurationDirectory: '/private/CREDENTIAL', password: 'PRIVATE_MARKER', tasks: status.tasks.map(t => ({ ...t, config: { token: 'PRIVATE_MARKER' } })) });
  const value = await managementApi.status();
  expect(value).toEqual(status); expect(JSON.stringify(value)).not.toContain('PRIVATE_MARKER'); expect(JSON.stringify(value)).not.toContain('CREDENTIAL');
});
it('encodes history filters using relative authenticated requests and never requests legacy data', async () => {
  respond(history);
  await managementApi.history({ task: 'a ? &', from: '2026-01-01', to: '', decision: 'rejected', status: 'completed', origin: 'manual', page: 1, perPage: 20 });
  const fetch = vi.mocked(globalThis.fetch);
  expect(fetch.mock.calls[0][0]).toBe('/api/management/history?task=a+%3F+%26&from=2026-01-01&decision=rejected&status=completed&origin=manual&page=1&perPage=20');
});
it('returns allowlisted native execution records and drops unknown properties', async () => {
  respond({ ...history, items: history.items.map(i => ({ ...i, passkey: 'PRIVATE_MARKER', url: 'https://private.invalid/PRIVATE' })) });
  const value = await managementApi.history({ task: '', from: '', to: '', decision: '', status: '', origin: '', page: 1, perPage: 20 });
  expect(value.items).toHaveLength(2);
  expect(value.items[0].title).toBe('Synthetic Show S01E01 1080p');
  expect(value.items[1].origin).toBe('manual');
  expect(JSON.stringify(value)).not.toContain('PRIVATE_MARKER');
});
it('rejects fabricated execution rows and malformed scheduling flags', async () => {
  respond({ ...history, items: [{ id: 'fabricated' }], total: 1 });
  await expect(managementApi.history({ task: '', from: '', to: '', decision: '', status: '', origin: '', page: 1, perPage: 20 })).rejects.toThrow();
  respond({ ...history, items: history.items.map(i => ({ ...i, id: 'exec-' + 'z'.repeat(32) })) });
  await expect(managementApi.history({ task: '', from: '', to: '', decision: '', status: '', origin: '', page: 1, perPage: 20 })).rejects.toThrow();
  respond({ ...schedule, schedulerEnabled: 'true' }); await expect(managementApi.schedule()).rejects.toThrow();
});
it.each([401, 403, 503])('keeps error bodies private for HTTP %s', async code => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('PRIVATE_MARKER', { status: code })));
  await expect(managementApi.status()).rejects.toThrow(`API request failed: ${code}`);
});
it('allowlists log event properties and encodes search/pagination', async () => {
  const expected = { ...logs, page: 2, retained: 21, total: 21 };
  respond({ ...expected, items: logs.items.map(e => ({ ...e, rawMessage: 'PRIVATE_MARKER', exception: 'PRIVATE_MARKER' })) });
  const result = await managementApi.logs({ search: 'task & result', component: 'HTTP', severity: 'Information', page: 2, perPage: 20 });
  expect(result).toEqual(expected); expect(JSON.stringify(result)).not.toContain('PRIVATE_MARKER');
  expect(String(vi.mocked(fetch).mock.calls[0][0])).toContain('search=task+%26+result');
});
const anyLogs = { search: '', component: '', severity: '', page: 1, perPage: 20 };
it.each([
  // The contract of an earlier build, and broken structures.
  { ...logs, contract: 1 }, { ...logs, dataset: 'safe-api-events' }, { ...logs, components: undefined },
  { ...logs, components: ['bad component!'] }, { ...logs, capacity: 0 }, { ...logs, persistent: true }, { ...logs, items: 'none' },
  { ...logs, total: 2 }, { ...logs, page: 3 },
  { ...logs, items: [{ ...logs.items[0], component: 'unlisted' }] },
  { ...logs, items: [{ ...logs.items[0], eventCode: 'not a code' }] },
  { ...logs, items: [{ ...logs.items[0], executionId: 'exec-PRIVATE' }] },
  { ...logs, items: [{ ...logs.items[0], message: '' }] },
  { ...logs, items: [{ ...logs.items[0], message: 'two\nlines' }] },
  { ...logs, items: [{ ...logs.items[0], message: 'x'.repeat(1025) }] },
  { ...logs, items: [{ ...logs.items[0], task: 'x'.repeat(257) }] },
  { ...logs, items: [{ ...logs.items[0], severity: 'Loud' }] },
  { ...logs, items: [{ ...logs.items[0], id: 0 }] },
  { ...logs, items: [null] },
])('refuses a log response that breaks the structural contract as a contract error', async value => {
  respond(value);
  await expect(managementApi.logs(anyLogs)).rejects.toBeInstanceOf(ContractError);
});
it('accepts the exact RSS simulation message the deployed server returned', async () => {
  const expected = { ...logs, items: [{ ...logs.items[0], component: 'Simulation', message: 'RSS simulation completed; effects disabled.' }] };
  respond(expected);
  expect(await managementApi.logs(anyLogs)).toEqual(expected);
});
it('accepts operational events with their code, task and execution beside earlier API events', async () => {
  respond({ ...mixedLogs, items: mixedLogs.items.map(e => ({ ...e, owner: 'PRIVATE_OWNER', properties: { secret: 'PRIVATE_MARKER' } })) });
  const result = await managementApi.logs(anyLogs);
  expect(result).toEqual(mixedLogs);
  expect(result.items.map(e => e.component)).toEqual(['task', 'filesystem', 'Simulation', 'HTTP']);
  expect(result.items[0]).toMatchObject({ eventCode: 'Task.Completed', task: 'series_feed', executionId: execution });
  expect(JSON.stringify(result)).not.toContain('PRIVATE');
});
it('accepts an empty page and keeps connection failures apart from contract errors', async () => {
  respond({ ...logs, items: [], total: 0, retained: 0 });
  expect((await managementApi.logs(anyLogs)).items).toEqual([]);
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status: 401 })));
  const failure = await managementApi.logs(anyLogs).catch((e: unknown) => e);
  expect(failure).toBeInstanceOf(Error);
  expect(failure).not.toBeInstanceOf(ContractError);
});

it('B1 accepts controlled execution and real Stage 5B schedules without fabricating state', async () => {
  respond({ ...controlledStatus, scheduleManagementApi: '/api/schedules', scheduleRecoveryApi: '/api/schedules/recovery', password: 'PRIVATE_MARKER' });
  expect(await managementApi.status()).toEqual(controlledStatus);
  respond({ ...realSchedule, projection: 'native-owned-schedules', nextAfterId: null, items: realSchedule.items.map(t => ({ ...t, schedule: { id: 'sch-example' }, token: 'PRIVATE_MARKER' })) });
  expect(await managementApi.schedule()).toEqual(realSchedule);
});
it.each([true, false])('accepts enabled=%s schedules and preserves nullable dates', async enabled => {
  const expected = { ...realSchedule, items: [{ ...realSchedule.items[0], enabled, grantStatus: enabled ? 'Active' as const : 'Stale' as const, authorizationEffective: enabled, expression: 'every 60 seconds', nextExecution: null, simulationAvailable: false }] };
  respond(expected); expect(await managementApi.schedule()).toEqual(expected);
});
it.each(['runtimeMode', 'executionEnabled', 'schedulerEnabled', 'historyAvailable', 'tasks'])('rejects missing required status %s', async field => {
  const body: Record<string, unknown> = { ...controlledStatus }; delete body[field]; respond(body); await expect(managementApi.status()).rejects.toThrow();
});
it.each([{ runtimeMode: 'automatic' }, { executionEnabled: 'true' }, { schedulerEnabled: 1 }, { requiresStandingAuthorization: 'true' }, { tasks: [null] }])('rejects malformed operational status %j', async bad => {
  respond({ ...controlledStatus, ...bad }); await expect(managementApi.status()).rejects.toThrow();
});
it.each(['available', 'schedulerEnabled', 'configurationStatus', 'items', 'diagnostic'])('rejects missing required schedule %s', async field => {
  const body: Record<string, unknown> = { ...realSchedule }; delete body[field]; respond(body); await expect(managementApi.schedule()).rejects.toThrow();
});
it.each(['task', 'expression', 'enabled', 'lastExecution', 'nextExecution', 'simulationAvailable'])('rejects missing required schedule item %s', async field => {
  const item: Record<string, unknown> = { ...realSchedule.items[0] }; delete item[field]; respond({ ...realSchedule, items: [item] }); await expect(managementApi.schedule()).rejects.toThrow();
});
it.each([{ expression: 42 }, { enabled: 'false' }, { nextExecution: 123 }, { nextExecution: 'invalid' }, { lastExecution: {} }, { simulationAvailable: 'true' }, { grantStatus: 'Authorized' }, { authorizationEffective: 'true' }, { authorizationVersion: -1 }, { nextOccurrence: 123 }, { lastExecutionHistoryTruncated: 'false' }])('rejects malformed real schedule items %j', async bad => {
  respond({ ...realSchedule, items: [{ ...realSchedule.items[0], ...bad }] }); await expect(managementApi.schedule()).rejects.toThrow();
});
it('accepts history acknowledgement sidecars while dropping unconsumed properties', async () => {
  respond({ ...history, items: history.items.map(i => ({ ...i, scheduledRecovery: { occurrenceId: 'occ-example', state: 'ReconciliationRequired', active: false, acknowledged: true, version: 4, acknowledgedAt: '2026-10-26T12:05:00Z' } })) });
  expect(await managementApi.history({ task: '', from: '', to: '', decision: '', status: '', origin: '', page: 1, perPage: 20 })).toEqual(history);
});
it.each(['Scheduler started; standing authorization is required for execution.', 'Scheduler stopping; awaiting admitted work or stop deadline.', 'Scheduler observed shutdown cancellation.', 'Scheduler stopped.'])('accepts exact sanitized scheduler lifecycle message %s', async message => {
  const expected = { ...logs, items: [{ ...logs.items[0], component: 'Worker', message }] }; respond(expected);
  expect(await managementApi.logs({ search: '', component: '', severity: '', page: 1, perPage: 20 })).toEqual(expected);
});

it('accepts execution disabled with hosted scheduler enabled and rejects contradictory runtime flags', async () => {
  const mixed = { ...status, schedulerEnabled: true, requiresStandingAuthorization: true }; respond(mixed); expect(await managementApi.status()).toEqual(mixed);
  respond({ ...controlledStatus, executionEnabled: false }); await expect(managementApi.status()).rejects.toThrow();
});
it.each([{ enabled: false }, { grantStatus: 'Revoked' }, { authorizationEffective: false }])('rejects contradictory scheduling authorization %j', async bad => {
  respond({ ...realSchedule, items: [{ ...realSchedule.items[0], ...bad }] }); await expect(managementApi.schedule()).rejects.toThrow();
});
it('accepts native authority with retired legacy storage and keeps additive fields safe', async () => {
  const native = { ...status, installationAuthority: 'native', nativeHistoryStatus: 'available', legacyDatabaseStatus: 'not-required' };
  respond({ ...native, owner: 'PRIVATE_MARKER', path: '/private/CREDENTIAL' });
  expect(await managementApi.status()).toEqual(native);
  respond({ ...native, nativeHistoryStatus: '/private/CREDENTIAL' });
  await expect(managementApi.status()).rejects.toThrow();
  respond({ ...native, installationAuthority: 'invented' });
  await expect(managementApi.status()).rejects.toThrow();
});
