import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { SubmissionHistory } from '../src/SubmissionHistory';
import { executionApi } from '../src/executionApi';
import { metadataApi, type MetadataAssociation, type TmdbMedia } from '../src/metadataApi';
import { result } from './manual-fixtures';
const reading = <T,>(items: T[]) => ({ received: items.length, items, rejected: [] });

vi.mock('../src/executionApi', () => ({ executionApi: { history: vi.fn() } }));
vi.mock('../src/metadataApi', () => ({
  metadataApi: {
    prepareSubmission: vi.fn(),
    get: vi.fn(),
    search: vi.fn(),
    select: vi.fn(),
    clear: vi.fn(),
    refresh: vi.fn(),
  },
}));
const media: TmdbMedia = {
  id: 42,
  kind: 'tv',
  title: 'Synthetic Show',
  originalTitle: null,
  year: 2021,
  posterUrl: 'https://image.tmdb.org/t/p/w185/SavedPoster.jpg',
  overview: 'A verified candidate.',
  date: '2021-01-01',
  language: 'en',
};
const target: MetadataAssociation = {
  key: 'a'.repeat(64),
  kind: 'tv',
  name: 'Wardens',
  year: null,
  tmdbId: null,
  selection: 'none',
  information: null,
  version: 0,
  updatedAt: null,
  checkedAt: null,
  status: 'no_match',
};
const matched: MetadataAssociation = {
  ...target,
  tmdbId: 42,
  selection: 'manual',
  information: media,
  version: 1,
};
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(executionApi.history).mockResolvedValue(reading([result]));
  vi.mocked(metadataApi.prepareSubmission).mockResolvedValue(target);
  vi.mocked(metadataApi.get).mockResolvedValue(target);
  vi.mocked(metadataApi.search).mockResolvedValue({
    status: 'ok',
    page: 1,
    totalPages: 1,
    hasMore: false,
    items: [media],
  });
  vi.mocked(metadataApi.select).mockResolvedValue(matched);
  vi.mocked(metadataApi.clear).mockResolvedValue({ ...target, selection: 'cleared', version: 2 });
});
afterEach(cleanup);
const show = () =>
  render(
    <MemoryRouter>
      <SubmissionHistory />
    </MemoryRouter>,
  );

it('opens artwork matching only on request and updates the card after explicit TMDb selection', async () => {
  show();
  await screen.findByRole('article', { name: 'Wardens' });
  expect(metadataApi.prepareSubmission).not.toHaveBeenCalled();
  expect(metadataApi.search).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Change artwork for Wardens' }));
  await userEvent.click(screen.getByRole('combobox', { name: 'Artwork media type' }));
  await userEvent.click(screen.getByRole('option', { name: 'TV series' }));
  await userEvent.click(screen.getByRole('button', { name: 'Manage TMDb artwork' }));
  expect(metadataApi.prepareSubmission).toHaveBeenCalledWith(result.id, 'E1', 'tv');
  const dialog = await screen.findByRole('dialog', { name: 'TMDb metadata: Wardens' });
  await userEvent.click(await within(dialog).findByRole('button', { name: 'Search TMDb' }));
  await userEvent.click(
    await within(dialog).findByRole('button', { name: 'Select Synthetic Show 2021 TMDb 42' }),
  );
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    {
      ...result,
      entries: [
        {
          ...result.entries[0],
          metadataKind: 'tv',
          metadata: {
            key: matched.key,
            tmdbId: 42,
            selection: 'manual',
            title: media.title,
            year: 2021,
            posterUrl: media.posterUrl,
          },
        },
      ],
    },
  ]));
  await userEvent.click(screen.getByRole('button', { name: 'Close metadata' }));
  await userEvent.click(screen.getByRole('button', { name: 'Close artwork' }));
  const card = screen.getByRole('article', { name: 'Wardens' });
  expect(within(card).getByRole('img', { name: 'Wardens poster' }).getAttribute('src')).toBe(
    media.posterUrl,
  );
  await userEvent.click(screen.getByRole('button', { name: 'Change artwork for Wardens' }));
  await userEvent.click(screen.getByRole('button', { name: 'Manage TMDb artwork' }));
  expect(metadataApi.prepareSubmission).toHaveBeenCalledTimes(2);
});

it('clears a saved association with confirmation and restores the history placeholder', async () => {
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    {
      ...result,
      entries: [
        {
          ...result.entries[0],
          metadataKind: 'tv',
          metadata: {
            key: target.key,
            tmdbId: 42,
            selection: 'manual',
            title: media.title,
            year: 2021,
            posterUrl: media.posterUrl,
          },
        },
      ],
    },
  ]));
  vi.mocked(metadataApi.get).mockResolvedValue(matched);
  vi.mocked(metadataApi.prepareSubmission).mockResolvedValue(matched);
  show();
  await userEvent.click(await screen.findByRole('button', { name: 'Change artwork for Wardens' }));
  await userEvent.click(screen.getByRole('button', { name: 'Manage TMDb artwork' }));
  await userEvent.click(await screen.findByRole('button', { name: 'Clear match' }));
  expect(metadataApi.clear).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Confirm clear match' }));
  expect(metadataApi.clear).toHaveBeenCalledWith(target.key, 1);
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    {
      ...result,
      entries: [
        {
          ...result.entries[0],
          metadataKind: 'tv',
          metadata: {
            key: matched.key,
            tmdbId: null,
            selection: 'cleared',
            title: null,
            year: null,
            posterUrl: null,
          },
        },
      ],
    },
  ]));
  await userEvent.click(screen.getByRole('button', { name: 'Close metadata' }));
  await userEvent.click(screen.getByRole('button', { name: 'Close artwork' }));
  const card = screen.getByRole('article', { name: 'Wardens' });
  expect(within(card).getByRole('img', { name: 'Artwork unavailable for Wardens' })).toBeTruthy();
});

it('targets the selected entry in a multi-entry execution and handles preparation errors safely', async () => {
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    {
      ...result,
      entries: [...result.entries, { ...result.entries[0], id: 'E2', title: 'Second release' }],
    },
  ]));
  vi.mocked(metadataApi.prepareSubmission).mockRejectedValue(new Error('PRIVATE_TOKEN'));
  show();
  await userEvent.click(await screen.findByRole('button', { name: 'Change artwork for Wardens' }));
  await userEvent.click(screen.getByRole('combobox', { name: 'Submission entry' }));
  await userEvent.click(screen.getByRole('option', { name: 'E2: Second release' }));
  await userEvent.click(screen.getByRole('button', { name: 'Manage TMDb artwork' }));
  expect(metadataApi.prepareSubmission).toHaveBeenCalledWith(result.id, 'E2', 'movie');
  expect(await screen.findByText(/Artwork could not be opened/)).toBeTruthy();
  expect(document.body.textContent).not.toContain('PRIVATE_TOKEN');
});

it('refreshes the history after editing so other episodes inherit the saved series poster', async () => {
  const second = {
    ...result,
    id: 'exec-' + 'b'.repeat(32),
    entries: [{ ...result.entries[0], title: 'Wardens episode 2' }],
  };
  vi.mocked(executionApi.history).mockResolvedValue(reading([result, second]));
  show();
  await userEvent.click(await screen.findByRole('button', { name: 'Change artwork for Wardens' }));
  expect(screen.getByText(/TV series matches are shared by matching episodes/)).toBeTruthy();
  await userEvent.click(screen.getByRole('combobox', { name: 'Artwork media type' }));
  await userEvent.click(screen.getByRole('option', { name: 'TV series' }));
  await userEvent.click(screen.getByRole('button', { name: 'Manage TMDb artwork' }));
  await userEvent.click(await screen.findByRole('button', { name: 'Search TMDb' }));
  await userEvent.click(
    await screen.findByRole('button', { name: 'Select Synthetic Show 2021 TMDb 42' }),
  );
  vi.mocked(executionApi.history).mockResolvedValue(reading(
    [result, second].map((receipt) => ({
      ...receipt,
      entries: receipt.entries.map((entry) => ({
        ...entry,
        metadataKind: 'tv',
        metadata: {
          key: matched.key,
          tmdbId: 42,
          selection: 'manual',
          title: media.title,
          year: 2021,
          posterUrl: media.posterUrl,
        },
      })),
    })),
  ));
  await userEvent.click(screen.getByRole('button', { name: 'Close metadata' }));
  await userEvent.click(screen.getByRole('button', { name: 'Close artwork' }));
  const sibling = await screen.findByRole('article', { name: 'Wardens episode 2' });
  expect(
    await within(sibling).findByRole('img', { name: 'Wardens episode 2 poster' }),
  ).toBeTruthy();
  expect(executionApi.history).toHaveBeenCalledTimes(2);
});
