import { afterEach, describe, expect, it, vi } from 'vitest';
import { api, SeriesPageOutOfRangeError } from '../src/api';

afterEach(() => vi.unstubAllGlobals());
const options = { page: 2, perPage: 20, query: '  100%_\\  ', inConfig: 'unconfigured' as const, order: 'desc' as const };
const headers = { 'X-Total-Count': '125', 'X-Pagination-Page': '2', 'X-Pagination-Per-Page': '20' };

describe('series API client', () => {
  it('reads array bodies and authoritative headers and encodes search/filter/page', async () => {
    const fetch = vi.fn().mockResolvedValue(new Response('[]', { headers }));
    vi.stubGlobal('fetch', fetch);
    const result = await api.series(options);
    expect(result).toEqual({ items: [], total: 125, page: 2, perPage: 20 });
    const url = new URL(fetch.mock.calls[0][0], 'https://localhost');
    expect(Object.fromEntries(url.searchParams)).toEqual({ page: '2', per_page: '20', in_config: 'unconfigured', query: '100%_\\', order: 'desc' });
  });

  it('reports out-of-range metadata for UI recovery', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status: 404, headers })));
    await expect(api.series(options)).rejects.toMatchObject({ total: 125, perPage: 20 });
    await expect(api.series(options)).rejects.toBeInstanceOf(SeriesPageOutOfRangeError);
  });

  it.each(['-1', 'NaN', '1.5', '', '9007199254740992'])('rejects invalid totals: %s', async total => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('[]', { headers: { ...headers, 'X-Total-Count': total } })));
    await expect(api.series(options)).rejects.toThrow('Invalid series pagination metadata');
  });

  it('rejects missing headers rather than hiding later pages', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('[]')));
    await expect(api.series(options)).rejects.toThrow('pagination metadata');
  });

  it('rejects non-array responses', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { headers })));
    await expect(api.series(options)).rejects.toThrow('Invalid series response');
  });

  it('preserves status errors and loads details by ID', async () => {
    const fetch = vi.fn().mockResolvedValueOnce(new Response('{}', { status: 503 }))
      .mockResolvedValueOnce(new Response('{"id":7}'));
    vi.stubGlobal('fetch', fetch);
    await expect(api.series(options)).rejects.toThrow('503');
    await expect(api.seriesDetail(7)).resolves.toEqual({ id: 7 });
    expect(fetch.mock.calls[1][0]).toBe('/api/series/7');
  });
});
