import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import NativeSeriesDetail, { nextActionFor } from '../src/SeriesHistory';
import { cutoffInstant, knowledgeStatement } from '../src/BaselineWorkflow';
import { canonicalIdentifier } from '../src/releaseIdentifiers';
import {
  type Route as FakeRoute,
  allCapabilities,
  baselineEvidence,
  fail,
  fakeServer,
  freshEvidence,
  ok,
  preview,
  reconciliationView,
  reference,
  sequenceEvidence,
  sequenceRepresentation,
} from './native-series-fixtures';

const consoleSpies: ReturnType<typeof vi.spyOn>[] = [];
beforeEach(() => {
  // No evidence, attestation or credential is written to browser logs or storage.
  for (const method of ['log', 'info', 'warn', 'error', 'debug'] as const)
    consoleSpies.push(vi.spyOn(console, method));
  vi.spyOn(Storage.prototype, 'setItem');
});
afterEach(() => {
  // Clean up first, so a failed assertion below never leaks this page into the next test.
  cleanup();
  vi.unstubAllGlobals();
  const logged = consoleSpies.splice(0).flatMap((spy) => spy.mock.calls);
  const stored = vi.mocked(Storage.prototype.setItem).mock.calls.length;
  vi.restoreAllMocks();
  expect(logged).toEqual([]);
  expect(stored).toBe(0);
});
// The long guided workflows open many menus; each has its own budget instead of a global change.
// The budget of the five tests that fill every coverage channel (50 to 90 form operations each).
// Measured (S9.1 Stage 8 final R5): 15-25 s alone and above 30 s in the full suite with two
// workers; of an 18 s six-channel fill, React rendering is 2.4 s and the rest is jsdom's fixed cost
// per operation on this page (event dispatch, MUI menus, layout reads), after the measured
// product re-render costs were corrected. 60 s keeps twice the observed worst case.
const workflow = 60_000;
/** Opens a menu and picks an option with direct events: the same handlers, without pointer simulation. */
function choose(scope: HTMLElement, label: string, option: string) {
  // Label and text lookups: role queries compute styles for every candidate, which in jsdom
  // costs about 100 ms per query on these forms (S9.1 Stage 8 final R5). Closed menus stay
  // mounted in jsdom, so the newest option of that name is the one of the open menu.
  fireEvent.mouseDown(
    within(scope).getAllByLabelText(label).find((e) => e.getAttribute('role') === 'combobox')!,
  );
  fireEvent.click(screen.getAllByText(option, { selector: '[role="option"]' }).at(-1)!);
}

const api = '/api/management/native-series';
const show = (id: string, tab = 'overview') =>
  render(
    <MemoryRouter initialEntries={[`/native-series/${id}?tab=${tab}`]}>
      <Routes>
        <Route path="/native-series/:id" element={<NativeSeriesDetail />} />
      </Routes>
    </MemoryRouter>,
  );
const routes = (
  id: string,
  evidence: object,
  descriptor: object,
  extra: Record<string, FakeRoute> = {},
) => ({
  [`GET ${api}/capabilities`]: ok(allCapabilities),
  [`GET ${api}/${id}/evidence`]: ok(evidence),
  [`GET ${api}/${id}/reference`]: ok({
    owner: 'owner',
    seriesId: id,
    revisionToken: 't'.repeat(64),
    evidenceDigest: null,
    generation: null,
    auditId: null,
    requiredAttributes: ['episode', 'quality'],
    ...descriptor,
  }),
  ...extra,
});

it('keeps identity, history, ordered evidence, qualification and authority apart and offers no activation', async () => {
  fakeServer(
    routes(
      'NS-example-fresh',
      freshEvidence,
      reference('incomplete', 'unavailable', { refusal: 'history-not-established' }),
    ),
  );
  show('NS-example-fresh');
  const table = await screen.findByRole('table', { name: 'What is and is not established' });
  expect(within(table).getByText('Identity registration')).toBeTruthy();
  expect(within(table).getByText('No history')).toBeTruthy();
  expect(within(table).queryByText(/Qualification/)).toBeNull();
  expect(within(table).getByText('Decided by the installation, not per series.')).toBeTruthy();
  expect(screen.getByText('Establish history')).toBeTruthy();
  expect(screen.queryByRole('button', { name: /activat/i })).toBeNull();
});

it('scenario B: shows retained activity separately, never as a completed download, and keeps it after the baseline', async () => {
  fakeServer(routes('NS-example-fresh', freshEvidence, reference('incomplete', 'unavailable')));
  show('NS-example-fresh', 'evidence');
  expect(
    await screen.findByText(/Confirmed handoff \(not a completed download\): S01E07/),
  ).toBeTruthy();
  expect(
    screen.getByText(
      /A confirmed handoff means Transmission accepted the torrent\. It is not a completed download\./,
    ),
  ).toBeTruthy();
  expect(screen.getByText(/Sequence 3: S01E07/)).toBeTruthy();
  expect(screen.getByText(/reservations 1/)).toBeTruthy();
});

it('scenario C: an unsupported sequence keeps its gaps, its receipt apart, and refuses a fabricated mapping', async () => {
  const server = fakeServer(
    routes(
      'NS-example-sequence',
      sequenceEvidence,
      reference('unsupported', 'unsupported', { refusal: 'history-unsupported' }),
      {
        'GET /api/management/historical-reconciliation/NS-example-sequence/representation?page=1&perPage=25':
          ok(sequenceRepresentation),
        'POST /api/management/historical-reconciliation/preview': (call: {
          body: { mappings: { interpretation: string }[] };
        }) =>
          ok(
            call.body.mappings[0].interpretation === 'episode'
              ? reconciliationView('mapping-insufficient', false, [
                  {
                    sourceRowId: 900,
                    interpretation: 'episode',
                    episode: '7',
                    outcome: 'mapping-insufficient',
                    unknown: [],
                    reasons: ['source-identity-differs'],
                  },
                ])
              : reconciliationView('placeholder-accounted', true, [
                  {
                    sourceRowId: 900,
                    interpretation: 'not-an-acquisition',
                    episode: null,
                    outcome: 'placeholder-accounted',
                    unknown: [],
                    reasons: ['no-release-rows-in-original-source'],
                  },
                ]),
          ),
      } as never,
    ),
  );
  show('NS-example-sequence', 'evidence');
  // The manual receipt stays a separate candidate with unknown release attributes.
  expect(
    await screen.findByText(
      /exec-fixture-manual\/E1 .* classified S01E07; release identity unverified; quality unknown; proper count unknown; discovery order unknown/,
    ),
  ).toBeTruthy();
  await userEvent.click(screen.getByRole('tab', { name: 'Unsupported history' }));
  const rows = await screen.findByRole('table', { name: 'Original episode rows' });
  expect(within(rows).getByText('900')).toBeTruthy();
  expect(within(rows).getByText('sequence')).toBeTruthy();
  expect(within(rows).getByText('none')).toBeTruthy();
  expect(screen.getByText('1 original episode rows with 0 original release rows')).toBeTruthy();
  // The receipt's episode is no number of this series, and another number is refused by the server.
  await userEvent.click(screen.getByRole('combobox', { name: 'Interpretation' }));
  await userEvent.click(screen.getByRole('option', { name: 'Canonical number' }));
  await userEvent.type(screen.getByRole('textbox', { name: 'Number' }), 'S01E07');
  await userEvent.type(
    screen.getByRole('textbox', { name: 'Basis' }),
    'Manual receipt classification',
  );
  await userEvent.type(
    screen.getByRole('textbox', { name: 'Reason for this reconciliation' }),
    'Synthetic review',
  );
  const ask = screen.getByRole('button', { name: 'Preview' }) as HTMLButtonElement;
  expect(ask.disabled).toBe(true);
  await userEvent.clear(screen.getByRole('textbox', { name: 'Number' }));
  await userEvent.type(screen.getByRole('textbox', { name: 'Number' }), '7');
  await userEvent.click(ask);
  const view = await screen.findByLabelText('Reconciliation preview');
  expect(within(view).getAllByText('Mapping insufficient').length).toBeGreaterThan(0);
  expect(within(view).getByText(/source identity differs/)).toBeTruthy();
  expect(within(view).getByText(/episode Number 7/i)).toBeTruthy();
  expect(within(view).getByText(/Not confirmable.*nothing is fabricated/)).toBeTruthy();
  expect(within(view).queryByRole('button', { name: 'Record reconciliation' })).toBeNull();
  expect(server.posts('/api/management/historical-reconciliation/confirm')).toHaveLength(0);
  // No qualification is promoted by any of this.
  await userEvent.click(screen.getByRole('tab', { name: 'Historical reference' }));
  expect(screen.queryByText('Qualification eligibility')).toBeNull();
});

it('a supported interpretation is confirmed once with the exact previewed proposal and leaves the history state unchanged', async () => {
  const server = fakeServer(
    routes('NS-example-sequence', sequenceEvidence, reference('unsupported', 'unsupported'), {
      'GET /api/management/historical-reconciliation/NS-example-sequence/representation?page=1&perPage=25':
        ok(sequenceRepresentation),
      'POST /api/management/historical-reconciliation/preview': ok(
        reconciliationView('placeholder-accounted', true, [
          {
            sourceRowId: 900,
            interpretation: 'not-an-acquisition',
            episode: null,
            outcome: 'placeholder-accounted',
            unknown: [],
            reasons: [],
          },
        ]),
      ),
      'POST /api/management/historical-reconciliation/confirm': ok({
        reconciliationId: 'HR1',
        repeated: false,
        outcome: 'placeholder-accounted',
        historyEffect: 'history-state-unchanged',
      }),
    }),
  );
  show('NS-example-sequence', 'reconciliation');
  await userEvent.click(await screen.findByRole('combobox', { name: 'Interpretation' }));
  await userEvent.click(screen.getByRole('option', { name: 'Not an acquisition' }));
  await userEvent.type(
    screen.getByRole('textbox', { name: 'Basis' }),
    'The placeholder has no release rows',
  );
  await userEvent.type(
    screen.getByRole('textbox', { name: 'Reason for this reconciliation' }),
    'Synthetic review',
  );
  await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
  await userEvent.click(
    await screen.findByRole('checkbox', { name: /history state stays unchanged/ }),
  );
  await userEvent.click(screen.getByRole('button', { name: 'Record reconciliation' }));
  expect(
    await screen.findByText(/history state is unchanged; this does not establish ordered release history/),
  ).toBeTruthy();
  const [previewed] = server.posts('/api/management/historical-reconciliation/preview');
  const [confirmed] = server.posts('/api/management/historical-reconciliation/confirm');
  expect((confirmed.body as { proposal: unknown }).proposal).toEqual(previewed.body);
  expect((confirmed.body as { revision: string }).revision).toBe('v'.repeat(64));
});

it('scenario D: the chain keeps every member and challenge, and supersession needs a fresh eligible preview', async () => {
  fakeServer(
    routes(
      'NS-example-baseline',
      baselineEvidence,
      reference('inapplicable', 'baseline-inapplicable', { refusal: 'baseline-inapplicable' }),
    ),
  );
  show('NS-example-baseline', 'baselines');
  const members = await screen.findAllByRole('listitem');
  expect(members).toHaveLength(2);
  expect(within(members[0]).getByText(/Superseded \(kept, never current again\)/)).toBeTruthy();
  expect(within(members[0]).getByText(/Challenges: baseline context changed/)).toBeTruthy();
  expect(within(members[1]).getByText('Current member')).toBeTruthy();
  expect(within(members[1]).getByText(/replaces HB1/)).toBeTruthy();
  expect(
    within(members[1]).getByText(
      /Resolved challenges baseline context changed by: Reviewed the changed configuration/,
    ),
  ).toBeTruthy();
  expect(screen.getByText('Inapplicable: a challenge is recorded')).toBeTruthy();
  // Reassessment is not a read: it needs its own explicit acknowledgement.
  expect((screen.getByRole('button', { name: 'Reassess' }) as HTMLButtonElement).disabled).toBe(
    true,
  );
  await userEvent.click(screen.getByRole('button', { name: 'Supersede the challenged baseline…' }));
  expect(
    screen.getByRole('textbox', {
      name: /How the replacement resolves “sources activation review required”/,
    }),
  ).toBeTruthy();
  expect(
    screen.getByText(
      /the server decides after a complete fresh assessment whether the same interpretation may be re-established/,
    ),
  ).toBeTruthy();
});

it(
  'the baseline workflow preselects nothing, sends no statement unless made, and binds confirmation to the preview',
  async () => {
    let attempts = 0;
    const server = fakeServer(
      routes('NS-example-fresh', freshEvidence, reference('incomplete', 'unavailable'), {
        'POST /api/management/native-baselines/preview': (call: {
          body: { coverage: { statement: string }[] };
        }) => ok(call.body.coverage.every((c) => c.statement) ? preview(true) : preview(false)),
        'POST /api/management/native-baselines/confirm': () => {
          attempts++;
          return fail(503, 'baseline-unavailable');
        },
      } as never),
    );
    show('NS-example-fresh', 'baselines');
    await userEvent.click(
      await screen.findByRole('button', { name: 'Establish an audited baseline…' }),
    );
    // No disposition or availability is preselected and no attestation is checked.
    for (const select of screen.getAllByRole('combobox', { name: 'Coverage disposition' }))
      expect(select.textContent).not.toMatch(/\w/);
    for (const box of screen.queryAllByRole('checkbox'))
      expect((box as HTMLInputElement).checked).toBe(false);
    expect((screen.getByRole('button', { name: 'Preview' }) as HTMLButtonElement).disabled).toBe(
      true,
    );
    fireEvent.change(screen.getByLabelText('Cutoff'), { target: { value: '2026-01-01T00:00' } });
    choose(document.body, 'Read the cutoff as', 'UTC');
    expect(
      screen.getByText(
        /Sent to the server as 2026-01-01T00:00:00.000Z\. The baseline concerns acquisitions strictly before this instant/,
      ),
    ).toBeTruthy();
    const fieldsets = screen.getAllByRole('group');
    for (const fieldset of fieldsets) {
      choose(fieldset, 'Coverage disposition', 'Operator attested coverage');
      choose(fieldset, 'Historical availability', 'Available now');
      fireEvent.change(within(fieldset).getByLabelText('Applicable scope'), {
        target: { value: 'All names' },
      });
      fireEvent.change(
        within(fieldset).getByLabelText(/Reviewed evidence references/),
        { target: { value: 'ref-1' } },
      );
      fireEvent.change(within(fieldset).getByLabelText('Basis of your knowledge'), {
        target: { value: 'Reviewed' },
      });
    }
    fireEvent.change(screen.getByRole('textbox', { name: 'Reason for this baseline' }), {
      target: { value: 'Synthetic' },
    });
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    // Without the statement made, nothing was sent on the operator's behalf and the server refuses.
    const first = server.posts('/api/management/native-baselines/preview')[0].body as {
      coverage: { statement: string; sufficientKnowledge: boolean }[];
    };
    expect(first.coverage.every((c) => c.statement === '' && !c.sufficientKnowledge)).toBe(true);
    expect(
      await screen.findByText(
        /Refused: operator knowledge insufficient\. A refused preview cannot be confirmed/,
      ),
    ).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Confirm baseline' })).toBeNull();
    for (const fieldset of fieldsets) {
      fireEvent.click(
        within(fieldset).getByLabelText('I make this statement for this channel.'),
      );
      fireEvent.click(
        within(fieldset).getByLabelText('I have sufficient knowledge of this channel.'),
      );
    }
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const second = server.posts('/api/management/native-baselines/preview')[1].body as {
      coverage: { statement: string }[];
    };
    expect(second.coverage.every((c) => c.statement === knowledgeStatement)).toBe(true);
    expect(await screen.findByText(/Eligible: the server found no refusal/)).toBeTruthy();
    // Changing an input invalidates the displayed preview.
    fireEvent.change(screen.getByRole('textbox', { name: 'Reason for this baseline' }), {
      target: { value: 'Synthetic, changed' },
    });
    expect(screen.getByText(/An input changed after this preview/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Confirm baseline' })).toBeNull();
    fireEvent.change(screen.getByRole('textbox', { name: 'Reason for this baseline' }), {
      target: { value: 'Synthetic' },
    });
    await userEvent.click(
      screen.getByRole('checkbox', {
        name: /I confirm this audited baseline exactly as previewed/,
      }),
    );
    await userEvent.click(screen.getByRole('button', { name: 'Confirm baseline' }));
    // A server error after confirmation leaves the outcome unknown: no retry, no new preview.
    expect(
      await screen.findByText(/may or may not have been recorded\. Do not assume nothing happened/),
    ).toBeTruthy();
    expect(
      (screen.getByRole('button', { name: 'Confirm baseline' }) as HTMLButtonElement).disabled,
    ).toBe(true);
    expect(attempts).toBe(1);
    const confirmed = server.posts('/api/management/native-baselines/confirm')[0].body as {
      proposal: unknown;
      revision: string;
      requestId: string;
      confirm: boolean;
    };
    expect(confirmed.proposal).toEqual(
      server.posts('/api/management/native-baselines/preview')[1].body,
    );
    expect(confirmed.revision).toBe('e'.repeat(64));
    expect(confirmed.requestId).toMatch(/^baseline-/);
    expect(server.calls.filter((c) => c.path.endsWith('/evidence'))).toHaveLength(1);
    await userEvent.click(screen.getByRole('button', { name: 'Read the current state' }));
    // The authoritative state is read again; the preview is gone and must be made anew.
    await waitFor(() =>
      expect(server.calls.filter((c) => c.path.endsWith('/evidence'))).toHaveLength(2),
    );
    expect(attempts).toBe(1);
  },
  workflow,
);

it(
  'a stale baseline preview cannot be confirmed and is not replaced silently',
  async () => {
    const server = fakeServer(
      routes(
        'NS-example-baseline',
        baselineEvidence,
        reference('inapplicable', 'baseline-inapplicable'),
        {
          'POST /api/management/native-baselines/supersession/preview': ok(
            preview(true, {
              supersedes: 'HS2',
              supersededInvalidations: ['sources-activation-review-required'],
            }),
          ),
          'POST /api/management/native-baselines/supersession/confirm': fail(
            409,
            'supersession-evidence-stale',
          ),
        } as never,
      ),
    );
    show('NS-example-baseline', 'baselines');
    await userEvent.click(
      await screen.findByRole('button', { name: 'Supersede the challenged baseline…' }),
    );
    fireEvent.change(screen.getByRole('textbox', { name: /How the replacement resolves/ }), {
      target: { value: 'Reviewed' },
    });
    fireEvent.change(screen.getByRole('textbox', { name: 'Reason for the replacement' }), {
      target: { value: 'Synthetic' },
    });
    fireEvent.change(screen.getByLabelText('Cutoff'), { target: { value: '2026-01-01T00:00' } });
    for (const fieldset of screen.getAllByRole('group')) {
      choose(fieldset, 'Coverage disposition', 'Operator attested: not applicable');
      choose(fieldset, 'Historical availability', 'Not applicable to this series');
      fireEvent.change(within(fieldset).getByLabelText('Applicable scope'), {
        target: { value: 'All names' },
      });
      fireEvent.change(
        within(fieldset).getByLabelText(/Reviewed evidence references/),
        { target: { value: 'ref-1' } },
      );
    }
    fireEvent.change(screen.getByRole('textbox', { name: 'Reason for this baseline' }), {
      target: { value: 'Synthetic' },
    });
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    await userEvent.click(await screen.findByRole('checkbox', { name: /exactly as previewed/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Confirm supersession' }));
    expect(
      await screen.findByText(/evidence or the baseline chain changed after the preview/),
    ).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Confirm supersession' })).toBeNull();
    expect(server.posts('/api/management/native-baselines/supersession/preview')).toHaveLength(1);
    expect(server.posts('/api/management/native-baselines/supersession/confirm')).toHaveLength(1);
  },
  workflow,
);

it('external evidence keeps filesystem presence, attestation and unknown attributes apart and keeps every status', async () => {
  const evidence = {
    ...sequenceEvidence,
    externalEpisodeEvidence: [
      {
        id: 'XE1',
        episode: 'S01E07',
        kind: 'filesystem-presence',
        recorded: '2026-01-20T10:00:00Z',
        acquired: null,
        quality: null,
        properCount: null,
        fingerprint: 'f'.repeat(64),
        attributeBasis: 'unknown',
        statusRevision: 's'.repeat(64),
        statuses: [
          { id: 'XS1', status: 'disputed', supersededBy: null, recorded: '2026-01-21T10:00:00Z' },
        ],
        orderedRelease: false,
        completedDownloadEstablished: false,
      },
      {
        id: 'XE2',
        episode: 'S01E08',
        kind: 'operator-acquisition',
        recorded: '2026-01-20T11:00:00Z',
        acquired: null,
        quality: '720p hdtv',
        properCount: 0,
        fingerprint: null,
        attributeBasis: 'operator-attested',
        statusRevision: 't'.repeat(64),
        statuses: [],
        orderedRelease: false,
        completedDownloadEstablished: false,
      },
    ],
  };
  fakeServer(
    routes('NS-example-sequence', evidence, reference('unsupported', 'unsupported'), {
      'POST /api/management/external-episode-evidence/filesystem/preview': ok({
        revision: 'w'.repeat(64),
        episodes: [],
        gaps: ['ambiguous-media-identity', 'media-parse-unavailable'],
        provenance: 'mounted-inventory',
        canRecord: false,
        historicalAbsenceEstablished: false,
      }),
    }),
  );
  show('NS-example-sequence', 'external');
  expect(await screen.findByText('Filesystem presence')).toBeTruthy();
  expect(screen.getByText('Operator attested acquisition')).toBeTruthy();
  expect(screen.getAllByText(/acquired unknown \(not established\)/)).toHaveLength(2);
  expect(
    screen.getByText(/quality unknown; proper count unknown; attributes unknown/),
  ).toBeTruthy();
  expect(screen.getByText(/^2026.*: disputed$|: disputed$/, { selector: 'li' })).toBeTruthy();
  // Supersession needs other evidence of the same episode; deletion does not exist.
  expect(screen.queryByRole('button', { name: /delete/i })).toBeNull();
  await userEvent.click(screen.getAllByRole('combobox', { name: 'Change status' })[0]);
  expect(
    screen
      .getByRole('option', { name: /Superseded by other evidence of S01E07/ })
      .getAttribute('aria-disabled'),
  ).toBe('true');
  await userEvent.keyboard('{Escape}');
  // Only configured scopes are offered; there is no path input.
  expect(screen.queryByRole('textbox', { name: /path/i })).toBeNull();
  await userEvent.click(screen.getByRole('combobox', { name: 'Configured task scope' }));
  await userEvent.click(screen.getByRole('option', { name: 'tv' }));
  await userEvent.click(screen.getByRole('button', { name: 'Inspect' }));
  expect(
    await screen.findByText(/Evidence gaps: ambiguous media identity; media parse unavailable/),
  ).toBeTruthy();
  expect(screen.getByText(/Historical absence established: no/)).toBeTruthy();
  expect(screen.getByText('Nothing unambiguous to record.')).toBeTruthy();
});

it('historical evidence beyond the ledger limit is reported as TD1, unavailable and not empty', async () => {
  fakeServer({
    ...routes(
      'NS-example-fresh',
      freshEvidence,
      reference('inapplicable', 'baseline-evidence-unavailable'),
    ),
    [`GET ${api}/NS-example-fresh/evidence`]: fail(422, 'history-evidence-limit'),
  });
  show('NS-example-fresh');
  expect(
    await screen.findByText(
      /more application records than a historical assessment can read \(TD1\)\. The evidence is unavailable, not empty/,
    ),
  ).toBeTruthy();
  // Shown where the provenance and current applicability are told apart, and on the reference.
  expect(screen.getAllByText('Unavailable: evidence cannot be read').length).toBeGreaterThan(0);
});

it('shows read-only evidence without mutation controls to a non-recovery operator', async () => {
  fakeServer({
    ...routes('NS-example-fresh', freshEvidence, reference('incomplete', 'unavailable')),
    [`GET ${api}/capabilities`]: ok({ ...allCapabilities, recoveryOperator: false }),
  });
  show('NS-example-fresh', 'baselines');
  expect(
    await screen.findByText(/Historical evidence is read by listed recovery operators/),
  ).toBeTruthy();
  expect(screen.queryByRole('button', { name: /Establish an audited baseline/ })).toBeNull();
});

it('derives the next action from typed reference fields exactly as the server overview does', () => {
  const d = (kind: string, applicability: string, refusal: string | null = null) =>
    ({ ...reference(kind, applicability), refusal }) as never;
  expect(nextActionFor(null)).toBe('evidence-unavailable');
  expect(nextActionFor(d('incomplete', 'unavailable'))).toBe('establish-history');
  expect(nextActionFor(d('inapplicable', 'baseline-inapplicable'))).toBe('supersede-baseline');
  expect(nextActionFor(d('inapplicable', 'baseline-context-changed'))).toBe('reassess-baseline');
  expect(nextActionFor(d('inapplicable', 'baseline-evidence-unavailable'))).toBe(
    'evidence-unavailable',
  );
  expect(nextActionFor(d('reviewed-reconciliation', 'applicable'))).toBe(
    'none-reviewed-history',
  );
  expect(nextActionFor(d('reviewed-reconciliation', 'outdated:source-changed'))).toBe(
    'review-reconciliation',
  );
  expect(nextActionFor(d('reviewed-reconciliation', 'unverified:source-unavailable'))).toBe(
    'evidence-unavailable',
  );
  expect(
    nextActionFor(d('verified-python-import', 'applicable', 'external-episode-evidence-unordered')),
  ).toBe('review-external-evidence');
  expect(nextActionFor(d('future-kind', 'applicable'))).toBe('evidence-unavailable');
  expect(canonicalIdentifier('S01E07', 'auto')).toBe(true);
  expect(canonicalIdentifier('S1E7', 'auto')).toBe(false);
  expect(canonicalIdentifier('S001E07', 'auto')).toBe(false);
  expect(cutoffInstant('2026-01-01T00:00', 'utc')).toBe('2026-01-01T00:00:00.000Z');
  expect(cutoffInstant('', 'utc')).toBeNull();
});

// ---------------------------------------------------------------- S9.1 Stage 8 final R3

const coverageView = (established: boolean, extra: object = {}) => ({
  refusals: established ? [] : ['operator-knowledge-insufficient'],
  channels: ['python', 'ledger', 'activity', 'manual', 'external', 'other'].map((channel) => ({
    channel,
    basis: established ? 'operator-attested' : 'unknown',
    inspections: ['fixture-inspection'],
    providers: [],
  })),
  requiredChannels: ['python', 'ledger', 'activity', 'manual', 'external', 'other'],
  technicalFindings: ['python-source-read'],
  technicalSources: [],
  dependsOnAttestation: true,
  cutoffSemantics: 'acquisitions-strictly-before-cutoff',
  ...extra,
});
const placeholderRow = {
  sourceRowId: 900,
  interpretation: 'not-an-acquisition',
  episode: null,
  outcome: 'placeholder-accounted',
  unknown: [],
  reasons: [],
};

async function proposeNotAnAcquisition() {
  choose(document.body, 'Interpretation', 'Not an acquisition');
  fireEvent.change(screen.getByRole('textbox', { name: 'Basis' }), {
    target: { value: 'The placeholder has no release rows' },
  });
  fireEvent.change(screen.getByRole('textbox', { name: 'Reason for this reconciliation' }), {
    target: { value: 'Synthetic review' },
  });
}
function fillCoverage(statements: boolean) {
  fireEvent.change(screen.getByLabelText('Cutoff'), { target: { value: '2026-01-01T00:00' } });
  choose(document.body, 'Read the cutoff as', 'UTC');
  for (const fieldset of screen.getAllByRole('group')) {
    choose(fieldset, 'Coverage disposition', 'Operator attested coverage');
    choose(fieldset, 'Historical availability', 'Available now');
    fireEvent.change(within(fieldset).getByLabelText('Applicable scope'), {
      target: { value: 'All names' },
    });
    fireEvent.change(within(fieldset).getByLabelText(/Reviewed evidence references/), {
      target: { value: 'ref-1' },
    });
    fireEvent.change(within(fieldset).getByLabelText('Basis of your knowledge'), {
      target: { value: 'Reviewed' },
    });
    if (statements) {
      fireEvent.click(within(fieldset).getByLabelText('I make this statement for this channel.'));
      fireEvent.click(within(fieldset).getByLabelText('I have sufficient knowledge of this channel.'));
    }
  }
}

const coverageRoutes = (onConfirm: () => FakeRoute) =>
  routes('NS-example-sequence', sequenceEvidence, reference('unsupported', 'unsupported'), {
    'GET /api/management/historical-reconciliation/NS-example-sequence/representation?page=1&perPage=25':
      ok(sequenceRepresentation),
    'POST /api/management/historical-reconciliation/preview': (call) => {
      const body = call.body as { coverage?: { statement: string }[] };
      if (!body.coverage) return ok(reconciliationView('placeholder-accounted', true, [placeholderRow]));
      const made = body.coverage.every((c) => c.statement === knowledgeStatement);
      return ok(
        reconciliationView(made ? 'coverage-established' : 'placeholder-accounted', true, [placeholderRow], {
          outcomes: made ? ['coverage-established'] : ['placeholder-accounted'],
          limitations: made ? [] : ['coverage-refused:operator-knowledge-insufficient'],
          coverage: coverageView(made),
        }),
      );
    },
    'POST /api/management/historical-reconciliation/confirm': (() => onConfirm()) as FakeRoute,
  });

it(
  'R3: the optional coverage assessment is off by default, preselects nothing and sends no statement unless made',
  async () => {
    const server = fakeServer(coverageRoutes(() => fail(500, 'unexpected')));
    show('NS-example-sequence', 'reconciliation');
    await screen.findByRole('combobox', { name: 'Interpretation' });
    await proposeNotAnAcquisition();
    // Optional and off: no coverage is proposed unless asked for.
    const toggle = screen.getByRole('checkbox', { name: /Also request a bounded historical coverage assessment/ });
    expect((toggle as HTMLInputElement).checked).toBe(false);
    expect(screen.queryByLabelText('Cutoff')).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    expect(await screen.findByText('No coverage assessment was requested.')).toBeTruthy();
    const plain = server.posts('/api/management/historical-reconciliation/preview')[0].body;
    expect(Object.keys(plain).sort()).toEqual(['mappings', 'reason', 'seriesId']);
    // Asking for coverage changes the proposal: the displayed preview is outdated at once.
    fireEvent.click(toggle);
    expect(screen.getByText('An input changed after the preview; preview again.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Record reconciliation' })).toBeNull();
    // Nothing preselected; no cutoff by default; preview needs the required inputs.
    expect(screen.getByText('Choose an explicit cutoff. There is no default.')).toBeTruthy();
    for (const select of screen.getAllByRole('combobox', { name: 'Coverage disposition' }))
      expect(select.textContent).not.toMatch(/\w/);
    for (const box of screen.getAllByRole('checkbox').filter((b) => b !== toggle))
      expect((box as HTMLInputElement).checked).toBe(false);
    expect((screen.getByRole('button', { name: 'Preview' }) as HTMLButtonElement).disabled).toBe(true);
    fillCoverage(false);
    expect(
      screen.getByText(
        /Sent to the server as 2026-01-01T00:00:00.000Z\. The coverage assessment concerns acquisitions strictly before this instant/,
      ),
    ).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    // Without the statements, none is sent and the server finds coverage insufficient.
    const unstated = server.posts('/api/management/historical-reconciliation/preview')[1].body as {
      cutoff: string;
      coverage: { statement: string; sufficientKnowledge: boolean; through: string }[];
      exclusions: unknown[];
    };
    expect(unstated.cutoff).toBe('2026-01-01T00:00:00.000Z');
    expect(unstated.coverage.every((c) => c.statement === '' && !c.sufficientKnowledge)).toBe(true);
    expect(unstated.coverage.every((c) => c.through === unstated.cutoff)).toBe(true);
    expect(unstated.exclusions).toEqual([]);
    const insufficient = await screen.findByLabelText('Coverage assessment');
    expect(
      within(insufficient).getByText(
        /Coverage not established\..*It is not an audited baseline and leaves the history state unchanged/,
      ),
    ).toBeTruthy();
    expect(within(insufficient).getByText('Coverage refusals: operator knowledge insufficient.')).toBeTruthy();
    expect(within(insufficient).getByText('Technical findings: python source read.')).toBeTruthy();
    expect(server.posts('/api/management/historical-reconciliation/confirm')).toHaveLength(0);
  },
  workflow,
);

it(
  'R3: an eligible combined preview is confirmed only as previewed; a changed cutoff invalidates it; an unknown outcome is never retried',
  async () => {
    let confirmations = 0;
    const server = fakeServer(
      coverageRoutes(() => {
        confirmations++;
        return fail(503, 'reconciliation-unavailable');
      }),
    );
    show('NS-example-sequence', 'reconciliation');
    await screen.findByRole('combobox', { name: 'Interpretation' });
    await proposeNotAnAcquisition();
    fireEvent.click(screen.getByRole('checkbox', { name: /Also request a bounded historical coverage assessment/ }));
    fillCoverage(true);
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const coverage = await screen.findByLabelText('Coverage assessment');
    await within(coverage).findByText(/Coverage established by the server\. It depends on operator attestation/);
    const stated = server.posts('/api/management/historical-reconciliation/preview')[0].body as {
      coverage: { statement: string; sufficientKnowledge: boolean }[];
    };
    expect(stated.coverage.every((c) => c.statement === knowledgeStatement && c.sufficientKnowledge)).toBe(true);
    // Changing the cutoff invalidates the eligible preview; restoring it binds again.
    fireEvent.change(screen.getByLabelText('Cutoff'), { target: { value: '2026-02-01T00:00' } });
    expect(screen.getByText('An input changed after the preview; preview again.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Record reconciliation' })).toBeNull();
    fireEvent.change(screen.getByLabelText('Cutoff'), { target: { value: '2026-01-01T00:00' } });
    fireEvent.click(await screen.findByRole('checkbox', { name: /history state stays unchanged/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Record reconciliation' }));
    // An unknown outcome: never retried, the state is read again first.
    expect(await screen.findByText(/may or may not have been recorded/)).toBeTruthy();
    expect(confirmations).toBe(1);
    const previews = server.posts('/api/management/historical-reconciliation/preview');
    const [confirmed] = server.posts('/api/management/historical-reconciliation/confirm');
    expect((confirmed.body as { proposal: unknown }).proposal).toEqual(previews.at(-1)!.body);
    expect((confirmed.body as { revision: string }).revision).toBe('v'.repeat(64));
    expect((confirmed.body as { requestId: string }).requestId).toMatch(/^reconciliation-/);
    // The original representation is untouched and nothing outside the reconciliation is written.
    expect(screen.getByRole('table', { name: 'Original episode rows' })).toBeTruthy();
    expect(
      server.calls.filter((c) => c.method === 'POST' && !c.path.includes('historical-reconciliation')),
    ).toHaveLength(0);
  },
  workflow,
);

// Fills all six coverage channels, as the baseline workflow tests do (measured 16 to 19 s in
// jsdom, dominated by accessible-name queries over the form): the same workflow budget.
it('R3: refused technical coverage and contradictory evidence are shown and cannot be confirmed', async () => {
  fakeServer(
    routes('NS-example-sequence', sequenceEvidence, reference('unsupported', 'unsupported'), {
      'GET /api/management/historical-reconciliation/NS-example-sequence/representation?page=1&perPage=25':
        ok(sequenceRepresentation),
      'POST /api/management/historical-reconciliation/preview': ok(
        reconciliationView('contradictory', false, [placeholderRow], {
          outcomes: ['contradictory'],
          refusals: ['reconciliation-contradictory'],
          contradictions: ['recovery-contradiction'],
          coverage: coverageView(false, { refusals: ['technical-coverage-unverified:python', 'source-rows-unaccounted'] }),
        }),
      ),
    }),
  );
  show('NS-example-sequence', 'reconciliation');
  await screen.findByRole('combobox', { name: 'Interpretation' });
  await proposeNotAnAcquisition();
  fireEvent.click(screen.getByRole('checkbox', { name: /Also request a bounded historical coverage assessment/ }));
  fillCoverage(false);
  await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
  const coverage = await screen.findByLabelText('Coverage assessment');
  expect(within(coverage).getByText(/Coverage refusals: technical coverage unverified: python; source rows unaccounted\./)).toBeTruthy();
  expect(screen.getByText('Contradictions: recovery contradiction.')).toBeTruthy();
  expect(screen.getByText(/Not confirmable: reconciliation contradictory/)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Record reconciliation' })).toBeNull();
}, workflow);
