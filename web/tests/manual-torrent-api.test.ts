import { afterEach, expect, it, vi } from 'vitest';
import { manualTorrentApi, type ManualPlan } from '../src/manualTorrentApi';
import { submissionRecord } from '../src/executionApi';

const plan: ManualPlan = { id: 'exec-' + 'a'.repeat(32), expiresAt: '2026-10-28T12:10:00Z', classification: { kind: 'Movie', title: 'The Matrix', series: null, season: null, episode: null, year: 1999, quality: '2160p bluray', confidence: 'medium', explanation: 'movie-title-and-year-pattern', source: 'torrent-metadata' }, selectedKind: 'Movie', destinationCategory: 'Movies', destination: '/video/Movies', destinations: [{ category: 'Series', path: '/video/Series' }, { category: 'Movies', path: '/video/Movies' }, { category: 'Other', path: '/video/Other' }], requiresCategoryChoice: false, enabled: true, payloadKind: 'metainfo' };
afterEach(() => vi.unstubAllGlobals());
it('inspects simulation entries by server references without a client-supplied URL', async () => {
  const fetch = fetchReply(plan); const simulationId = 'sim-' + 'a'.repeat(32);
  await manualTorrentApi.inspectSimulation(simulationId, 'E4');
  expect(fetch.mock.calls[1][0]).toBe('/api/execution/manual/inspect-simulation');
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ simulationId, entryId: 'E4' });
});
it('sends torrent bytes with CSRF and no local filename or path', async () => {
  const fetch = fetchReply(plan);
  const file = new File(['fixture metainfo'], 'PRIVATE.torrent');
  await manualTorrentApi.inspectFile(file);
  expect(fetch.mock.calls[1][0]).toBe('/api/execution/manual/inspect-file');
  expect(fetch.mock.calls[1][1].headers).toEqual({ 'Content-Type': 'application/x-bittorrent', 'X-CSRF-TOKEN': 'csrf' });
  expect(fetch.mock.calls[1][1].body).toBe(file);
  expect(JSON.stringify(fetch.mock.calls[1][1].headers)).not.toContain('PRIVATE');
});
it('bounds file upload size before requesting CSRF or sending bytes', async () => {
  const fetch = vi.fn(); vi.stubGlobal('fetch', fetch);
  await expect(manualTorrentApi.inspectFile(new File([], 'empty.torrent'))).rejects.toThrow('The torrent file is empty.');
  await expect(manualTorrentApi.inspectFile(new File([new Uint8Array(1048577)], 'large.torrent'))).rejects.toThrow('at most 1 MiB');
  expect(fetch).not.toHaveBeenCalled();
});
it('accepts series and season subfolders and rejects paths outside the series root', async () => {
  const seriesPlan: ManualPlan = { ...plan, classification: { ...plan.classification, kind: 'SeriesEpisode', title: 'Northern Harbor', series: 'Northern Harbor', season: 1, episode: 1, year: null, explanation: 'native-series-parser-match', confidence: 'high' }, selectedKind: 'SeriesEpisode', destinationCategory: 'Series', destination: '/video/Series/Northern Harbor/S1' };
  fetchReply(seriesPlan);
  expect((await manualTorrentApi.inspect('https://fixture.invalid/file')).destination).toBe(seriesPlan.destination);
  fetchReply({ ...seriesPlan, destination: '/video/Series/../S1' });
  await expect(manualTorrentApi.inspect('https://fixture.invalid/file')).rejects.toThrow('Invalid manual torrent response.');
});
function fetchReply(reply: unknown, status = 200) {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify(reply), { status })); vi.stubGlobal('fetch', fetch); return fetch;
}
it('uses CSRF for inspection and never retains the input URL from a server reply', async () => {
  const fetch = fetchReply({ ...plan, rawUrl: 'PRIVATE', classification: { ...plan.classification, passkey: 'PRIVATE' } });
  const result = await manualTorrentApi.inspect('https://fixture.invalid/PRIVATE');
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf'); expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ url: 'https://fixture.invalid/PRIVATE' }); expect(JSON.stringify(result)).not.toContain('PRIVATE');
});
it('category corrections send no URL or filesystem path', async () => {
  const fetch = fetchReply(plan); await manualTorrentApi.select(plan.id, 'Movie');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ planId: plan.id, kind: 'Movie' });
});
it('confirmation sends only the opaque plan and explicit approval', async () => {
  const fetch = fetchReply({}); await expect(manualTorrentApi.confirm(plan.id)).rejects.toThrow('Invalid execution response.');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ planId: plan.id, confirm: true });
});
it('rejects a destination inconsistent with the server-selected category', async () => {
  fetchReply({ ...plan, destination: '/arbitrary' }); await expect(manualTorrentApi.inspect('https://fixture.invalid/file')).rejects.toThrow('Invalid manual torrent response.');
});
it('uses fixed errors for unknown credential-bearing responses', async () => {
  fetchReply({ error: 'https://user:PRIVATE@host/' }, 422); await expect(manualTorrentApi.inspect('https://fixture.invalid/file')).rejects.toThrow('The request could not be completed.');
});
it('retains only the durable manual classification fields from history', () => {
  const result = submissionRecord({ id: plan.id, task: 'Manual add', sourceGeneration: 'src-' + 'a'.repeat(16), mode: 'execute', status: 'completed', startedAt: '2026-10-28T12:00:00Z', finishedAt: null, learning: 'not-implemented-legacy-read-only', origin: 'manual', orderingMode: 'python-compatible', entries: [{ id: 'E1', title: 'The Matrix', decision: 'accepted', status: 'submitted', reason: 'transmission-confirmed', infoHash: 'a'.repeat(40), torrentId: 7, attempts: 1, provenance: [], manual: { ...plan.classification, detectedKind: 'Movie', selectedKind: 'Movie', destinationCategory: 'Movies', userSelected: false, inputUrl: 'PRIVATE' } }] } as unknown as Parameters<typeof submissionRecord>[0]);
  expect(result.entries[0].manual?.year).toBe(1999); expect(result.origin).toBe('manual'); expect(JSON.stringify(result)).not.toContain('PRIVATE');
});
