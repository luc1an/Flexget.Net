import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { Dashboard, History, Schedule, Logs, Settings } from '../src/Management';
import App from '../src/App';
import AuthGate from '../src/AuthGate';
import { managementApi } from '../src/managementApi';
import { api } from '../src/api';
import { frontendBuild } from '../src/version';
import { simulationApi } from '../src/simulationApi';
import { executionApi } from '../src/executionApi';
import { status, history, schedule, logs, mixedLogs, execution } from './management-fixtures';
import { ContractError } from '../src/managementApi';

vi.mock('../src/executionApi', () => ({ executionApi: { status: vi.fn(), history: vi.fn(), connection: vi.fn() } }));
vi.mock('../src/simulationApi', () => ({ simulationApi: { list: vi.fn(), detail: vi.fn(), run: vi.fn() } }));
vi.mock('../src/managementApi', async importOriginal => ({ ...(await importOriginal<typeof import('../src/managementApi')>()), managementApi: { status: vi.fn(), history: vi.fn(), schedule: vi.fn(), logs: vi.fn(), execution: vi.fn(), readiness: vi.fn() } }));
vi.mock('../src/api', async original => {
  const actual = await original<typeof import('../src/api')>();
  return { ...actual, api: { ...actual.api, health: vi.fn(), version: vi.fn() } };
});
beforeEach(() => {
  vi.resetAllMocks(); vi.mocked(managementApi.readiness).mockResolvedValue({ tasks: [], server: { state: 'ready', diagnostics: [] } }); vi.mocked(executionApi.status).mockResolvedValue({ enabled: false }); vi.mocked(executionApi.history).mockResolvedValue({ received: 0, items: [], rejected: [] }); vi.mocked(simulationApi.list).mockResolvedValue([]); vi.mocked(managementApi.status).mockResolvedValue(status);
  vi.mocked(managementApi.history).mockResolvedValue(history); vi.mocked(managementApi.schedule).mockResolvedValue(schedule);
  vi.mocked(managementApi.logs).mockResolvedValue(logs); vi.mocked(managementApi.execution).mockRejectedValue(new Error('404'));
  vi.mocked(api.health).mockResolvedValue({ status: 'healthy' }); vi.mocked(api.version).mockResolvedValue(frontendBuild);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const show = (component: React.ReactNode) => render(<MemoryRouter>{component}</MemoryRouter>);

it('dashboard shows actual discovered tasks and API health without invented execution counts', async () => {
  show(<Dashboard />);
  expect(await screen.findByText('1 configured tasks')).toBeTruthy();
  expect(await screen.findByText('API: healthy')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Inspect torrent' })).toBeNull(); expect(screen.getByRole('button', { name: 'Add Torrent' })).toBeTruthy();
  expect(screen.getByText('Recent submissions')).toBeTruthy();
  expect(screen.queryByText('Accepted entries')).toBeNull();
  expect(screen.queryByText(/GET tasks returned 200/)).toBeNull();
  expect(screen.getByRole('link', { name: 'View tasks' }).getAttribute('href')).toBe('/tasks');
});
it('shows loading, safe error and working refresh', async () => {
  vi.mocked(managementApi.status).mockImplementationOnce(() => new Promise(() => {}));
  const view = show(<Settings />); expect(screen.getByLabelText('Loading Runtime capabilities and storage')).toBeTruthy(); view.unmount();
  vi.mocked(managementApi.status).mockRejectedValueOnce(new Error('PRIVATE_MARKER'));
  show(<Settings />); await userEvent.click(screen.getByRole('tab', { name: 'Advanced and Diagnostics' })); expect(await screen.findByText(/Unable to load this data/)).toBeTruthy(); expect(screen.queryByText('PRIVATE_MARKER')).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Refresh Runtime capabilities and storage' }));
  expect(await screen.findByText('synthetic_task')).toBeTruthy();
});
it('history lists real native execution records and applies task, date, decision, status and source filters', async () => {
  show(<History />); await userEvent.click(screen.getByRole('button', { name: 'Execution history' }));
  expect(await screen.findByText('Synthetic Show S01E01 1080p')).toBeTruthy();
  expect(screen.getByText('Synthetic Movie 1999')).toBeTruthy();
  expect(screen.getByText('Manual add')).toBeTruthy();
  expect(screen.getByText(/Task execution outcomes are separate from imported download history in Series/)).toBeTruthy();
  await userEvent.click(screen.getByRole('combobox', { name: 'Task' })); await userEvent.click(await screen.findByRole('option', { name: 'synthetic_task' }));
  fireEvent.change(screen.getByLabelText('From date'), { target: { value: '2026-01-01' } });
  await userEvent.click(screen.getByRole('combobox', { name: 'Entry decision' })); await userEvent.click(screen.getByRole('option', { name: 'rejected' }));
  await userEvent.click(screen.getByRole('combobox', { name: 'Execution status' })); await userEvent.click(screen.getByRole('option', { name: 'completed' }));
  await userEvent.click(screen.getByRole('combobox', { name: 'Submission source' })); await userEvent.click(screen.getByRole('option', { name: 'RSS task' }));
  await waitFor(() => expect(managementApi.history).toHaveBeenLastCalledWith(expect.objectContaining({ task: 'synthetic_task', from: '2026-01-01', decision: 'rejected', status: 'completed', origin: 'task', page: 1 }), expect.any(AbortSignal)));
  await userEvent.click(screen.getByRole('button', { name: 'Clear filters' }));
  await waitFor(() => expect(managementApi.history).toHaveBeenLastCalledWith(expect.objectContaining({ task: '', from: '', decision: '', status: '', origin: '' }), expect.any(AbortSignal)));
  // Five select interactions in jsdom: about 2.4 s alone and up to 4.5 s beside the other files,
  // too close to the default of 5 s. Only this test is given longer.
}, 15_000);
it('history paginates native execution records and reports an empty filtered result', async () => {
  vi.mocked(managementApi.history).mockResolvedValue({ ...history, items: [], total: 0 });
  show(<History />); await userEvent.click(screen.getByRole('button', { name: 'Execution history' }));
  expect(await screen.findByText(/No FlexGet.NET execution records match these filters/)).toBeTruthy();
});
it('history validates date order and tolerates unavailable task discovery', async () => {
  vi.mocked(managementApi.status).mockRejectedValue(new Error('private'));
  show(<History />); expect(await screen.findByText(/Task filter options unavailable/)).toBeTruthy();
  fireEvent.change(screen.getByLabelText('From date'), { target: { value: '2026-10-26' } });
  fireEvent.change(screen.getByLabelText('To date'), { target: { value: '2026-01-01' } });
  expect(await screen.findByText('From date must be on or before To date.')).toBeTruthy();
});
it('schedule lists disabled tasks with no pretend Run or simulation controls', async () => {
  show(<Schedule />); expect(await screen.findByText('synthetic_task')).toBeTruthy(); expect(screen.getByText('Disabled')).toBeTruthy();
  expect(screen.getByText('Not configured')).toBeTruthy(); expect(screen.queryByRole('button', { name: /run|simulate/i })).toBeNull();
});
it('shows meaningful empty discovery and log states', async () => {
  vi.mocked(managementApi.schedule).mockResolvedValue({ ...schedule, items: [], configurationStatus: 'missing' });
  const view = show(<Schedule />); expect(await screen.findByText('No tasks configured.')).toBeTruthy(); expect(screen.getByText(/Configuration discovery: missing/)).toBeTruthy(); view.unmount();
  vi.mocked(managementApi.logs).mockResolvedValue({ ...logs, items: [], total: 0 }); show(<Logs />);
  expect(await screen.findByText('No safe events match these filters.')).toBeTruthy();
});
it('logs search, severity, pagination and safe event details work', async () => {
  vi.mocked(managementApi.logs).mockResolvedValue({ ...logs, total: 21, retained: 21 }); show(<Logs />);
  await userEvent.click(await screen.findByRole('button', { name: 'View event 1' }));
  expect(screen.getByRole('dialog', { name: 'Safe event details' })).toBeTruthy();
  expect(screen.getAllByText(/none attached to this event/)).toHaveLength(2); await userEvent.click(screen.getByRole('button', { name: 'Close' }));
  await userEvent.click(await screen.findByRole('button', { name: 'Go to next page' }));
  await waitFor(() => expect(managementApi.logs).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2 }), expect.any(AbortSignal)));
  fireEvent.change(screen.getByLabelText('Search safe messages'), { target: { value: 'tasks' } });
  await userEvent.click(screen.getByRole('combobox', { name: 'Severity' })); await userEvent.click(screen.getByRole('option', { name: 'Error' }));
  await waitFor(() => expect(managementApi.logs).toHaveBeenLastCalledWith(expect.objectContaining({ search: 'tasks', severity: 'Error', page: 1 }), expect.any(AbortSignal)));
});
it('settings retain application/build/reference information and read-only storage/capabilities', async () => {
  show(<Settings />); expect(await screen.findByText('Application version: ' + frontendBuild.applicationVersion)).toBeTruthy();
  expect(await screen.findByText(/Legacy SQLite copy: available-read-only/)).toBeTruthy(); expect(screen.getByText('rss, template')).toBeTruthy();
  expect(screen.getByText(/Configuration directory: Private path withheld/)).toBeTruthy(); await userEvent.click(screen.getByRole('tab', { name: 'Private Trackers' })); expect(screen.getAllByRole('textbox')).toHaveLength(2); expect(screen.getByRole('textbox', { name: 'Tracker hostname' })).toBeTruthy(); expect(screen.getByRole('textbox', { name: 'Query parameter name' })).toBeTruthy();
});
it('all five pages are reachable through existing navigation and theme/About remain available', async () => {
  const toggle = vi.fn(); show(<App mode="dark" onToggleTheme={toggle} />);
  for (const label of ['Activity', 'Schedule', 'Logs', 'Settings', 'Dashboard']) {
    await userEvent.click(screen.getByRole('link', { name: label })); expect(screen.getByRole('heading', { name: label, level: 1 })).toBeTruthy();
  }
  expect(screen.getByRole('button', { name: 'About FlexGet.NET' })).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Toggle color theme' })); expect(toggle).toHaveBeenCalledOnce();
});
it('authentication gate prevents management loading before sign-in', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status: 401 })));
  show(<AuthGate><Dashboard /></AuthGate>);
  expect(await screen.findByLabelText(/Username/)).toBeTruthy(); expect(managementApi.status).not.toHaveBeenCalled();
});
it('log pagination recovers when retained events disappear', async () => {
  vi.mocked(managementApi.logs).mockResolvedValueOnce({ ...logs, total: 21, retained: 21 })
    .mockResolvedValue({ ...logs, items: [], total: 0, retained: 0 });
  show(<Logs />); await screen.findByRole('button', { name: 'View event 1' });
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  await waitFor(() => expect(managementApi.logs).toHaveBeenLastCalledWith(expect.objectContaining({ page: 1 }), expect.any(AbortSignal)));
  expect(await screen.findByText('No safe events match these filters.')).toBeTruthy();
});
it('missing execution details provide an unavailable state and return navigation', async () => {
  render(<MemoryRouter initialEntries={['/history/missing']}><App mode="light" onToggleTheme={() => {}} /></MemoryRouter>);
  expect(await screen.findByText(/Unable to load this data/)).toBeTruthy(); expect(screen.getByText(/unknown or unpersisted execution/)).toBeTruthy();
  await userEvent.click(screen.getByRole('link', { name: 'Back to history' }));
  expect(await screen.findByText('Synthetic Show S01E01 1080p')).toBeTruthy();
});
it('execution details summarize decisions in words and keep codes and traces behind an explicit action', async () => {
  vi.mocked(managementApi.execution).mockResolvedValue({
    execution: history.items[0],
    entries: [
      { id: 'E1', decision: 'accepted', reasons: ['transmission-confirmed'], trace: ['input:rss', 'quality:1080p'] },
      { id: 'E2', decision: 'undecided', reasons: ['no-accepting-rule'], trace: ['input:rss'] },
      { id: 'E3', decision: 'undecided', reasons: ['no-accepting-rule'], trace: ['input:rss'] },
    ],
  });
  render(<MemoryRouter initialEntries={['/history/' + history.items[0].id]}><App mode="light" onToggleTheme={() => {}} /></MemoryRouter>);
  expect(await screen.findByText('Synthetic Show S01E01 1080p')).toBeTruthy();
  expect(screen.getByText(/Result completed/)).toBeTruthy();
  const summary = screen.getByLabelText('Decision summary');
  expect(summary.textContent).toContain('3 entries: 1 accepted, 0 rejected, 2 undecided.');
  expect(summary.textContent).toContain('No rule of the task accepted it. (2)');
  const table = screen.getByRole('table', { name: 'Execution entries' });
  expect(table.textContent).toContain('transmission confirmed');
  // No raw code or plugin trace until asked for.
  expect(table.textContent).not.toContain('no-accepting-rule');
  expect(screen.queryByText('input:rss, quality:1080p')).toBeNull();
  const details = screen.getByRole('button', { name: 'Show diagnostic details' });
  expect(details.getAttribute('aria-expanded')).toBe('false');
  await userEvent.click(details);
  expect(screen.getByText('input:rss, quality:1080p')).toBeTruthy();
  expect(screen.getAllByText('no-accepting-rule')).toHaveLength(2);
  expect(screen.getByRole('button', { name: 'Hide diagnostic details' }).getAttribute('aria-expanded')).toBe('true');
});

it('shows operational events with their code, task and execution, and filters by catalogue component', async () => {
  vi.mocked(managementApi.logs).mockResolvedValue(mixedLogs); show(<Logs />);
  const table = await screen.findByRole('table', { name: 'Structured logs' });
  expect(table.textContent).toContain('Task.Completed');
  expect(table.textContent).toContain('series_feed');
  expect(table.textContent).toContain('RSS simulation completed; effects disabled.');
  expect(document.querySelector(`a[href="/history/${execution}"]`)).toBeTruthy();
  expect(screen.queryByText(/correlation is not emitted/)).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'View event 4' }));
  expect(screen.getByRole('dialog', { name: 'Safe event details' }).textContent).toContain(`Execution: ${execution}`);
  await userEvent.click(screen.getByRole('button', { name: 'Close' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  await userEvent.click(screen.getByRole('combobox', { name: 'Component' }));
  expect(screen.getByRole('option', { name: 'filesystem' })).toBeTruthy();
  await userEvent.click(screen.getByRole('option', { name: 'task' }));
  await waitFor(() => expect(managementApi.logs).toHaveBeenLastCalledWith(expect.objectContaining({ component: 'task', page: 1 }), expect.any(AbortSignal)));
});
it('says a log response of another contract is not a connection or sign-in problem', async () => {
  vi.mocked(managementApi.logs).mockRejectedValue(new ContractError('log')); show(<Logs />);
  expect(await screen.findByText(/not in the form this page expects/)).toBeTruthy();
  expect(screen.queryByText(/Check your API connection/)).toBeNull();
});
it('settings displays native history after the Python database is retired', async () => {
  vi.mocked(managementApi.status).mockResolvedValue({ ...status, installationAuthority: 'native', nativeHistoryStatus: 'available', legacyDatabaseStatus: 'not-required' });
  show(<Settings />);
  fireEvent.click(screen.getByRole('tab', { name: 'Advanced and Diagnostics' }));
  expect(await screen.findByText(/History authority: native/)).toBeTruthy();
  expect(screen.getByText(/Ready for RSS simulation/)).toBeTruthy();
  expect(screen.queryByText(/Unavailable or incomplete/)).toBeNull();
});
