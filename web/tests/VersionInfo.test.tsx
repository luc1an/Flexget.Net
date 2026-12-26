import { act, cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import VersionInfo from '../src/VersionInfo';
import { api } from '../src/api';
import { buildsDiffer, frontendBuild } from '../src/version';

vi.mock('../src/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../src/api')>();
  return { ...actual, api: { ...actual.api, version: vi.fn() } };
});
beforeEach(() => { vi.resetAllMocks(); vi.mocked(api.version).mockResolvedValue({ ...frontendBuild }); });
afterEach(cleanup);
it('shows compact frontend version and distinct About metadata with reference disclaimer', async () => {
  render(<VersionInfo />);
  expect(screen.getByRole('button', { name: 'About FlexGet.NET' }).textContent).toContain(frontendBuild.applicationVersion);
  await userEvent.click(screen.getByRole('button', { name: 'About FlexGet.NET' }));
  expect(await screen.findByText('Backend')).toBeTruthy();
  expect(screen.getAllByText('Application version: ' + frontendBuild.applicationVersion)).toHaveLength(2);
  expect(screen.getAllByText('Branch: ' + frontendBuild.branch)).toHaveLength(2);
  expect(screen.getByText(/does not imply complete compatibility/).textContent).toContain('FlexGet 3.22.6');
  await userEvent.click(screen.getByRole('button', { name: 'Close' }));
});
it('shows loading, unavailable and retry states without raw error details', async () => {
  let reject!: (error: Error) => void;
  vi.mocked(api.version).mockImplementationOnce(() => new Promise((_, fail) => { reject = fail; }));
  render(<VersionInfo />);await userEvent.click(screen.getByRole('button', { name: 'About FlexGet.NET' }));
  expect(screen.getByRole('status').textContent).toContain('Loading backend');
  await act(async () => reject(new Error('private sentinel')));
  expect(await screen.findByText('Backend build information unavailable.')).toBeTruthy();
  expect(screen.queryByText('private sentinel')).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Retry' }));expect(await screen.findByText('Backend')).toBeTruthy();
});
it('warns in the footer and About dialog for different application versions', async () => {
  vi.mocked(api.version).mockResolvedValue({ ...frontendBuild, applicationVersion: '99.0.0' });render(<VersionInfo />);
  expect(await screen.findByText('Frontend/backend version mismatch')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'About FlexGet.NET' }));
  expect(screen.getByText(/deploy matching images/)).toBeTruthy();
});
it('compares full commits but ignores separate build timestamps and branch labels', () => {
  const build = { ...frontendBuild, commit: 'a'.repeat(40) };
  expect(buildsDiffer(build, { ...build, commit: 'a'.repeat(7) + 'b'.repeat(33) })).toBe(true);
  expect(buildsDiffer(build, { ...build, buildDate: '2000-01-01T00:00:00Z', branch: 'release' })).toBe(false);
  expect(buildsDiffer(build, { ...build, upstreamReferenceVersion: '3.22.7' })).toBe(true);
  expect(buildsDiffer(build, { ...build, commit: 'unknown' })).toBe(false);
});
it('explains when unknown commits prevent full build identity verification', async () => {
  vi.mocked(api.version).mockResolvedValue({ ...frontendBuild, commit: 'unknown', shortCommit: 'unknown' });render(<VersionInfo />);
  await userEvent.click(screen.getByRole('button', { name: 'About FlexGet.NET' }));
  expect(await screen.findByText(/could not be fully verified/)).toBeTruthy();
});
