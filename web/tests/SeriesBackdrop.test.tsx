import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { AppearanceProvider, useAppearance } from '../src/Appearance';
import { SeriesBackdrop } from '../src/SeriesBackdrop';
import { api, type SeriesSummary } from '../src/api';
import { metadataApi } from '../src/metadataApi';
import { isBackdropUrl } from '../src/artworkPresentation';
vi.mock('../src/api', () => ({ api: { series: vi.fn() } }));
vi.mock('../src/metadataApi', () => ({ metadataApi: { backdrop: vi.fn() } }));
const url = 'https://image.tmdb.org/t/p/w1280/FixtureBackdrop.jpg';
const images: { onload: (() => void) | null; onerror: (() => void) | null; src: string }[] = [];
const show: SeriesSummary = { id: 'NS-example', name: 'Example', alternate_names: [], in_tasks: [], metadata: { key: 'a'.repeat(64), kind: 'tv', name: 'Example', year: null, tmdbId: 42, selection: 'manual', information: null, version: 1, updatedAt: null, checkedAt: null, status: 'cached_identity' } };
const page = { items: [show], total: 1, page: 1, perPage: 20 };
function Probe() {
  const { backdrop, value, update, artworkChanged } = useAppearance();
  return <><span data-testid="backdrop">{backdrop}</span><button onClick={() => update({ ...value, theme: 'daylight' })}>Change theme</button><button onClick={artworkChanged}>Artwork changed</button></>;
}
const renderBackdrop = () => render(<AppearanceProvider><SeriesBackdrop /><Probe /></AppearanceProvider>);
beforeEach(() => {
  vi.resetAllMocks(); images.length = 0;
  vi.stubGlobal('Image', class { onload = null; onerror = null; src = ''; constructor() { images.push(this); } });
  vi.mocked(api.series).mockResolvedValue(page); vi.mocked(metadataApi.backdrop).mockResolvedValue(url);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); localStorage.clear(); });
it('samples the library and retains a real matched backdrop across theme changes', async () => {
  vi.spyOn(Math, 'random').mockReturnValue(.6);
  vi.mocked(api.series).mockResolvedValue({ ...page, total: 60 });
  renderBackdrop();
  await waitFor(() => expect(images).toHaveLength(1));
  expect(api.series).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2 }), expect.any(AbortSignal));
  expect(metadataApi.backdrop).toHaveBeenCalledWith(show.metadata!.key, expect.any(AbortSignal));
  expect(images[0].src).toBe(url);
  await act(async () => images[0].onload?.());
  expect(screen.getByTestId('backdrop').textContent).toBe(url);
  await userEvent.click(screen.getByRole('button', { name: 'Change theme' }));
  expect(screen.getByTestId('backdrop').textContent).toBe(url);
  expect(metadataApi.backdrop).toHaveBeenCalledTimes(1);
});
it('does not use unmatched or explicitly cleared associations', async () => {
  vi.mocked(api.series).mockResolvedValue({ ...page, items: [{ ...show, metadata: { ...show.metadata!, selection: 'cleared', tmdbId: null } }] });
  renderBackdrop(); await act(async () => {});
  expect(metadataApi.backdrop).not.toHaveBeenCalled(); expect(images).toHaveLength(0);
  expect(screen.getByTestId('backdrop').textContent).toBe('');
});
it('falls back when the image fails to load', async () => {
  renderBackdrop(); await waitFor(() => expect(images).toHaveLength(1));
  await act(async () => images[0].onerror?.());
  expect(screen.getByTestId('backdrop').textContent).toBe('');
});
it('discards an old in-flight image after artwork is cleared or changed', async () => {
  vi.mocked(api.series).mockResolvedValueOnce(page).mockResolvedValue({ ...page, total: 0, items: [] });
  renderBackdrop(); await waitFor(() => expect(images).toHaveLength(1));
  const staleLoad = images[0].onload;
  await userEvent.click(screen.getByRole('button', { name: 'Artwork changed' }));
  await act(async () => staleLoad?.());
  expect(screen.getByTestId('backdrop').textContent).toBe('');
});
it('accepts only validated widescreen TMDb image URLs', () => {
  expect(isBackdropUrl(url)).toBe(true);
  for (const invalid of ['https://private.invalid/image.jpg', url + '\n', url.replace('w1280', 'w185'), 'javascript:alert(1)']) expect(isBackdropUrl(invalid)).toBe(false);
});
