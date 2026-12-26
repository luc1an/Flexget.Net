import { cleanup, render, screen, within, fireEvent, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import App from '../src/App';
import { api } from '../src/api';
import { fakeServer } from './native-series-fixtures';
vi.mock('../src/api', async original => {
  const actual = await original<typeof import('../src/api')>();
  return { ...actual, api: { ...actual.api, series: vi.fn(), seriesDetail: vi.fn() } };
});
const series = { id: 'NS-fixture', name: 'Fixture Show', alternate_names: ['Fixture Alias'], in_tasks: ['tv'], history_state: 'incomplete', episodes: [], seasons: [], refusals: ['imported-history-unavailable'] };
beforeEach(() => {
  vi.resetAllMocks(); fakeServer({});
  vi.mocked(api.series).mockResolvedValue({ items: [series], total: 1, page: 1, perPage: 20 });
  vi.mocked(api.seriesDetail).mockResolvedValue(series);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it.each(['17', 'NS-fixture'])('opens a direct Series detail route with ID %s', async id => {
  render(<MemoryRouter initialEntries={['/series/' + id]}><App mode="dark" onToggleTheme={() => {}} /></MemoryRouter>);
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('Fixture Alias')).toBeTruthy();
  expect(api.seriesDetail).toHaveBeenCalledWith(id, expect.any(AbortSignal));
  expect(within(dialog).getByRole('link', { name: 'Review history' }).getAttribute('href')).toBe('/series/NS-fixture/history');
  expect(within(dialog).getByText(/Missing records do not prove/)).toBeTruthy();
});
it('keeps library filters when opening and closing a routed detail', async () => {
  render(<MemoryRouter initialEntries={['/series']}><App mode="dark" onToggleTheme={() => {}} /></MemoryRouter>);
  const search = await screen.findByRole('textbox', { name: 'Search series' });
  fireEvent.change(search, { target: { value: 'Fixture' } });
  await userEvent.click(await screen.findByRole('button', { name: 'View Fixture Show' }));
  const dialog = await screen.findByRole('dialog');
  await within(dialog).findByText('Fixture Alias');
  await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect((screen.getByRole('textbox', { name: 'Search series' }) as HTMLInputElement).value).toBe('Fixture');
});
it('distinguishes completed imports, handoffs and uncertain acquisitions', async () => {
  vi.mocked(api.seriesDetail).mockResolvedValue({ ...series, episodes: [
    { identifier: 'S01E01', quality: '1080p', properCount: 0, downloaded: true, state: 'downloaded', origin: 'import' },
    { identifier: 'S01E02', quality: '1080p', properCount: 0, downloaded: null, state: 'handed-off', origin: 'native-event' },
    { identifier: 'S01E03', quality: '1080p', properCount: 0, downloaded: null, state: 'uncertain', origin: 'native-event' },
  ] });
  render(<MemoryRouter initialEntries={['/series/NS-fixture']}><App mode="dark" onToggleTheme={() => {}} /></MemoryRouter>);
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText(/Downloaded in imported history/)).toBeTruthy();
  expect(within(dialog).getByText(/Successful torrent client handoff — completion unknown/)).toBeTruthy();
  expect(within(dialog).getByText(/uncertain/)).toBeTruthy();
});
