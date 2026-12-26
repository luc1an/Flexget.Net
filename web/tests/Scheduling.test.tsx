import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import { SchedulingPage, ScheduleDetails, RecoveryQueue, RecoveryDetails } from '../src/Scheduling';
import { definition, wireSchedule, authority, absent, activeGrant, recovery, projection, readiness, audit, consentAudit, sid, oid, gid, at } from './scheduling-fixtures';
import { controlledStatus } from './management-fixtures';
import type { Schedule, Authority, Recovery } from '../src/schedulingApi';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
function server() {
  const state = { schedules: [{ ...definition }], authority: { ...absent } as Authority, recovery: { ...recovery } as Recovery, execution: true, tasks: ['fixture_task', 'other_task'], conflict: false, loseGrantResponse: false, loseAckResponse: false, failRefresh: false, grantKeys: new Map<string, typeof activeGrant>(), calls: [] as { path: string; method: string; body: Record<string, unknown> }[] };
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const u = new URL(url, 'https://localhost'); const path = u.pathname; const method = init?.method ?? 'GET'; const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
    state.calls.push({ path, method, body });
    const reply = (value: unknown, status = 200) => new Response(JSON.stringify(value), { status });
    if (path === '/api/auth/csrf') return reply({ token: 'csrf-token' });
    if (method !== 'GET') {
      expect((init?.headers as Record<string, string>)['X-CSRF-TOKEN']).toBe('csrf-token'); expect(body).not.toHaveProperty('owner');
      const current = state.schedules[0];
      if (method === 'PUT') {
        if (state.conflict) { state.conflict = false; state.schedules[0] = { ...current, revision: current.revision + 1 }; return reply({ error: 'schedule-revision-conflict' }, 409); }
        expect(body.expectedRevision).toBe(current.revision);
        const requested = body.trigger as Schedule['trigger'];
        const unchangedTrigger = current.trigger.kind === 'interval' ? requested.kind === 'interval' && current.trigger.intervalSeconds === requested.intervalSeconds && Date.parse(current.trigger.anchorUtc) === Date.parse(requested.anchorUtc) : requested.kind === 'cron' && requested.expression === current.trigger.expression && requested.timeZoneId === current.trigger.timeZoneId;
        if (current.enabled === body.enabled && unchangedTrigger) return reply(wireSchedule(current));
        const updated = { ...current, revision: current.revision + 1, enabled: Boolean(body.enabled), trigger: body.trigger as Schedule['trigger'] }; state.schedules[0] = updated;
        state.authority = { version: state.authority.version + (state.authority.activeGrant ? 1 : 0), activeGrant: null, effective: false, state: state.authority.activeGrant ? 'Invalidated' : 'Absent' }; return reply(wireSchedule(updated));
      }
      if (method === 'DELETE') { expect(body.expectedRevision).toBe(current.revision); const deleted = { ...current, enabled: false, revision: current.revision + 1, deletedAt: at }; state.schedules[0] = deleted; return reply(wireSchedule(deleted)); }
      if (path.endsWith('/revoke')) { expect(body.expectedAuthorizationVersion).toBe(state.authority.version); state.authority = { version: state.authority.version + 1, activeGrant: null, effective: false, state: 'Revoked' }; return reply({ ...activeGrant, state: 'Revoked', endedAt: at }); }
      if (path.endsWith('/grants')) {
        expect(body.authorize).toBe(true);
        const existing = state.grantKeys.get(String(body.requestId)); if (existing) return reply(existing);
        expect(body.expectedAuthorizationVersion).toBe(state.authority.version); expect(body.expectedRevision).toBe(current.revision);
        const grant = { ...activeGrant, revision: current.revision }; state.grantKeys.set(String(body.requestId), grant); state.authority = { version: state.authority.version + 1, activeGrant: grant, effective: true, state: 'Active' };
        if (state.loseGrantResponse) { state.loseGrantResponse = false; throw new TypeError('PRIVATE network uncertainty'); } return reply(grant);
      }
      if (path.endsWith('/acknowledge')) {
        if (state.conflict) { state.conflict = false; state.recovery = { ...state.recovery, version: state.recovery.version + 1 }; return reply({ error: 'schedule-state-conflict' }, 409); }
        if (state.recovery.acknowledgement) return state.recovery.acknowledgement.requestId === body.requestId ? reply(state.recovery.acknowledgement) : reply({}, 409);
        expect(body.expectedVersion).toBe(state.recovery.version); expect(body.acknowledge).toBe(true);
        const reasons = { 'operator-review': 'OperatorReview', 'investigating-externally': 'InvestigatingExternally', 'no-replay-requested': 'NoReplayRequested' } as const;
        const ack = { occurrenceId: oid, actor: 'identity-owner', requestId: String(body.requestId), expectedVersion: state.recovery.version, auditVersion: state.recovery.version + 1, reason: reasons[body.reason as keyof typeof reasons], at };
        state.recovery = { ...state.recovery, version: ack.auditVersion, acknowledgement: ack, active: false, canAcknowledge: false };
        if (state.loseAckResponse) { state.loseAckResponse = false; throw new TypeError('PRIVATE timeout after commit'); } return reply(ack);
      }
      if (path === '/api/schedules') { const created = { ...definition, task: String(body.task), enabled: Boolean(body.enabled), trigger: body.trigger as Schedule['trigger'] }; state.schedules = [created]; return reply(wireSchedule(created)); }
      return reply({}, 404);
    }
    if (state.failRefresh && path.startsWith('/api/schedules')) return reply({}, 503);
    if (path === '/api/tasks') return reply(state.tasks);
    if (path === '/api/management/status') return reply({ ...controlledStatus, executionEnabled: state.execution, runtimeMode: state.execution ? 'controlled-execution' : 'read-only' });
    if (path === '/api/management/readiness') return reply(readiness);
    if (path === '/api/management/schedule') return reply({ ...projection, items: projection.items.map(p => ({ ...p, nextExecution: state.execution && state.authority.effective ? p.nextExecution : null, authorizationEffective: state.authority.effective, grantStatus: state.authority.state })) });
    if (path === '/api/schedules') return reply(state.schedules.filter(s => !s.deletedAt && (!u.searchParams.has('afterId') || s.id > u.searchParams.get('afterId')!)).map(wireSchedule));
    if (path === '/api/schedules/recovery') return reply(state.recovery.active ? [state.recovery] : []);
    if (path.endsWith('/authorization')) return reply(state.authority);
    if (path.endsWith('/grants')) return reply(state.authority.activeGrant ? [state.authority.activeGrant] : []);
    if (path.endsWith('/grant-transitions')) return reply(state.authority.version ? consentAudit : []);
    if (path.endsWith('/revisions')) return reply(state.schedules.map(wireSchedule));
    if (path.endsWith('/occurrences')) return reply([state.recovery.occurrence]);
    if (path.includes('/occurrences/')) return reply({ occurrence: state.recovery.occurrence, authorizationGrantId: gid, recovery: state.recovery, transitions: audit });
    if (path.endsWith('/audit')) return reply(audit);
    if (path.endsWith('/reservations')) return reply([{ entryId: 'E1', infoHash: 'a'.repeat(40), endpointIdentity: 'b'.repeat(64), identityCount: 2 }]);
    if (path.startsWith('/api/schedules/recovery/')) return reply(state.recovery);
    if (path === '/api/schedules/' + sid) return reply(wireSchedule(state.schedules[0]));
    return reply({}, 404);
  }));
  return state;
}
function show(path = '/schedule') { return render(<MemoryRouter initialEntries={[path]}><Routes><Route path="/schedule" element={<SchedulingPage />} /><Route path="/schedule/recovery" element={<RecoveryQueue />} /><Route path="/schedule/recovery/:occurrenceId" element={<RecoveryDetails />} /><Route path="/schedule/:id" element={<ScheduleDetails />} /></Routes></MemoryRouter>); }
const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
const writes = (s: ReturnType<typeof server>) => s.calls.filter(c => c.method !== 'GET');
async function confirm(name: string) { click(name); const dialog = await screen.findByRole('dialog'); fireEvent.click(within(dialog).getByRole('button', { name: 'Confirm ' + name })); }
async function closeReview() { const button = await screen.findByRole('button', { name: 'Close and review state' }); await waitFor(() => expect(button.hasAttribute('disabled')).toBe(false)); fireEvent.click(button); }
it('shows real scheduling, consent, revision, readiness and mixed execution-disabled state', async () => {
  const s = server(); s.authority = { ...authority }; s.execution = false; show();
  expect(await screen.findByText(/Standing authorization: Active; effective: true/)).toBeTruthy();
  expect(screen.getByText(/every 3600 seconds; timezone: UTC/)).toBeTruthy(); expect(screen.getByText(/Enabled; revision 1/)).toBeTruthy();
  expect(await screen.findByText('Server execution disabled or unavailable.')).toBeTruthy(); expect(screen.getByText('Next eligible execution estimate: Unavailable')).toBeTruthy(); expect(writes(s)).toHaveLength(0);
});
it('shows eligible time as estimate only with effective consent and readiness', async () => {
  const s = server(); s.authority = { ...authority }; show();
  expect(await screen.findByText('Next eligible execution estimate: ' + new Date(projection.items[0].nextExecution).toLocaleString())).toBeTruthy();
});
it('shows empty schedules and creates an interval without implicit consent', async () => {
  const s = server(); s.schedules = []; show(); expect(await screen.findByText('No schedules.')).toBeTruthy();
  click('Create schedule'); const dialog = await screen.findByRole('dialog'); expect(within(dialog).getByText(/does not grant execution consent/)).toBeTruthy();
  fireEvent.mouseDown(within(dialog).getByLabelText('YAML task')); fireEvent.click(await screen.findByRole('option', { name: 'other_task' }));
  fireEvent.change(within(dialog).getByLabelText('Interval seconds'), { target: { value: '59' } }); expect(within(dialog).getByRole('button', { name: 'Review schedule changes' }).hasAttribute('disabled')).toBe(true);
  fireEvent.change(within(dialog).getByLabelText('Interval seconds'), { target: { value: '120' } }); fireEvent.click(within(dialog).getByRole('button', { name: 'Review schedule changes' }));
  fireEvent.click(screen.getByRole('button', { name: 'Confirm Create schedule' })); await closeReview();
  expect(writes(s)).toHaveLength(1); expect(writes(s)[0].body).toMatchObject({ task: 'other_task', enabled: false, trigger: { kind: 'interval', intervalSeconds: 120 } });
});
it('edits cron and IANA timezone using expectedRevision and does not authorize implicitly', async () => {
  const s = server(); show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); click('Edit schedule');
  const dialog = screen.getByRole('dialog'); fireEvent.mouseDown(within(dialog).getByLabelText('Schedule type')); fireEvent.click(await screen.findByRole('option', { name: 'Cron' }));
  fireEvent.change(screen.getByLabelText('Cron expression'), { target: { value: '0 8 * * *' } }); fireEvent.change(screen.getByLabelText('IANA timezone'), { target: { value: 'Europe/Bucharest' } });
  click('Review schedule changes'); fireEvent.click(screen.getByRole('button', { name: 'Confirm Save schedule changes' })); await closeReview();
  expect(await screen.findByText('0 8 * * * (Europe/Bucharest)')).toBeTruthy(); expect(writes(s)[0].body).toMatchObject({ expectedRevision: 1, trigger: { kind: 'cron', expression: '0 8 * * *', timeZoneId: 'Europe/Bucharest' } }); expect(writes(s)).toHaveLength(1);
});
it('enables, disables and deletes through confirmed revisioned mutations', async () => {
  const s = server(); show('/schedule/' + sid); await screen.findByText('Manage fixture_task');
  await confirm('Disable schedule'); await closeReview(); expect(screen.getByText('Disabled; revision 2')).toBeTruthy();
  await confirm('Enable schedule'); await closeReview(); expect(screen.getByText('Enabled; revision 3')).toBeTruthy();
  await confirm('Delete schedule'); await closeReview(); expect(screen.getByText('Disabled; revision 4; deleted')).toBeTruthy(); expect(writes(s).map(c => c.body.expectedRevision)).toEqual([1, 2, 3]); expect(writes(s).some(c => c.path.endsWith('/grants'))).toBe(false);
});
it('refreshes revision conflicts and never silently overwrites', async () => {
  const s = server(); s.conflict = true; show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); await confirm('Disable schedule');
  expect(await screen.findByText(/State changed. Review/)).toBeTruthy(); await closeReview(); expect(screen.getByText('Enabled; revision 2')).toBeTruthy(); expect(writes(s)).toHaveLength(1);
});
it('requires explicit grant and revocation confirmation and displays audit and bound scope', async () => {
  const s = server(); show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); click('Grant automatic execution'); expect(writes(s)).toHaveLength(0);
  const dialog = screen.getByRole('dialog'); expect(within(dialog).getByText(/allows automatic execution of fixture_task/)).toBeTruthy(); fireEvent.click(within(dialog).getByRole('button', { name: 'Confirm Grant automatic execution' })); await closeReview();
  expect(await screen.findByText(/Grant status: Active; effective authorization: true; authorization version: 1/)).toBeTruthy(); expect(screen.getByText('Bound revision: 1; current revision: 1')).toBeTruthy(); expect(await screen.findByText(/ExplicitGrant; grant/)).toBeTruthy();
  await confirm('Revoke standing consent'); await closeReview(); expect(screen.getByText(/Grant status: Revoked/)).toBeTruthy(); expect(writes(s)[0].body).toMatchObject({ authorize: true, expectedRevision: 1, expectedAuthorizationVersion: 0 });
});
it('shows stale consent and never automatically renews it', async () => {
  const s = server(); s.authority = { ...authority, effective: false, state: 'Stale' }; show('/schedule/' + sid);
  expect(await screen.findByText(/Grant status: Stale; effective authorization: false/)).toBeTruthy(); expect(screen.getByText(/no automatic renewal occurs/)).toBeTruthy(); expect(writes(s)).toHaveLength(0);
});
it('refreshes after lost grant response and retries only with the same logical request ID', async () => {
  const s = server(); s.loseGrantResponse = true; show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); await confirm('Grant automatic execution');
  const retry = await screen.findByRole('button', { name: 'Retry same request' }); expect(screen.getByText(/Authoritative server state refreshed/)).toBeTruthy(); fireEvent.click(retry); await closeReview();
  expect(writes(s)).toHaveLength(2); expect(writes(s)[0].body).toEqual(writes(s)[1].body); expect(s.grantKeys.size).toBe(1); expect(screen.queryByText(/PRIVATE/)).toBeNull();
});
it('shows occurrence lifecycle, receipt status, admission evidence and bounded audit/reservations', async () => {
  server(); show('/schedule/recovery/' + encodeURIComponent(oid)); expect(await screen.findByText('Recovery: fixture_task')).toBeTruthy();
  expect(await screen.findByText(/Receipt: completed/)).toBeTruthy(); expect(screen.getByText('Notifications interrupted: 1')).toBeTruthy(); expect(await screen.findByText('Admitted grant: ' + gid)).toBeTruthy();
  expect(await screen.findByText(/2 reserved identities; info hash/)).toBeTruthy(); expect(await screen.findByText(/#3: Running .*ReconciliationRequired/)).toBeTruthy(); expect(screen.getByText(/Reconciliation reason: ExecutionUncertain/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: /retry execution|resend|release reservation/i })).toBeNull();
});
it('acknowledges review explicitly, preserves uncertainty historically and retires the active queue', async () => {
  const s = server(); show('/schedule/recovery'); expect(await screen.findByText(/fixture_task; schedule/)).toBeTruthy();
  fireEvent.click(screen.getByRole('link', { name: 'Evidence and audit ' + oid })); await screen.findByText('Recovery: fixture_task');
  click('Acknowledge operator review'); expect(writes(s)).toHaveLength(0); expect(screen.getByText(/does not assert that external effects succeeded or failed/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Confirm Acknowledge operator review' })); await closeReview();
  expect(await screen.findByText(/Acknowledged: OperatorReview; actor identity-owner/)).toBeTruthy(); expect(screen.getByText(/Reconciliation reason: ExecutionUncertain/)).toBeTruthy();
  fireEvent.click(screen.getByRole('link', { name: 'Back to recovery queue' })); expect(await screen.findByText('No active recovery queue.')).toBeTruthy(); expect(writes(s)).toHaveLength(1);
});
it('duplicate acknowledgement after a lost response retains the same key and version', async () => {
  const s = server(); s.loseAckResponse = true; show('/schedule/recovery/' + encodeURIComponent(oid)); await screen.findByText('Recovery: fixture_task');
  await confirm('Acknowledge operator review'); fireEvent.click(await screen.findByRole('button', { name: 'Retry same request' })); await closeReview();
  expect(writes(s)).toHaveLength(2); expect(writes(s)[0].body).toEqual(writes(s)[1].body); expect(s.recovery.version).toBe(4);
});
it('refreshes stale acknowledgement versions and requires renewed review', async () => {
  const s = server(); s.conflict = true; show('/schedule/recovery/' + encodeURIComponent(oid)); await screen.findByText('Recovery: fixture_task'); await confirm('Acknowledge operator review');
  expect(await screen.findByText(/State changed. Review/)).toBeTruthy(); await closeReview(); expect(screen.getByText('Audit version: 4; active queue: true')).toBeTruthy(); expect(writes(s)).toHaveLength(1); expect(screen.queryByRole('button', { name: 'Retry same request' })).toBeNull();
});
it('disables acknowledgement while Running and shows distinct lifecycle evidence', async () => {
  const s = server(); s.recovery = { ...s.recovery, occurrence: { ...s.recovery.occurrence, state: 'Running', reason: null }, canAcknowledge: false, reconciliationReason: null }; show('/schedule/recovery/' + encodeURIComponent(oid));
  await screen.findByText('Recovery: fixture_task'); expect(screen.getByRole('button', { name: 'Acknowledge operator review' }).hasAttribute('disabled')).toBe(true); expect(screen.getByText(/Running work must first become quiescent/)).toBeTruthy(); expect(writes(s)).toHaveLength(0);
});


it('paginates actual schedule rows with exclusive cursors instead of accumulating unbounded data', async () => {
  const s = server(); s.schedules = Array.from({ length: 21 }, (_, i) => ({ ...definition, id: 'sch-' + i.toString(16).padStart(32, '0'), task: 'task_' + i }));
  // Model the native fixed-size page in this fixture without changing the application client.
  const original = vi.mocked(fetch).getMockImplementation()!;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url.startsWith('/api/schedules?')) { const u = new URL(url, 'https://localhost'); const cursor = u.searchParams.get('afterId'); const rows = s.schedules.filter(r => !cursor || r.id > cursor).slice(0, 20); return new Response(JSON.stringify(rows.map(wireSchedule))); }
    return original(url, init);
  }));
  show(); await screen.findByRole('link', { name: 'Manage task_19' }); click('Next schedules');
  expect(await screen.findByRole('link', { name: 'Manage task_20' })).toBeTruthy(); expect(screen.queryByRole('link', { name: 'Manage task_0' })).toBeNull();
  expect(screen.getByRole('button', { name: 'Next schedules' }).hasAttribute('disabled')).toBe(true);
});
it('handles concurrent consent revocation by refreshing authorization version without retry', async () => {
  const s = server(); const original = vi.mocked(fetch).getMockImplementation()!;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url.endsWith('/grants') && init?.method === 'POST') { s.authority = { version: 2, activeGrant: null, effective: false, state: 'Revoked' }; return new Response('{}', { status: 409 }); }
    return original(url, init);
  }));
  show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); await confirm('Grant automatic execution');
  expect(await screen.findByText(/State changed. Review/)).toBeTruthy(); await closeReview(); expect(screen.getByText(/Grant status: Revoked; effective authorization: false; authorization version: 2/)).toBeTruthy(); expect(screen.queryByRole('button', { name: 'Retry same request' })).toBeNull();
});
it('keeps mutations locked after uncertainty until an authoritative refresh succeeds', async () => {
  const s = server(); s.loseGrantResponse = true; const original = vi.mocked(fetch).getMockImplementation()!;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    try { return await original(url, init); } catch (e) { s.failRefresh = true; throw e; }
  }));
  show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); await confirm('Grant automatic execution');
  expect(await screen.findByText(/Authoritative refresh failed/)).toBeTruthy(); expect(screen.getByRole('button', { name: 'Close and review state' }).hasAttribute('disabled')).toBe(true); expect(screen.queryByRole('button', { name: 'Retry same request' })).toBeNull();
  s.failRefresh = false; click('Refresh authoritative state'); await closeReview(); expect(screen.getByText(/Grant status: Active/)).toBeTruthy(); expect(writes(s)).toHaveLength(1);
});
it('shows missing task readiness and session-expiry errors without disclosing response details', async () => {
  const s = server(); const original = vi.mocked(fetch).getMockImplementation()!;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/api/management/readiness') return new Response(JSON.stringify({ server: { state: 'ready', diagnostics: [] }, tasks: [] }));
    return original(url, init);
  }));
  s.authority = { ...authority }; const view = show(); expect(await screen.findByText('Task or server readiness is blocked or unavailable.')).toBeTruthy(); view.unmount();
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ exception: 'PRIVATE' }), { status: 401 })));
  show('/schedule/' + sid); expect(await screen.findByText('Session unavailable. Sign in again before continuing.')).toBeTruthy(); expect(screen.queryByText(/PRIVATE/)).toBeNull(); expect(screen.queryByRole('button', { name: 'Grant automatic execution' })).toBeNull();
});
it.each(['Claimed', 'Blocked', 'Skipped', 'Interrupted', 'Finished'] as const)('distinguishes %s occurrences visibly', async state => {
  const s = server(); s.recovery = { ...recovery, occurrence: { ...recovery.occurrence, state, executionId: state === 'Finished' ? recovery.occurrence.executionId : null }, receipt: state === 'Finished' ? recovery.receipt : null, active: ['Claimed', 'Interrupted'].includes(state), canAcknowledge: ['Claimed', 'Interrupted'].includes(state) };
  show('/schedule/' + sid); expect(await screen.findByText(new RegExp('; ' + state + ';'))).toBeTruthy();
});

it('requires useful client validation for IANA timezone and leaves cron syntax to the server', async () => {
  server(); show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); click('Edit schedule');
  fireEvent.mouseDown(screen.getByLabelText('Schedule type')); fireEvent.click(await screen.findByRole('option', { name: 'Cron' }));
  fireEvent.change(screen.getByLabelText('IANA timezone'), { target: { value: 'Invalid/Zone' } }); expect(screen.getByRole('button', { name: 'Review schedule changes' }).hasAttribute('disabled')).toBe(true);
  fireEvent.change(screen.getByLabelText('IANA timezone'), { target: { value: 'Europe/Bucharest' } }); expect(screen.getByRole('button', { name: 'Review schedule changes' }).hasAttribute('disabled')).toBe(false);
});
it('does not duplicate a mutation when the confirmation is activated twice', async () => {
  const s = server(); show('/schedule/' + sid); await screen.findByText('Manage fixture_task'); click('Grant automatic execution');
  const button = screen.getByRole('button', { name: 'Confirm Grant automatic execution' }); fireEvent.click(button); fireEvent.click(button); await closeReview(); expect(writes(s)).toHaveLength(1);
});
it('preserves supported acknowledgement reason and shows existing retirement on direct historical load', async () => {
  const s = server(); const view = show('/schedule/recovery/' + encodeURIComponent(oid)); await screen.findByText('Recovery: fixture_task');
  fireEvent.mouseDown(screen.getByLabelText('Review reason')); fireEvent.click(await screen.findByRole('option', { name: 'Investigating externally' }));
  await confirm('Acknowledge operator review'); await closeReview(); expect(writes(s)[0].body.reason).toBe('investigating-externally'); view.unmount();
  show('/schedule/recovery/' + encodeURIComponent(oid)); expect(await screen.findByText(/Acknowledged: InvestigatingExternally/)).toBeTruthy(); expect(screen.queryByRole('button', { name: 'Acknowledge operator review' })).toBeNull(); expect(screen.getByText(/Reconciliation reason: ExecutionUncertain/)).toBeTruthy();
});

it('reports an unchanged edit as recorded without inventing a revision or invalidating consent', async () => {
  const s = server(); s.authority = { ...authority }; show('/schedule/' + sid); await screen.findByText('Manage fixture_task');
  click('Edit schedule'); click('Review schedule changes'); click('Confirm Save schedule changes');
  expect(await screen.findByText('Action recorded. Review the refreshed server state.')).toBeTruthy(); await closeReview();
  expect(screen.getByText('Enabled; revision 1')).toBeTruthy(); expect(screen.getByText(/Grant status: Active; effective authorization: true; authorization version: 1/)).toBeTruthy(); expect(writes(s)).toHaveLength(1);
});
