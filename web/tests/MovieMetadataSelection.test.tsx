import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, it, vi } from 'vitest';
import { SimulationReport } from '../src/SimulationReport';
import { metadataApi, type MetadataAssociation, type TmdbMedia } from '../src/metadataApi';
import type { SimulationResult } from '../src/simulationApi';

vi.mock('../src/metadataApi', () => ({
  metadataApi: { get: vi.fn(), search: vi.fn(), select: vi.fn(), refreshMissing: vi.fn() },
}));
afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});

it('lets a rejected movie choose persistent presentation metadata without changing its decision', async () => {
  const key = 'a'.repeat(64);
  const target: MetadataAssociation = {
    key,
    kind: 'movie',
    name: 'Synthetic Movie',
    year: 2026,
    tmdbId: null,
    selection: 'none',
    information: null,
    version: 0,
    updatedAt: null,
    checkedAt: null,
    status: 'ambiguous_match',
  };
  const information: TmdbMedia = {
    id: 43,
    kind: 'movie',
    title: 'Alternate Movie',
    originalTitle: 'Alternate Movie',
    year: 2026,
    posterUrl: 'https://image.tmdb.org/t/p/w185/AlternatePoster.jpg',
    overview: 'Synthetic selection.',
    date: '2026-01-01',
    language: 'en',
  };
  vi.mocked(metadataApi.get).mockResolvedValue(target);
  vi.mocked(metadataApi.search).mockResolvedValue({
    status: 'ok',
    page: 1,
    totalPages: 1,
    hasMore: false,
    items: [information],
  });
  vi.mocked(metadataApi.select).mockResolvedValue({
    ...target,
    tmdbId: 43,
    information,
    selection: 'manual',
    version: 1,
    status: 'cached_identity',
  });
  const entry = {
    id: 'E1',
    sourceIndex: 1,
    title: 'Synthetic.Movie.2026.1080p',
    series: null,
    episode: null,
    quality: '1080p',
    downloadedReleases: null,
    decision: 'rejected' as const,
    reason: 'state-MovieIdMissing',
    trace: ['unchanged'],
    unsupportedRules: [],
    sourceVerified: true,
    provisional: false,
    movie: {
      title: 'Synthetic Movie',
      year: 2026,
      metadata: 'lookup-ambiguous',
      history: 'missing-id',
    },
    metadata: { key, tmdbId: null, selection: 'none', title: null, year: null, posterUrl: null },
  };
  const report: SimulationResult = {
    simulationId: 'sim-' + 'a'.repeat(32),
    task: 'movies',
    simulationTime: '2026-11-14T12:00:00Z',
    status: 'completed',
    summary: { accepted: 0, rejected: 1, undecided: 0 },
    sourceGeneration: 'src-aaaaaaaaaaaaaaaa',
    mode: 'simulation',
    effectsEnabled: false,
    nonDurable: true,
    privacy: 'explicit-opt-in-titles-visible',
    entries: [entry],
    unsupportedRules: [],
    orderingMode: 'python-compatible',
  };
  render(<SimulationReport value={report} />);
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  await userEvent.click(screen.getByRole('button', { name: 'Search TMDb' }));
  await userEvent.click(await screen.findByRole('button', { name: 'Search TMDb' }));
  await userEvent.click(
    await screen.findByRole('button', { name: 'Select Alternate Movie 2026 TMDb 43' }),
  );
  await userEvent.click(screen.getByRole('button', { name: 'Close metadata' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(
    screen.getByRole('img', { name: 'Synthetic Movie (2026) poster' }).getAttribute('src'),
  ).toBe(information.posterUrl);
  expect(screen.getByText('Rejected')).toBeTruthy();
  expect(entry.decision).toBe('rejected');
  expect(entry.trace).toEqual(['unchanged']);
  expect(metadataApi.select).toHaveBeenCalledExactlyOnceWith(key, 43, 0);
});
