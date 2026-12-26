import { MemoryRouter } from 'react-router-dom';
import { act, cleanup, fireEvent, render as renderBase, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, it, vi } from 'vitest';
import { SubmissionHistory } from '../src/SubmissionHistory';
import {
  executionApi,
  ExecutionResponseError,
  submissionRecord,
  type ContractDiagnostic,
  type HistoryReading,
  type Submission,
} from '../src/executionApi';
import type { HistoryReadingState } from '../src/SubmissionHistory';
import { productionShapedHistory } from './submission-history-fixtures';
const reading = <T,>(items: T[]) => ({ received: items.length, items, rejected: [] });

// The real error classes and validators are kept; only the requests are replaced.
vi.mock('../src/executionApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../src/executionApi')>()),
  executionApi: { history: vi.fn(), reconcile: vi.fn(), remove: vi.fn() },
}));
const render = (ui: React.ReactElement) => renderBase(ui, { wrapper: MemoryRouter });
afterEach(() => {
  cleanup();
  vi.resetAllMocks();
});
const receipt = (
  id: string,
  title: string,
  origin: 'manual' | 'task',
  status: string,
): Submission => ({
  id,
  task: origin === 'manual' ? 'Manual add' : 'weekly_movies',
  origin,
  status,
  mode: 'execute',
  startedAt: '2026-10-28T12:00:00Z',
  finishedAt: null,
  sourceGeneration: 'src-aaaaaaaaaaaaaaaa',
  learning: 'not-implemented-legacy-read-only',
  orderingMode: 'python-compatible',
  entries: [
    {
      id: 'E1',
      title,
      status: 'submitted',
      decision: 'accepted',
      reason: 'transmission-confirmed',
      attempts: 1,
      infoHash: null,
      torrentId: null,
      provenance: [],
    },
  ],
});
it('combines title, source and outcome filters without changing the stored receipts', async () => {
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    receipt('one', 'Example Movie', 'manual', 'completed'),
    receipt('two', 'Example Episode', 'task', 'partial'),
  ]));
  render(<SubmissionHistory />);
  await screen.findByText('Example Movie');
  fireEvent.change(screen.getByLabelText('Search submissions'), { target: { value: 'EXAMPLE' } });
  await userEvent.click(screen.getByRole('combobox', { name: 'Source' }));
  await userEvent.click(screen.getByRole('option', { name: 'Manual' }));
  expect(screen.queryByText('Example Episode')).toBeNull();
  await userEvent.click(screen.getByRole('combobox', { name: 'Result' }));
  await userEvent.click(screen.getByRole('option', { name: 'partial' }));
  expect(screen.getByText('No submissions match these filters.')).toBeTruthy();
  expect(screen.queryByText('Example Movie')).toBeNull();
  expect(executionApi.history).toHaveBeenCalledTimes(1);
});
it('limits Dashboard to five receipts and refreshes after a submission', async () => {
  vi.mocked(executionApi.history).mockResolvedValue(reading(
    Array.from({ length: 6 }, (_, i) => receipt(String(i), `Release ${i}`, 'manual', 'completed')),
  ));
  const view = render(<SubmissionHistory recent refreshKey={0} />);
  const table = await screen.findByRole('region', { name: 'Submission history' });
  expect(within(table).getAllByRole('article')).toHaveLength(5);
  expect(screen.queryByText('Release 5')).toBeNull();
  expect(screen.queryByLabelText('Search submissions')).toBeNull();
  view.rerender(<SubmissionHistory recent refreshKey={1} />);
  expect(executionApi.history).toHaveBeenCalledTimes(2);
});
it('shows an unavailable state without claiming an empty history', async () => {
  vi.mocked(executionApi.history).mockRejectedValue(new Error('offline'));
  render(<SubmissionHistory />);
  await screen.findByText('Submission history unavailable. The request failed.');
  expect(screen.queryByText('No submissions recorded.')).toBeNull();
});

it('sorts mixed sources by persisted timestamp before taking the recent window', async () => {
  const older = { ...receipt('older', 'Older manual', 'manual', 'completed'), startedAt: '2026-10-27T12:00:00Z' };
  const newer = { ...receipt('newer', 'Newer task', 'task', 'partial'), startedAt: '2026-10-29T12:00:00Z' };
  vi.mocked(executionApi.history).mockResolvedValue(reading([older, newer]));
  render(<SubmissionHistory recent />);
  const region = await screen.findByRole('region', { name: 'Submission history' });
  expect(within(region).getAllByRole('article').map(card => card.getAttribute('aria-label'))).toEqual(['Newer task', 'Older manual']);
  expect(within(region).getByText('Manual')).toBeTruthy();
  expect(within(region).getByText('Automated Task')).toBeTruthy();
});

it('paginates the bounded receipt collection and resets the page on filtering', async () => {
  vi.mocked(executionApi.history).mockResolvedValue(reading(Array.from({ length: 14 }, (_, index) => receipt(String(index).padStart(2, '0'), `Release ${index}`, 'manual', 'completed'))));
  render(<SubmissionHistory />);
  await screen.findByText('Release 0');
  expect(screen.queryByText('Release 13')).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  expect(screen.getByText('Release 13')).toBeTruthy();
  expect(screen.queryByText('Release 0')).toBeNull();
  fireEvent.change(screen.getByLabelText('Search submissions'), { target: { value: 'Release 0' } });
  expect(screen.getByText('Release 0')).toBeTruthy();
  expect(screen.queryByText('Release 13')).toBeNull();
});

it('confirms only the selected removal, supports cancellation, and refreshes with filters preserved', async () => {
  const first = { ...receipt('one', 'Synthetic Movie', 'manual', 'completed'), canRemove: true };
  const second = {
    ...receipt('two', 'Synthetic Episode', 'task', 'completed'),
    canRemove: false,
    removalProtection: 'Protected recovery evidence',
  };
  vi.mocked(executionApi.history)
    .mockResolvedValueOnce(reading([first, second]))
    .mockResolvedValue(reading([second]));
  vi.mocked(executionApi.remove).mockResolvedValue();
  render(<SubmissionHistory />);
  await screen.findByText('Synthetic Movie');
  expect(
    (
      screen.getByRole('button', {
        name: 'Remove submission Synthetic Episode',
      }) as HTMLButtonElement
    ).disabled,
  ).toBe(true);
  expect(screen.getByText('Protected recovery evidence')).toBeTruthy();
  await userEvent.click(
    await screen.findByRole('button', { name: 'Remove submission Synthetic Movie' }),
  );
  expect(screen.getByRole('dialog', { name: 'Remove submission history record?' })).toBeTruthy();
  expect(
    screen.getByText(/torrent and downloaded files in Transmission remain untouched/),
  ).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Cancel' }));
  expect(executionApi.remove).not.toHaveBeenCalled();
  fireEvent.change(screen.getByLabelText('Search submissions'), {
    target: { value: 'Synthetic Movie' },
  });
  await userEvent.click(
    await screen.findByRole('button', { name: 'Remove submission Synthetic Movie' }),
  );
  await userEvent.click(screen.getByRole('button', { name: 'Remove permanently' }));
  expect(executionApi.remove).toHaveBeenCalledExactlyOnceWith('one');
  await screen.findByText('No submissions match these filters.');
  expect((screen.getByLabelText('Search submissions') as HTMLInputElement).value).toBe(
    'Synthetic Movie',
  );
  expect(executionApi.history).toHaveBeenCalledTimes(2);
});

it('prevents duplicate requests and refreshes on a backend conflict', async () => {
  let reject!: (reason: Error) => void;
  vi.mocked(executionApi.history).mockResolvedValue(reading([
    { ...receipt('one', 'Synthetic Movie', 'manual', 'completed'), canRemove: true },
  ]));
  vi.mocked(executionApi.remove).mockReturnValue(
    new Promise<void>((_resolve, failure) => {
      reject = failure;
    }),
  );
  render(<SubmissionHistory />);
  await screen.findByText('Synthetic Movie');
  await userEvent.click(
    await screen.findByRole('button', { name: 'Remove submission Synthetic Movie' }),
  );
  const confirm = screen.getByRole('button', { name: 'Remove permanently' });
  fireEvent.click(confirm);
  fireEvent.click(confirm);
  expect(executionApi.remove).toHaveBeenCalledTimes(1);
  expect((confirm as HTMLButtonElement).disabled).toBe(true);
  reject(new Error('Protected recovery evidence'));
  await screen.findByText('Protected recovery evidence');
  expect(executionApi.history).toHaveBeenCalledTimes(2);
});

const shaped = () =>
  productionShapedHistory().map((value) => submissionRecord(value as unknown as Submission));
const rejected: ContractDiagnostic[] = [
  {
    execution: 'exec-' + 'c'.repeat(32),
    entry: null,
    field: 'sourceGeneration',
    category: 'unsupported-format',
  },
  { execution: null, entry: 'E4', field: 'entries[].status', category: 'unsupported-value' },
];

it('shows the whole production-shaped history of manual and scheduled receipts', async () => {
  const items = shaped();
  const loaded = vi.fn();
  vi.mocked(executionApi.history).mockResolvedValue(reading(items));
  render(<SubmissionHistory onReading={loaded} />);
  const region = await screen.findByRole('region', { name: 'Submission history' });
  expect(within(region).getAllByRole('article')).toHaveLength(12);
  expect(screen.getByText('1–12 of 23')).toBeTruthy();
  expect(screen.queryByRole('status', { name: 'Submission history is incomplete' })).toBeNull();
  expect(screen.queryByText(/unavailable/)).toBeNull();
  expect(loaded).toHaveBeenLastCalledWith({ status: 'complete', items, readAt: expect.any(String) });
  // The newest receipts are the scheduled ones; their details open like any other.
  await userEvent.click(
    within(region).getAllByRole('button', { name: 'View submission synthetic_series_task' })[0],
  );
  const dialog = screen.getByRole('dialog', { name: 'Submission details' });
  expect(within(dialog).getAllByText(/Synthetic Feed Release 4\./).length).toBeGreaterThan(0);
});

it('shows readable receipts and reports the unreadable ones instead of omitting them', async () => {
  const items = shaped().slice(0, 21);
  const loaded = vi.fn();
  vi.mocked(executionApi.history).mockResolvedValue({ received: 23, items, rejected });
  render(<SubmissionHistory onReading={loaded} />);
  const warning = await screen.findByRole('status', { name: 'Submission history is incomplete' });
  expect(warning.textContent).toContain('Received 23 receipts: 21 readable, 2 could not be read.');
  expect(warning.textContent).toContain(
    'An unreadable receipt is not evidence that no submission occurred.',
  );
  expect(within(warning).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
    `Receipt exec-${'c'.repeat(32)}: field sourceGeneration has an unsupported format.`,
    'A receipt without a valid identifier, entry E4: field entries[].status has an unsupported value.',
  ]);
  const region = screen.getByRole('region', { name: 'Submission history' });
  expect(within(region).getAllByRole('article')).toHaveLength(12);
  expect(screen.getByText('1–12 of 21')).toBeTruthy();
  // No card, and so no removal, artwork or reconciliation control, exists for a rejected receipt.
  expect(within(region).queryByText(new RegExp('c'.repeat(32)))).toBeNull();
  expect(screen.queryByText(/Check your session/)).toBeNull();
  expect(loaded).toHaveBeenLastCalledWith({ status: 'incomplete', items, readAt: expect.any(String) });
});

it('never presents an entirely unreadable history as empty', async () => {
  vi.mocked(executionApi.history).mockResolvedValue({ received: 2, items: [], rejected });
  render(<SubmissionHistory />);
  const warning = await screen.findByRole('status', { name: 'Submission history is incomplete' });
  expect(warning.textContent).toContain('Received 2 receipts: 0 readable, 2 could not be read.');
  expect(screen.queryByText('No submissions recorded.')).toBeNull();
});

it('reports an incomplete history on the dashboard too', async () => {
  vi.mocked(executionApi.history).mockResolvedValue({
    received: 23,
    items: shaped().slice(0, 21),
    rejected,
  });
  render(<SubmissionHistory recent />);
  const region = await screen.findByRole('region', { name: 'Submission history' });
  expect(within(region).getAllByRole('article')).toHaveLength(5);
  expect(screen.getByRole('status', { name: 'Submission history is incomplete' })).toBeTruthy();
});

it.each<[string, ExecutionResponseError, string]>([
  [
    'authentication',
    new ExecutionResponseError('authentication', 401),
    'You are not signed in, or your session has ended. Sign in again.',
  ],
  [
    'authorization',
    new ExecutionResponseError('authorization', 403),
    'Your account is not authorized to read execution receipts.',
  ],
  ['network', new ExecutionResponseError('network', null), 'The server could not be reached.'],
  [
    'server',
    new ExecutionResponseError('server', 500),
    'The server failed while answering (HTTP 500). Try again later.',
  ],
  [
    'invalid JSON',
    new ExecutionResponseError('invalid-json', 200),
    'The server answered, but the answer is not valid JSON. This is not a sign-in problem.',
  ],
  [
    'contract',
    new ExecutionResponseError('contract', 200, {
      execution: null,
      entry: null,
      field: '(response)',
      category: 'missing-or-wrong-type',
    }),
    'Invalid execution response. The server answered, but not in the form this page expects: A receipt without a valid identifier: field (response) is missing or of the wrong type. This is not a sign-in problem.',
  ],
  ['cancelled', new ExecutionResponseError('cancelled', null), 'The request was cancelled.'],
])('presents a %s failure as such', async (_, failure, message) => {
  vi.mocked(executionApi.history).mockRejectedValue(failure);
  render(<SubmissionHistory />);
  await screen.findByText('Submission history unavailable. ' + message);
  expect(screen.queryByText('No submissions recorded.')).toBeNull();
  if (!['authentication'].includes(failure.kind))
    expect(screen.queryByText(/Check your session|Sign in again/)).toBeNull();
});

// ---------------------------------------------------------------- reading lifecycle (S9.1 Stage 8 final R4)

const two = () => shaped().slice(0, 2);
const lastState = (fn: ReturnType<typeof vi.fn>) => fn.mock.calls.at(-1)![0] as HistoryReadingState;
const removeButtons = () =>
  screen.getAllByRole('button', { name: /^Remove submission/ }) as HTMLButtonElement[];
function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((a, b) => {
    resolve = a;
    reject = b;
  });
  return { promise, resolve, reject };
}

it('reports the initial reading states: loading, then complete, incomplete or unavailable', async () => {
  const pending = deferred<HistoryReading>();
  vi.mocked(executionApi.history).mockReturnValueOnce(pending.promise);
  const state = vi.fn();
  render(<SubmissionHistory onReading={state} />);
  expect(lastState(state).status).toBe('loading');
  expect(screen.queryByText('No submissions recorded.')).toBeNull();
  await act(async () => pending.resolve(reading(two())));
  expect(lastState(state).status).toBe('complete');
  cleanup();
  vi.mocked(executionApi.history).mockRejectedValueOnce(new ExecutionResponseError('server', 503));
  render(<SubmissionHistory onReading={state} />);
  await screen.findByText(/The server failed while answering \(HTTP 503\)/);
  expect(lastState(state)).toEqual({ status: 'unavailable', items: [], readAt: null });
  expect(screen.queryByText('No submissions recorded.')).toBeNull();
  expect(screen.queryByRole('status', { name: 'Previous submission reading' })).toBeNull();
});

it.each<[string, ExecutionResponseError]>([
  ['HTTP 401', new ExecutionResponseError('authentication', 401)],
  ['HTTP 403', new ExecutionResponseError('authorization', 403)],
  ['a network failure', new ExecutionResponseError('network', null)],
  ['invalid JSON', new ExecutionResponseError('invalid-json', 200)],
  [
    'an invalid response contract',
    new ExecutionResponseError('contract', 200, {
      execution: null,
      entry: null,
      field: '(response)',
      category: 'missing-or-wrong-type',
    }),
  ],
  ['a cancelled request', new ExecutionResponseError('cancelled', null)],
])(
  'keeps the receipts of a successful reading as previous results after %s',
  async (_, failure) => {
    const items = two().map((r) => ({ ...r, canRemove: true }));
    const state = vi.fn();
    vi.mocked(executionApi.history)
      .mockResolvedValueOnce(reading(items))
      .mockRejectedValueOnce(failure);
    render(<SubmissionHistory onReading={state} />);
    await screen.findAllByRole('article');
    expect(removeButtons().every((b) => !b.disabled)).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Refresh submissions' }));
    const notice = await screen.findByRole('status', { name: 'Previous submission reading' });
    expect(notice.textContent).toContain('The latest reading failed');
    expect(notice.textContent).toContain('their current state is not verified');
    expect(screen.getByText('Submission history unavailable. ' + failure.message)).toBeTruthy();
    // The earlier receipts stay visible with their recorded status, and cannot be changed.
    expect(screen.getAllByRole('article')).toHaveLength(2);
    expect(removeButtons().every((b) => b.disabled)).toBe(true);
    expect(lastState(state)).toEqual({ status: 'previous', items, readAt: expect.any(String) });
    expect(screen.queryByText('No submissions recorded.')).toBeNull();
  },
);

it('moves between complete and partial readings and recovers after a failed refresh', async () => {
  const items = two();
  const state = vi.fn();
  vi.mocked(executionApi.history)
    .mockResolvedValueOnce(reading(items))
    .mockResolvedValueOnce({ received: 3, items, rejected: rejected.slice(0, 1) })
    .mockRejectedValueOnce(new ExecutionResponseError('network', null))
    .mockResolvedValueOnce(reading(items));
  render(<SubmissionHistory onReading={state} />);
  await screen.findAllByRole('article');
  expect(lastState(state).status).toBe('complete');
  const refresh = () => userEvent.click(screen.getByRole('button', { name: 'Refresh submissions' }));
  await refresh();
  await screen.findByRole('status', { name: 'Submission history is incomplete' });
  expect(lastState(state).status).toBe('incomplete');
  await refresh();
  await screen.findByRole('status', { name: 'Previous submission reading' });
  expect(lastState(state).status).toBe('previous');
  await refresh();
  await waitFor(() => expect(lastState(state).status).toBe('complete'));
  expect(screen.queryByRole('status', { name: 'Previous submission reading' })).toBeNull();
  expect(screen.queryByRole('status', { name: 'Submission history is incomplete' })).toBeNull();
  expect(screen.queryByText(/Submission history unavailable/)).toBeNull();
});

it('shows a refresh in progress without acting on the receipts being re-read', async () => {
  const items = two().map((r) => ({ ...r, canRemove: true }));
  const pending = deferred<HistoryReading>();
  const state = vi.fn();
  vi.mocked(executionApi.history).mockResolvedValueOnce(reading(items)).mockReturnValueOnce(pending.promise);
  render(<SubmissionHistory onReading={state} />);
  await screen.findAllByRole('article');
  await userEvent.click(screen.getByRole('button', { name: 'Refresh submissions' }));
  expect(lastState(state).status).toBe('refreshing');
  expect(removeButtons().every((b) => b.disabled)).toBe(true);
  await act(async () => pending.resolve(reading(items)));
  expect(lastState(state).status).toBe('complete');
  expect(removeButtons().every((b) => !b.disabled)).toBe(true);
});

it('never lets an obsolete answer replace a newer reading', async () => {
  const [first, second] = [deferred<HistoryReading>(), deferred<HistoryReading>()];
  const older = shaped().slice(0, 1);
  const newer = shaped().slice(5, 7);
  // These requests ignore cancellation, as a slow server answer would.
  vi.mocked(executionApi.history).mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
  const state = vi.fn();
  const view = render(<SubmissionHistory onReading={state} refreshKey={0} />);
  view.rerender(<SubmissionHistory onReading={state} refreshKey={1} />);
  await act(async () => second.resolve(reading(newer)));
  await act(async () => first.resolve(reading(older)));
  await act(async () => first.reject(new Error('late failure')));
  expect(lastState(state)).toEqual({ status: 'complete', items: newer, readAt: expect.any(String) });
  expect(screen.getAllByRole('article')).toHaveLength(2);
  expect(screen.queryByText(/Submission history unavailable/)).toBeNull();
});

it('closes the details of a receipt the latest reading could not read, with no action left', async () => {
  const items = two();
  const [kept, lost] = items;
  vi.mocked(executionApi.history)
    .mockResolvedValueOnce(reading(items))
    .mockResolvedValueOnce({
      received: 2,
      items: [kept],
      rejected: [{ execution: lost.id, entry: null, field: 'sourceGeneration', category: 'unsupported-format' }],
    });
  render(<SubmissionHistory />);
  await screen.findAllByRole('article');
  await userEvent.click(screen.getAllByRole('button', { name: `View submission ${lost.task}` }).at(-1)!);
  const dialog = screen.getByRole('dialog', { name: 'Submission details' });
  expect(within(dialog).getByRole('button', { name: 'Change artwork' })).toBeTruthy();
  // The history is read again while the dialog is open (the page refresh behind it).
  await act(async () => {
    fireEvent.click(screen.getByRole('button', { name: 'Refresh submissions', hidden: true }));
  });
  await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Submission details' })).toBeNull());
  expect(
    screen.getByText(`The receipt ${lost.id} could not be read in the latest reading. Its details and actions were closed; nothing was changed.`),
  ).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Change artwork' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Reconcile with Transmission' })).toBeNull();
});

it('keeps the received, readable and rejected counts accurate after a removal and refresh', async () => {
  const items = shaped().slice(0, 3).map((r) => ({ ...r, canRemove: true }));
  vi.mocked(executionApi.history)
    .mockResolvedValueOnce({ received: 4, items, rejected: rejected.slice(0, 1) })
    .mockResolvedValueOnce({ received: 3, items: items.slice(1), rejected: rejected.slice(0, 1) });
  vi.mocked(executionApi.remove).mockResolvedValue();
  render(<SubmissionHistory />);
  const warning = await screen.findByRole('status', { name: 'Submission history is incomplete' });
  expect(warning.textContent).toContain('Received 4 receipts: 3 readable, 1 could not be read.');
  await userEvent.click(removeButtons()[0]);
  await userEvent.click(screen.getByRole('button', { name: 'Remove permanently' }));
  await waitFor(() => expect(executionApi.history).toHaveBeenCalledTimes(2));
  await waitFor(() =>
    expect(
      screen.getByRole('status', { name: 'Submission history is incomplete' }).textContent,
    ).toContain('Received 3 receipts: 2 readable, 1 could not be read.'),
  );
});

// ---------------------------------------------------------------- production maintenance M1

const candidate = (id: string, status: string, decision = 'undecided') => ({
  id,
  title: `Candidate ${id}`,
  decision,
  status,
  reason: status === 'blocked' ? 'no-accepting-rule' : 'transmission-confirmed',
  attempts: 0,
  infoHash: null,
  torrentId: null,
  provenance: [],
});

it('M1: shows submission activity only; a task execution without any submission has no card', async () => {
  const blocked: Submission = {
    ...receipt('exec-' + 'b'.repeat(32), 'unused', 'task', 'completed'),
    task: 'movies_feed',
    entries: Array.from({ length: 5 }, (_, i) => candidate('E' + (i + 1), i % 2 ? 'skipped' : 'blocked')),
  };
  const mixed: Submission = {
    ...receipt('exec-' + 'm'.repeat(32), 'unused', 'task', 'completed'),
    task: 'series_feed',
    startedAt: '2026-10-29T12:00:00Z',
    entries: [
      candidate('E1', 'filtered-out', 'rejected'),
      candidate('E2', 'blocked'),
      { ...candidate('E3', 'submitted', 'accepted'), title: 'Wanted.Show.S02E08.1080p', attempts: 1 },
      { ...candidate('E4', 'already-present', 'accepted'), title: 'Wanted.Show.S02E09.1080p', attempts: 1 },
      { ...candidate('E5', 'failed', 'accepted'), title: 'Wanted.Show.S02E10.1080p', attempts: 1 },
      candidate('E6', 'eligible', 'accepted'),
    ],
  };
  const loaded = vi.fn();
  vi.mocked(executionApi.history).mockResolvedValue(reading([blocked, mixed]));
  render(<SubmissionHistory onReading={loaded} />);
  const region = await screen.findByRole('region', { name: 'Submission history' });
  const cards = within(region).getAllByRole('article');
  // One card: the mixed receipt, titled by its first submission entry.
  expect(cards).toHaveLength(1);
  expect(cards[0].getAttribute('aria-label')).toBe('Wanted.Show.S02E08.1080p');
  expect(within(region).queryByText(/Candidate E/)).toBeNull();
  await userEvent.click(within(cards[0]).getByRole('button', { name: 'View submission series_feed' }));
  const dialog = screen.getByRole('dialog', { name: 'Submission details' });
  for (const title of ['Wanted.Show.S02E08.1080p', 'Wanted.Show.S02E09.1080p', 'Wanted.Show.S02E10.1080p'])
    expect(within(dialog).getByText(title)).toBeTruthy();
  expect(within(dialog).queryByText(/Candidate E/)).toBeNull();
  // The complete receipts still reach the Dashboard; nothing is changed in them.
  expect(lastState(loaded).items).toEqual([blocked, mixed]);
  expect(lastState(loaded).items[1].entries).toHaveLength(6);
});

it('M1: a receipt that requires reconciliation stays visible, and an empty activity is not an unavailable history', async () => {
  const uncertain: Submission = {
    ...receipt('exec-' + 'u'.repeat(32), 'unused', 'task', 'reconciliation-required'),
    entries: [candidate('E1', 'blocked')],
  };
  vi.mocked(executionApi.history).mockResolvedValue(reading([uncertain]));
  render(<SubmissionHistory />);
  const region = await screen.findByRole('region', { name: 'Submission history' });
  expect(within(region).getAllByRole('article')).toHaveLength(1);
  cleanup();
  vi.mocked(executionApi.history).mockResolvedValue(
    reading([{ ...uncertain, status: 'completed' }]),
  );
  render(<SubmissionHistory />);
  expect(await screen.findByText('No submissions recorded.')).toBeTruthy();
  expect(screen.queryByText(/unavailable/)).toBeNull();
});
