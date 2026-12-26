import { afterEach, expect, test, vi } from 'vitest';
import { privateTrackerApi } from '../src/privateTrackerApi';
const setting = { id: 'a'.repeat(32), hostname: 'tracker.invalid', parameterName: 'passkey', enabled: true, hasPasskey: true };
afterEach(() => vi.unstubAllGlobals());

test('list retains metadata only even if response contains a secret field', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify([{ ...setting, passkey: 'PRIVATE' }]))));
  const rows = await privateTrackerApi.list();
  expect(rows).toEqual([setting]); expect(JSON.stringify(rows)).not.toContain('PRIVATE');
});

test('replacement uses CSRF and never retains the returned key', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ ...setting, passkey: 'PRIVATE' })));
  vi.stubGlobal('fetch', fetch);
  const value = await privateTrackerApi.save({ id: setting.id, hostname: setting.hostname, parameterName: 'passkey', enabled: true, passkey: 'PRIVATE' });
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf');
  expect(JSON.parse(fetch.mock.calls[1][1].body).passkey).toBe('PRIVATE'); expect(value).toEqual(setting);
});

test('unknown errors cannot display an authenticated tracker URL', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ error: 'https://tracker.invalid/?passkey=PRIVATE' }), { status: 422 })));
  await expect(privateTrackerApi.save({ id: null, hostname: setting.hostname, parameterName: 'passkey', enabled: true, passkey: 'PRIVATE' })).rejects.toThrow('The request could not be completed.');
});

test('deletion uses CSRF and a closed id-only route', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf' }))).mockResolvedValueOnce(new Response(JSON.stringify({ deleted: true })));
  vi.stubGlobal('fetch', fetch); await privateTrackerApi.remove(setting.id);
  expect(fetch.mock.calls[1][0]).toBe('/api/execution/trackers/' + setting.id + '/delete');
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf');
});
