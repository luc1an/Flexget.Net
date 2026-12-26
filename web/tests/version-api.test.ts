import { afterEach, expect, it, vi } from 'vitest';
import { api } from '../src/api';
import { frontendBuild } from '../src/version';

afterEach(() => vi.unstubAllGlobals());
it('reads allowlisted authenticated version metadata', async () => {
  const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...frontendBuild, unexpected: 'private' })));
  vi.stubGlobal('fetch', fetch);
  expect(await api.version()).toEqual(frontendBuild);
  expect(fetch.mock.calls[0][0]).toBe('/api/version');
});
it.each([{ commit: 'bad' }, { shortCommit: 'bad' }, { branch: 123 }, { buildDate: 'not-a-date' }, { applicationVersion: 'garbage' }, { upstreamReferenceVersion: null }])('rejects invalid metadata %j', async invalid => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...frontendBuild, ...invalid }))));
  await expect(api.version()).rejects.toThrow('Invalid build metadata.');
});
