import { afterEach, expect, it, vi } from 'vitest';
import {
  describeDiagnostic,
  executionApi,
  ExecutionResponseError,
  submissionRecord,
  type Submission,
} from '../src/executionApi';
import {
  manualReceipt,
  productionShapedHistory,
  scheduledGeneration,
  scheduledReceipt,
  type Receipt,
} from './submission-history-fixtures';

afterEach(() => vi.unstubAllGlobals());

const json = (value: unknown, status = 200) =>
  new Response(JSON.stringify(value), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
function serve(...responses: (Response | (() => Promise<Response>))[]) {
  const fetch = vi.fn();
  for (const r of responses)
    fetch.mockImplementationOnce(typeof r === 'function' ? r : async () => r);
  vi.stubGlobal('fetch', fetch);
  return fetch;
}
async function failure(promise: Promise<unknown>): Promise<ExecutionResponseError> {
  try {
    await promise;
  } catch (e) {
    expect(e).toBeInstanceOf(ExecutionResponseError);
    return e as ExecutionResponseError;
  }
  throw new Error('expected a failure');
}

it('accepts every receipt of the production-shaped history: 18 manual and 5 scheduled', async () => {
  const history = productionShapedHistory();
  serve(json(history));
  const reading = await executionApi.history();
  expect(reading.received).toBe(23);
  expect(reading.rejected).toEqual([]);
  expect(reading.items).toHaveLength(23);
  const manual = reading.items.filter((r) => r.origin === 'manual');
  const scheduled = reading.items.filter((r) => r.origin === 'task');
  expect(manual).toHaveLength(18);
  expect(scheduled).toHaveLength(5);
  expect(scheduled.every((r) => r.entries.length === 100)).toBe(true);
  expect(scheduled.every((r) => r.notifications?.length === 3)).toBe(true);
  expect(manual.every((r) => r.entries[0].manual?.destinationCategory)).toBe(true);
  expect(manual.filter((r) => r.entries[0].metadata).length).toBe(9);
  // The original generation identifiers are kept exactly, in both formats.
  reading.items.forEach((r, i) => expect(r.sourceGeneration).toBe(history[i].sourceGeneration));
  expect(new Set(scheduled.map((r) => r.sourceGeneration))).toEqual(new Set([scheduledGeneration]));
  expect(manual.every((r) => /^src-[a-f0-9]{16}$/.test(r.sourceGeneration))).toBe(true);
});

it.each([
  ['a prefixed source identifier', 'src-1f574beb7b1821b7'],
  ['a configuration digest', 'a'.repeat(64)],
  ['a configuration digest of mixed digits', '0123456789abcdef'.repeat(4)],
])('accepts %s as the source generation', (_, generation) => {
  const value = submissionRecord({
    ...manualReceipt(0),
    sourceGeneration: generation,
  } as Submission);
  expect(value.sourceGeneration).toBe(generation);
});

it.each([
  ['an uppercase digest', 'A'.repeat(64)],
  ['a digest one digit short', 'a'.repeat(63)],
  ['a digest one digit long', 'a'.repeat(65)],
  ['a short prefixed identifier', 'src-' + 'a'.repeat(15)],
  ['a long prefixed identifier', 'src-' + 'a'.repeat(17)],
  ['a prefixed digest', 'src-' + 'a'.repeat(64)],
  ['an uppercase prefix', 'SRC-' + 'a'.repeat(16)],
  ['a labelled digest', 'sha256:' + 'a'.repeat(64)],
  ['a non-hexadecimal digest', 'g'.repeat(64)],
  ['surrounding whitespace', ' ' + 'a'.repeat(64)],
  ['an empty value', ''],
  ['a number', 42],
  ['null', null],
  ['no value', undefined],
])('rejects %s as the source generation, naming only the field', (_, generation) => {
  const receipt = { ...scheduledReceipt(0), sourceGeneration: generation } as unknown as Submission;
  let error: unknown;
  try {
    submissionRecord(receipt);
  } catch (e) {
    error = e;
  }
  expect(error).toBeInstanceOf(ExecutionResponseError);
  const e = error as ExecutionResponseError;
  expect(e.kind).toBe('contract');
  expect(e.diagnostic).toEqual({
    execution: receipt.id,
    entry: null,
    field: 'sourceGeneration',
    category: typeof generation === 'string' ? 'unsupported-format' : 'missing-or-wrong-type',
  });
  expect(e.message).toContain('Invalid execution response.');
  expect(e.message).toContain('This is not a sign-in problem.');
  if (typeof generation === 'string' && generation) expect(e.message).not.toContain(generation);
});

it('shows the readable receipts of a mixed history and reports every rejected one', async () => {
  const history = productionShapedHistory();
  const brokenTask = { ...history[1], sourceGeneration: 'sha256:' + scheduledGeneration };
  const brokenManual = structuredClone(history[10]) as unknown as {
    id: string;
    entries: { status: string; title: string; infoHash: string }[];
  };
  brokenManual.entries[0].status = 'downloaded';
  const unidentified = { ...history[20], id: 'https://tracker.invalid/?passkey=SECRET' };
  history[1] = brokenTask;
  history[10] = brokenManual as unknown as Receipt;
  history[20] = unidentified;
  serve(json(history));
  const reading = await executionApi.history();
  expect(reading.received).toBe(23);
  expect(reading.items).toHaveLength(20);
  expect(reading.items.map((r) => r.id)).not.toContain(brokenTask.id);
  expect(reading.rejected).toEqual([
    {
      execution: brokenTask.id,
      entry: null,
      field: 'sourceGeneration',
      category: 'unsupported-format',
    },
    {
      execution: brokenManual.id,
      entry: 'E1',
      field: 'entries[].status',
      category: 'unsupported-value',
    },
    // An identifier that is not valid is never repeated.
    { execution: null, entry: null, field: 'id', category: 'unsupported-format' },
  ]);
  const text = reading.rejected.map(describeDiagnostic).join(' ');
  expect(text).toBe(
    `Receipt ${brokenTask.id}: field sourceGeneration has an unsupported format. ` +
      `Receipt ${brokenManual.id}, entry E1: field entries[].status has an unsupported value. ` +
      'A receipt without a valid identifier: field id has an unsupported format.',
  );
  for (const secret of [
    'SECRET',
    'tracker.invalid',
    'downloaded',
    scheduledGeneration,
    brokenManual.entries[0].title,
    brokenManual.entries[0].infoHash,
  ])
    expect(text).not.toContain(secret);
});

it('names the entry and the field of a rejected scheduled entry or notification', async () => {
  const entry = scheduledReceipt(1) as unknown as { id: string; entries: { reason: string }[] };
  entry.entries[57].reason = 'https://tracker.invalid/announce?passkey=SECRET';
  const notification = scheduledReceipt(2) as unknown as {
    id: string;
    notifications: { status: string }[];
  };
  notification.notifications[0].status = 'sent';
  serve(json([entry, notification]));
  const reading = await executionApi.history();
  expect(reading.items).toEqual([]);
  expect(reading.rejected).toEqual([
    {
      execution: entry.id,
      entry: 'E58',
      field: 'entries[].reason',
      category: 'unsupported-format',
    },
    {
      execution: notification.id,
      entry: 'E1',
      field: 'notifications[].status',
      category: 'unsupported-value',
    },
  ]);
  expect(reading.rejected.map(describeDiagnostic).join(' ')).not.toContain('SECRET');
});

it('reads the details of a scheduled receipt and keeps its digest', async () => {
  const receipt = scheduledReceipt(3) as { id: string };
  const fetch = serve(json(receipt));
  const detail = await executionApi.detail(receipt.id);
  expect(detail.sourceGeneration).toBe(scheduledGeneration);
  expect(detail.entries).toHaveLength(100);
  expect(fetch.mock.calls[0][0]).toBe('/api/execution/history/' + receipt.id);
});

it('keeps an individual receipt strict: one rejected field rejects the details', async () => {
  const receipt = { ...scheduledReceipt(3), sourceGeneration: 'A'.repeat(64) } as { id: string };
  serve(json(receipt));
  const e = await failure(executionApi.detail(receipt.id));
  expect(e.kind).toBe('contract');
  expect(e.diagnostic?.field).toBe('sourceGeneration');
});

it('accepts a scheduled receipt in a reconciliation answer and a plan with a prefixed identifier', async () => {
  const scheduled = { ...scheduledReceipt(4), status: 'completed' } as { id: string };
  serve(json({ token: 'csrf' }), json(scheduled));
  expect((await executionApi.reconcile(scheduled.id)).sourceGeneration).toBe(scheduledGeneration);
  const plan = {
    ...manualReceipt(1),
    task: 'fixture_task',
    origin: 'task',
    mode: 'dry-run',
    status: 'planned',
  };
  serve(json({ token: 'csrf' }), json(plan));
  expect((await executionApi.plan('fixture_task')).sourceGeneration).toBe(plan.sourceGeneration);
});

it('keeps execution confirmation strict', async () => {
  serve(
    json({ token: 'csrf' }),
    json({ ...manualReceipt(1), sourceGeneration: 'src-' + 'A'.repeat(16) }),
  );
  const e = await failure(executionApi.confirm('exec-' + 'a'.repeat(32)));
  expect(e.kind).toBe('contract');
  expect(e.diagnostic?.field).toBe('sourceGeneration');
  expect(e.message).toContain('Invalid execution response.');
});

it.each([
  [401, 'authentication', 'You are not signed in, or your session has ended.'],
  [403, 'authorization', 'Your account is not authorized to read execution receipts.'],
  [404, 'not-found', 'This receipt does not exist for your account.'],
  [500, 'server', 'The server failed while answering (HTTP 500).'],
  [503, 'server', 'The server failed while answering (HTTP 503).'],
  [409, 'refused', 'The server refused the request (HTTP 409).'],
])('classifies HTTP %i as %s', async (status, kind, message) => {
  serve(json({ error: 'x' }, status));
  const e = await failure(executionApi.history());
  expect(e.kind).toBe(kind);
  expect(e.status).toBe(status);
  expect(e.message).toContain(message);
});

it('distinguishes invalid JSON from a contract failure, neither being a session problem', async () => {
  serve(new Response('<html>proxy error</html>', { status: 200 }));
  const invalid = await failure(executionApi.history());
  expect(invalid.kind).toBe('invalid-json');
  expect(invalid.message).toBe(
    'The server answered, but the answer is not valid JSON. This is not a sign-in problem.',
  );
  serve(json({ items: [] }));
  const shape = await failure(executionApi.history());
  expect(shape.kind).toBe('contract');
  expect(shape.diagnostic).toEqual({
    execution: null,
    entry: null,
    field: '(response)',
    category: 'missing-or-wrong-type',
  });
  serve(json(Array.from({ length: 51 }, (_, i) => manualReceipt(i % 18))));
  expect((await failure(executionApi.history())).diagnostic?.category).toBe('limit-exceeded');
  for (const e of [invalid, shape]) expect(e.message).not.toMatch(/session|sign in again/i);
});

it('distinguishes a network failure from a cancelled request', async () => {
  serve(() => Promise.reject(new TypeError('Failed to fetch')));
  expect((await failure(executionApi.history())).kind).toBe('network');
  const controller = new AbortController();
  serve(() => {
    controller.abort();
    return Promise.reject(new DOMException('aborted', 'AbortError'));
  });
  const cancelled = await failure(executionApi.history(controller.signal));
  expect(cancelled.kind).toBe('cancelled');
  expect(cancelled.message).toBe('The request was cancelled.');
});
