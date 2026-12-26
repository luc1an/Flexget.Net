import { cleanup, render, screen, fireEvent, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, it, vi } from 'vitest';
import { InstallationSettings } from '../src/InstallationSettings';
import { fakeServer, ok, fail } from './native-series-fixtures';
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const legacy = { authority: 'legacy', recorded: 'legacy', reason: null };
it('requires explicit statements and confirmation and preserves the CSRF protocol', async () => {
  const server = fakeServer({
    'GET /api/management/installation': ok(legacy),
    'POST /api/management/installation/transition': ok({ activated: true }),
  });
  render(<InstallationSettings />);
  const action = await screen.findByRole('button', { name: 'Activate FlexGet.NET execution' });
  expect((action as HTMLButtonElement).disabled).toBe(true);
  fireEvent.change(screen.getByLabelText('Type ACTIVATE to confirm'), { target: { value: 'ACTIVATE' } });
  expect((action as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox', { name: 'I have stopped Python FlexGet execution' }));
  await userEvent.click(screen.getByRole('checkbox', { name: 'I have backed up both application stores and the library' }));
  await userEvent.click(action);
  await screen.findByText(/server completed the transition/);
  const calls = server.calls.filter(c => c.method === 'POST');
  expect(calls).toHaveLength(1);
  expect(calls[0].headers['x-csrf-token']).toBe('csrf-fixture-token');
  expect(calls[0].body).toMatchObject({ action: 'activate', confirm: true, pythonStopped: true, backupsTaken: true });
});
it('exposes authorization refusals without offering a transition', async () => {
  fakeServer({ 'GET /api/management/installation': fail(403, 'installation-operator-required') });
  render(<InstallationSettings />);
  expect(await screen.findByText(/Access requires an installation operator/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Activate FlexGet.NET execution' })).toBeNull();
});
it('does not retry or report success after an interrupted transition', async () => {
  const server = fakeServer({
    'GET /api/management/installation': ok({ authority: 'native', recorded: 'native', reason: null }),
    'POST /api/management/installation/transition': () => { throw new Error('Connection interrupted'); },
  });
  render(<InstallationSettings />);
  const action = await screen.findByRole('button', { name: 'Roll back to Python history' });
  fireEvent.change(screen.getByLabelText('Type ROLL BACK to confirm'), { target: { value: 'ROLL BACK' } });
  await userEvent.click(action);
  await waitFor(() => expect((action as HTMLButtonElement).disabled).toBe(true));
  expect(await screen.findByText(/interrupted response does not prove/)).toBeTruthy();
  expect(screen.queryByText(/server completed/)).toBeNull();
  expect(server.calls.filter(c => c.method === 'POST')).toHaveLength(1);
});
