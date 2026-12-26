import { afterEach, expect, it, vi } from 'vitest';
import { executionApi, executionBlockerMessage } from '../src/executionApi';

afterEach(() => vi.unstubAllGlobals());
const planBody = (extra: Record<string, unknown>) => ({
  id: 'exec-' + 'a'.repeat(32),
  task: 'fixture_task',
  sourceGeneration: 'src-' + 'a'.repeat(16),
  mode: 'dry-run',
  status: 'planned',
  startedAt: '2026-10-28T12:00:00Z',
  finishedAt: null,
  learning: 'not-implemented-legacy-read-only',
  orderingMode: 'python-compatible',
  entries: [],
  ...extra,
});
it('uses CSRF and sends only an opaque plan identity for explicit confirmation', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ id: 'invalid' })));
  vi.stubGlobal('fetch', fetch); await expect(executionApi.confirm('exec-' + 'a'.repeat(32))).rejects.toThrow('Invalid execution response.');
  expect(fetch.mock.calls[1][0]).toBe('/api/execution/confirm'); expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ planId: 'exec-' + 'a'.repeat(32), confirm: true });
});
it('never echoes unknown connection errors or authenticated URLs', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error: 'http://user:PRIVATE@host/' }), { status: 422 })));
  await expect(executionApi.connection()).rejects.toThrow('The request could not be completed.');
});
it('classifies known authentication failures without echoing credentials', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error: 'transmission-authentication-failed', password: 'PRIVATE' }), { status: 422 })));
  await expect(executionApi.connection()).rejects.toThrow('Transmission rejected the configured username or password.');
});
it('explains unsupported task destinations and points to effects-disabled simulation', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error: 'transmission-directory-unsupported' }), { status: 422 })));
  await expect(executionApi.plan('series_task')).rejects.toThrow('Templated paths such as {{ series_name }}, relative paths and ~ are not supported yet. Use Simulate RSS');
});
it('keeps a stable execution blocker of a validated plan', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ executionBlocker: 'transmission-origin-not-approved' })))));
  const plan = await executionApi.plan('fixture_task');
  expect(plan.executionBlocker).toBe('transmission-origin-not-approved');
});
it('rejects an ordering mode that is not one of the supported identifiers', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ orderingMode: 'latest' })))));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});
it('sends the requested ordering mode with the execution preview', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ orderingMode: 'quality-first' }))));
  vi.stubGlobal('fetch', fetch);
  const plan = await executionApi.plan('fixture_task', 'quality-first');
  expect(plan.orderingMode).toBe('quality-first');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ task: 'fixture_task', orderingMode: 'quality-first' });
});
it('explains an unusable current configuration without naming a file or task', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error: 'execution-configuration-unavailable' }), { status: 409 })));
  await expect(executionApi.confirm('exec-' + 'a'.repeat(32))).rejects.toThrow('The task configuration on the server changed or cannot be read.');
});
it('rejects an execution blocker that is not a stable code', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ executionBlocker: 'Not A Code' })))));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});
it('explains every known execution blocker code and blocks an unknown one', () => {
  expect(executionBlockerMessage('transmission-origin-not-approved')).toContain('different Transmission origin than the server approves');
  // Every message keeps the candidate decisions inspectable and never names a host or a value.
  for (const code of ['transmission-origin-not-approved'])
    expect(executionBlockerMessage(code)).toContain('can be inspected but cannot be submitted');
  // An unknown code still explains that the execution is blocked, without repeating the code.
  const unknown = executionBlockerMessage('some-unknown-blocker');
  expect(unknown).toContain('can be inspected but cannot be submitted');
  expect(unknown).not.toContain('some-unknown-blocker');
});
it('never resolves an inherited Object member as an execution blocker message', () => {
  const fallback =
    'This execution is blocked by a server-side configuration check. The releases and their decisions can be inspected but cannot be submitted.';
  // A prototype member is not a blocker message. Every unknown code returns the generic
  // safe warning instead of a function, an object or an arbitrary unknown code.
  for (const code of ['constructor', 'toString', 'valueOf', 'hasOwnProperty', '__proto__']) {
    const message = executionBlockerMessage(code);
    expect(typeof message).toBe('string');
    expect(message).toBe(fallback);
    expect(message).not.toContain(code);
  }
  // Another unknown blocker code returns the same generic safe warning.
  expect(executionBlockerMessage('another-unknown-blocker')).toBe(fallback);
  // The known blocker messages are unchanged and are not the generic fallback.
  expect(executionBlockerMessage('transmission-origin-not-approved')).not.toBe(fallback);
});
const notification = (extra: Record<string, unknown>) => ({
  identity: 'entries.0',
  mechanism: 'email',
  status: 'delivered',
  code: null,
  detail: null,
  entryId: 'E1',
  ...extra,
});
it('retains the notification outcomes of an execution', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: [notification({}), notification({ identity: 'task.0', status: 'failed', code: 'notification-smtp-connection-failed', entryId: null })] })))));
  const plan = await executionApi.plan('fixture_task');
  // The outcomes are a secondary effect of the execution and are retained next to it.
  expect(plan.notifications).toHaveLength(2);
  expect(plan.notifications?.[0]).toEqual({ identity: 'entries.0', mechanism: 'email', status: 'delivered', code: null, detail: null, entryId: 'E1' });
  expect(plan.notifications?.[1].status).toBe('failed');
  expect(plan.notifications?.[1].code).toBe('notification-smtp-connection-failed');
});
it('retains an interrupted notification outcome whose result is unknown', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: [notification({ status: 'interrupted' })] })))));
  const plan = await executionApi.plan('fixture_task');
  expect(plan.notifications?.[0].status).toBe('interrupted');
});
it('rejects a notification outcome with an unknown status', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: [notification({ status: 'unknown-outcome' })] })))));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});
it('rejects a notification identity that names a destination or a credential', async () => {
  for (const identity of ['entries.0@someone@example.com', 'entries.0:fixture-password', 'Entries.0'])
    {
      vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: [notification({ identity })] })))));
      await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
    }
});
it('rejects a notification outcome whose diagnostic is not a stable code', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: [notification({ code: 'Not A Code' })] })))));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});
const notificationOutcomes = (count: number) =>
  Array.from({ length: count }, (_, index) =>
    notification({ identity: `entries.${index}`, entryId: `E${index + 1}` }),
  );
it('retains an unsupported hyphenated notifier in confirmation and history', async () => {
  const outcome = notification({ mechanism: 'custom-notifier', status: 'unsupported', code: 'notification-mechanism-unsupported' });
  const body = planBody({ mode: 'execute', status: 'completed', notifications: [outcome] });
  vi.stubGlobal('fetch', vi.fn()
    .mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' })))
    .mockResolvedValueOnce(new Response(JSON.stringify(body)))
    .mockResolvedValueOnce(new Response(JSON.stringify([body]))));
  expect((await executionApi.confirm(body.id)).notifications).toEqual([outcome]);
  expect((await executionApi.history()).items[0].notifications).toEqual([outcome]);
});
it('accepts an execution response with more than one hundred notification outcomes', async () => {
  const outcomes = notificationOutcomes(102);
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ mode: 'execute', status: 'completed', notifications: outcomes })))));
  const receipt = await executionApi.confirm('exec-' + 'a'.repeat(32));
  // The bound of the server is the bound of the client: a receipt that the server produces is
  // always a receipt that this client accepts.
  expect(receipt.notifications).toHaveLength(102);
  expect(receipt.notifications?.[101].identity).toBe('entries.101');
  expect(receipt.notifications?.[101].entryId).toBe('E102');
});
it('accepts the same notification outcomes in the execution history', async () => {
  const outcomes = notificationOutcomes(102);
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify([planBody({ mode: 'execute', status: 'completed', notifications: outcomes })]))));
  const history = (await executionApi.history()).items;
  // The history and the immediate response accept exactly the same valid receipt.
  expect(history[0].notifications).toHaveLength(102);
  expect(history[0].notifications?.[0].identity).toBe('entries.0');
  expect(history[0].notifications?.[0].entryId).toBe('E1');
});
it('rejects a receipt with more notification outcomes than the server can produce', async () => {
  // The server plans at most 4016 outcomes: 500 entries with 8 notifiers, plus the task
  // section and the abort section. A receipt beyond that bound is not a receipt of this
  // contract.
  const outcomes = notificationOutcomes(4017);
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(planBody({ notifications: outcomes })))));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});

it.each([true, false])('accepts hosted scheduler flag %s in execution status', async schedulerEnabled => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ enabled: true, schedulerEnabled, requiresStandingAuthorization: true, learning: 'not-implemented-legacy-read-only' }))));
  expect(await executionApi.status()).toEqual({ enabled: true });
});
it.each([undefined, 'true', 1])('rejects invalid execution scheduler flag %s', async schedulerEnabled => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ enabled: true, schedulerEnabled, learning: 'not-implemented-legacy-read-only' }))));
  await expect(executionApi.status()).rejects.toThrow();
});
it('keeps the fallback authorization and attribution, and refuses a malformed one', async () => {
  const entry = { id: 'E2', title: 't', decision: 'rejected', status: 'filtered-out', reason: 'SeriesLowerCandidate', infoHash: null, torrentId: null, attempts: 0, provenance: null };
  const answer = (value: unknown) => vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(value)));
  vi.stubGlobal('fetch', answer(planBody({ contentFallback: { maxRounds: 5 }, entries: [{ ...entry, fallback: 'candidate', fallbackFor: 'E1' }] })));
  const plan = await executionApi.plan('fixture_task');
  expect(plan.contentFallback).toEqual({ maxRounds: 5 });
  expect(plan.entries[0]).toMatchObject({ fallback: 'candidate', fallbackFor: 'E1' });
  vi.stubGlobal('fetch', answer(planBody({ entries: [{ ...entry, fallback: 'candidate', fallbackFor: '<x>' }] })));
  await expect(executionApi.plan('fixture_task')).rejects.toThrow('Invalid execution response.');
});
