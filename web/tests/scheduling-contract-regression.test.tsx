import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import { Dashboard, History, Schedule } from '../src/Management';
import Tasks from '../src/Tasks';
import { controlledStatus, realSchedule, history } from './management-fixtures';

// Isolate unrelated submission widgets; management HTTP calls and validators stay real.
vi.mock('../src/ManualTorrentAdd', () => ({ default: () => null }));
vi.mock('../src/Execution', () => ({ SubmissionHistory: () => null, TransmissionSettingsPanel: () => null, ExecutionDialog: () => null }));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
it.each(['Dashboard', 'Tasks', 'Schedules', 'History'])('B1 renders %s with real Stage 5B responses through runtime validators', async panel => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const path = url.split('?')[0];
    const responses: Record<string, unknown> = {
      '/api/health': { status: 'healthy' },
      '/api/tasks': ['synthetic_task'],
      '/api/management/status': controlledStatus,
      '/api/management/schedule': { ...realSchedule, projection: 'native-owned-schedules', nextAfterId: null },
      '/api/management/history': { ...history, items: history.items.map(i => ({ ...i, scheduledRecovery: { active: false, acknowledged: true } })) },
      '/api/management/readiness': { server: { state: 'ready', diagnostics: [] }, tasks: [{ name: 'synthetic_task', simulation: { state: 'ready', diagnostics: [] }, execution: { state: 'ready', diagnostics: [] } }] },
    };
    return new Response(JSON.stringify(responses[path]), { status: path in responses ? 200 : 404 });
  }));
  const panels = { Dashboard: <Dashboard />, Tasks: <Tasks />, Schedules: <Schedule />, History: <History /> };
  render(<MemoryRouter>{panels[panel as keyof typeof panels]}</MemoryRouter>);
  if (panel === 'Dashboard') expect(await screen.findByText('1 configured tasks')).toBeTruthy();
  if (panel === 'Tasks') expect(await screen.findByText('synthetic_task')).toBeTruthy();
  if (panel === 'Schedules') {
    expect(await screen.findByText('*/5 * * * *')).toBeTruthy();
    expect(screen.getByText('Enabled')).toBeTruthy();
    expect(screen.getByText(new Date(realSchedule.items[0].nextExecution!).toLocaleString())).toBeTruthy();
    expect(screen.queryByRole('button', { name: /grant|acknowledge|create schedule|run/i })).toBeNull();
  }
  if (panel === 'History') expect(await screen.findByText('Synthetic Show S01E01 1080p')).toBeTruthy();
  expect(screen.queryByText(/Unable to load this data|Task discovery unavailable|Task filter options unavailable|Scheduler not implemented|No tasks will run automatically/)).toBeNull();
});
