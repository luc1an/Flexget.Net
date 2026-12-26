import { afterEach, expect, it, vi } from 'vitest';
import { schedulingApi as api, newRequestId } from '../src/schedulingApi';
import { definition, wireSchedule, authority, activeGrant, absent, recovery, occurrence, audit, consentAudit, sid, oid, gid, at } from './scheduling-fixtures';
const reply = (v: unknown, status = 200) => new Response(JSON.stringify(v), { status });
const respond = (v: unknown) => vi.stubGlobal('fetch', vi.fn().mockResolvedValue(reply(v)));
afterEach(() => vi.unstubAllGlobals());
it('parses actual DTO shapes, strips owner/secrets, and bounds owner-scoped cursor requests', async () => {
  respond([{ ...wireSchedule(), owner: 'PRIVATE', password: 'PRIVATE' }]);
  expect(await api.list()).toEqual([definition]); expect(String(vi.mocked(fetch).mock.calls[0][0])).toBe('/api/schedules?limit=20');
  respond([occurrence]); expect(await api.occurrences(sid)).toEqual([occurrence]);
  respond({ ...authority, owner: 'PRIVATE', activeGrant: { ...activeGrant, owner: 'PRIVATE' } }); expect(await api.authority(sid)).toEqual(authority);
  respond(recovery); expect(await api.recovery(oid)).toEqual(recovery);
  respond(audit); expect(await api.audit(oid)).toEqual(audit);
  respond(consentAudit); expect(await api.grantAudit(sid)).toEqual(consentAudit);
  respond([]); await api.reservations(oid, 'entry & secret'); expect(String(vi.mocked(fetch).mock.calls[0][0])).toContain('afterEntryId=entry+%26+secret');
  expect(String(vi.mocked(fetch).mock.calls[0][0])).not.toContain('owner=');
});
it('requires CSRF for every schedule mutation and sends only explicit contract fields', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(reply({ token: 'csrf-token' })).mockResolvedValueOnce(reply(wireSchedule())); vi.stubGlobal('fetch', fetch);
  await api.create({ ...definition, owner: 'PRIVATE' } as typeof definition);
  expect(fetch.mock.calls[0][0]).toBe('/api/auth/csrf');
  const request = fetch.mock.calls[1][1]; expect(request.method).toBe('POST'); expect(request.headers['X-CSRF-TOKEN']).toBe('csrf-token');
  expect(JSON.parse(request.body)).toEqual({ task: definition.task, enabled: true, trigger: definition.trigger }); expect(request.body).not.toContain('owner');
});
it('retains a logical grant request ID across explicit retries and sends optimistic versions', async () => {
  const key = newRequestId(); const input = { expectedRevision: 1, expectedAuthorizationVersion: 0, requestId: key, authorize: true as const };
  const fetch = vi.fn().mockImplementation(async (path: string) => reply(path === '/api/auth/csrf' ? { token: 'csrf' } : activeGrant)); vi.stubGlobal('fetch', fetch);
  await api.grant(sid, input); await api.grant(sid, input);
  expect(fetch.mock.calls.filter(c => c[1]?.method).map(c => JSON.parse(c[1].body))).toEqual([input, input]); expect(newRequestId()).not.toBe(key);
});
it('uses stable acknowledgement request keys, exact reason and audit version', async () => {
  const key = newRequestId(); const input = { expectedVersion: 3, requestId: key, reason: 'operator-review' as const, acknowledge: true as const };
  const ack = { occurrenceId: oid, actor: 'identity-owner', requestId: key, expectedVersion: 3, auditVersion: 4, reason: 'OperatorReview', at };
  vi.stubGlobal('fetch', vi.fn(async (path: string) => reply(path === '/api/auth/csrf' ? { token: 'csrf' } : ack)));
  expect(await api.acknowledge(oid, input)).toEqual(ack); expect(await api.acknowledge(oid, input)).toEqual(ack);
  const calls = vi.mocked(fetch).mock.calls.filter(c => c[1]?.method); expect(calls.map(c => JSON.parse(c[1]!.body as string))).toEqual([input, input]);
});
it.each([401, 403, 404, 409, 503])('keeps error bodies private for status %s', async status => {
  respond({ exception: 'PRIVATE', error: 'https://PRIVATE/secret' });
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(reply({ error: 'PRIVATE' }, status)));
  await expect(api.detail(sid)).rejects.not.toThrow('PRIVATE');
});
it.each(['id', 'task', 'enabled', 'revision', 'trigger', 'configurationFingerprint', 'createdAt', 'modifiedAt', 'deletedAt'])('rejects missing schedule field %s', async key => {
  const bad: Record<string, unknown> = { ...wireSchedule() }; delete bad[key]; respond([bad]); await expect(api.list()).rejects.toThrow();
});
it.each([{ revision: -1 }, { enabled: 'true' }, { modifiedAt: null }, { configurationFingerprint: 'secret' }, { trigger: { kind: 'interval', intervalSeconds: 59, anchorUtc: at, expression: null, timeZoneId: null } }, { trigger: { kind: 'cron', intervalSeconds: 60, anchorUtc: null, expression: '* * * * *', timeZoneId: 'UTC' } }])('rejects malformed definitions %j', async bad => {
  respond([{ ...wireSchedule(), ...bad }]); await expect(api.list()).rejects.toThrow();
});
it.each([{ ...authority, effective: false }, { ...absent, effective: true }, { ...authority, version: -1 }, { ...authority, activeGrant: { ...activeGrant, endedAt: at } }, { ...authority, activeGrant: { ...activeGrant, scheduleId: 'foreign' } }])('rejects inconsistent authorization %j', async value => {
  respond(value); await expect(api.authority(sid)).rejects.toThrow();
});
it.each([{ ...recovery, canAcknowledge: false }, { ...recovery, version: 0 }, { ...recovery, active: false }, { ...recovery, receipt: { ...recovery.receipt, id: 'exec-' + 'd'.repeat(32) } }, { ...recovery, occurrence: { ...occurrence, state: 'Success' } }, { ...recovery, notificationStatuses: [{ status: 'success', count: 1 }] }, { ...recovery, recoveryAt: 123 }])('rejects malformed recovery evidence %j', async value => {
  respond(value); await expect(api.recovery(oid)).rejects.toThrow();
});
it('accepts already acknowledged historical uncertainty and rejects fabricated retirement', async () => {
  const ack = { occurrenceId: oid, actor: 'identity-owner', requestId: 'd'.repeat(32), expectedVersion: 3, auditVersion: 4, reason: 'OperatorReview', at };
  respond({ ...recovery, acknowledgement: ack, version: 4, active: false, canAcknowledge: false }); expect((await api.recovery(oid)).occurrence.state).toBe('ReconciliationRequired');
  respond({ ...recovery, acknowledgement: ack, version: 3, active: false, canAcknowledge: false }); await expect(api.recovery(oid)).rejects.toThrow();
});
it('rejects oversized, duplicated, unordered or nonadvancing pages and invalid cursors', async () => {
  for (const value of [Array.from({ length: 21 }, () => wireSchedule()), [wireSchedule(), wireSchedule()]]) { respond(value); await expect(api.list()).rejects.toThrow(); }
  respond([wireSchedule()]); await expect(api.list(sid)).rejects.toThrow(); await expect(api.list('x'.repeat(257))).rejects.toThrow();
  respond(audit); await expect(api.audit(oid, 2)).rejects.toThrow();
  respond([{ ...audit[0], sequence: 0 }]); await expect(api.audit(oid)).rejects.toThrow();
});
it('accepts cron DTOs and legacy unknown-actor acknowledgements without inventing identity', async () => {
  const cron = { ...definition, trigger: { kind: 'cron' as const, expression: '0 8 * * *', timeZoneId: 'Europe/Bucharest' } }; respond(wireSchedule(cron)); expect(await api.detail(sid)).toEqual(cron);
  respond({ ...recovery, active: false, canAcknowledge: false, version: 4, acknowledgement: { occurrenceId: oid, actor: null, requestId: null, expectedVersion: 3, auditVersion: 4, reason: 'LegacyOperatorAcknowledgement', at } }); expect((await api.recovery(oid)).acknowledgement?.actor).toBeNull();
});

it('accepts interrupted notification registration after restart', async () => {
  respond({ ...recovery, notificationRegistrationState: 'interrupted' }); expect((await api.recovery(oid)).notificationRegistrationState).toBe('interrupted');
});
it('rejects active authority bound to a different definition snapshot', async () => {
  respond(authority); await expect(api.authority(sid, undefined, { ...definition, revision: 2 })).rejects.toThrow();
});
it('rejects acknowledgements for a different request or occurrence', async () => {
  const input = { expectedVersion: 3, requestId: 'a'.repeat(32), reason: 'operator-review' as const, acknowledge: true as const };
  vi.stubGlobal('fetch', vi.fn(async (path: string) => new Response(JSON.stringify(path === '/api/auth/csrf' ? { token: 'csrf' } : { occurrenceId: oid, actor: 'owner', requestId: 'b'.repeat(32), expectedVersion: 3, auditVersion: 4, reason: 'OperatorReview', at }))));
  await expect(api.acknowledge(oid, input)).rejects.toThrow();
});

const updateReply = (value: unknown, status = 200) => vi.stubGlobal('fetch', vi.fn(async (path: string) => path === '/api/auth/csrf' ? reply({ token: 'csrf' }) : reply(value, status)));
it('accepts the backend unchanged-update response with its original revision', async () => {
  updateReply(wireSchedule());
  expect(await api.update(sid, 1, { enabled: definition.enabled, trigger: definition.trigger })).toEqual(definition);
});
it('accepts a changed update at exactly the next revision with matching authoritative fields', async () => {
  const changed = { ...definition, enabled: false, revision: 2 }; updateReply(wireSchedule(changed));
  expect(await api.update(sid, 1, { enabled: false, trigger: definition.trigger })).toEqual(changed);
});
it.each([
  { id: 'foreign' }, { revision: 0 }, { revision: 3 }, { revision: 1.5 },
  { enabled: false }, { trigger: { kind: 'interval', intervalSeconds: 7200, anchorUtc: definition.trigger.kind === 'interval' ? definition.trigger.anchorUtc : at } },
  { modifiedAt: 'malformed' }, { deletedAt: at, enabled: false },
])('rejects an update response with wrong identity, revision or authoritative values %j', async bad => {
  updateReply(wireSchedule({ ...definition, ...bad } as typeof definition));
  await expect(api.update(sid, 1, { enabled: true, trigger: definition.trigger })).rejects.toThrow();
});
it('keeps optimistic-concurrency conflicts distinct from valid no-op responses', async () => {
  updateReply({ error: 'schedule-revision-conflict' }, 409);
  await expect(api.update(sid, 1, { enabled: true, trigger: definition.trigger })).rejects.toMatchObject({ status: 409 });
});
it('compares interval anchor instants and validates cron fields for no-op updates', async () => {
  const interval = { ...definition, trigger: { kind: 'interval' as const, intervalSeconds: 3600, anchorUtc: '2026-01-01T00:00:00Z' } }; updateReply(wireSchedule(interval));
  expect((await api.update(sid, 1, { enabled: true, trigger: definition.trigger })).revision).toBe(1);
  const cron = { ...definition, trigger: { kind: 'cron' as const, expression: '0 8 * * *', timeZoneId: 'Europe/Bucharest' } }; updateReply(wireSchedule(cron));
  expect((await api.update(sid, 1, { enabled: true, trigger: cron.trigger })).revision).toBe(1);
  await expect(api.update(sid, 1, { enabled: true, trigger: { ...cron.trigger, timeZoneId: 'UTC' } })).rejects.toThrow();
});
