import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, Link, Outlet, RouterProvider } from 'react-router-dom';
import { EditorView } from '@codemirror/view';
import { ThemeProvider } from '@mui/material';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import AuthGate from '../src/AuthGate';
import ConfigurationEditor from '../src/ConfigurationEditor';
import { makeTheme } from '../src/theme';
import { configuration, source, validation } from './configuration-editor-fixtures';

beforeEach(() => {
  Object.defineProperty(Range.prototype, 'getClientRects', { configurable: true, value: () => [] });
  Object.defineProperty(Range.prototype, 'getBoundingClientRect', {
    configurable: true,
    value: () => new DOMRect(),
  });
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function show(initial = '/configuration', pendingSave = false) {
  let finishSave!: (response: Response) => void;
  const json = (value: unknown) => new Response(JSON.stringify(value));
  const fetch = vi.fn((input: RequestInfo | URL, options?: RequestInit): Promise<Response> => {
    const path = String(input);
    if (path === '/api/auth/me') return Promise.resolve(json({ username: 'fixture-admin' }));
    if (path === '/api/auth/csrf') return Promise.resolve(json({ token: 'FIXTURE_CSRF' }));
    if (path === '/api/auth/logout') return Promise.resolve(new Response(null, { status: 204 }));
    if (path === '/api/management/configuration' && options?.method === 'PUT') {
      if (pendingSave)
        return new Promise((done) => {
          finishSave = done;
        });
      return Promise.resolve(json({ saved: true, taskCount: 1, validation }));
    }
    if (path === '/api/management/configuration') return Promise.resolve(json(configuration));
    return Promise.reject(new Error('Unexpected fixture request'));
  });
  vi.stubGlobal('fetch', fetch);
  const router = createMemoryRouter(
    [
      {
        element: (
          <AuthGate>
            <Outlet />
          </AuthGate>
        ),
        children: [
          {
            path: '/configuration',
            element: (
              <>
                <Link to="/settings">Settings</Link>
                <ConfigurationEditor />
              </>
            ),
          },
          {
            path: '/settings',
            element: (
              <>
                <p>Settings destination</p>
                <Link to="/configuration">Configuration Editor</Link>
              </>
            ),
          },
        ],
      },
    ],
    { initialEntries: [initial] },
  );
  const rendered = render(
    <ThemeProvider theme={makeTheme('light')}>
      <RouterProvider router={router} />
    </ThemeProvider>,
  );
  const logoutRequests = () => fetch.mock.calls.filter(([path]) => path === '/api/auth/logout');
  const saveRequests = () =>
    fetch.mock.calls.filter(
      ([path, options]) => path === '/api/management/configuration' && options?.method === 'PUT',
    );
  const editor = () => EditorView.findFromDOM(rendered.container.querySelector('.cm-editor')!)!;
  return {
    router,
    fetch,
    logoutRequests,
    saveRequests,
    editor,
    finish: () => finishSave(json({ saved: true, taskCount: 1, validation })),
  };
}
async function loaded() {
  await screen.findByRole('textbox', { name: 'YAML configuration' });
  await waitFor(() =>
    expect((screen.getByRole('button', { name: 'Validate' }) as HTMLButtonElement).disabled).toBe(
      false,
    ),
  );
}
function change(editor: EditorView) {
  act(() =>
    editor.dispatch({ changes: { from: editor.state.doc.length, insert: '# local unsaved edit' } }),
  );
}
const logoutButton = () => screen.getByRole('button', { name: 'Sign out' });

it('signs out a clean editor normally using the existing cookie/header protocol', async () => {
  const host = show();
  await loaded();
  await userEvent.click(logoutButton());
  expect(await screen.findByRole('button', { name: 'Sign in' })).toBeTruthy();
  expect(host.logoutRequests()).toHaveLength(1);
  expect(host.logoutRequests()[0][1]).toEqual({
    method: 'POST',
    credentials: 'same-origin',
    headers: { 'X-CSRF-TOKEN': 'FIXTURE_CSRF' },
  });
  expect(screen.queryByRole('dialog')).toBeNull();
});
it('defers all sign-out requests for a dirty editor and cancelling preserves the session and exact text', async () => {
  const host = show();
  await loaded();
  change(host.editor());
  await userEvent.click(logoutButton());
  const dialog = await screen.findByRole('dialog', { name: 'Sign out of Configuration Editor?' });
  expect(host.logoutRequests()).toHaveLength(0);
  expect(host.fetch.mock.calls.filter(([path]) => path === '/api/auth/csrf')).toHaveLength(0);
  await userEvent.click(within(dialog).getByRole('button', { name: 'Keep editing' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByText('fixture-admin')).toBeTruthy();
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Save Configuration' }));
  await screen.findByText(/Configuration saved and activated/);
  expect(host.saveRequests()[0][1]?.body).toBe(source + '# local unsaved edit');
  expect(host.logoutRequests()).toHaveLength(0);
});
it('signs out and unmounts a dirty editor only after confirmation', async () => {
  const host = show();
  await loaded();
  change(host.editor());
  await userEvent.click(logoutButton());
  const dialog = await screen.findByRole('dialog', { name: 'Sign out of Configuration Editor?' });
  expect(host.logoutRequests()).toHaveLength(0);
  await userEvent.click(within(dialog).getByRole('button', { name: 'Sign out and leave' }));
  await screen.findByRole('button', { name: 'Sign in' });
  expect(host.logoutRequests()).toHaveLength(1);
  expect(screen.queryByRole('textbox', { name: 'YAML configuration' })).toBeNull();
});
it('protects a pending save even when the editor is clean, and cancellation lets the save finish', async () => {
  const host = show('/configuration', true);
  await loaded();
  await userEvent.click(screen.getByRole('button', { name: 'Save Configuration' }));
  await waitFor(() => expect(host.saveRequests()).toHaveLength(1));
  expect(screen.queryByText('Unsaved changes')).toBeNull();
  await userEvent.click(logoutButton());
  const dialog = await screen.findByRole('dialog', { name: 'Sign out of Configuration Editor?' });
  expect(
    within(dialog).getByText(/A save is in progress and may already have activated/),
  ).toBeTruthy();
  expect(host.logoutRequests()).toHaveLength(0);
  await userEvent.click(within(dialog).getByRole('button', { name: 'Keep editing' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  await act(async () => host.finish());
  await screen.findByText(/Configuration saved and activated/);
  expect(screen.getByText('fixture-admin')).toBeTruthy();
  await userEvent.click(logoutButton());
  await screen.findByRole('button', { name: 'Sign in' });
  expect(host.logoutRequests()).toHaveLength(1);
});
it('allows confirmed sign out during a pending save and aborts the editor fetch', async () => {
  const host = show('/configuration', true);
  await loaded();
  await userEvent.click(screen.getByRole('button', { name: 'Save Configuration' }));
  await waitFor(() => expect(host.saveRequests()).toHaveLength(1));
  await userEvent.click(logoutButton());
  const dialog = await screen.findByRole('dialog', { name: 'Sign out of Configuration Editor?' });
  await userEvent.click(within(dialog).getByRole('button', { name: 'Sign out and leave' }));
  await screen.findByRole('button', { name: 'Sign in' });
  expect(host.logoutRequests()).toHaveLength(1);
  expect(host.saveRequests()[0][1]?.signal?.aborted).toBe(true);
  await act(async () => host.finish());
  expect(screen.queryByText(/Configuration saved and activated/)).toBeNull();
});
it('retains router navigation protection with the real authentication gate', async () => {
  const host = show();
  await loaded();
  change(host.editor());
  await userEvent.click(screen.getByRole('link', { name: 'Settings' }));
  const dialog = await screen.findByRole('dialog', { name: 'Leave Configuration Editor?' });
  await userEvent.click(within(dialog).getByRole('button', { name: 'Keep editing' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(host.router.state.location.pathname).toBe('/configuration');
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
  expect(host.logoutRequests()).toHaveLength(0);
});
it('leaves sign out on other pages unchanged and removes the editor guard on navigation', async () => {
  const host = show();
  await loaded();
  change(host.editor());
  await userEvent.click(screen.getByRole('link', { name: 'Settings' }));
  const dialog = await screen.findByRole('dialog', { name: 'Leave Configuration Editor?' });
  await userEvent.click(within(dialog).getByRole('button', { name: 'Leave editor' }));
  await screen.findByText('Settings destination');
  await userEvent.click(logoutButton());
  await screen.findByRole('button', { name: 'Sign in' });
  expect(host.logoutRequests()).toHaveLength(1);
  expect(screen.queryByRole('dialog')).toBeNull();
});
it('signs out normally on another page without mounting the editor', async () => {
  const host = show('/settings');
  await screen.findByText('Settings destination');
  await userEvent.click(logoutButton());
  await screen.findByRole('button', { name: 'Sign in' });
  expect(host.logoutRequests()).toHaveLength(1);
  expect(host.fetch.mock.calls.some(([path]) => path === '/api/management/configuration')).toBe(
    false,
  );
});
