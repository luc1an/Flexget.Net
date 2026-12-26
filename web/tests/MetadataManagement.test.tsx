import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { MetadataMatchDialog } from '../src/MetadataMatchDialog';
import { RefreshMissingMetadata } from '../src/RefreshMissingMetadata';
import {
  metadataApi,
  type BulkMetadataResult,
  type MetadataAssociation,
  type TmdbMedia,
} from '../src/metadataApi';

vi.mock('../src/metadataApi', () => ({
  metadataApi: {
    get: vi.fn(),
    search: vi.fn(),
    select: vi.fn(),
    refresh: vi.fn(),
    clear: vi.fn(),
    refreshMissing: vi.fn(),
  },
}));
const key = 'a'.repeat(64);
const info: TmdbMedia = {
  id: 42,
  kind: 'tv',
  title: 'Synthetic Series',
  originalTitle: 'Original Synthetic Series',
  year: 2021,
  posterUrl: 'https://image.tmdb.org/t/p/w185/SyntheticPoster.jpg',
  overview: 'Synthetic overview for choosing the correct TV show.',
  date: '2021-01-01',
  language: 'en',
};
const target: MetadataAssociation = {
  key,
  kind: 'tv',
  name: 'Imported Series',
  year: null,
  tmdbId: null,
  selection: 'none',
  information: null,
  version: 0,
  updatedAt: null,
  checkedAt: null,
  status: 'ambiguous_match',
};
const manual: MetadataAssociation = {
  ...target,
  tmdbId: 42,
  selection: 'manual',
  information: info,
  version: 1,
  status: 'cached_identity',
};
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(metadataApi.get).mockResolvedValue(target);
});
afterEach(cleanup);

it('searches candidates with real posters, identifying information and bounded pagination then saves the selected ID', async () => {
  vi.mocked(metadataApi.search).mockResolvedValue({
    status: 'ok',
    page: 1,
    totalPages: 8,
    hasMore: true,
    items: [info],
  });
  vi.mocked(metadataApi.select).mockResolvedValue(manual);
  const changed = vi.fn();
  render(<MetadataMatchDialog targetKey={key} onClose={vi.fn()} onChanged={changed} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Search TMDb' }));
  const image = await screen.findByRole('img', { name: 'Synthetic Series poster' });
  expect(image.getAttribute('src')).toBe(info.posterUrl);
  expect(screen.getByText('Synthetic overview for choosing the correct TV show.')).toBeTruthy();
  expect(screen.getByText('Original title: Original Synthetic Series')).toBeTruthy();
  expect(screen.getByText('TMDb TV ID: 42')).toBeTruthy();
  expect(screen.getByText(/Showing at most three pages/)).toBeTruthy();
  await userEvent.click(
    screen.getByRole('button', { name: 'Select Synthetic Series 2021 TMDb 42' }),
  );
  expect(metadataApi.select).toHaveBeenCalledExactlyOnceWith(key, 42, 0);
  expect(changed).toHaveBeenCalledWith(manual);
  expect(screen.getByText(/Manually selected match/)).toBeTruthy();
});

it('displays saved information without automatically searching and refreshes by the saved association', async () => {
  vi.mocked(metadataApi.get).mockResolvedValue(manual);
  vi.mocked(metadataApi.refresh).mockResolvedValue({ ...manual, version: 2 });
  render(<MetadataMatchDialog targetKey={key} onClose={vi.fn()} />);
  await screen.findByText(/Manually selected match/);
  expect(metadataApi.search).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Refresh information' }));
  expect(metadataApi.refresh).toHaveBeenCalledExactlyOnceWith(key, 1);
});

it('keeps an existing match when changing is cancelled and requires confirmation to clear it', async () => {
  vi.mocked(metadataApi.get).mockResolvedValue(manual);
  vi.mocked(metadataApi.search).mockResolvedValue({
    status: 'ok',
    page: 1,
    totalPages: 1,
    hasMore: false,
    items: [],
  });
  vi.mocked(metadataApi.clear).mockResolvedValue({
    ...target,
    version: 2,
    selection: 'cleared',
    status: 'no_match',
  });
  const close = vi.fn();
  render(<MetadataMatchDialog targetKey={key} onClose={close} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Clear match' }));
  expect(metadataApi.clear).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Keep match' }));
  expect(metadataApi.clear).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Clear match' }));
  await userEvent.click(screen.getByRole('button', { name: 'Confirm clear match' }));
  expect(metadataApi.clear).toHaveBeenCalledExactlyOnceWith(key, 1);
  await screen.findByRole('button', { name: 'Search TMDb' });
  expect(screen.queryByRole('button', { name: 'Clear match' })).toBeNull();
});

it('retains known information on a provider error and handles stale versions without changing the displayed match', async () => {
  vi.mocked(metadataApi.get).mockResolvedValue(manual);
  vi.mocked(metadataApi.refresh).mockResolvedValue({ ...manual, status: 'provider_error' });
  render(<MetadataMatchDialog targetKey={key} onClose={vi.fn()} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Refresh information' }));
  expect(await screen.findByText(/Last known information has been retained/)).toBeTruthy();
  expect(screen.getByRole('img', { name: 'Synthetic Series poster' })).toBeTruthy();
  vi.mocked(metadataApi.refresh).mockRejectedValue(
    new Error('This metadata changed in another session.'),
  );
  await userEvent.click(screen.getByRole('button', { name: 'Refresh information' }));
  expect(await screen.findByText('This metadata changed in another session.')).toBeTruthy();
  expect(screen.getByText('Synthetic overview for choosing the correct TV show.')).toBeTruthy();
});

it('shows bulk progress, prevents duplicate starts and summarizes bounded batches', async () => {
  let resolve!: (value: BulkMetadataResult) => void;
  vi.mocked(metadataApi.refreshMissing)
    .mockReturnValueOnce(
      new Promise((done) => {
        resolve = done;
      }),
    )
    .mockResolvedValueOnce({ total: 1, updated: 1, failed: 0, skipped: 0, results: [] });
  const finished = vi.fn();
  const keys = Array.from({ length: 6 }, (_, i) => String(i).repeat(64));
  render(<RefreshMissingMetadata keys={keys} onFinished={finished} />);
  const start = screen.getByRole('button', { name: 'Refresh missing information' });
  fireEvent.click(start);
  fireEvent.click(start);
  expect(metadataApi.refreshMissing).toHaveBeenCalledTimes(1);
  expect(screen.getByRole('progressbar', { name: 'Metadata refresh progress' })).toBeTruthy();
  await act(async () => {
    resolve({
      total: 5,
      updated: 3,
      failed: 1,
      skipped: 1,
      results: [{ key, status: 'updated', metadata: manual }],
    });
  });
  expect(await screen.findByText('4 updated · 1 skipped · 1 unavailable')).toBeTruthy();
  expect(metadataApi.refreshMissing).toHaveBeenCalledTimes(2);
  expect(vi.mocked(metadataApi.refreshMissing).mock.calls[0][0]).toHaveLength(5);
  expect(vi.mocked(metadataApi.refreshMissing).mock.calls[1][0]).toHaveLength(1);
  await waitFor(() => expect(finished).toHaveBeenCalledWith([manual]));
});
