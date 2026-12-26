import { act, cleanup, fireEvent, render, screen, within, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { Dashboard, Logs, Settings } from '../src/Management';
import { MediaSubmissionCard } from '../src/MediaSubmissionCard';
import { TaskSummaryCard } from '../src/TaskSummaryCard';
import { managementApi } from '../src/managementApi';
import { executionApi, ExecutionResponseError } from '../src/executionApi';
import { manualTorrentApi } from '../src/manualTorrentApi';
import { api } from '../src/api';
import { status, schedule, logs, realSchedule } from './management-fixtures';
import { plan, result } from './manual-fixtures';
import { frontendBuild } from '../src/version';
const reading = <T,>(items: T[]) => ({ received: items.length, items, rejected: [] });

vi.mock('../src/managementApi', () => ({
  managementApi: { status: vi.fn(), schedule: vi.fn(), readiness: vi.fn(), logs: vi.fn() },
}));
vi.mock('../src/executionApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../src/executionApi')>()),
  executionApi: { status: vi.fn(), history: vi.fn() },
}));
vi.mock('../src/manualTorrentApi', () => ({
  manualTorrentApi: { inspect: vi.fn(), confirm: vi.fn(), destinations: vi.fn() },
}));
vi.mock('../src/api', async (original) => {
  const actual = await original<typeof import('../src/api')>();
  return { ...actual, api: { ...actual.api, health: vi.fn(), version: vi.fn() } };
});
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(managementApi.status).mockResolvedValue(status);
  vi.mocked(managementApi.schedule).mockResolvedValue(schedule);
  vi.mocked(managementApi.readiness).mockResolvedValue({
    tasks: [],
    server: { state: 'ready', diagnostics: [] },
  });
  vi.mocked(managementApi.logs).mockResolvedValue(logs);
  vi.mocked(executionApi.history).mockResolvedValue(reading([]));
  vi.mocked(executionApi.status).mockResolvedValue({ enabled: false });
  vi.mocked(api.health).mockResolvedValue({ status: 'healthy' });
  vi.mocked(api.version).mockResolvedValue(frontendBuild);
  vi.mocked(manualTorrentApi.destinations).mockResolvedValue([]);
  vi.mocked(manualTorrentApi.inspect).mockResolvedValue(plan);
  vi.mocked(manualTorrentApi.confirm).mockResolvedValue(result);
});
afterEach(cleanup);
const show = (ui: React.ReactElement) => render(<MemoryRouter>{ui}</MemoryRouter>);

it('opens the manual modal, guards pending work, refreshes on success and keeps the receipt until Done', async () => {
  let complete!: (value: typeof result) => void;
  vi.mocked(manualTorrentApi.confirm).mockImplementation(
    () =>
      new Promise((resolve) => {
        complete = resolve;
      }),
  );
  show(<Dashboard />);
  await screen.findByText('No submissions recorded.');
  expect(screen.queryByLabelText('Torrent URL or magnet URI')).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Add Torrent' }));
  const dialog = screen.getByRole('dialog', { name: 'Add Torrent' });
  fireEvent.change(within(dialog).getByLabelText('Torrent URL or magnet URI'), {
    target: { value: 'magnet:?xt=urn:btih:' + 'a'.repeat(40) },
  });
  await userEvent.click(within(dialog).getByRole('button', { name: 'Inspect torrent' }));
  const submit = await within(dialog).findByRole('button', { name: 'Submit manual torrent' });
  expect((submit as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(within(dialog).getByRole('checkbox'));
  await userEvent.click(submit);
  expect(
    (within(dialog).getByRole('button', { name: 'Close' }) as HTMLButtonElement).disabled,
  ).toBe(true);
  fireEvent.keyDown(dialog, { key: 'Escape' });
  expect(screen.getByRole('dialog')).toBeTruthy();
  vi.mocked(executionApi.history).mockResolvedValue(reading([result]));
  await act(async () => complete(result));
  await waitFor(() => expect(executionApi.history).toHaveBeenCalledTimes(2));
  expect(await within(dialog).findByText('submitted')).toBeTruthy();
  await userEvent.click(within(dialog).getByRole('button', { name: 'Done' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByRole('article', { name: 'Wardens' })).toBeTruthy();
});

it('renders only verified artwork and shows receipt outcomes without claiming a completed download', () => {
  const props = { submission: result, onView: vi.fn(), onRemove: vi.fn(), busy: false };
  const view = show(
    <MediaSubmissionCard
      {...props}
      metadata={{
        key: 'a'.repeat(64),
        tmdbId: 42,
        selection: 'manual',
        title: 'Wardens',
        year: null,
        posterUrl: 'https://image.tmdb.org/t/p/w185/abc.jpg',
      }}
    />,
  );
  expect(screen.getByRole('img', { name: 'Wardens poster' })).toBeTruthy();
  expect(screen.getByText('Manual')).toBeTruthy();
  expect(screen.getByText(/Transmission ID 7/)).toBeTruthy();
  expect(screen.queryByText(/download complete/i)).toBeNull();
  view.rerender(
    <MemoryRouter>
      <MediaSubmissionCard
        {...props}
        submission={{ ...result, origin: 'task', task: 'weekly_tv' }}
      />
    </MemoryRouter>,
  );
  expect(screen.getByRole('img', { name: 'Artwork unavailable for Wardens' })).toBeTruthy();
  expect(screen.getByText('Automated Task')).toBeTruthy();
  expect(screen.getByText('weekly_tv')).toBeTruthy();
});

it('shows schedule and readiness independently without treating either as execution authorization', () => {
  show(
    <TaskSummaryCard
      name="synthetic_task"
      plugins={['rss', 'transmission']}
      schedule={realSchedule.items[0]}
      readiness={{
        name: 'synthetic_task',
        simulation: { state: 'ready', diagnostics: [] },
        execution: { state: 'blocked', diagnostics: [] },
      }}
      onDetails={vi.fn()}
      onExecute={vi.fn()}
      onSimulate={vi.fn()}
    />,
  );
  expect(screen.getByText('Execution: blocked')).toBeTruthy();
  expect(screen.getByText('Schedule: Enabled')).toBeTruthy();
  expect(screen.getByText('Standing authorization: Active')).toBeTruthy();
  expect(screen.getByText(/Readiness does not authorize execution/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: /^Execute$/ })).toBeNull();
  expect(screen.getByRole('link', { name: 'Execution history' }).getAttribute('href')).toBe(
    '/history?task=synthetic_task',
  );
});

it('provides keyboard Settings navigation with one visible labelled panel and honest metadata status', async () => {
  show(<Settings />);
  const general = screen.getByRole('tab', { name: 'General' });
  general.focus();
  await userEvent.keyboard('{ArrowRight}{Enter}');
  expect(screen.getByRole('tabpanel', { name: 'Appearance' })).toBeTruthy();
  await userEvent.keyboard('{ArrowRight}{Enter}');
  expect(screen.getByRole('tabpanel', { name: 'Account and Security' })).toBeTruthy();
  await userEvent.click(screen.getByRole('tab', { name: 'Metadata Providers' }));
  expect(screen.getByRole('tabpanel', { name: 'Metadata Providers' })).toBeTruthy();
  expect(screen.getByText('TMDb authentication: status unavailable')).toBeTruthy();
  expect(screen.getAllByRole('tabpanel')).toHaveLength(1);
  const panels = Array.from(document.querySelectorAll('[role="tabpanel"]'));
  expect(new Set(panels.map((panel) => panel.id)).size).toBe(11);
  expect(screen.queryByLabelText(/password/i)).toBeNull();
});

it('shows independent safe logs without inventing telemetry configuration or correlations', async () => {
  show(<Logs />);
  await screen.findByRole('button', { name: 'View event 1' });
  expect(screen.getByText(/Export status is unknown/)).toBeTruthy();
  expect(screen.queryByRole('link', { name: /exec-/ })).toBeNull();
  expect(screen.queryByText('Telemetry disabled')).toBeNull();
  expect(screen.queryByText('Telemetry enabled')).toBeNull();
});

it('counts running receipts only when the history is complete and still shows a known reconciliation', async () => {
  const running = { ...result, status: 'running' };
  const uncertain = { ...result, id: 'exec-' + 'b'.repeat(32), status: 'reconciliation-required' };
  vi.mocked(executionApi.history).mockResolvedValue(reading([running, uncertain]));
  const view = show(<Dashboard />);
  expect(await screen.findByText('1 recorded running')).toBeTruthy();
  view.unmount();
  vi.mocked(executionApi.history).mockResolvedValue({
    received: 3,
    items: [running, uncertain],
    rejected: [
      { execution: null, entry: null, field: 'sourceGeneration', category: 'unsupported-format' },
    ],
  });
  show(<Dashboard />);
  await screen.findByRole('status', { name: 'Submission history is incomplete' });
  expect(await screen.findByText('See recorded activity')).toBeTruthy();
  expect(screen.queryByText(/recorded running/)).toBeNull();
  expect(screen.getByRole('link', { name: 'Review activity' })).toBeTruthy();
});

it('shows no running count from a failed refresh and dates a reconciliation known from an earlier reading', async () => {
  const running = { ...result, status: 'running' };
  const uncertain = { ...result, id: 'exec-' + 'b'.repeat(32), status: 'reconciliation-required' };
  vi.mocked(executionApi.history)
    .mockResolvedValueOnce(reading([running, uncertain]))
    .mockRejectedValueOnce(new ExecutionResponseError('network', null));
  show(<Dashboard />);
  expect(await screen.findByText('1 recorded running')).toBeTruthy();
  expect(screen.queryByText(/has not been verified since/)).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Refresh submissions' }));
  expect(await screen.findByText('Unavailable: the latest reading failed')).toBeTruthy();
  expect(screen.queryByText(/recorded running/)).toBeNull();
  // The known reconciliation requirement stays, dated to the reading it comes from.
  expect(screen.getByRole('link', { name: 'Review activity' })).toBeTruthy();
  expect(screen.getByText(/This is from the reading at .*; it has not been verified since\./)).toBeTruthy();
});
