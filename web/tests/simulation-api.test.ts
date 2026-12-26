import { afterEach, expect, it, vi } from 'vitest';
import { simulationApi } from '../src/simulationApi';
import { simulation } from './simulation-fixture';
afterEach(() => vi.unstubAllGlobals());
it('rejects an ordering mode that is not one of the supported identifiers', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...simulation, orderingMode: 'latest' }))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('rejects a report whose entries do not carry their source position', async () => {
  const value = { ...simulation, entries: simulation.entries.map((e, i) => ({ ...e, id: `E${i + 2}`, sourceIndex: i + 2 })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('rejects a report that drops or repeats a source position', async () => {
  const value = { ...simulation, entries: [simulation.entries[0], { ...simulation.entries[1], id: 'E1', sourceIndex: 1 }] };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('accepts a quality-first report that keeps every source position', async () => {
  const value = { ...simulation, orderingMode: 'quality-first', entries: [{ ...simulation.entries[1], id: 'E2', sourceIndex: 2 }, { ...simulation.entries[0], id: 'E1', sourceIndex: 1 }] };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const result = await simulationApi.detail(simulation.simulationId);
  expect(result.orderingMode).toBe('quality-first');
  expect(result.entries.map((e) => e.id)).toEqual(['E2', 'E1']);
  expect(result.entries.map((e) => e.sourceIndex)).toEqual([2, 1]);
});
it('sends the requested ordering mode with the simulation request', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ ...simulation, orderingMode: 'quality-first' })));
  vi.stubGlobal('fetch', fetch);
  await simulationApi.run('task', '<rss/>', undefined, undefined, true, false, 'quality-first');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ task: 'task', rssXml: '<rss/>', showTitles: true, orderingMode: 'quality-first' });
});
it('retains download availability without exposing private entry URLs', async () => {
  const value = { ...simulation, entries: simulation.entries.map(e => ({ ...e, downloadAvailable: true, downloadUrl: 'PRIVATE' })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const result = await simulationApi.detail(simulation.simulationId);
  expect(result.entries[0].downloadAvailable).toBe(true); expect(JSON.stringify(result)).not.toContain('PRIVATE');
});
it('retains only closed watchlist membership statuses', async () => {
  const value = { ...simulation, entries: simulation.entries.map(e => ({ ...e, movie: { title: null, year: 2020, metadata: 'feed-id', history: 'checked-no-match', watchlist: 'matched', privateListUrl: 'PRIVATE' } })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const result = await simulationApi.detail(simulation.simulationId);
  expect(result.entries[0].movie?.watchlist).toBe('matched'); expect(JSON.stringify(result)).not.toContain('PRIVATE');
  value.entries[0].movie.watchlist = 'PRIVATE';
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('retains bounded movie assessments while discarding private metadata and IDs', async () => {
  const movie = { title: '911 Reclaiming Ground Zero', year: 2026, metadata: 'tmdb-match', history: 'checked-no-match', imdbId: 'PRIVATE' };
  const value = { ...simulation, privacy: 'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld', entries: simulation.entries.map(e => ({ ...e, movie })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const result = await simulationApi.detail(simulation.simulationId);
  expect(result.entries[0].movie?.year).toBe(2026);
  expect(result.entries[0].movie?.history).toBe('checked-no-match');
  expect(JSON.stringify(result)).not.toContain('PRIVATE');
});
it('rejects movie titles in a report with titles hidden', async () => {
  const value = { ...simulation, privacy: 'titles-urls-config-values-and-legacy-identifiers-withheld', entries: simulation.entries.map((e, i) => ({ ...e, title: `Entry ${i + 1}`, series: null, movie: { title: 'PRIVATE', year: 2026, metadata: 'feed-id', history: 'checked-no-match' } })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('requests the configured server-side feed without sending a feed URL or captured body', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ ...simulation, inputSource: 'configured' })));
  vi.stubGlobal('fetch', fetch);
  const result = await simulationApi.run('task', '', undefined, undefined, true, true);
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ task: 'task', rssXml: '', showTitles: true, fetchConfiguredRss: true, orderingMode: 'python-compatible' });
  expect(fetch.mock.calls[1][0]).toBe('/api/simulation/run'); expect(result.inputSource).toBe('configured');
});
it('accepts checked filesystem evidence without exposing private inventory fields', async () => {
  const value = { ...simulation, entries: simulation.entries.map(e => ({ ...e, filesystem: 'checked', mediaPath: 'PRIVATE' })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const report = await simulationApi.detail(simulation.simulationId);
  expect(report.entries[0].filesystem).toBe('checked');
  expect(JSON.stringify(report)).not.toContain('PRIVATE');
});
it('retains only closed subscription eligibility ranking and history statuses', async () => {
  const value = { ...simulation, entries: simulation.entries.map(e => ({ ...e, subscription: 'matched', eligibility: 'eligible', ranking: 'best-eligible', history: 'no-downloaded-match', privateSubscriptionName: 'PRIVATE' })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  const report = await simulationApi.detail(simulation.simulationId);
  expect(report.entries[0].subscription).toBe('matched'); expect(report.entries[0].ranking).toBe('best-eligible');
  expect(JSON.stringify(report)).not.toContain('PRIVATE');
});
it.each(['subscription', 'eligibility', 'ranking', 'history'])('refuses private/unverified %s status values', async key => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...simulation, entries: simulation.entries.map(e => ({ ...e, [key]: 'PRIVATE' })) }))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
it('submits captured XML with CSRF to a relative URL and allowlists the report', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ ...simulation, rawConfiguration: 'PRIVATE', entries: simulation.entries.map(e => ({ ...e, url: 'PRIVATE' })) })));
  vi.stubGlobal('fetch', fetch);
  const v = await simulationApi.run('task', '<rss/>', simulation.simulationTime);
  expect(fetch.mock.calls[0][0]).toBe('/api/auth/csrf');
  expect(fetch.mock.calls[1][0]).toBe('/api/simulation/run');
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('fixture-csrf');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ task: 'task', rssXml: '<rss/>', simulationTime: simulation.simulationTime, showTitles: true, orderingMode: 'python-compatible' });
  expect(v).toEqual(simulation); expect(JSON.stringify(v)).not.toContain('PRIVATE');
});
it.each([400, 401, 403, 409, 413, 408, 422])('keeps error bodies private (%s)', async status => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response('PRIVATE', { status })));
  await expect(simulationApi.run('task', '<rss/>', undefined)).rejects.not.toThrow('PRIVATE');
});
it.each([
  ['captured-rss-missing-entry-metadata', 'MissingUrl', 'lack a usable title or download link', 'Missing usable link (item 2)'],
  ['captured-rss-malformed', 'MalformedXml', 'not valid supported RSS/Atom XML', 'Malformed XML or prohibited XML construct'],
  ['captured-rss-unsupported', 'UnsupportedDate', 'feature not supported', 'Unsupported date format'],
  ['captured-rss-malformed-or-missing-entry-metadata', 'MissingTitle', 'malformed or an item lacks', 'Missing usable title'],
])('shows safe actionable diagnostics for %s', async (error, code, message, detail) => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error, diagnostics: [{ code, item: 2, rawValue: 'PRIVATE' }, { code: 'PRIVATE', item: 'PRIVATE' }], secret: 'PRIVATE' }), { status: 400, headers: { 'Content-Type': 'application/json' } })));
  try { await simulationApi.run('task', '<rss/>', undefined); throw new Error('Expected rejection'); }
  catch (e) { expect((e as Error).message).toContain(message); expect((e as Error).message).toContain(detail); expect((e as Error).message).not.toContain('PRIVATE'); }
});
it.each([JSON.stringify({ error: 'https://private.invalid/TOKEN' }), JSON.stringify({ error: 'constructor' }), 'PRIVATE'.repeat(1000), '<html>PRIVATE</html>'])('does not echo unknown, malformed or oversized JSON error bodies', async body => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'fixture-csrf' }))).mockResolvedValueOnce(new Response(body, { status: 400, headers: { 'Content-Type': 'application/json' } })));
  await expect(simulationApi.run('task', '<rss/>', undefined)).rejects.toThrow('Request rejected (400). Refresh the page');
});
it.each([
  { ...simulation, effectsEnabled: true },
  { ...simulation, entries: [{ ...simulation.entries[0], title: 'PRIVATE' }] },
  { ...simulation, entries: simulation.entries.map(e => ({ ...e, trace: ['https://private.invalid/TOKEN'] })) },
  { ...simulation, summary: { accepted: 99, rejected: 0, undecided: 0 } },
])('refuses unverified or unredacted reports', async value => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});

it('validates independent evidence statuses and rejects untrusted diagnostic values', async () => {
  const value = { ...simulation, entries: simulation.entries.map(e => ({ ...e, sqliteHistoryStatus: 'complete', downloadedQuality: 'lower-only', upgradeEligibility: 'allowed', filesystem: 'unavailable' })) };
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  expect((await simulationApi.detail(simulation.simulationId)).entries[0].sqliteHistoryStatus).toBe('complete');
  value.entries[0].filesystem = 'https://private.invalid/TOKEN';
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(value))));
  await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow('Invalid simulation response.');
});
