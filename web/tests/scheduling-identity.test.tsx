import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import { ScheduleDetails, RecoveryDetails } from '../src/Scheduling';
import { definition, wireSchedule, activeGrant, recovery, at } from './scheduling-fixtures';
import type { Schedule } from '../src/schedulingApi';
function deferred<T>() { let resolve!: (v: T) => void; let reject!: (e: unknown) => void; const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no; }); return { promise, resolve, reject }; }
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const aid = 'sch-' + 'a'.repeat(32), bid = 'sch-' + 'b'.repeat(32);
const ao = 'occ2-' + aid + ':639028260000000000', bo = 'occ2-' + bid + ':639028260000000000';
const path = (id: string) => '/api/schedules/' + encodeURIComponent(id);
function fixture() {
  const records: Record<string, Schedule> = { [aid]: { ...definition, id: aid, task: 'Task A' }, [bid]: { ...definition, id: bid, task: 'Task B', revision: 7 } };
  const grant = (id: string) => ({ ...activeGrant, id: 'grant-' + (id === aid ? 'c' : 'd').repeat(64), scheduleId: id, task: records[id].task, revision: records[id].revision });
  const recoveries = Object.fromEntries([[ao, aid], [bo, bid]].map(([o, s]) => [o, { ...recovery, version: o === ao ? 30 : 9, occurrence: { ...recovery.occurrence, id: o, scheduleId: s, task: records[s].task, revision: records[s].revision }, receipt: { ...recovery.receipt!, task: records[s].task } }]));
  const gates = new Map<string, ReturnType<typeof deferred<unknown>>>();
  const requests: { url: string; method: string; body: Record<string, unknown> }[] = [];
  let loseResponse = false;
  const terminal = new Map<string, 'Invalidated' | 'Revoked'>();
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET', body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
    requests.push({ url, method, body });
    const u = new URL(url, 'https://localhost'); const parts = u.pathname.split('/').map(decodeURIComponent); const id = parts[3], o = parts[4];
    if (url === '/api/auth/csrf') return new Response(JSON.stringify({ token: 'csrf' }));
    if (method !== 'GET') {
      expect((init!.headers as Record<string, string>)['X-CSRF-TOKEN']).toBe('csrf');
      if (gates.has(method + ' ' + u.pathname)) return new Response(JSON.stringify(await gates.get(method + ' ' + u.pathname)!.promise));
      if (loseResponse) { loseResponse = false; throw new TypeError('lost response'); }
      if (url.endsWith('/acknowledge')) return new Response(JSON.stringify({ occurrenceId: o, actor: 'owner', requestId: body.requestId, expectedVersion: body.expectedVersion, auditVersion: Number(body.expectedVersion) + 1, reason: 'OperatorReview', at }));
      if (method === 'PUT') { terminal.set(id, 'Invalidated'); records[id] = { ...records[id], revision: records[id].revision + 1, enabled: Boolean(body.enabled), trigger: body.trigger as Schedule['trigger'] }; return new Response(JSON.stringify(wireSchedule(records[id]))); }
      if (method === 'DELETE') { terminal.set(id, 'Invalidated'); records[id] = { ...records[id], revision: records[id].revision + 1, enabled: false, deletedAt: at }; return new Response(JSON.stringify(wireSchedule(records[id]))); }
      if (url.endsWith('/revoke')) terminal.set(id, 'Revoked');
      return new Response(JSON.stringify(url.endsWith('/revoke') ? { ...grant(id), state: 'Revoked', endedAt: at } : grant(id)));
    }
    if (gates.has(u.pathname)) return new Response(JSON.stringify(await gates.get(u.pathname)!.promise));
    if (id === 'recovery') {
      if (parts[5] === 'audit') { const after = Number(u.searchParams.get('afterSequence') ?? 0); return new Response(JSON.stringify(Array.from({ length: 20 }, (_, i) => ({ sequence: after + i + 1, from: 'Claimed', to: 'Claimed', reason: null, executionId: null, at })))); }
      if (parts[5] === 'reservations') return new Response(JSON.stringify([{ entryId: 'entry-' + (o === ao ? 'A' : 'B'), infoHash: null, endpointIdentity: null, identityCount: 1 }]));
      return new Response(JSON.stringify(recoveries[o]));
    }
    if (parts[4] === 'authorization') return new Response(JSON.stringify(terminal.has(id) ? { version: id === aid ? 2 : 6, activeGrant: null, effective: false, state: terminal.get(id) } : { version: id === aid ? 1 : 5, activeGrant: grant(id), effective: true, state: 'Active' }));
    if (parts[4] === 'occurrences' && parts[5]) return new Response(JSON.stringify({ occurrence: recoveries[parts[5]].occurrence, authorizationGrantId: grant(id).id }));
    if (parts.length > 4) return new Response('[]');
    return new Response(JSON.stringify(wireSchedule(records[id])));
  }));
  return { records, recoveries, grant, requests, gates, lose: () => { loseResponse = true; }, writes: () => requests.filter(r => r.method !== 'GET') };
}
function show(initial = '/schedule/' + aid) { const router = createMemoryRouter([{ path: '/schedule/:id', element: <ScheduleDetails /> }, { path: '/recovery/:occurrenceId', element: <RecoveryDetails /> }], { initialEntries: [initial] }); render(<RouterProvider router={router} />); return router; }
async function navigate(router: ReturnType<typeof show>, to: string) { await act(async () => { await router.navigate(to); }); }
const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
async function ready(task: string) { await screen.findByText('Manage ' + task); }
async function closed() { const b = await screen.findByRole('button', { name: 'Close and review state' }); await waitFor(() => expect(b.hasAttribute('disabled')).toBe(false)); fireEvent.click(b); }
it('hides A controls immediately while B is pending and captures B for grant confirmation', async () => {
  const f = fixture(), router = show(); await ready('Task A'); click('Grant automatic execution'); expect(within(screen.getByRole('dialog')).getByText(/execution of Task A/)).toBeTruthy();
  const b = deferred<unknown>(); f.gates.set(path(bid), b); await navigate(router, '/schedule/' + bid);
  expect(screen.queryByRole('dialog')).toBeNull(); expect(screen.queryByText('Manage Task A')).toBeNull(); expect(screen.queryByRole('button', { name: /Grant automatic execution|Edit schedule|Delete schedule|Revoke standing consent/ })).toBeNull();
  await act(async () => b.resolve(wireSchedule(f.records[bid]))); await ready('Task B'); click('Grant automatic execution'); expect(within(screen.getByRole('dialog')).getByText(/execution of Task B/)).toBeTruthy(); click('Confirm Grant automatic execution'); await closed();
  expect(f.writes()).toHaveLength(1); expect(f.writes()[0]).toMatchObject({ url: path(bid) + '/grants', body: { expectedRevision: 7, expectedAuthorizationVersion: 5, authorize: true } });
});
it.each(['success', 'error'] as const)('late A %s cannot replace B state', async outcome => {
  const f = fixture(), a = deferred<unknown>(); f.gates.set(path(aid), a); const router = show(); await navigate(router, '/schedule/' + bid); await ready('Task B');
  await act(async () => { if (outcome === 'success') a.resolve(wireSchedule(f.records[aid])); else a.reject(new Error('late A error')); });
  expect(screen.getByText('Manage Task B')).toBeTruthy(); expect(screen.queryByText('Manage Task A')).toBeNull(); click('Grant automatic execution'); click('Confirm Grant automatic execution'); await closed(); expect(f.writes()[0].url).toBe(path(bid) + '/grants');
});
it.each(['Revoke standing consent', 'Delete schedule', 'Disable schedule', 'Save schedule changes'])('binds %s to its confirmed resource and discards its dialog on navigation', async action => {
  const f = fixture(), router = show(); await ready('Task A');
  const open = () => { if (action === 'Save schedule changes') { click('Edit schedule'); fireEvent.change(screen.getByLabelText('Interval seconds'), { target: { value: '7200' } }); click('Review schedule changes'); } else click(action); };
  open(); await navigate(router, '/schedule/' + bid); await ready('Task B'); expect(screen.queryByRole('dialog')).toBeNull();
  open(); click('Confirm ' + action); await closed();
  const write = f.writes()[0]; expect(f.writes()).toHaveLength(1); expect(write.url).toBe(action === 'Revoke standing consent' ? path(bid) + '/grants/' + f.grant(bid).id + '/revoke' : path(bid));
  expect(write.body[action === 'Revoke standing consent' ? 'expectedAuthorizationVersion' : 'expectedRevision']).toBe(action === 'Revoke standing consent' ? 5 : 7);
});
it('keeps an already submitted A mutation and its result isolated from B', async () => {
  const f = fixture(), router = show(); await ready('Task A'); const pending = deferred<unknown>(); f.gates.set('POST ' + path(aid) + '/grants', pending);
  click('Grant automatic execution'); click('Confirm Grant automatic execution'); await waitFor(() => expect(f.writes()).toHaveLength(1));
  await navigate(router, '/schedule/' + bid); await ready('Task B'); await act(async () => pending.resolve(f.grant(aid)));
  expect(screen.queryByRole('dialog')).toBeNull(); expect(screen.getByText(/authorization version: 5/)).toBeTruthy(); expect(f.writes()[0].url).toBe(path(aid) + '/grants');
  expect(f.requests.filter(r => r.url === path(aid))).toHaveLength(1);
});
it('discards A retry key on selection change and gives B a distinct logical grant operation', async () => {
  const f = fixture(), router = show(); await ready('Task A'); f.lose(); click('Grant automatic execution'); click('Confirm Grant automatic execution'); await screen.findByRole('button', { name: 'Retry same request' });
  const old = f.writes()[0]; await navigate(router, '/schedule/' + bid); await ready('Task B'); expect(screen.queryByRole('button', { name: 'Retry same request' })).toBeNull();
  click('Grant automatic execution'); click('Confirm Grant automatic execution'); await closed(); expect(f.writes()[1].url).toBe(path(bid) + '/grants'); expect(f.writes()[1].body.requestId).not.toBe(old.body.requestId);
});
it('resets recovery reason, audit cursor, reservations and confirmation before acknowledging B', async () => {
  const f = fixture(), router = show('/recovery/' + encodeURIComponent(ao)); await screen.findByText('Recovery: Task A'); await screen.findByText(/Entry entry-A/);
  await screen.findByText(/#20:/); click('Next Occurrence audit'); await screen.findByText(/#40:/);
  fireEvent.mouseDown(screen.getByLabelText('Review reason')); fireEvent.click(await screen.findByRole('option', { name: 'Investigating externally' })); click('Acknowledge operator review');
  const b = deferred<unknown>(); f.gates.set('/api/schedules/recovery/' + encodeURIComponent(bo), b); await navigate(router, '/recovery/' + encodeURIComponent(bo));
  expect(screen.queryByRole('dialog')).toBeNull(); expect(screen.queryByText(/entry-A|Recovery: Task A/)).toBeNull(); expect(screen.queryByRole('button', { name: 'Acknowledge operator review' })).toBeNull();
  await act(async () => b.resolve(f.recoveries[bo])); await screen.findByText('Recovery: Task B'); expect(await screen.findByText(/Entry entry-B/)).toBeTruthy(); expect(await screen.findByText(/#1:/)).toBeTruthy(); expect(screen.queryByText(/#40:/)).toBeNull();
  click('Acknowledge operator review'); click('Confirm Acknowledge operator review'); await closed();
  expect(f.writes()[0]).toMatchObject({ url: '/api/schedules/recovery/' + encodeURIComponent(bo) + '/acknowledge', body: { expectedVersion: 9, reason: 'operator-review', acknowledge: true } });
  expect(f.requests.some(r => r.url.includes(encodeURIComponent(bo) + '/audit?') && r.url.includes('afterSequence'))).toBe(false);
});
it('late recovery A response and pending A acknowledgement cannot overwrite B evidence or retry state', async () => {
  const f = fixture(), router = show('/recovery/' + encodeURIComponent(ao)); await screen.findByText('Recovery: Task A');
  const pending = deferred<unknown>(); f.gates.set('POST /api/schedules/recovery/' + encodeURIComponent(ao) + '/acknowledge', pending);
  click('Acknowledge operator review'); click('Confirm Acknowledge operator review'); await waitFor(() => expect(f.writes()).toHaveLength(1));
  const old = f.writes()[0]; await navigate(router, '/recovery/' + encodeURIComponent(bo)); await screen.findByText('Recovery: Task B');
  await act(async () => pending.resolve({ occurrenceId: ao, actor: 'owner', requestId: old.body.requestId, expectedVersion: 30, auditVersion: 31, reason: 'OperatorReview', at }));
  expect(screen.queryByRole('dialog')).toBeNull(); expect(screen.getByText('Audit version: 9; active queue: true')).toBeTruthy();
  click('Acknowledge operator review'); click('Confirm Acknowledge operator review'); await closed(); expect(f.writes()[1].body.requestId).not.toBe(old.body.requestId); expect(f.writes()[1].url).toContain(encodeURIComponent(bo));
});

it('late A recovery reads cannot replace B detail, admission or reservation evidence', async () => {
  const f = fixture(), pending = deferred<unknown>(); f.gates.set('/api/schedules/recovery/' + encodeURIComponent(ao), pending);
  const router = show('/recovery/' + encodeURIComponent(ao)); await navigate(router, '/recovery/' + encodeURIComponent(bo)); await screen.findByText('Recovery: Task B'); await screen.findByText(/Entry entry-B/);
  await act(async () => pending.resolve(f.recoveries[ao]));
  expect(screen.queryByText('Recovery: Task A')).toBeNull(); expect(screen.queryByText(/Entry entry-A/)).toBeNull(); expect(screen.getByText('Audit version: 9; active queue: true')).toBeTruthy();
});
it('B errors expose neither A controls nor its unsaved editor state', async () => {
  const f = fixture(), router = show(); await ready('Task A'); click('Edit schedule'); fireEvent.change(screen.getByLabelText('Interval seconds'), { target: { value: '7200' } });
  const b = deferred<unknown>(); f.gates.set(path(bid), b); await navigate(router, '/schedule/' + bid); expect(screen.queryByRole('dialog')).toBeNull();
  await act(async () => b.reject(new Error('B unavailable'))); await screen.findByRole('alert'); expect(screen.queryByRole('button', { name: /Grant automatic execution|Delete schedule|Edit schedule/ })).toBeNull(); expect(f.writes()).toHaveLength(0);
  f.gates.delete(path(bid)); click('Refresh schedule details'); await ready('Task B'); click('Edit schedule'); expect(screen.getByText('Task: Task B; expected revision 7')).toBeTruthy(); expect((screen.getByLabelText('Interval seconds') as HTMLInputElement).value).toBe('3600');
});
it('resets occurrence-history pagination when the selected schedule changes', async () => {
  const f = fixture(), original = vi.mocked(fetch).getMockImplementation()!;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url.startsWith(path(aid) + '/occurrences?')) {
      const after = new URL(url, 'https://localhost').searchParams.get('afterId');
      const rows = Array.from({ length: 40 }, (_, i) => ({ ...f.recoveries[ao].occurrence, id: 'occ2-' + aid + ':' + String(i).padStart(18, '0') }));
      return new Response(JSON.stringify(rows.filter(o => !after || o.id > after).slice(0, 20)));
    }
    return original(url, init);
  }));
  const router = show(); await ready('Task A'); await screen.findByText('Occurrence: occ2-' + aid + ':' + String(19).padStart(18, '0')); click('Next Occurrence history'); await screen.findByText('Occurrence: occ2-' + aid + ':' + String(39).padStart(18, '0'));
  await navigate(router, '/schedule/' + bid); await ready('Task B'); expect(await screen.findByText('No occurrence history.')).toBeTruthy(); expect(screen.queryByText('Occurrence: occ2-' + aid + ':' + String(39).padStart(18, '0'))).toBeNull();
  expect(f.requests.filter(r => r.url.startsWith(path(bid) + '/occurrences?')).map(r => r.url)).toEqual([path(bid) + '/occurrences?limit=20']);
});
