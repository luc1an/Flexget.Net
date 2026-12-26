import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import ManualTorrentAdd from '../src/ManualTorrentAdd';
import { manualTorrentApi, type ManualPlan } from '../src/manualTorrentApi';
import { type Submission } from '../src/executionApi';

vi.mock('../src/manualTorrentApi', () => ({ manualTorrentApi: { inspect: vi.fn(), inspectFile: vi.fn(), inspectSimulation: vi.fn(), select: vi.fn(), confirm: vi.fn() } }));
import { plan, result } from './manual-fixtures';
beforeEach(() => { vi.resetAllMocks(); vi.mocked(manualTorrentApi.inspect).mockResolvedValue(plan); vi.mocked(manualTorrentApi.confirm).mockResolvedValue(result); });
afterEach(cleanup);
it('reviews a simulation entry using opaque references and submits only after explicit confirmation', async () => {
  vi.mocked(manualTorrentApi.inspectSimulation).mockResolvedValue(plan);
  const simulationEntry = { simulationId: 'sim-' + 'a'.repeat(32), entryId: 'E3', title: 'Wardens release', decision: 'Rejected', reason: 'EpisodeAlreadyDownloaded' };
  render(<ManualTorrentAdd simulationEntry={simulationEntry} />);
  expect(screen.getByText(/This is a manual override/)).toBeTruthy();
  expect(screen.queryByLabelText('Torrent URL or magnet URI')).toBeNull();
  expect(manualTorrentApi.inspectSimulation).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  expect(manualTorrentApi.inspectSimulation).toHaveBeenCalledWith(simulationEntry.simulationId, 'E3');
  const submit = await screen.findByRole('button', { name: 'Submit manual torrent' });
  expect((submit as HTMLButtonElement).disabled).toBe(true); expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(submit);
  expect(manualTorrentApi.confirm).toHaveBeenCalledWith(plan.id); expect(manualTorrentApi.inspect).not.toHaveBeenCalled();
});
it('uploads a chosen torrent only on inspection and requires the same confirmation', async () => {
  vi.mocked(manualTorrentApi.inspectFile).mockResolvedValue(plan);
  render(<ManualTorrentAdd />);
  await userEvent.click(screen.getByRole('button', { name: 'Torrent file' }));
  const file = new File(['fixture metainfo'], 'movie.torrent', { type: 'application/x-bittorrent' });
  await userEvent.upload(screen.getByLabelText('Torrent file'), file);
  expect(manualTorrentApi.inspectFile).not.toHaveBeenCalled();
  expect(manualTorrentApi.inspect).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  expect(manualTorrentApi.inspectFile).toHaveBeenCalledWith(file);
  const submit = await screen.findByRole('button', { name: 'Submit manual torrent' });
  expect((submit as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(submit);
  expect(manualTorrentApi.confirm).toHaveBeenCalledWith(plan.id);
  await screen.findByText('submitted');
  expect(screen.queryByText('movie.torrent (1 KiB)')).toBeNull();
});
it('invalidates a reviewed file when changing to a link', async () => {
  vi.mocked(manualTorrentApi.inspectFile).mockResolvedValue(plan);
  render(<ManualTorrentAdd />);
  await userEvent.click(screen.getByRole('button', { name: 'Torrent file' }));
  await userEvent.upload(screen.getByLabelText('Torrent file'), new File(['fixture'], 'one.torrent'));
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  await screen.findByText('Title: Wardens');
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(screen.getByRole('button', { name: 'Link or magnet' }));
  expect(screen.queryByRole('button', { name: 'Submit manual torrent' })).toBeNull();
  expect((screen.getByRole('button', { name: 'Inspect torrent' }) as HTMLButtonElement).disabled).toBe(true);
  expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
});
it('rejects empty and oversized files before contacting the server', async () => {
  render(<ManualTorrentAdd />);
  await userEvent.click(screen.getByRole('button', { name: 'Torrent file' }));
  await userEvent.upload(screen.getByLabelText('Torrent file'), new File([], 'empty.torrent'));
  expect(screen.getByText(/The torrent file is empty/)).toBeTruthy();
  await userEvent.upload(screen.getByLabelText('Torrent file'), new File([new Uint8Array(1048577)], 'large.torrent'));
  expect(screen.getByText('The torrent file must be at most 1 MiB.')).toBeTruthy();
  expect(manualTorrentApi.inspectFile).not.toHaveBeenCalled();
  expect((screen.getByRole('button', { name: 'Inspect torrent' }) as HTMLButtonElement).disabled).toBe(true);
});
async function inspect() {
  fireEvent.change(screen.getByLabelText('Torrent URL or magnet URI'), { target: { value: 'https://fixture.invalid/PRIVATE' } });
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  await screen.findByText('Title: Wardens');
}
it('does not acquire on paste and requires explicit confirmation after inspection', async () => {
  render(<ManualTorrentAdd />);
  fireEvent.change(screen.getByLabelText('Torrent URL or magnet URI'), { target: { value: 'https://fixture.invalid/PRIVATE' } });
  expect(manualTorrentApi.inspect).not.toHaveBeenCalled(); expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  const submit = await screen.findByRole('button', { name: 'Submit manual torrent' }); expect((submit as HTMLButtonElement).disabled).toBe(true);
  expect(screen.getByText('Proposed Transmission destination: /video/Series')).toBeTruthy();
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(submit);
  expect(manualTorrentApi.confirm).toHaveBeenCalledWith(plan.id); expect(await screen.findByText('submitted')).toBeTruthy();
  expect((screen.getByLabelText('Torrent URL or magnet URI') as HTMLInputElement).value).toBe('');
});
it('replaces the plan and resets confirmation when an automatic classification is corrected', async () => {
  const corrected = { ...plan, id: 'exec-' + 'b'.repeat(32), selectedKind: 'Movie' as const, destinationCategory: 'Movies' as const, destination: '/video/Movies' };
  vi.mocked(manualTorrentApi.select).mockResolvedValue(corrected); render(<ManualTorrentAdd />); await inspect();
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(screen.getByRole('combobox', { name: 'Submission category' }));
  await userEvent.click(within(await screen.findByRole('listbox')).getByRole('option', { name: 'Movie' }));
  await screen.findByText('Proposed Transmission destination: /video/Movies'); expect(manualTorrentApi.select).toHaveBeenCalledWith(plan.id, 'Movie');
  expect((screen.getByRole('checkbox') as HTMLInputElement).checked).toBe(false);
  expect((screen.getByRole('button', { name: 'Submit manual torrent' }) as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(screen.getByRole('button', { name: 'Submit manual torrent' }));
  expect(manualTorrentApi.confirm).toHaveBeenCalledWith(corrected.id);
});
it('requires a category for unknown content and never permits arbitrary paths', async () => {
  vi.mocked(manualTorrentApi.inspect).mockResolvedValue({ ...plan, classification: { ...plan.classification, kind: 'Unknown', confidence: 'none' }, selectedKind: null, destinationCategory: null, destination: null, requiresCategoryChoice: true });
  render(<ManualTorrentAdd />); await inspect(); expect(screen.getByText('Choose a category before submission.')).toBeTruthy();
  expect((screen.getByRole('checkbox') as HTMLInputElement).disabled).toBe(true); expect(screen.queryByRole('textbox', { name: /destination/i })).toBeNull(); expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
});
it('shows low-confidence magnet evidence and keeps disabled execution inert', async () => {
  vi.mocked(manualTorrentApi.inspect).mockResolvedValue({ ...plan, classification: { ...plan.classification, confidence: 'low', source: 'magnet-display-name' }, enabled: false, payloadKind: 'magnet' });
  render(<ManualTorrentAdd />); await inspect(); expect(screen.getByText(/Magnet classification is based only/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Submit manual torrent' }) as HTMLButtonElement).disabled).toBe(true);
});
it('editing the URL invalidates the displayed plan and confirmation', async () => {
  render(<ManualTorrentAdd />); await inspect(); await userEvent.click(screen.getByRole('checkbox'));
  fireEvent.change(screen.getByLabelText('Torrent URL or magnet URI'), { target: { value: 'magnet:?xt=urn:btih:other' } });
  expect(screen.queryByRole('button', { name: 'Submit manual torrent' })).toBeNull(); expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
});

it('warns before inspecting HTTP and does not acquire merely by entering a URL', () => {
  render(<ManualTorrentAdd />);
  fireEvent.change(screen.getByLabelText('Torrent URL or magnet URI'), { target: { value: 'http://tracker.invalid/download?id=2233' } });
  expect(screen.getByText(/This URL uses HTTP/)).toBeTruthy();
  expect(manualTorrentApi.inspect).not.toHaveBeenCalled();
});
it('shows a restricted inspection as a preview that cannot be submitted', async () => {
  vi.mocked(manualTorrentApi.inspect).mockResolvedValue({ ...plan, restriction: 'manual-add-restricted-by-authority' });
  render(<ManualTorrentAdd />);
  await userEvent.type(screen.getByLabelText('Torrent URL or magnet URI'), 'magnet:?xt=urn:btih:' + 'a'.repeat(40));
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  expect(await screen.findByText(/preview only. Every manual addition, movies included/)).toBeTruthy();
  expect((screen.getByRole('checkbox') as HTMLInputElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Submit manual torrent' }) as HTMLButtonElement).disabled).toBe(true);
  expect(manualTorrentApi.confirm).not.toHaveBeenCalled();
});
