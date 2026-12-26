import { afterEach, expect, it, vi } from 'vitest';
import { executionApi } from '../src/executionApi';
import { metadataApi } from '../src/metadataApi';
import { result } from './manual-fixtures';

afterEach(() => vi.unstubAllGlobals());

it('registers artwork using CSRF and only the existing receipt entry and media type', async () => {
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(new Response(JSON.stringify({ token: 'csrf-token' })))
    .mockResolvedValueOnce(new Response(JSON.stringify({ key: 'a'.repeat(64) })));
  vi.stubGlobal('fetch', fetch);
  await metadataApi.prepareSubmission(result.id, 'E1', 'tv');
  expect(fetch.mock.calls[1][0]).toBe(`/api/execution/history/${result.id}/entries/E1/artwork`);
  expect(fetch.mock.calls[1][1].headers['X-CSRF-TOKEN']).toBe('csrf-token');
  expect(JSON.parse(fetch.mock.calls[1][1].body)).toEqual({ kind: 'tv' });
});

it('retains validated persisted artwork while dropping unknown metadata fields', async () => {
  const metadata = {
    key: 'a'.repeat(64),
    tmdbId: 42,
    selection: 'manual',
    title: 'Verified Show',
    year: 2021,
    posterUrl: 'https://image.tmdb.org/t/p/w185/Verified.jpg',
  };
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValue(
        new Response(
          JSON.stringify([
            {
              ...result,
              entries: [
                {
                  ...result.entries[0],
                  metadataKind: 'tv',
                  metadata: { ...metadata, secret: 'PRIVATE' },
                },
              ],
            },
          ]),
        ),
      ),
  );
  const receipt = (await executionApi.history()).items[0];
  expect(receipt.entries[0].metadata).toEqual(metadata);
  expect(receipt.entries[0].metadataKind).toBe('tv');
});

it.each([
  { posterUrl: 'https://untrusted.invalid/image.jpg' },
  { key: 'invalid' },
  { tmdbId: -1 },
  { selection: 'cleared', tmdbId: 42 },
])(
  'rejects invalid artwork references instead of displaying unverified data: %j',
  async (invalid) => {
    vi.stubGlobal(
      'fetch',
      vi
        .fn()
        .mockResolvedValue(
          new Response(
            JSON.stringify([
              {
                ...result,
                entries: [
                  {
                    ...result.entries[0],
                    metadataKind: 'movie',
                    metadata: {
                      key: 'a'.repeat(64),
                      tmdbId: 42,
                      selection: 'manual',
                      title: 'Verified',
                      year: 2021,
                      posterUrl: null,
                      ...invalid,
                    },
                  },
                ],
              },
            ]),
          ),
        ),
    );
    // The receipt is rejected as a whole and reported; nothing of it is displayed.
    const reading = await executionApi.history();
    expect(reading.items).toHaveLength(0);
    expect(reading.rejected).toEqual([
      { execution: result.id, entry: 'E1', field: 'entries[].metadata', category: 'unsupported-value' },
    ]);
  },
);
