import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, expect, it, vi } from 'vitest';
import ManualTorrentAdd from '../src/ManualTorrentAdd';
import { MediaSubmissionCard } from '../src/MediaSubmissionCard';
import { RecoveryPanel } from '../src/Recovery';
import { canonicalIdentifier, identifierText } from '../src/releaseIdentifiers';
import Series from '../src/Series';
import { api } from '../src/api';
import { nativeHistoryApi } from '../src/nativeHistoryApi';
import NativeSeriesDetail from '../src/SeriesHistory';
import { simulationApi } from '../src/simulationApi';
import { SimulationReport } from '../src/SimulationReport';
import { manualTorrentApi, type ManualPlan } from '../src/manualTorrentApi';
import { submissionRecord } from '../src/executionApi';
import { plan, result } from './manual-fixtures';
import {
  allCapabilities,
  fakeServer,
  freshEvidence,
  ok,
  reference,
  sequenceEvidence,
} from './native-series-fixtures';
import { simulation } from './simulation-fixture';

// S4B.5B.4: a release of a numbered series is its number, and nothing is an episode of it.
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});
const reply = (...bodies: unknown[]) => {
  const fetch = vi.fn();
  for (const body of bodies) fetch.mockResolvedValueOnce(new Response(JSON.stringify(body)));
  vi.stubGlobal('fetch', fetch);
};

it('knows the identifiers of each numbering and converts none', () => {
  for (const value of ['0', '1', '42', '1234567890'])
    expect(canonicalIdentifier(value, 'sequence')).toBe(true);
  for (const value of ['', '01', '-1', '4.2', ' 42', '12345678901', 'S01E42', 'S00E42'])
    expect(canonicalIdentifier(value, 'sequence')).toBe(false);
  for (const mode of ['ep', 'auto', undefined]) {
    expect(canonicalIdentifier('S01E42', mode)).toBe(true);
    expect(canonicalIdentifier('42', mode)).toBe(false);
    expect(canonicalIdentifier('S1E42', mode)).toBe(false);
  }
  expect(['42', 'S01E42', 'S01'].map(identifierText)).toEqual(['Number 42', 'S01E42', 'S01']);
});

it('reads and shows a simulated number, and refuses what is no identifier', async () => {
  const numbered = (episode: string) => ({
    ...simulation,
    entries: [
      { ...simulation.entries[0], series: null, episode, seriesIdentification: 'sequence' },
      ...simulation.entries.slice(1),
    ],
  });
  reply(numbered('42'));
  const value = await simulationApi.detail(simulation.simulationId);
  expect(value.entries[0].episode).toBe('42');
  render(<SimulationReport value={value} />);
  expect(screen.getByText('Number 42')).toBeTruthy();
  for (const episode of ['042', 'number', '4 2']) {
    reply(numbered(episode));
    await expect(simulationApi.detail(simulation.simulationId)).rejects.toThrow(
      'Invalid simulation response.',
    );
  }
});

it.each(['42', 'S01E07'])('reads a report of a withheld release (%s)', async (episode) => {
  // What the server answers while the history of a series cannot be used.
  const withheld = {
    ...simulation.entries[1],
    episode,
    reason: 'series:series-history-unavailable',
    subscription: 'matched',
    eligibility: 'unsupported',
    ranking: 'not-ranked',
    history: 'unknown',
  };
  reply({ ...simulation, entries: [simulation.entries[0], withheld] });
  const value = await simulationApi.detail(simulation.simulationId);
  expect(value.entries[1]).toMatchObject({ episode, eligibility: 'unsupported' });
});

const numberedPlan: ManualPlan = {
  ...plan,
  classification: {
    ...plan.classification,
    title: 'Daily Example',
    series: 'Daily Example',
    season: null,
    episode: null,
    sequenceNumber: '42',
    explanation: 'verified-sequence-number',
  },
  destination: '/video/Series/Daily Example/S2026',
};
it('accepts a verified number only without a season, and files it under a year', async () => {
  reply({ token: 'csrf' }, numberedPlan);
  const read = await manualTorrentApi.inspect('https://fixture.invalid/file');
  expect(read.classification.sequenceNumber).toBe('42');
  for (const wrong of [
    { ...numberedPlan, destination: '/video/Series/Daily Example/S0' },
    { ...numberedPlan, destination: '/video/Series' },
    { ...numberedPlan, classification: { ...numberedPlan.classification, season: 2026 } },
    { ...numberedPlan, classification: { ...numberedPlan.classification, sequenceNumber: '042' } },
  ]) {
    reply({ token: 'csrf' }, wrong);
    await expect(manualTorrentApi.inspect('https://fixture.invalid/file')).rejects.toThrow(
      'Invalid manual torrent response.',
    );
  }
});

it('shows the number before a manual addition and no season or episode', async () => {
  vi.spyOn(manualTorrentApi, 'inspect').mockResolvedValue(numberedPlan);
  render(<ManualTorrentAdd />);
  await userEvent.type(screen.getByLabelText('Torrent URL or magnet URI'), 'https://f.invalid/t');
  await userEvent.click(screen.getByRole('button', { name: 'Inspect torrent' }));
  expect(await screen.findByText('Number: 42')).toBeTruthy();
  expect(screen.queryByText(/Season:|Episode:/)).toBeNull();
  vi.restoreAllMocks();
});

it('shows the number in a receipt and keeps an episodic one as it was', () => {
  const { kind, ...detected } = numberedPlan.classification;
  const receipt = (manual: object) =>
    submissionRecord({
      ...result,
      entries: [
        {
          ...result.entries[0],
          manual: {
            ...detected,
            detectedKind: kind,
            selectedKind: kind,
            destinationCategory: 'Series',
            userSelected: false,
            ...manual,
          },
        },
      ],
    } as never);
  const card = (manual: object) =>
    render(
      <MemoryRouter>
        <MediaSubmissionCard
          submission={receipt(manual)}
          onView={() => {}}
          onRemove={() => {}}
          busy={false}
        />
      </MemoryRouter>,
    );
  card({});
  expect(screen.getByText('Number 42')).toBeTruthy();
  expect(screen.queryByText(/Season|Episode \d/)).toBeNull();
  cleanup();
  card({ sequenceNumber: undefined, season: 2, episode: 4 });
  expect(screen.getByText('Season 2 · Episode 4')).toBeTruthy();
});

it('shows the numbers of a series and of a conflict, and an episode as it was', async () => {
  const show = { id: 'NS1', name: 'Daily Example', alternate_names: [], in_tasks: [] };
  const entry = { quality: '720p hdtv', properCount: 0, downloaded: false, state: 'handed-off' };
  vi.spyOn(api, 'series').mockResolvedValue({ items: [show], total: 1, page: 1, perPage: 20 });
  vi.spyOn(api, 'seriesDetail').mockResolvedValue({
    ...show,
    episodes: [
      { ...entry, identifier: '42' },
      { ...entry, identifier: 'S01E07' },
    ],
  } as never);
  render(<Series />);
  await userEvent.click(await screen.findByRole('button', { name: /Daily Example/ }));
  const dialog = await screen.findByRole('dialog');
  expect(await within(dialog).findByText('Number 42')).toBeTruthy();
  expect(within(dialog).getByText('S01E07')).toBeTruthy();
  cleanup();

  vi.spyOn(nativeHistoryApi, 'dispositions').mockResolvedValue([]);
  vi.spyOn(nativeHistoryApi, 'generations').mockResolvedValue([]);
  const conflict = {
    key: 'uncertain:exec:E1',
    type: 'uncertain-submission',
    series: 'NS1',
    seriesName: 'Daily Example',
    episode: '42',
    revision: 'a'.repeat(64),
    evidence: {},
    procedure: 'reconcile-first',
    resolved: false,
    stale: false,
    disposition: null,
    options: [],
  };
  vi.spyOn(nativeHistoryApi, 'conflicts').mockResolvedValue({
    total: 1,
    unresolved: 1,
    items: [conflict],
  } as never);
  render(<RecoveryPanel />);
  expect(await screen.findByText('Daily Example Number 42')).toBeTruthy();
  vi.restoreAllMocks();
});

const history = (evidence: object, tab: string) => {
  const api = '/api/management/native-series';
  fakeServer({
    [`GET ${api}/capabilities`]: ok(allCapabilities),
    [`GET ${api}/NS1/evidence`]: ok(evidence),
    [`GET ${api}/NS1/reference`]: ok({
      owner: 'owner',
      seriesId: 'NS1',
      revisionToken: 't'.repeat(64),
      evidenceDigest: null,
      generation: null,
      auditId: null,
      requiredAttributes: ['episode', 'quality'],
      ...reference('verified-python-import', 'applicable'),
    }),
  });
  render(
    <MemoryRouter initialEntries={[`/native-series/NS1?tab=${tab}`]}>
      <Routes>
        <Route path="/native-series/:id" element={<NativeSeriesDetail />} />
      </Routes>
    </MemoryRouter>,
  );
};
const numberedEvidence = {
  ...sequenceEvidence,
  seriesId: 'NS1',
  identification: 'sequence',
  beginIdentifier: '1',
  historicalReceipts: [
    {
      ...sequenceEvidence.historicalReceipts[0],
      classifiedSeason: null,
      classifiedEpisode: null,
      classifiedNumber: '42',
    },
  ],
};

it('shows where the numbers begin, and the number of a receipt', async () => {
  history(numberedEvidence, 'overview');
  expect(await screen.findByText('Begins at')).toBeTruthy();
  expect(screen.getByText('Number 1')).toBeTruthy();
  await userEvent.click(screen.getByRole('tab', { name: 'Historical evidence' }));
  expect(await screen.findByText(/classified Number 42; release identity unverified/)).toBeTruthy();
});

it('asks for evidence in the numbering of the series', async () => {
  history(numberedEvidence, 'external');
  const number = await screen.findByRole('textbox', { name: 'Number' });
  await userEvent.type(number, 'S01E42');
  expect(number.getAttribute('aria-invalid')).toBe('true');
  await userEvent.clear(number);
  await userEvent.type(number, '42');
  expect(number.getAttribute('aria-invalid')).toBe('false');
  cleanup();
  history({ ...freshEvidence, seriesId: 'NS1' }, 'external');
  const episode = await screen.findByRole('textbox', { name: 'Episode' });
  await userEvent.type(episode, '42');
  expect(episode.getAttribute('aria-invalid')).toBe('true');
  await userEvent.clear(episode);
  await userEvent.type(episode, 'S01E42');
  expect(episode.getAttribute('aria-invalid')).toBe('false');
});
