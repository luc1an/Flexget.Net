import { MemoryRouter } from 'react-router-dom';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { ExecutionDialog, SubmissionHistory, TransmissionSettingsPanel } from '../src/Execution';
import { executionApi, type Submission } from '../src/executionApi';
const reading = <T,>(items: T[]) => ({ received: items.length, items, rejected: [] });

vi.mock('../src/executionApi', async importOriginal => {
  const actual = await importOriginal<typeof import('../src/executionApi')>();
  return { ...actual, executionApi: { status: vi.fn(), plan: vi.fn(), confirm: vi.fn(), connection: vi.fn(), history: vi.fn(), reconcile: vi.fn() } };
});
const plan: Submission = { id: 'exec-' + 'a'.repeat(32), task: 'fixture_task', sourceGeneration: 'src-' + 'a'.repeat(16), mode: 'dry-run', status: 'planned', startedAt: '2026-10-28T12:00:00Z', finishedAt: null, learning: 'not-implemented-legacy-read-only', orderingMode: 'python-compatible', entries: [{ id: 'E1', title: 'Show S01E01 1080p', decision: 'accepted', status: 'eligible', reason: 'EpisodeFirstMatch', attempts: 0, infoHash: null, torrentId: null, provenance: [] }] };
beforeEach(() => { vi.resetAllMocks(); vi.mocked(executionApi.status).mockResolvedValue({ enabled: true }); vi.mocked(executionApi.plan).mockResolvedValue(plan); vi.mocked(executionApi.confirm).mockResolvedValue({ ...plan, mode: 'execute', status: 'completed', entries: [{ ...plan.entries[0], status: 'submitted' }] }); vi.mocked(executionApi.history).mockResolvedValue(reading([])); });
afterEach(cleanup);
it('offers the ordering modes and shows the mode of the execution preview', async () => {
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  const ordering = await screen.findByRole('combobox', { name: 'Ordering' });
  expect(ordering.textContent).toContain('Python compatible (source order)');
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByText('Ordering: Python compatible (source order)')).toBeTruthy();
});
it('sends the chosen ordering mode with the execution preview', async () => {
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(await screen.findByRole('combobox', { name: 'Ordering' }));
  await userEvent.click(await screen.findByRole('option', { name: 'Quality first' }));
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  await waitFor(() => expect(executionApi.plan).toHaveBeenCalledWith('fixture_task', 'quality-first'));
});
it('clears the preview and the confirmation when the ordering mode changes', async () => {
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByRole('table', { name: 'Submission outcomes' })).toBeTruthy();
  await userEvent.click(screen.getByRole('checkbox'));
  // A different ordering mode is a different preview, so the old plan and the old
  // confirmation are never carried over to it.
  await userEvent.click(await screen.findByRole('combobox', { name: 'Ordering' }));
  await userEvent.click(await screen.findByRole('option', { name: 'Quality first' }));
  expect(screen.queryByRole('table', { name: 'Submission outcomes' })).toBeNull();
  expect(screen.queryByRole('checkbox')).toBeNull();
});
it('requires a preview and explicit checkbox before submitting eligible entries', async () => {
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  expect(screen.queryByRole('button', { name: 'Submit eligible releases' })).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const submit = await screen.findByRole('button', { name: 'Submit eligible releases' }); expect((submit as HTMLButtonElement).disabled).toBe(true);
  expect(executionApi.confirm).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(submit);
  await waitFor(() => expect(executionApi.confirm).toHaveBeenCalledWith(plan.id));
  expect(await screen.findByText('submitted')).toBeTruthy();
});
it('says what confirming also authorizes and which release a receipt used', async () => {
  const first = { ...plan.entries[0], title: 'Selected release' };
  const other = { ...plan.entries[0], id: 'E2', title: 'Other release', decision: 'rejected', status: 'filtered-out', reason: 'SeriesLowerCandidate', fallback: 'candidate' as const, fallbackFor: 'E1' };
  const filtered = { ...plan, contentFallback: { maxRounds: 5 }, entries: [first, other] };
  vi.mocked(executionApi.plan).mockResolvedValue(filtered);
  vi.mocked(executionApi.confirm).mockResolvedValue({ ...filtered, mode: 'execute', status: 'completed', entries: [{ ...first, status: 'filtered-out' }, { ...other, status: 'submitted', fallback: 'attempted' }] });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByText(/at most 5 further rounds/)).toBeTruthy();
  // The candidate is not eligible, so the default filter hides it; its own filter shows it.
  expect(screen.queryByText(/Fallback candidate for Selected release/)).toBeNull();
  await userEvent.click(screen.getByRole('combobox', { name: 'Release status' }));
  await userEvent.click(screen.getByRole('option', { name: 'Fallback candidates (1)' }));
  expect(screen.getByText(/Fallback candidate for Selected release: submitted only if/)).toBeTruthy();
  await userEvent.click(screen.getByRole('checkbox', { name: /marked fallback candidates/ }));
  await userEvent.click(screen.getByRole('button', { name: 'Submit eligible releases' }));
  expect(await screen.findByText(/Fallback: tried because Selected release/)).toBeTruthy();
  expect(screen.queryByText(/further rounds/)).toBeNull();
});
it('keeps submission disabled when the server is disabled', async () => {
  vi.mocked(executionApi.status).mockResolvedValue({ enabled: false }); render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await screen.findByText(/Execution is disabled/); await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect((await screen.findByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true); expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('offers a separate RSS simulation after a blocked execution preview without running it automatically', async () => {
  vi.mocked(executionApi.plan).mockRejectedValue(new Error('Execution preview requires a fixed absolute Transmission destination.'));
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  await screen.findByText('Execution preview requires a fixed absolute Transmission destination.');
  expect(screen.queryByRole('button', { name: 'Submit eligible releases' })).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Simulate RSS' }));
  expect(screen.getByRole('dialog', { name: 'Simulate RSS: fixture_task' })).toBeTruthy();
  expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('keeps the candidate table visible and blocks the submission when the plan carries an execution blocker', async () => {
  const blocked = { ...plan, executionBlocker: 'transmission-origin-not-approved', entries: [{ ...plan.entries[0], reason: 'EpisodeFirstMatch', provenance: ['provenance:EpisodeFirstMatch'] }] };
  vi.mocked(executionApi.plan).mockResolvedValue(blocked);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByText(/can be inspected but cannot be submitted/)).toBeTruthy();
  // The complete candidate table and its decision provenance stay visible.
  expect(screen.getByRole('table', { name: 'Submission outcomes' })).toBeTruthy();
  expect(screen.getByText('Show S01E01 1080p')).toBeTruthy();
  expect(screen.getByText('Decision details')).toBeTruthy();
  expect(screen.getByText('provenance Episode First Match')).toBeTruthy();
  // The confirmation and the submission stay disabled.
  expect((screen.getByRole('checkbox') as HTMLInputElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);
  expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('explains an unapproved Transmission origin and keeps the submission disabled', async () => {
  const blocked = { ...plan, executionBlocker: 'transmission-origin-not-approved' };
  vi.mocked(executionApi.plan).mockResolvedValue(blocked);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByText(/different Transmission origin than the server approves/)).toBeTruthy();
  // The candidate table stays visible and the submission stays disabled.
  expect(screen.getByRole('table', { name: 'Submission outcomes' })).toBeTruthy();
  expect((screen.getByRole('checkbox') as HTMLInputElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);
  expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('explains an unknown execution blocker code generically and keeps the submission disabled', async () => {
  const blocked = { ...plan, executionBlocker: 'constructor' };
  vi.mocked(executionApi.plan).mockResolvedValue(blocked);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  // An unknown code never renders a prototype member as a message.
  const blocker = await screen.findByText(/blocked by a server-side configuration check/);
  expect(blocker.textContent).toBe(
    'This execution is blocked by a server-side configuration check. The releases and their decisions can be inspected but cannot be submitted.',
  );
  expect(blocker.textContent).not.toContain('constructor');
  // The confirmation and the submission stay disabled.
  expect((screen.getByRole('checkbox') as HTMLInputElement).disabled).toBe(true);
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);
  expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('shows the notification outcome separately from the submission status', async () => {
  const confirmed = {
    ...plan,
    mode: 'execute' as const,
    status: 'completed',
    entries: [{ ...plan.entries[0], status: 'submitted' }],
    notifications: [
      { identity: 'entries.0', mechanism: 'email', status: 'delivered', code: null, detail: null, entryId: 'E1' },
      { identity: 'task.0', mechanism: 'email', status: 'failed', code: 'notification-smtp-connection-failed', detail: null, entryId: null },
    ],
  };
  vi.mocked(executionApi.confirm).mockResolvedValue(confirmed);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Preview eligible releases' }));
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(screen.getByRole('button', { name: 'Submit eligible releases' }));
  // The notification status has its own table and never replaces the submission status.
  const notifications = await screen.findByRole('table', { name: 'Notification outcomes' });
  expect(notifications.textContent).toContain('Delivered');
  expect(notifications.textContent).toContain('Failed');
  expect(notifications.textContent).toContain('The SMTP server could not be reached.');
  expect(screen.getByRole('table', { name: 'Submission outcomes' }).textContent).toContain('submitted');
});
it('shows an unsupported hyphenated notifier beside a successful submission', async () => {
  vi.mocked(executionApi.confirm).mockResolvedValue({
    ...plan, mode: 'execute', status: 'completed',
    entries: [{ ...plan.entries[0], status: 'submitted' }],
    notifications: [{ identity: 'entries.0', mechanism: 'custom-notifier', status: 'unsupported',
      code: 'notification-mechanism-unsupported', detail: null, entryId: 'E1' }],
  });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Preview eligible releases' }));
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(screen.getByRole('button', { name: 'Submit eligible releases' }));
  const notifications = await screen.findByRole('table', { name: 'Notification outcomes' });
  expect(notifications.textContent).toContain('custom-notifier');
  expect(notifications.textContent).toContain('Unsupported');
  expect(screen.getByRole('table', { name: 'Submission outcomes' }).textContent).toContain('submitted');
});
it('keeps the notification outcome table usable with a large result set', async () => {
  const confirmed = {
    ...plan,
    mode: 'execute' as const,
    status: 'completed',
    entries: [{ ...plan.entries[0], status: 'submitted' }],
    notifications: Array.from({ length: 120 }, (_, index) => ({
      identity: `entries.${index}`,
      mechanism: 'email',
      status: 'delivered',
      code: null,
      detail: null,
      entryId: `E${index + 1}`,
    })),
  };
  vi.mocked(executionApi.confirm).mockResolvedValue(confirmed);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(await screen.findByRole('button', { name: 'Preview eligible releases' }));
  await userEvent.click(screen.getByRole('checkbox'));
  await userEvent.click(screen.getByRole('button', { name: 'Submit eligible releases' }));
  // Every outcome of a large result set stays inspectable, and the submission status is
  // still shown next to it.
  const notifications = await screen.findByRole('table', { name: 'Notification outcomes' });
  expect(notifications.querySelectorAll('tbody tr')).toHaveLength(120);
  expect(notifications.textContent).toContain('entries.119');
  expect(screen.getByRole('table', { name: 'Submission outcomes' }).textContent).toContain('submitted');
});
it('tests the connection only on an explicit settings action', async () => {
  vi.mocked(executionApi.connection).mockResolvedValue({ status: 'connected', rpcVersion: 16 }); render(<TransmissionSettingsPanel />);
  expect(executionApi.connection).not.toHaveBeenCalled(); await userEvent.click(screen.getByRole('button', { name: 'Test Transmission connection' }));
  expect(await screen.findByText('Connected · RPC 16')).toBeTruthy(); expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('separates durable history and exposes read-only reconciliation', async () => {
  const uncertain = { ...plan, mode: 'execute' as const, status: 'reconciliation-required', entries: [{ ...plan.entries[0], status: 'reconciliation-required' }] };
  vi.mocked(executionApi.history).mockResolvedValue(reading([uncertain])); vi.mocked(executionApi.reconcile).mockResolvedValue({ ...uncertain, status: 'completed', entries: [{ ...uncertain.entries[0], status: 'already-present' }] });
  render(<MemoryRouter><SubmissionHistory /></MemoryRouter>); await userEvent.click(await screen.findByRole('button', { name: /fixture_task/ }));
  await userEvent.click(screen.getByRole('button', { name: 'Reconcile with Transmission' })); expect(await screen.findByText('already present')).toBeTruthy(); expect(executionApi.confirm).not.toHaveBeenCalled();
});
it('puts the confirmation above a long release list with the eligible count, and keeps submission in the footer', async () => {
  // The largest list a feed realistically gives: 100 candidates.
  const entries = Array.from({ length: 100 }, (_, i) => ({
    ...plan.entries[0], id: 'E' + (i + 1), title: 'Release ' + (i + 1),
    status: i % 40 === 0 ? 'eligible' : 'filtered-out', decision: i % 40 === 0 ? 'accepted' : 'rejected',
  }));
  vi.mocked(executionApi.plan).mockResolvedValue({ ...plan, entries });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const group = await screen.findByRole('group', { name: 'Submission confirmation' });
  await chooseStatus('All releases (100)');
  const table = screen.getByRole('table', { name: 'Submission outcomes' });
  expect(table.querySelectorAll('tbody tr')).toHaveLength(100);
  // Before the list in the document, so it is reached without scrolling past 100 rows.
  expect(group.compareDocumentPosition(table) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  expect(group.textContent).toContain('3 eligible releases');
  expect(group.textContent).toContain('I confirm submission of the eligible releases to Transmission.');
  const submit = screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement;
  expect(submit.closest('.MuiDialogActions-root')).toBeTruthy();
  expect(submit.disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox'));
  expect(submit.disabled).toBe(false);
  // A new preview starts unconfirmed.
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  await screen.findByRole('group', { name: 'Submission confirmation' });
  expect((screen.getByRole('checkbox') as HTMLInputElement).checked).toBe(false);
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);
  // Rendering a long table in jsdom takes a few seconds.
}, 20_000);

it('says when nothing is eligible and keeps fallback wording beside the count', async () => {
  vi.mocked(executionApi.plan).mockResolvedValueOnce({ ...plan, entries: [{ ...plan.entries[0], status: 'filtered-out', decision: 'rejected' }] });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const group = await screen.findByRole('group', { name: 'Submission confirmation' });
  expect(group.textContent).toContain('0 eligible releases');
  expect(group.textContent).toContain('nothing can be submitted');
  await userEvent.click(screen.getByRole('checkbox'));
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);

  cleanup();
  vi.mocked(executionApi.plan).mockResolvedValueOnce({
    ...plan, contentFallback: { maxRounds: 5 },
    entries: [plan.entries[0], { ...plan.entries[0], id: 'E2', title: 'Other', status: 'filtered-out', fallback: 'candidate' }],
  } as typeof plan);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const fallback = await screen.findByRole('group', { name: 'Submission confirmation' });
  expect(fallback.textContent).toContain('I confirm submission of the eligible releases, or of their marked fallback candidates, to Transmission.');
  expect(fallback.textContent).toContain('1 eligible release');
});
// The release status filter: a plan with every preview category, interleaved in plan order.
const mixed = (() => {
  const base = plan.entries[0];
  const entry = (id: string, status: string, extra: Partial<typeof base> = {}) => ({ ...base, id, title: `Release ${id}`, status, ...extra });
  const entries = [
    entry('S1', 'skipped', { decision: 'undecided', reason: 'SeriesUnmatched', provenance: ['provenance:SeriesUnmatched'] }),
    entry('E1', 'eligible'),
    entry('F1', 'filtered-out', { decision: 'rejected', fallback: 'candidate' as const, fallbackFor: 'E1' }),
    entry('S2', 'skipped', { decision: 'undecided' }),
    entry('F2', 'filtered-out', { decision: 'rejected', fallback: 'candidate' as const, fallbackFor: 'E2' }),
    entry('E2', 'eligible'),
    entry('F3', 'filtered-out', { decision: 'rejected' }),
    entry('U1', 'blocked', { decision: 'undecided' }),
    entry('B1', 'blocked'),
    entry('N1', 'native-receipt-present'),
    entry('S3', 'skipped', { decision: 'undecided' }),
  ];
  return { ...plan, contentFallback: { maxRounds: 5 }, entries } as Submission;
})();
const shownTitles = () =>
  Array.from(screen.getByRole('table', { name: 'Submission outcomes' }).querySelectorAll('tbody tr')).map((r) => (r.textContent ?? '').slice(0, 10));
async function chooseStatus(name: string) {
  await userEvent.click(screen.getByRole('combobox', { name: 'Release status' }));
  await userEvent.click(await screen.findByRole('option', { name }));
}
it('offers every release status with its count beside the ordering and defaults to eligible releases', async () => {
  vi.mocked(executionApi.plan).mockResolvedValue(mixed);
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  // No preview yet, so there is nothing to filter.
  expect(screen.queryByRole('combobox', { name: 'Release status' })).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const status = await screen.findByRole('combobox', { name: 'Release status' });
  expect(status.textContent).toBe('Eligible releases (2)');
  expect(shownTitles()).toEqual(['Release E1', 'Release E2']);
  expect(screen.getByText('Showing 2 of 11 releases · Eligible releases')).toBeTruthy();
  await userEvent.click(status);
  expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual([
    'All releases (11)', 'Eligible releases (2)', 'Fallback candidates (2)', 'Filtered out releases (3)', 'Skipped releases (3)',
    'Undecided releases (4)', 'Blocked releases (2)', 'Already received releases (1)',
  ]);
  await userEvent.keyboard('{Escape}');
  // Both selectors sit in one row: the ordering and the release status.
  expect(screen.getByRole('combobox', { name: 'Ordering' }).closest('.MuiStack-root')).toBe(status.closest('.MuiStack-root'));
});
it('filters only the presentation: plan order, counts, confirmation and submission stay those of the whole preview', async () => {
  vi.mocked(executionApi.plan).mockResolvedValue(mixed);
  vi.mocked(executionApi.confirm).mockResolvedValue({ ...mixed, mode: 'execute', status: 'completed', entries: mixed.entries.map((e) => (e.status === 'eligible' ? { ...e, status: 'submitted' } : e)) });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  const checkbox = await screen.findByRole('checkbox', { name: /or of their marked fallback candidates/ });
  await userEvent.click(checkbox);
  await chooseStatus('Skipped releases (3)');
  // Same plan order, no new preview, no new feed read, confirmation kept.
  expect(shownTitles()).toEqual(['Release S1', 'Release S2', 'Release S3']);
  expect(executionApi.plan).toHaveBeenCalledTimes(1);
  expect((checkbox as HTMLInputElement).checked).toBe(true);
  // The count beside the confirmation and its fallback wording cover the hidden releases too.
  expect(screen.getByText('2 eligible releases')).toBeTruthy();
  // Decision details stay reachable on a filtered row.
  expect(screen.getAllByText('Decision details')).toHaveLength(3);
  expect(screen.getByText('provenance Series Unmatched')).toBeTruthy();
  await chooseStatus('All releases (11)');
  expect(shownTitles()).toEqual(mixed.entries.map((e) => e.title));
  await chooseStatus('Undecided releases (4)');
  expect(shownTitles()).toEqual(['Release S1', 'Release S2', 'Release U1', 'Release S3']);
  // Submission confirms the whole plan, whatever is shown.
  await userEvent.click(screen.getByRole('button', { name: 'Submit eligible releases' }));
  await waitFor(() => expect(executionApi.confirm).toHaveBeenCalledWith(mixed.id));
  expect(executionApi.confirm).toHaveBeenCalledTimes(1);
  expect(executionApi.plan).toHaveBeenCalledTimes(1);
  // The outcome shows every release, and the statuses it gained are offered.
  await waitFor(() => expect(screen.getByRole('combobox', { name: 'Release status' }).textContent).toBe('All releases (11)'));
  await userEvent.click(screen.getByRole('combobox', { name: 'Release status' }));
  expect(screen.getByRole('option', { name: 'Submitted releases (2)' })).toBeTruthy();
});
it('shows an empty state when no release matches and returns to eligible releases on a new preview', async () => {
  vi.mocked(executionApi.plan).mockResolvedValue({ ...mixed, entries: mixed.entries.filter((e) => e.status !== 'skipped') });
  render(<ExecutionDialog task="fixture_task" onClose={vi.fn()} />);
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  await screen.findByRole('combobox', { name: 'Release status' });
  await chooseStatus('Skipped releases (0)');
  expect(screen.getByText('No release matches “Skipped releases”. Choose another release status to see the other 8 releases.')).toBeTruthy();
  expect(screen.getByRole('group', { name: 'Submission confirmation' })).toBeTruthy();
  // A new preview starts again from the eligible releases.
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  await waitFor(() => expect(screen.getByRole('combobox', { name: 'Release status' }).textContent).toBe('Eligible releases (2)'));
  expect(executionApi.plan).toHaveBeenCalledTimes(2);
  // A preview without eligible releases opens on an empty eligible list that says so.
  vi.mocked(executionApi.plan).mockResolvedValue({ ...mixed, entries: mixed.entries.filter((e) => e.status === 'skipped') });
  await userEvent.click(screen.getByRole('button', { name: 'Preview eligible releases' }));
  expect(await screen.findByText('No release matches “Eligible releases”. Choose another release status to see the other 3 releases.')).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Submit eligible releases' }) as HTMLButtonElement).disabled).toBe(true);
});
