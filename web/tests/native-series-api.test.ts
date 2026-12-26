import { afterEach, expect, it, vi } from 'vitest';
import { NativeApiError, nativeSeriesApi } from '../src/nativeSeriesApi';
import {
  actionLabel,
  applicabilityLabel,
  kindLabel,
} from '../src/nativeSeriesPresentation';
import { fail, fakeServer, ok, overview, overviewRows, preview, row } from './native-series-fixtures';

afterEach(() => vi.unstubAllGlobals());

const references = '/api/management/native-series/references';
const options = { page: 1, perPage: 25, filter: 'configured' as const, query: '' };
async function failure(work: Promise<unknown>): Promise<NativeApiError> {
  try {
    await work;
  } catch (e) {
    return e as NativeApiError;
  }
  throw new Error('expected a failure');
}

it('parses the overview contract and keeps an unknown status value as the server stated it', async () => {
  const unknownKind = row('Example Future', { reference: { ...overviewRows[1].reference, kind: 'future-reference-kind' } });
  fakeServer({ [`GET ${references}`]: ok(overview([unknownKind])) });
  const value = await nativeSeriesApi.overview(options);
  expect(value.items[0].reference?.kind).toBe('future-reference-kind');
  // Shown as unrecognized with a warning, never as a success.
  expect(kindLabel('future-reference-kind')).toMatchObject({ known: false, tone: 'warning' });
  expect(applicabilityLabel('applicable-maybe')).toMatchObject({ known: false, tone: 'warning' });
  expect(actionLabel('activate-native')).toMatchObject({ known: false });
});

it('sends the overview filters and search as explicit bounded parameters', async () => {
  const server = fakeServer({ [`GET ${references}`]: ok(overview()) });
  await nativeSeriesApi.overview({ page: 2, perPage: 25, filter: 'missing-identity', query: ' fresh ' });
  expect(server.calls[0].path).toBe(`${references}?page=2&perPage=25&filter=missing-identity&query=fresh`);
});

it('refuses answers that break the contract instead of inventing a status', async () => {
  // Invalid identities and negative counts are contract failures, not sign-in problems.
  for (const body of [
    overview([row('Bad', { seriesId: null })]),
    overview([row('Bad', { identity: 'missing-identity', seriesId: 'NS-invented' })]),
    { ...overview(), summary: { ...overview().summary, configured: -1 } },
  ]) {
    fakeServer({ [`GET ${references}`]: ok(body) });
    const error = await failure(nativeSeriesApi.overview(options));
    expect(error.kind).toBe('contract');
    expect(error.message).toMatch(/not a sign-in problem/);
  }
  // A preview that says eligible while refusing is not this contract either.
  fakeServer({ 'POST /api/management/native-baselines/preview': ok({ ...preview(true), refusals: ['coverage-missing'] }) });
  expect((await failure(nativeSeriesApi.previewBaseline({} as never))).kind).toBe('contract');
});

it('tells authentication, authorization, unavailable, stale, concurrent, limit and refusal apart', async () => {
  const cases: [ReturnType<typeof fail>, string][] = [
    [fail(401), 'authentication'],
    [fail(403), 'authorization'],
    [fail(503, 'history-evidence-unavailable'), 'unavailable'],
    [fail(409, 'history-evidence-changed'), 'concurrent'],
    [fail(422, 'history-evidence-limit'), 'limit'],
    [fail(404, 'history-series-unknown'), 'not-found'],
    [fail(408, 'baseline-cancelled'), 'cancelled'],
  ];
  for (const [reply, kind] of cases) {
    fakeServer({ 'GET /api/management/native-series/NS1/evidence': reply });
    const error = await failure(nativeSeriesApi.evidence('NS1'));
    expect(error.kind).toBe(kind);
  }
  fakeServer({ 'GET /api/management/native-series/NS1/evidence': fail(422, 'history-evidence-limit') });
  expect((await failure(nativeSeriesApi.evidence('NS1'))).message).toMatch(/TD1.*unavailable, not empty/);
  fakeServer({ 'POST /api/management/native-baselines/confirm': fail(409, 'baseline-evidence-stale') });
  expect((await failure(nativeSeriesApi.confirmBaseline({} as never, 'r', 'q'))).kind).toBe('stale');
  fakeServer({ 'POST /api/management/native-baselines/confirm': fail(409, 'series-import-busy') });
  expect((await failure(nativeSeriesApi.confirmBaseline({} as never, 'r', 'q'))).kind).toBe('concurrent');
  fakeServer({ 'POST /api/management/native-baselines/confirm': fail(422, 'baseline-evidence-refused') });
  expect((await failure(nativeSeriesApi.confirmBaseline({} as never, 'r', 'q'))).kind).toBe('refused');
});

it('never treats an interrupted or unexplained confirmation as nothing having happened', async () => {
  const path = 'POST /api/management/native-baselines/confirm';
  fakeServer({});
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) =>
      String(input).endsWith('/csrf') ? new Response(JSON.stringify({ token: 't' })) : Promise.reject(new TypeError('offline')),
    ),
  );
  expect((await failure(nativeSeriesApi.confirmBaseline({} as never, 'r', 'q'))).kind).toBe('outcome-unknown');
  // The same failure of a read or a preview changed nothing: it is a network failure.
  expect((await failure(nativeSeriesApi.previewBaseline({} as never))).kind).toBe('network');
  expect((await failure(nativeSeriesApi.overview(options))).kind).toBe('network');
  for (const reply of [fail(503, 'baseline-unavailable'), fail(500), fail(408, 'baseline-cancelled'), ok({ unexpected: true })]) {
    fakeServer({ [path]: reply });
    const error = await failure(nativeSeriesApi.confirmBaseline({} as never, 'r', 'q'));
    expect(error.kind).toBe('outcome-unknown');
    expect(error.message).toMatch(/may or may not have been recorded/);
  }
});

it('sends every mutation with the antiforgery token and same-origin credentials', async () => {
  const server = fakeServer({
    'POST /api/management/native-series/registration': ok({
      seriesId: 'NS1', reused: false, lifecycle: 'discovered', historyState: 'none', identification: 'auto',
      origin: 'configuration', historicalCompletenessChanged: false,
    }),
  });
  await nativeSeriesApi.register('Example Missing', 'c'.repeat(64));
  const post = server.posts('/api/management/native-series/registration')[0];
  expect(post.headers['x-csrf-token']).toBe('csrf-fixture-token');
  expect(post.body).toEqual({ name: 'Example Missing', configurationDigest: 'c'.repeat(64), confirm: true });
  expect((server.fetch.mock.calls[1][1] as RequestInit).credentials).toBe('same-origin');
});

it('rejects a reconciliation answer that claims to change the history state', async () => {
  fakeServer({
    'POST /api/management/historical-reconciliation/confirm': ok({
      reconciliationId: 'HR1', repeated: false, outcome: 'coverage-established', historyEffect: 'history-complete',
    }),
  });
  const error = await failure(nativeSeriesApi.confirmReconciliation({} as never, 'r', 'q'));
  // An answer to a confirmation that is not the contract leaves the outcome unknown.
  expect(error.kind).toBe('outcome-unknown');
});
