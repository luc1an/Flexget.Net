import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import Tasks from '../src/Tasks';
import { api, type TaskDetail } from '../src/api';
import { managementApi, type ReadinessReport } from '../src/managementApi';

vi.mock('../src/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../src/api')>();
  return { ...actual, api: { ...actual.api, tasks: vi.fn(), taskDetail: vi.fn() } };
});
vi.mock('../src/managementApi', () => ({ managementApi: { readiness: vi.fn(), status: vi.fn(), schedule: vi.fn() } }));
const detail: TaskDetail = {
  name: 'fixture_task',
  plugins: ['rss', 'seen', 'template'],
  configAvailable: false,
  executionEnabled: false,
};
const readiness: ReadinessReport = {
  tasks: [
    {
      name: 'fixture_task',
      simulation: { state: 'ready', diagnostics: [] },
      execution: {
        state: 'blocked',
        diagnostics: [
          {
            code: 'execution-disabled',
            severity: 'error',
            impact: 'blocked',
            explanation: 'Transmission submission is disabled on this server.',
            context: 'transmission',
            action: 'Enable Transmission submission on the server.',
            requiresConnectivity: false,
          },
        ],
      },
    },
    {
      name: 'second_task',
      simulation: { state: 'unavailable', diagnostics: [] },
      execution: { state: 'unavailable', diagnostics: [] },
    },
  ],
  server: { state: 'ready', diagnostics: [] },
};
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(api.tasks).mockResolvedValue(['fixture_task', 'second_task']);
  vi.mocked(api.taskDetail).mockResolvedValue(detail);
  vi.mocked(managementApi.readiness).mockResolvedValue(readiness);
});
afterEach(cleanup);

it('shows list loading and empty states', async () => {
  let resolve!: (names: string[]) => void;
  vi.mocked(api.tasks).mockImplementationOnce(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  render(<Tasks />);
  expect(screen.getByRole('status', { name: 'Loading tasks' })).toBeTruthy();
  await act(async () => resolve([]));
  expect(await screen.findByText('No tasks configured.')).toBeTruthy();
});

it('shows a discovery error and retries successfully', async () => {
  vi.mocked(api.tasks).mockRejectedValueOnce(new Error('API request failed: 503'));
  render(<Tasks />);
  expect((await screen.findByRole('alert')).textContent).toContain('503');
  await userEvent.click(screen.getByRole('button', { name: 'Retry' }));
  expect(await screen.findByRole('button', { name: 'View fixture_task details' })).toBeTruthy();
});

it('loads safe task details without editing or execution actions', async () => {
  let resolve!: (value: TaskDetail) => void;
  vi.mocked(api.taskDetail).mockImplementationOnce(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  const dialog = await screen.findByRole('dialog');
  expect(within(dialog).getByRole('status', { name: 'Loading task details' })).toBeTruthy();
  await act(async () => resolve(detail));
  expect(await within(dialog).findByText('rss')).toBeTruthy();
  expect(within(dialog).getByText('Submission requires a separate preview')).toBeTruthy();
  expect(within(dialog).getByText(/inherited.*not expanded/)).toBeTruthy();
  expect(
    within(dialog).queryByRole('button', { name: /run|execute|edit|save|delete/i }),
  ).toBeNull();
  await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByRole('button', { name: 'View second_task details' })).toBeTruthy();
});

it('shows simulation and execution readiness with blocking reasons and next steps', async () => {
  render(<Tasks />);
  expect(await screen.findByText('Simulation: ready')).toBeTruthy();
  expect(screen.getByText('Execution: blocked')).toBeTruthy();
  expect(screen.getByText('Simulation: unavailable')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'View fixture_task details' }));
  const dialog = await screen.findByRole('dialog');
  expect(
    await within(dialog).findByText('Transmission submission is disabled on this server.'),
  ).toBeTruthy();
  expect(within(dialog).getByText('execution-disabled')).toBeTruthy();
  expect(within(dialog).getByText(/Next step: Enable Transmission/)).toBeTruthy();
  expect(within(dialog).getByText(/Context: transmission/)).toBeTruthy();
});

it('shows tasks with no plugins', async () => {
  vi.mocked(api.taskDetail).mockResolvedValue({ ...detail, plugins: [] });
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  expect(await screen.findByText('No plugins configured.')).toBeTruthy();
});

it('shows detail errors and supports retry', async () => {
  vi.mocked(api.taskDetail).mockRejectedValueOnce(new Error('API request failed: 422'));
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  const dialog = await screen.findByRole('dialog');
  expect((await within(dialog).findByRole('alert')).textContent).toContain('422');
  await userEvent.click(within(dialog).getByRole('button', { name: 'Retry' }));
  expect(await within(dialog).findByText('rss')).toBeTruthy();
});

it('shows missing task detail errors', async () => {
  vi.mocked(api.taskDetail).mockRejectedValueOnce(new Error('API request failed: 404'));
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  expect((await screen.findByRole('alert')).textContent).toContain('404');
});

it('aborts a closed detail request and ignores its stale response', async () => {
  let resolve!: (value: TaskDetail) => void;
  vi.mocked(api.taskDetail)
    .mockImplementationOnce(
      () =>
        new Promise((done) => {
          resolve = done;
        }),
    )
    .mockResolvedValue({ ...detail, name: 'second_task', plugins: ['accept_all'] });
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Close' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(vi.mocked(api.taskDetail).mock.calls[0][1]?.aborted).toBe(true);
  await userEvent.click(screen.getByRole('button', { name: 'View second_task details' }));
  await screen.findByText('accept_all');
  await act(async () => resolve(detail));
  expect(within(screen.getByRole('dialog')).queryByText('rss')).toBeNull();
});

it('never renders unexpected raw configuration fields', async () => {
  vi.mocked(api.taskDetail).mockResolvedValue({
    ...detail,
    config: { password: 'fixture-secret-password' },
  } as TaskDetail);
  render(<Tasks />);
  await userEvent.click(await screen.findByRole('button', { name: 'View fixture_task details' }));
  await screen.findByText('rss');
  expect(document.body.textContent).not.toContain('fixture-secret-password');
});

it('aborts list loading when unmounted', () => {
  vi.mocked(api.tasks).mockImplementationOnce(() => new Promise(() => {}));
  const view = render(<Tasks />);
  const signal = vi.mocked(api.tasks).mock.calls[0][0];
  view.unmount();
  expect(signal?.aborted).toBe(true);
});
