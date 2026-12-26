import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import App from '../src/App';
import AuthGate from '../src/AuthGate';
import { allCapabilities, fakeServer, ok, overview } from './native-series-fixtures';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

// S9.1 Stage 8 final R6: the account and its sign out live in the sidebar footer of the shell,
// not in a control floating over the page.
it('places the account and sign out in the sidebar, with the existing sign out protocol', async () => {
  const server = fakeServer({
    'GET /api/auth/me': ok({ username: 'fixture-operator' }),
    'POST /api/auth/logout': ok({}),
    'GET /api/management/native-series/capabilities': ok(allCapabilities),
    'GET /api/management/native-series/references': ok(overview()),
  });
  render(
    <AuthGate>
      <MemoryRouter initialEntries={['/settings/history']}>
        <App mode="light" onToggleTheme={() => {}} />
      </MemoryRouter>
    </AuthGate>,
  );
  await screen.findByRole('table', { name: 'History diagnostics' });
  const signOut = screen.getAllByRole('button', { name: 'Sign out' });
  // Exactly one: the shell's place replaces the corner fallback.
  expect(signOut).toHaveLength(1);
  const sidebar = signOut[0].closest('aside');
  expect(sidebar).not.toBeNull();
  const account = within(sidebar as HTMLElement).getByRole('group', { name: 'Account' });
  expect(account.textContent).toContain('Signed in as fixture-operator');
  // It sits after the navigation, never inside the page content.
  expect(screen.getByRole('main').contains(signOut[0])).toBe(false);
  // Keyboard reachable, and the same request as before.
  signOut[0].focus();
  expect(document.activeElement).toBe(signOut[0]);
  await userEvent.keyboard('{Enter}');
  expect(await screen.findByRole('button', { name: 'Sign in' })).toBeTruthy();
  const logout = server.calls.filter((c) => c.method === 'POST' && c.path === '/api/auth/logout');
  expect(logout).toHaveLength(1);
  expect(logout[0].headers['x-csrf-token']).toBe('csrf-fixture-token');
});
