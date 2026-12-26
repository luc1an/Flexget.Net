import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { RecoveryPanel as NativeHistory } from '../src/Recovery';
import { RecoveryPanel } from '../src/Recovery';
import { nativeHistoryApi, type Conflict } from '../src/nativeHistoryApi';

vi.mock('../src/nativeHistoryApi', async importOriginal => {
  const actual = await importOriginal<typeof import('../src/nativeHistoryApi')>();
  return { ...actual, nativeHistoryApi: { conflicts: vi.fn(), dispositions: vi.fn(), decide: vi.fn(), apply: vi.fn(), generations: vi.fn() } };
});
const conflict: Conflict = {
  key: 'uncertain:exec:E1', type: 'uncertain-submission', series: 'S1', seriesName: 'Show', episode: 'S01E01', revision: 'a'.repeat(64),
  evidence: { torrentHash: 'abc' }, procedure: 'reconcile-first', resolved: false, stale: false, disposition: null,
  options: [{ disposition: 'not-happened', consequences: ['releases-only-this-submissions-reservation-and-claims'] }],
};
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(nativeHistoryApi.conflicts).mockResolvedValue({ total: 1, unresolved: 1, items: [conflict] });
  vi.mocked(nativeHistoryApi.dispositions).mockResolvedValue([{ id: 'RD1', type: 'source-generation', key: 'k', disposition: 'accept-new-generation', reason: 'r', created: '2026-11-28T10:00:00Z', superseded: false, state: 'pending-projection' }]);
  vi.mocked(nativeHistoryApi.generations).mockResolvedValue([]);
  vi.mocked(nativeHistoryApi.decide).mockResolvedValue({} as never);
  vi.mocked(nativeHistoryApi.apply).mockResolvedValue({} as never);
});
afterEach(cleanup);

it('shows the evidence and consequences and records only an explicitly confirmed decision', async () => {
  render(<RecoveryPanel />);
  await userEvent.click(await screen.findByRole('button', { name: 'Inspect' }));
  expect(screen.getByText(/"torrentHash": "abc"/)).toBeTruthy();
  const record = screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement;
  await userEvent.click(screen.getByRole('combobox', { name: 'Decision' }));
  await userEvent.click(screen.getByRole('option', { name: 'not happened' }));
  expect(screen.getByText(/releases only this submission’s reservation and claims/)).toBeTruthy();
  await userEvent.type(screen.getByRole('textbox', { name: 'Reason' }), 'checked the files');
  expect(record.disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(record);
  await waitFor(() => expect(nativeHistoryApi.decide).toHaveBeenCalledWith(expect.objectContaining({ key: conflict.key, revision: conflict.revision, disposition: 'not-happened', reason: 'checked the files', confirm: true })));
});

it('offers to apply a decision that is still pending', async () => {
  render(<RecoveryPanel />);
  await userEvent.click(await screen.findByRole('button', { name: 'Pending: apply' }));
  await waitFor(() => expect(nativeHistoryApi.apply).toHaveBeenCalledWith('RD1'));
});

it('says who may see conflicts when they are refused', async () => {
  vi.mocked(nativeHistoryApi.conflicts).mockRejectedValue(new Error('403'));
  render(<RecoveryPanel />);
  expect(await screen.findByText(/listed recovery operator/)).toBeTruthy();
});

it('says the whole scope of a new generation before it can be confirmed, and shows a stale review', async () => {
  vi.mocked(nativeHistoryApi.conflicts).mockResolvedValue({ total: 1, unresolved: 1, items: [{
    ...conflict, key: 'generation:G1', type: 'source-generation', seriesName: null, series: null, episode: null,
    evidence: { scope: { ownerSeries: 174, seriesBecomingPending: 173, tables: [{ name: 'native_series', rows: 174 }], currentFingerprints: ['sha256:old'], proposedFingerprint: 'sha256:new' } },
    options: [{ disposition: 'accept-new-generation', consequences: ['cannot-be-undone'] }],
  }] });
  vi.mocked(nativeHistoryApi.decide).mockRejectedValue(new Error('The evidence changed since you reviewed it. Refresh and review again.'));
  render(<RecoveryPanel />);
  await userEvent.click(await screen.findByRole('button', { name: 'Inspect' }));
  expect(screen.getByText(/entire imported library/)).toBeTruthy();
  expect(screen.getByText('173 of 174 series will become pending.')).toBeTruthy();
  expect(screen.getByText(/import the library again/)).toBeTruthy();
  await userEvent.click(screen.getByRole('combobox', { name: 'Decision' }));
  await userEvent.click(screen.getByRole('option', { name: 'accept new generation' }));
  await userEvent.type(screen.getByRole('textbox', { name: 'Reason' }), 'rebuilt library');
  await userEvent.click(screen.getByRole('checkbox', { name: /all 174 series/ }));
  await userEvent.click(screen.getByRole('button', { name: 'Record decision' }));
  expect(await screen.findByText(/evidence changed since you reviewed it/)).toBeTruthy();
});

