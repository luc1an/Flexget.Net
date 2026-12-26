import { afterEach, expect, it, vi } from 'vitest';
import { api } from '../src/api';

afterEach(() => vi.unstubAllGlobals());
const metadata = { name: 'task ? # &', plugins: ['rss'], configAvailable: false, executionEnabled: false };

it('gets names without configuration and safely encodes detail names', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response('["task ? # &"]'))
    .mockResolvedValueOnce(new Response(JSON.stringify({ ...metadata, config: { password: 'fixture-secret-password' } })));
  vi.stubGlobal('fetch', fetch);
  await expect(api.tasks()).resolves.toEqual(['task ? # &']);
  await expect(api.taskDetail(metadata.name)).resolves.toEqual(metadata);
  expect(fetch.mock.calls[0][0]).toBe('/api/tasks?include_config=false');
  expect(fetch.mock.calls[1][0]).toBe('/api/tasks/task%20%3F%20%23%20%26');
});

it.each([{}, ['name', 7], { config: 'fixture-secret' }])('rejects invalid task lists', async body => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(body))));
  await expect(api.tasks()).rejects.toThrow('Invalid task metadata');
});

it.each([null, {}, { ...metadata, plugins: ['https://fixture.invalid/secret'] },
  { ...metadata, plugins: [7] }, { ...metadata, executionEnabled: true }, { ...metadata, configAvailable: true }])('rejects unsafe detail metadata', async body => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(body))));
  await expect(api.taskDetail('fixture_task')).rejects.toThrow('Invalid task metadata');
});

it.each([401, 404, 422, 503])('preserves detail HTTP errors: %s', async status => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status })));
  await expect(api.taskDetail('fixture_task')).rejects.toThrow(String(status));
});
