import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import PrivateTrackers from '../src/PrivateTrackers';
import { privateTrackerApi } from '../src/privateTrackerApi';
vi.mock('../src/privateTrackerApi', () => ({ privateTrackerApi: { list: vi.fn(), save: vi.fn(), remove: vi.fn() } }));
const setting = { id: 'a'.repeat(32), hostname: 'tracker.invalid', parameterName: 'passkey', enabled: true, hasPasskey: true };
beforeEach(() => { vi.resetAllMocks(); vi.mocked(privateTrackerApi.list).mockResolvedValue([setting]); vi.mocked(privateTrackerApi.save).mockResolvedValue(setting); vi.mocked(privateTrackerApi.remove).mockResolvedValue(undefined); });
afterEach(cleanup);

test('lists metadata only and replacement input starts empty', async () => {
  render(<PrivateTrackers />); await screen.findByText(/tracker.invalid/);
  await userEvent.click(screen.getByRole('button', { name: 'Edit tracker tracker.invalid' }));
  const key = screen.getByLabelText('Replacement passkey') as HTMLInputElement;
  expect(key.value).toBe(''); expect(key.type).toBe('password');
  expect(screen.getByText(/HTTP transmits the passkey without encryption/)).toBeTruthy();
  await userEvent.type(key, 'REPLACEMENT-SECRET');
  await userEvent.click(screen.getByRole('button', { name: 'Save tracker' }));
  await waitFor(() => expect(privateTrackerApi.save).toHaveBeenCalledWith({ id: setting.id, hostname: setting.hostname, parameterName: 'passkey', enabled: true, passkey: 'REPLACEMENT-SECRET', removePasskey: false }));
});

test('blank preserves stored value and removal is explicit', async () => {
  render(<PrivateTrackers />); await screen.findByText(/tracker.invalid/);
  await userEvent.click(screen.getByRole('button', { name: 'Edit tracker tracker.invalid' }));
  await userEvent.click(screen.getByRole('button', { name: 'Save tracker' }));
  await waitFor(() => expect(privateTrackerApi.save).toHaveBeenCalledWith({ id: setting.id, hostname: setting.hostname, parameterName: 'passkey', enabled: true, removePasskey: false }));
  await screen.findByRole('button', { name: 'Edit tracker tracker.invalid' });
  await userEvent.click(screen.getByRole('button', { name: 'Edit tracker tracker.invalid' }));
  await userEvent.click(screen.getByLabelText('Remove stored passkey'));
  await userEvent.click(screen.getByRole('button', { name: 'Save tracker' }));
  await waitFor(() => expect(privateTrackerApi.save).toHaveBeenLastCalledWith({ id: setting.id, hostname: setting.hostname, parameterName: 'passkey', enabled: true, removePasskey: true }));
});

test('allows multiple trackers and explicit delete', async () => {
  render(<PrivateTrackers />); await screen.findByText(/tracker.invalid/);
  await userEvent.type(screen.getByLabelText('Tracker hostname'), 'second.invalid');
  await userEvent.type(screen.getByLabelText('Passkey'), 'NEW-SECRET');
  await userEvent.click(screen.getByLabelText('Tracker enabled'));
  await userEvent.click(screen.getByRole('button', { name: 'Add tracker' }));
  await waitFor(() => expect(privateTrackerApi.save).toHaveBeenCalledWith({ id: null, hostname: 'second.invalid', parameterName: 'passkey', enabled: false, passkey: 'NEW-SECRET', removePasskey: false }));
  expect((screen.getByLabelText('Passkey') as HTMLInputElement).value).toBe('');
  await userEvent.click(screen.getByRole('button', { name: 'Delete tracker tracker.invalid' }));
  await waitFor(() => expect(privateTrackerApi.remove).toHaveBeenCalledWith(setting.id));
});
