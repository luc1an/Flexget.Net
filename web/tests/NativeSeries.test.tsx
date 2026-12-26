import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import NativeSeries from '../src/HistoryDiagnostics';
import {
  allCapabilities,
  fail,
  fakeServer,
  ok,
  overview,
  overviewRows,
  registrationPreview,
} from './native-series-fixtures';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const capabilities = 'GET /api/management/native-series/capabilities';
const references = 'GET /api/management/native-series/references';
const show = () =>
  render(
    <MemoryRouter initialEntries={['/native-series']}>
      <Routes>
        <Route path="/native-series" element={<NativeSeries />} />
        <Route path="/series/:id/history" element={<p>Detail opened</p>} />
      </Routes>
    </MemoryRouter>,
  );

it('shows every configured series with the denominator, overlapping counts and unassessed qualification', async () => {
  fakeServer({ [capabilities]: ok(allCapabilities), [references]: ok(overview()) });
  show();
  const table = await screen.findByRole('table', { name: 'History diagnostics' });
  expect(within(table).getAllByRole('row')).toHaveLength(overviewRows.length + 1);
  expect(screen.getByText(/Series 1 to 5 of 5 matching “All configured series”; 5 series in all\. 0 active filters/)).toBeTruthy();
  // Runtime qualification indicators are removed; historical counts remain.
  const summary = screen.getByLabelText('Overview summary');
  expect(within(summary).getAllByRole('term').map((t) => t.textContent)).toEqual([
    'Configured series',
    'Missing identities',
    'Applicable historical references',
    'Unsupported or incomplete history',
    'References requiring review',
    'Evidence unavailable',
  ]);
  const secondary = screen.getByLabelText('Secondary overview counts');
  expect(screen.queryByText('Qualified series')).toBeNull();
  // Provenance and applicability are counted apart; no "verified imported" count implies applicability.
  expect(within(secondary).getByText('Imported histories')).toBeTruthy();
  expect(within(secondary).getByText('Imported histories that apply')).toBeTruthy();
  expect(within(secondary).getByText('Imported histories that do not apply')).toBeTruthy();
  expect(screen.queryByText(/Verified imported/)).toBeNull();
  // A missing identity stays in with its gap and the supported action.
  expect(within(table).getByText('Example Missing')).toBeTruthy();
  expect(within(table).getByText('Missing identity')).toBeTruthy();
  expect(within(table).getByText('native identity missing')).toBeTruthy();
  expect(within(table).getByRole('button', { name: 'Register…' })).toBeTruthy();
  expect(within(table).getByText('Unsupported history')).toBeTruthy();
  expect(within(table).getByText('No longer configured')).toBeTruthy();
  // Nothing here can activate native acceptance.
  expect(screen.queryByRole('button', { name: /activ/i })).toBeNull();
  expect(screen.getByText(/do not prove a download completed or authorize execution/)).toBeTruthy();
});

it('sends search, filters and pages to the server and resets the page', async () => {
  const server = fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: (call) => ok(overview(overviewRows, { filtered: 60, page: Number(new URL('http://x' + call.path).searchParams.get('page')) })),
  });
  show();
  await screen.findByRole('table', { name: 'History diagnostics' });
  await userEvent.click(screen.getByRole('button', { name: 'Next' }));
  await waitFor(() => expect(server.calls.at(-1)!.path).toContain('page=2'));
  await userEvent.click(screen.getByRole('combobox', { name: 'Show' }));
  await userEvent.click(screen.getByRole('option', { name: 'Missing native identity' }));
  await waitFor(() => expect(server.calls.at(-1)!.path).toContain('page=1&perPage=25&filter=missing-identity'));
  await userEvent.type(screen.getByRole('textbox', { name: 'Search series' }), 'seq');
  await waitFor(() => expect(server.calls.at(-1)!.path).toContain('query=seq'));
  expect(await screen.findByText(/2 active filters/)).toBeTruthy();
});

it('reports unreadable configuration and unavailable evidence as unknown, never as an empty library', async () => {
  fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: ok(overview(overviewRows.slice(0, 1), { configuration: 'unavailable', summary: { ...overview().summary, configured: null } })),
  });
  show();
  expect(await screen.findByText(/configuration cannot be read.*This is not an empty library/)).toBeTruthy();
  expect(within(screen.getByLabelText('Overview summary')).getAllByText('unknown').length).toBeGreaterThan(0);
  cleanup();
  fakeServer({ [capabilities]: ok(allCapabilities), [references]: fail(503, 'overview-unavailable') });
  show();
  expect(await screen.findByText(/Evidence unavailable\./)).toBeTruthy();
  expect(screen.getByText(/unavailable, not empty/)).toBeTruthy();
  expect(screen.queryByText(/sign in/i)).toBeNull();
  expect(screen.queryByRole('table')).toBeNull();
});

it('distinguishes an authorization refusal from a session problem and keeps registration for import operators', async () => {
  const server = fakeServer({
    [capabilities]: ok({ ...allCapabilities, recoveryOperator: false }),
    [references]: fail(403),
  });
  show();
  expect(await screen.findByText(/read by listed recovery operators\. Your account is not one\. As a series import operator/)).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Register a configured series…' })).toBeTruthy();
  // The overview is not requested at all without the recovery operator policy.
  expect(server.calls.some((c) => c.path.startsWith('/api/management/native-series/references'))).toBe(false);
  cleanup();
  fakeServer({ [capabilities]: ok({ ...allCapabilities, seriesImportOperator: false }), [references]: fail(403) });
  show();
  expect(await screen.findByText('Not authorized.')).toBeTruthy();
  expect(screen.queryByText(/sign in again/i)).toBeNull();
  expect(screen.queryByRole('button', { name: 'Register…' })).toBeNull();
});

it('registers an identity only after explicit confirmation, once, and says a reused identity is not a second one', async () => {
  let resolve: (value: Response) => void = () => {};
  const server = fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: ok(overview()),
    'GET /api/management/native-series/registration': ok(registrationPreview),
  });
  const original = server.fetch.getMockImplementation()!;
  server.fetch.mockImplementation(async (input, init) =>
    init?.method === 'POST' && String(input).endsWith('/registration')
      ? new Promise<Response>((r) => (resolve = r))
      : original(input, init),
  );
  show();
  await userEvent.click(await screen.findByRole('button', { name: 'Register…' }));
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('Named by: tv, tv-hd')).toBeTruthy();
  expect(within(dialog).getByText('Alternate names declared: Example Missing US')).toBeTruthy();
  expect(within(dialog).getByText(/does not establish historical coverage \(not even empty coverage\)/)).toBeTruthy();
  const register = within(dialog).getByRole('button', { name: 'Register identity' });
  expect((register as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(within(dialog).getByRole('checkbox', { name: /identity only/ }));
  await userEvent.click(register);
  // While the request is active the button is disabled, and even a forced second click sends nothing.
  const active = within(dialog).getByRole('button', { name: 'Registering…' }) as HTMLButtonElement;
  expect(active.disabled).toBe(true);
  fireEvent.click(active);
  const posts = () => server.fetch.mock.calls.filter(([, init]) => init?.method === 'POST');
  await waitFor(() => expect(posts()).toHaveLength(1));
  resolve(
    new Response(
      JSON.stringify({ seriesId: 'NS-example-missing', reused: true, lifecycle: 'discovered', historyState: 'none', identification: 'auto', origin: 'configuration', historicalCompletenessChanged: false }),
    ),
  );
  expect(await within(dialog).findByText(/existing native identity was reused; no second identity was created/)).toBeTruthy();
  expect(within(dialog).getByText(/No baseline or historical coverage follows/)).toBeTruthy();
  expect(posts()).toHaveLength(1);
  expect(JSON.parse(String(posts()[0][1]!.body))).toEqual({ name: 'Example Missing', configurationDigest: 'c'.repeat(64), confirm: true });
});

it('a stale registration preview is read again and never confirmed with the new digest by itself', async () => {
  const server = fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: ok(overview()),
    'GET /api/management/native-series/registration': ok(registrationPreview),
    'POST /api/management/native-series/registration': fail(409, 'native-registration-configuration-stale'),
  });
  show();
  await userEvent.click(await screen.findByRole('button', { name: 'Register…' }));
  const dialog = await screen.findByRole('dialog');
  await userEvent.click(await within(dialog).findByRole('checkbox', { name: /identity only/ }));
  await userEvent.click(within(dialog).getByRole('button', { name: 'Register identity' }));
  expect(await within(dialog).findByText(/configuration changed after the registration preview/)).toBeTruthy();
  expect((within(dialog).getByRole('button', { name: 'Register identity' }) as HTMLButtonElement).disabled).toBe(true);
  await userEvent.click(within(dialog).getByRole('button', { name: 'Read the preview again' }));
  await waitFor(() => expect(server.calls.filter((c) => c.path === '/api/management/native-series/registration' && c.method === 'GET')).toHaveLength(2));
  // The acknowledgement is asked again; nothing was sent with the new preview.
  expect((within(dialog).getByRole('checkbox', { name: /identity only/ }) as HTMLInputElement).checked).toBe(false);
  expect(server.posts('/api/management/native-series/registration')).toHaveLength(1);
});

it('navigates to the detail of a registered series and links the related workspaces', async () => {
  fakeServer({ [capabilities]: ok(allCapabilities), [references]: ok(overview()) });
  show();
  await screen.findByRole('table', { name: 'History diagnostics' });
  const nav = screen.getByRole('navigation', { name: 'Related workspaces' });
  for (const [name, href] of [
    ['Acquisition recovery', '/settings/recovery'],
  ])
    expect(within(nav).getByRole('link', { name }).getAttribute('href')).toBe(href);
  await userEvent.click(screen.getByRole('button', { name: 'Open Example Sequence' }));
  expect(await screen.findByText('Detail opened')).toBeTruthy();
});

// ---------------------------------------------------------------- S9.1 Stage 8 final R1

it('R1: a consistency refusal is told apart, keeps the previous rows marked as previous, offers no action from them and recovers on reading again', async () => {
  let reads = 0;
  const server = fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: () => {
      reads++;
      return reads === 2
        ? { status: 409, body: { error: 'overview-evidence-changed', changed: ['configuration', 'content-read-during-change', 'C:/not a name'] } }
        : ok(overview());
    },
  });
  show();
  const table = await screen.findByRole('table', { name: 'History diagnostics' });
  expect(within(table).getByRole('button', { name: 'Register…' })).toBeTruthy();
  await userEvent.click(screen.getAllByRole('button', { name: 'Read again' })[0]);
  expect(await screen.findByText('Changed meanwhile.')).toBeTruthy();
  expect(screen.getByText(/An input of the overview changed while it was assembled\. Nothing of that reading is shown/)).toBeTruthy();
  // Inputs by name only; anything that is not a name is not repeated.
  expect(screen.getByText('Changed while it was read: the configuration, a file read while it was changing.')).toBeTruthy();
  expect(screen.queryByText(/not a name/)).toBeNull();
  // Not a sign-in, authorization, network, contract, unavailable or limit failure.
  expect(screen.queryByText(/Not signed in|Not authorized|No connection|Unexpected answer|Evidence unavailable\.|Resource limit/)).toBeNull();
  const notice = screen.getByRole('status', { name: 'Previous reading' });
  expect(notice.textContent).toMatch(/results of the previous reading.*not the current assessed evidence, and no action is offered/);
  const previousTable = screen.getByRole('table', { name: 'History diagnostics' });
  expect(within(previousTable).queryByRole('button', { name: 'Register…' })).toBeNull();
  expect(within(previousTable).getAllByText('From the previous reading; read again for current guidance').length).toBe(overviewRows.length);
  // Only reads: nothing was mutated, and nothing is read again by itself.
  expect(server.calls.filter((c) => c.method !== 'GET')).toHaveLength(0);
  expect(reads).toBe(2);
  await userEvent.click(screen.getAllByRole('button', { name: 'Read again' })[0]);
  await waitFor(() => expect(screen.queryByRole('status', { name: 'Previous reading' })).toBeNull());
  expect(screen.queryByText('Changed meanwhile.')).toBeNull();
  expect(within(screen.getByRole('table', { name: 'History diagnostics' })).getByRole('button', { name: 'Register…' })).toBeTruthy();
});

it('R1: a refusal of other parameters never shows another reading’s rows', async () => {
  fakeServer({
    [capabilities]: ok(allCapabilities),
    [references]: (call) =>
      call.path.includes('filter=unsupported')
        ? { status: 409, body: { error: 'overview-evidence-changed', changed: ['python-source'] } }
        : ok(overview()),
  });
  show();
  await screen.findByRole('table', { name: 'History diagnostics' });
  fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Show' }));
  fireEvent.click(screen.getByRole('option', { name: 'Unsupported history' }));
  expect(await screen.findByText('Changed while it was read: the Python source.')).toBeTruthy();
  expect(screen.queryByRole('table', { name: 'History diagnostics' })).toBeNull();
  expect(screen.queryByRole('status', { name: 'Previous reading' })).toBeNull();
});
