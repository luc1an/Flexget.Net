import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import App from '../src/App';
import { allCapabilities, fakeServer, ok, overview } from './native-series-fixtures';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

it('consolidates daily navigation and exposes history tools from Settings', async () => {
  fakeServer({
    'GET /api/management/native-series/capabilities': ok(allCapabilities),
    'GET /api/management/native-series/references': ok(overview()),
  });
  render(<MemoryRouter initialEntries={['/settings/history']}><App mode="light" onToggleTheme={() => {}} /></MemoryRouter>);
  const nav = screen.getAllByRole('navigation', { name: 'Main navigation' })[0];
  expect(within(nav).getAllByRole('link').map(link => link.textContent)).toEqual([
    'Dashboard', 'Series', 'Tasks', 'Schedule', 'Activity', 'Logs', 'Settings',
  ]);
  for (const label of ['Native series', 'Native history', 'Operational validation', 'Configuration Editor', 'Movies', 'Music'])
    expect(within(nav).queryByRole('link', { name: label })).toBeNull();
  expect(await screen.findByRole('table', { name: 'History diagnostics' })).toBeTruthy();
  expect(within(nav).getByRole('link', { name: 'Series' }).getAttribute('href')).toBe('/series');
});

it('redirects old history routes to contextual recovery and preserves detail tabs', async () => {
  const server = fakeServer({ 'GET /api/management/native-series/capabilities': ok(allCapabilities) });
  render(<MemoryRouter initialEntries={['/native-series/NS-fixture?tab=external']}><App mode="dark" onToggleTheme={() => {}} /></MemoryRouter>);
  expect(await screen.findByRole('tab', { name: 'External evidence' })).toBeTruthy();
  expect(screen.getByRole('tab', { name: 'External evidence' }).getAttribute('aria-selected')).toBe('true');
  expect(server.calls.some(call => call.path.includes('/native-series/NS-fixture'))).toBe(true);
});

it('uses the existing dashboard fallback for the retired validation route without calling validation APIs', async () => {
  const server = fakeServer({});
  render(
    <MemoryRouter initialEntries={['/operational-validation']}>
      <App mode="light" onToggleTheme={() => {}} />
    </MemoryRouter>,
  );
  expect(await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).toBeTruthy();
  expect(server.calls.some((call) => call.path.includes('/operational-validation'))).toBe(false);
});
