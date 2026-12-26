import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import Series from '../src/Series';
import { api, SeriesPageOutOfRangeError, type SeriesPage } from '../src/api';

vi.mock('../src/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../src/api')>();
  return {
    ...actual,
    api: {
      ...actual.api,
      series: vi.fn(),
      seriesDetail: vi.fn(),
      invalidateSeriesArtwork: vi.fn(),
    },
  };
});

const show = { id: 1, name: 'Fixture Show', alternate_names: [], in_tasks: [] };
const result: SeriesPage = { items: [show], total: 125, page: 1, perPage: 20 };
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(api.series).mockResolvedValue(result);
});
afterEach(cleanup);

it('converts zero-based UI pages to one-based requests and resets on search', async () => {
  render(<Series />);
  await screen.findByText('Fixture Show');
  expect(vi.mocked(api.series).mock.calls[0][0].page).toBe(1);
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  await waitFor(() => expect(vi.mocked(api.series).mock.lastCall?.[0].page).toBe(2));
  fireEvent.change(screen.getByLabelText('Search series'), { target: { value: 'rock & roll' } });
  await waitFor(() =>
    expect(vi.mocked(api.series).mock.lastCall?.[0]).toMatchObject({
      page: 1,
      query: 'rock & roll',
    }),
  );
});

it('resets the page for filter, ordering and page-size changes', async () => {
  render(<Series />);
  await screen.findByText('Fixture Show');
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  await userEvent.click(screen.getByRole('combobox', { name: 'Configuration' }));
  await userEvent.click(screen.getByRole('option', { name: 'Configured' }));
  await waitFor(() =>
    expect(vi.mocked(api.series).mock.lastCall?.[0]).toMatchObject({
      page: 1,
      inConfig: 'configured',
    }),
  );
  await userEvent.click(screen.getByRole('combobox', { name: 'Name order' }));
  await userEvent.click(screen.getByRole('option', { name: 'Z to A' }));
  await waitFor(() => expect(vi.mocked(api.series).mock.lastCall?.[0].order).toBe('desc'));
  await userEvent.click(screen.getByRole('combobox', { name: /rows per page/i }));
  await userEvent.click(screen.getByRole('option', { name: '100' }));
  await waitFor(() =>
    expect(vi.mocked(api.series).mock.lastCall?.[0]).toMatchObject({ page: 1, perPage: 100 }),
  );
});

it('opens read-only details and preserves the current search when closed', async () => {
  vi.mocked(api.seriesDetail).mockResolvedValue({
    ...show,
    alternate_names: ['Fixture Alias'],
    in_tasks: ['fixture_task'],
  });
  render(<Series />);
  fireEvent.change(screen.getByLabelText('Search series'), { target: { value: 'Fixture' } });
  await userEvent.click(await screen.findByRole('button', { name: /Fixture Show/ }));
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('Fixture Alias')).toBeTruthy();
  expect(within(dialog).getByText('fixture_task')).toBeTruthy();
  expect(within(dialog).queryByRole('button', { name: /run|delete|save/i })).toBeNull();
  await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
  expect((screen.getByLabelText('Search series') as HTMLInputElement).value).toBe('Fixture');
});

it('shows empty associations and detail failures', async () => {
  vi.mocked(api.seriesDetail)
    .mockResolvedValueOnce(show)
    .mockRejectedValueOnce(new Error('API request failed: 404'));
  render(<Series />);
  await userEvent.click(await screen.findByRole('button', { name: /Fixture Show/ }));
  let dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('No alternate names.')).toBeTruthy();
  await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  await userEvent.click(screen.getByRole('button', { name: /Fixture Show/ }));
  dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByRole('alert')).toBeTruthy();
});

it('recovers to a valid page when data shrinks', async () => {
  vi.mocked(api.series)
    .mockResolvedValueOnce(result)
    .mockRejectedValueOnce(new SeriesPageOutOfRangeError(1, 20))
    .mockResolvedValue({ ...result, total: 1 });
  render(<Series />);
  await screen.findByText('Fixture Show');
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  await waitFor(() => expect(vi.mocked(api.series).mock.calls).toHaveLength(3));
  expect(vi.mocked(api.series).mock.lastCall?.[0].page).toBe(1);
  expect(screen.queryByRole('alert')).toBeNull();
});

it('ignores stale responses after search changes and shows an empty result', async () => {
  let resolve!: (value: SeriesPage) => void;
  vi.mocked(api.series)
    .mockImplementationOnce(
      () =>
        new Promise((done) => {
          resolve = done;
        }),
    )
    .mockResolvedValue({ items: [], total: 0, page: 1, perPage: 20 });
  render(<Series />);
  fireEvent.change(screen.getByLabelText('Search series'), { target: { value: 'no-match' } });
  expect(await screen.findByText('No matching series.')).toBeTruthy();
  await act(async () => {
    resolve(result);
  });
  expect(screen.queryByText('Fixture Show')).toBeNull();
  expect(vi.mocked(api.series).mock.calls[0][1]?.aborted).toBe(true);
});

it('returns to the first page when the dataset becomes empty', async () => {
  vi.mocked(api.series)
    .mockResolvedValueOnce(result)
    .mockResolvedValue({ items: [], total: 0, page: 2, perPage: 20 });
  render(<Series />);
  await screen.findByText('Fixture Show');
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  await waitFor(() => expect(vi.mocked(api.series).mock.calls).toHaveLength(3));
  expect(vi.mocked(api.series).mock.lastCall?.[0].page).toBe(1);
  expect(await screen.findByText('No matching series.')).toBeTruthy();
});

it('shows API failures', async () => {
  vi.mocked(api.series).mockRejectedValue(new Error('Series request failed: 503'));
  render(<Series />);
  expect((await screen.findByRole('alert')).textContent).toContain('503');
});

it('renders the associated real poster in a portrait card and preserves detail selection', async () => {
  const poster = 'https://image.tmdb.org/t/p/w185/SyntheticSeriesPoster.jpg';
  vi.mocked(api.series).mockResolvedValue({ ...result, items: [{ ...show, artwork_url: poster }] });
  vi.mocked(api.seriesDetail).mockResolvedValue(show);
  render(<Series />);
  const image = await screen.findByRole('img', { name: 'Fixture Show poster' });
  expect(image.getAttribute('src')).toBe(poster);
  expect(image.getAttribute('width')).toBe('140');
  expect(image.getAttribute('height')).toBe('210');
  await userEvent.click(image);
  expect(api.seriesDetail).toHaveBeenCalledWith(show.id, expect.any(AbortSignal));
});

it('uses a neutral placeholder for missing, untrusted or failed poster artwork', async () => {
  vi.mocked(api.series).mockResolvedValue({
    ...result,
    items: [
      { ...show, artwork_url: 'https://private.invalid/secret' },
      {
        ...show,
        id: 2,
        name: 'Other Synthetic Series',
        artwork_url: 'https://image.tmdb.org/t/p/w185/SyntheticOtherPoster.jpg',
      },
    ],
  });
  render(<Series />);
  expect(
    await screen.findByRole('img', { name: 'Artwork unavailable for Fixture Show' }),
  ).toBeTruthy();
  const image = screen.getByRole('img', { name: 'Other Synthetic Series poster' });
  expect(image.getAttribute('src')).toBe(
    'https://image.tmdb.org/t/p/w185/SyntheticOtherPoster.jpg',
  );
  fireEvent.error(image);
  expect(
    screen.getByRole('img', { name: 'Artwork unavailable for Other Synthetic Series' }),
  ).toBeTruthy();
  expect(document.querySelector('img[src*="private.invalid"]')).toBeNull();
});

it('shows structured artwork diagnostics and refreshes only artwork without resetting filters', async () => {
  vi.mocked(api.seriesDetail).mockResolvedValue({ ...show, artwork_status: 'ambiguous_match' });
  vi.mocked(api.invalidateSeriesArtwork).mockResolvedValue();
  render(<Series />);
  fireEvent.change(screen.getByLabelText('Search series'), { target: { value: 'Fixture' } });
  await userEvent.click(await screen.findByRole('button', { name: 'View Fixture Show' }));
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText(/Multiple matching identities/)).toBeTruthy();
  await userEvent.click(within(dialog).getByRole('button', { name: 'Refresh artwork' }));
  await waitFor(() => expect(api.invalidateSeriesArtwork).toHaveBeenCalledExactlyOnceWith(1));
  await waitFor(() => expect(api.seriesDetail).toHaveBeenCalledTimes(2));
  expect((screen.getByLabelText('Search series') as HTMLInputElement).value).toBe('Fixture');
});

it('opens opaque native series IDs and distinguishes handoffs from completed downloads', async () => {
  const native = { ...show, id: 'NS-native-fixture', history_state: 'complete', history_source: 'python-import',
    episodes: [{ identifier: 'S01E02', quality: '720p', properCount: 0, downloaded: null, state: 'handed-off', origin: 'native-event' }],
    seasons: [], refusals: [] };
  vi.mocked(api.series).mockResolvedValue({ ...result, items: [native], total: 1 });
  vi.mocked(api.seriesDetail).mockResolvedValue(native);
  render(<Series />);
  await userEvent.click(await screen.findByRole('button', { name: 'View Fixture Show' }));
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('S01E02')).toBeTruthy();
  expect(within(dialog).getByText(/Successful torrent client handoff/)).toBeTruthy();
  expect(within(dialog).queryByText(/Downloaded in imported history/)).toBeNull();
  expect(api.seriesDetail).toHaveBeenCalledWith('NS-native-fixture', expect.any(AbortSignal));
});
