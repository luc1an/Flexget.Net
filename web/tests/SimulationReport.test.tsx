import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, it } from 'vitest';
import { SimulationReport } from '../src/SimulationReport';
import type { SimulationResult } from '../src/simulationApi';
import { simulation } from './simulation-fixture';

afterEach(cleanup);
it('shows the effective ordering mode of the report', async () => {
  render(<SimulationReport value={simulation} />);
  expect(screen.getByText('Ordering: Python compatible (source order)')).toBeTruthy();
  expect(screen.getByText(/Candidates keep the order of the captured feed/)).toBeTruthy();
});
it('shows the quality-first ordering mode and keeps the order of the report', async () => {
  const entries = [
    { ...simulation.entries[1], id: 'E2', sourceIndex: 2 },
    { ...simulation.entries[0], id: 'E1', sourceIndex: 1 },
  ];
  render(<SimulationReport value={{ ...simulation, orderingMode: 'quality-first', entries }} />);
  expect(screen.getByText('Ordering: Quality first')).toBeTruthy();
  expect(screen.getByText(/Candidates are listed by descending parsed quality/)).toBeTruthy();
  const downloads = screen.getAllByRole('button', { name: /^Download / });
  // The first release row is the candidate of the second source position.
  expect(downloads[0].getAttribute('aria-label')).toBe('Download Entry 2');
  expect(downloads[1].getAttribute('aria-label')).toBe('Download Entry 1');
});
it('renders the candidates in the order of the response and never merges separated groups', async () => {
  // The same series appears again after another series. The two groups of that
  // series stay apart, and every candidate keeps its place in the response.
  const entries = [
    {
      ...simulation.entries[0],
      id: 'E1',
      sourceIndex: 1,
      series: 'Alpha',
      title: 'Alpha S01E01 720p',
    },
    {
      ...simulation.entries[0],
      id: 'E2',
      sourceIndex: 2,
      series: 'Beta',
      title: 'Beta S01E01 720p',
    },
    {
      ...simulation.entries[0],
      id: 'E3',
      sourceIndex: 3,
      series: 'Alpha',
      title: 'Alpha S01E02 720p',
    },
  ];
  const value = {
    ...simulation,
    privacy: 'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld',
    entries,
  };
  for (const orderingMode of ['python-compatible', 'quality-first'] as const) {
    const view = render(<SimulationReport value={{ ...value, orderingMode }} />);
    const downloads = screen.getAllByRole('button', { name: /^Download / });
    expect(downloads.map((button) => button.getAttribute('aria-label'))).toEqual([
      'Download Alpha S01E01 720p',
      'Download Beta S01E01 720p',
      'Download Alpha S01E02 720p',
    ]);
    // The separated groups of one series are two regions, never one.
    expect(screen.getAllByRole('region', { name: 'Alpha' })).toHaveLength(2);
    expect(screen.getAllByRole('region', { name: 'Beta' })).toHaveLength(1);
    view.unmount();
  }
});
it('offers manual review for every simulation decision without starting inspection on row click', async () => {
  const entries = Array.from({ length: 4 }, (_, i) => ({
    ...simulation.entries[0],
    id: `E${i + 1}`,
    title: `Release ${i + 1}`,
    downloadAvailable: true,
    decision: (i === 0 ? 'accepted' : i === 1 ? 'rejected' : 'undecided') as
      | 'accepted'
      | 'rejected'
      | 'undecided',
    subscription: i === 2 ? 'unmatched' : 'matched',
    provisional: i === 3,
  }));
  render(
    <SimulationReport
      value={{ ...simulation, entries, summary: { accepted: 1, rejected: 1, undecided: 2 } }}
    />,
  );
  for (const entry of entries) {
    const button = await screen.findByRole('button', { name: `Download ${entry.title}` });
    expect((button as HTMLButtonElement).disabled).toBe(false);
    await userEvent.click(button);
    const dialog = screen.getByRole('dialog', { name: 'Review manual download' });
    expect(within(dialog).getByRole('button', { name: 'Inspect torrent' })).toBeTruthy();
    expect(within(dialog).queryByRole('button', { name: 'Submit manual torrent' })).toBeNull();
    expect(within(dialog).getByText(/This is a manual override/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
  }
});

it('shows IMDb watchlist membership as the accepting reason for a movie', async () => {
  const entry = {
    ...simulation.entries[0],
    title: 'Wanted.Movie.2020.1080p',
    series: null,
    episode: null,
    reason: 'ImdbWatchlistMatch',
    movie: {
      title: 'Wanted Movie',
      year: 2020,
      metadata: 'feed-id',
      history: 'checked-no-match',
      watchlist: 'matched',
    },
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        privacy:
          'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld',
        entries: [entry],
        summary: { accepted: 1, rejected: 0, undecided: 0 },
      }}
    />,
  );
  expect(screen.getByText('Movie is on your IMDb watchlist')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(screen.getByText('IMDb watchlist: Matched')).toBeTruthy();
});

it('shows movie identity and duplicate evidence without episode subscription and upgrade metrics', async () => {
  const entry = {
    ...simulation.entries[1],
    title: '911.Reclaiming.Ground.Zero.2026.1080p.AMZN.WEB-DL.AAC2.0.H.264-NYXIS',
    series: null,
    episode: null,
    reason: 'no-accepting-rule',
    movie: {
      title: '911 Reclaiming Ground Zero',
      year: 2026,
      metadata: 'tmdb-match',
      history: 'checked-no-match',
    },
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        privacy:
          'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld',
        entries: [entry],
        summary: { accepted: 0, rejected: 0, undecided: 1 },
      }}
    />,
  );
  expect(screen.getByText('Movies and releases')).toBeTruthy();
  expect(screen.getByRole('region', { name: '911 Reclaiming Ground Zero (2026)' })).toBeTruthy();
  expect(screen.queryByRole('combobox', { name: 'Subscription' })).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(screen.getByText('Movie: 911 Reclaiming Ground Zero (2026)')).toBeTruthy();
  expect(screen.getByText('Movie metadata: Matched by TMDb')).toBeTruthy();
  expect(
    screen.getByText('Movie duplicate check: Not found in imported movie history'),
  ).toBeTruthy();
  expect(screen.getByText(/No supported accepting rule accepted this movie/)).toBeTruthy();
  expect(screen.queryByText(/Subscription:/)).toBeNull();
  expect(screen.queryByText(/Downloaded quality comparison:/)).toBeNull();
  expect(screen.queryByText(/Upgrade eligibility:/)).toBeNull();
});

it('explains strict movie ID rejection without claiming the movie was already downloaded', async () => {
  const entry = {
    ...simulation.entries[0],
    decision: 'rejected' as const,
    reason: 'state-MovieIdMissing',
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        entries: [entry],
        summary: { accepted: 0, rejected: 1, undecided: 0 },
      }}
    />,
  );
  expect(screen.getByText('Movie ID missing for strict duplicate checking')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(screen.getByText('Reason: state-MovieIdMissing')).toBeTruthy();
  expect(screen.getByText(/no verified ID after feed extraction/)).toBeTruthy();
  expect(entry.decision).toBe('rejected');
});

it('separates 96 unsubscribed skips from four rejections without changing engine decisions', async () => {
  const value: SimulationResult = {
    ...simulation,
    summary: { accepted: 0, rejected: 4, undecided: 96 },
    entries: Array.from({ length: 100 }, (_, i) => ({
      ...simulation.entries[1],
      id: `E${i + 1}`,
      title: `Entry ${i + 1}`,
      decision: i < 4 ? 'rejected' : 'undecided',
      subscription: i < 4 ? 'matched' : 'unmatched',
      eligibility: i < 4 ? 'ineligible' : 'not-subscribed',
      reason: i < 4 ? 'EpisodeAlreadyDownloaded' : 'offline-decision-not-final',
    })),
  };
  render(<SimulationReport value={value} />);
  expect(screen.getByText('0 accepted · 4 rejected · 0 undecided · 96 skipped')).toBeTruthy();
  expect(screen.getAllByText('Skipped — not subscribed')).toHaveLength(16);
  await userEvent.click(screen.getByRole('combobox', { name: 'Decision' }));
  await userEvent.click(screen.getByRole('option', { name: 'Undecided (0)' }));
  expect(screen.getByText('No releases match these filters.')).toBeTruthy();
  await userEvent.click(screen.getByRole('combobox', { name: 'Decision' }));
  await userEvent.click(screen.getByRole('option', { name: 'Skipped (96)' }));
  expect(screen.getByText(/^96 of 100 releases match/)).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Details for Entry 5' }));
  expect(await screen.findByText(/Engine state: undecided/)).toBeTruthy();
  expect(screen.getByText('Reason: offline-decision-not-final')).toBeTruthy();
  expect(screen.getByText('series-unsupported')).toBeTruthy(); // Keep underlying diagnostics available.
  expect(value.summary.undecided).toBe(96);
  expect(value.entries[4].decision).toBe('undecided');
});

it('retains undecided for incomplete evidence or unknown subscriptions and never relabels terminal decisions', () => {
  const value: SimulationResult = {
    ...simulation,
    summary: { accepted: 1, rejected: 1, undecided: 2 },
    entries: [
      { ...simulation.entries[1], id: 'E1', subscription: 'matched' },
      { ...simulation.entries[1], id: 'E2' },
      { ...simulation.entries[0], id: 'E3', subscription: 'unmatched' },
      { ...simulation.entries[1], id: 'E4', subscription: 'unmatched', decision: 'rejected' },
    ],
  };
  render(<SimulationReport value={value} />);
  expect(screen.queryByText('Skipped — not subscribed')).toBeNull();
  expect(screen.getAllByText('Undecided')).toHaveLength(2);
  expect(screen.getByText('Accepted')).toBeTruthy();
  expect(screen.getByText('Rejected')).toBeTruthy();
  expect(screen.getByText('1 accepted · 1 rejected · 2 undecided')).toBeTruthy();
});

it('displays complete SQLite evidence separately from unavailable filesystem evidence', async () => {
  const entry = {
    ...simulation.entries[0],
    decision: 'undecided' as const,
    provisional: true,
    sqliteHistoryStatus: 'complete',
    downloadedQuality: 'lower-only',
    upgradeEligibility: 'allowed',
    filesystem: 'unavailable',
    history: 'downloaded',
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        entries: [entry],
        summary: { accepted: 0, rejected: 0, undecided: 1 },
      }}
    />,
  );
  expect(screen.getByText('Complete')).toBeTruthy();
  expect(screen.getByText('Unavailable')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(await screen.findByText('SQLite completeness: Complete')).toBeTruthy();
  expect(screen.getByText('Downloaded quality comparison: Lower only')).toBeTruthy();
  expect(screen.getByText('Upgrade eligibility: Allowed')).toBeTruthy();
  expect(screen.getByText('Filesystem: Unavailable')).toBeTruthy();
});

it('shows the verified series identification of a matched entry', async () => {
  const entry = { ...simulation.entries[0], seriesIdentification: 'ep' };
  render(
    <SimulationReport
      value={{
        ...simulation,
        entries: [entry],
        summary: { accepted: 1, rejected: 0, undecided: 0 },
      }}
    />,
  );
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(await screen.findByText('Series identification: Ep')).toBeTruthy();
});

it('shows an unresolved series identification without inventing one', async () => {
  const entry = { ...simulation.entries[0], seriesIdentification: 'unverified' };
  render(
    <SimulationReport
      value={{
        ...simulation,
        entries: [entry],
        summary: { accepted: 0, rejected: 0, undecided: 1 },
      }}
    />,
  );
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(await screen.findByText('Series identification: Unverified')).toBeTruthy();
});
const report = (): SimulationResult => ({
  ...simulation,
  privacy: 'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld',
  summary: { accepted: 1, rejected: 1, undecided: 1 },
  entries: [
    {
      ...simulation.entries[0],
      id: 'E1',
      title: 'Wardens S02E04 720p',
      series: 'Wardens',
      episode: 'S02E04',
      quality: '720p',
      decision: 'rejected',
      reason: 'SeriesLowerCandidate',
      ranking: 'inferior-eligible',
      subscription: 'matched',
    },
    {
      ...simulation.entries[0],
      id: 'E2',
      title: 'Wardens S02E04 1080p',
      series: 'Wardens',
      episode: 'S02E04',
      quality: '1080p',
      decision: 'accepted',
      ranking: 'best-eligible',
      subscription: 'matched',
    },
    {
      ...simulation.entries[1],
      id: 'E3',
      title: 'Northern Harbor S01E07 720p',
      series: 'Northern Harbor',
      episode: 'S01E07',
      quality: '720p',
      subscription: 'unmatched',
    },
  ],
});

it('groups reported series and compares episode qualities and decisions in compact rows', async () => {
  render(<SimulationReport value={report()} />);
  const wardens = screen.getByRole('region', { name: 'Wardens' });
  expect(within(wardens).getByText('720p')).toBeTruthy();
  expect(within(wardens).getByText('1080p')).toBeTruthy();
  expect(within(wardens).getByText('Rejected')).toBeTruthy();
  expect(within(wardens).getByText('Accepted')).toBeTruthy();
  expect(within(wardens).getByText('Best eligible')).toBeTruthy();
  expect(screen.getByRole('region', { name: 'Northern Harbor' })).toBeTruthy();
  expect(screen.queryByText('Diagnostic trace')).toBeNull();
  const button = within(wardens).getByRole('button', { name: 'Details for Wardens S02E04 720p' });
  await userEvent.click(button);
  expect(button.getAttribute('aria-expanded')).toBe('true');
  expect(await screen.findByText('Reason: SeriesLowerCandidate')).toBeTruthy();
  await userEvent.click(button);
  expect(button.getAttribute('aria-expanded')).toBe('false');
});

it('combines search, decision and subscription filters with a working reset', async () => {
  render(<SimulationReport value={report()} />);
  fireEvent.change(screen.getByLabelText('Search releases'), { target: { value: 'S02E04' } });
  expect(screen.getByText('2 of 3 releases match')).toBeTruthy();
  expect(screen.queryByRole('region', { name: 'Northern Harbor' })).toBeNull();
  await userEvent.click(screen.getByRole('combobox', { name: 'Decision' }));
  await userEvent.click(screen.getByRole('option', { name: 'Accepted (1)' }));
  expect(screen.getByText('1 of 3 releases match')).toBeTruthy();
  expect(screen.queryByText('720p')).toBeNull();
  await userEvent.click(screen.getByRole('combobox', { name: 'Subscription' }));
  await userEvent.click(screen.getByRole('option', { name: 'Not subscribed' }));
  expect(screen.getByText('No releases match these filters.')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Clear filters' }));
  expect(screen.getByText('3 of 3 releases match')).toBeTruthy();
});

it('keeps hidden series private and paginates releases without changing run totals', async () => {
  const value = {
    ...simulation,
    summary: { accepted: 25, rejected: 0, undecided: 0 },
    entries: Array.from({ length: 25 }, (_, i) => ({
      ...simulation.entries[0],
      id: `E${i + 1}`,
      title: `Entry ${i + 1}`,
      series: null,
    })),
  };
  render(<SimulationReport value={value} />);
  expect(screen.getByRole('region', { name: 'Series names hidden' })).toBeTruthy();
  expect(screen.getAllByRole('button', { name: /^Details for Entry / })).toHaveLength(20);
  expect(screen.getByText('20 shown of 25 matching releases')).toBeTruthy();
  await userEvent.click(screen.getByRole('button', { name: 'Go to next page' }));
  expect(screen.getAllByRole('button', { name: /^Details for Entry / })).toHaveLength(5);
  expect(screen.getByText('25 accepted · 0 rejected · 0 undecided')).toBeTruthy();
  fireEvent.change(screen.getByLabelText('Search releases'), { target: { value: 'Entry 1' } });
  expect(screen.getByRole('button', { name: 'Details for Entry 1' })).toBeTruthy();
});

it('shows truthful empty and unidentified-series states and expandable limitations', async () => {
  const view = render(
    <SimulationReport
      value={{ ...simulation, summary: { accepted: 0, rejected: 0, undecided: 0 }, entries: [] }}
    />,
  );
  expect(screen.getByText('No entries in the captured feed.')).toBeTruthy();
  expect(screen.queryByLabelText('Search releases')).toBeNull();
  view.rerender(
    <SimulationReport
      value={{
        ...report(),
        entries: [{ ...report().entries[2], series: null }],
        summary: { accepted: 0, rejected: 0, undecided: 1 },
        unsupportedRules: ['exists_series:filesystem-adapter-unavailable'],
      }}
    />,
  );
  expect(screen.getByRole('region', { name: 'Unidentified series' })).toBeTruthy();
  expect(screen.queryByText('exists_series:filesystem-adapter-unavailable')).toBeNull();
  await userEvent.click(screen.getByRole('button', { name: 'Compatibility limitations (1)' }));
  expect(await screen.findByText('exists_series:filesystem-adapter-unavailable')).toBeTruthy();
});

it('shows original unidentified movie titles and stable artwork placeholders', () => {
  const title = 'Synthetic.Movie.2026.1080p.WEBRip.x264';
  const entry = {
    ...simulation.entries[0],
    title,
    movie: { title: null, year: null, metadata: 'lookup-ambiguous', history: 'missing-id' },
  };
  render(
    <SimulationReport
      value={{ ...simulation, privacy: 'explicit-opt-in-titles-visible', entries: [entry] }}
    />,
  );
  expect(screen.getByRole('region', { name: 'Unidentified movie' })).toBeTruthy();
  expect(screen.getByText(title)).toBeTruthy();
  expect(
    screen.getByRole('img', { name: 'Artwork unavailable for Unidentified movie' }),
  ).toBeTruthy();
});

it('renders one trusted thumbnail per group and falls back after an image error', () => {
  const entry = {
    ...simulation.entries[0],
    artworkUrl: 'https://image.tmdb.org/t/p/w92/SyntheticPoster.jpg',
    movie: {
      title: 'Synthetic Movie',
      year: 2026,
      metadata: 'tmdb-match',
      history: 'checked-no-match',
    },
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        privacy: 'explicit-opt-in-titles-visible',
        entries: [entry, { ...entry, id: 'E99' }],
      }}
    />,
  );
  const image = screen.getByRole('img', { name: 'Synthetic Movie (2026) poster' });
  expect(image.getAttribute('width')).toBe('40');
  expect(image.getAttribute('height')).toBe('60');
  fireEvent.error(image);
  expect(
    screen.getByRole('img', { name: 'Artwork unavailable for Synthetic Movie (2026)' }),
  ).toBeTruthy();
});

it('shows artwork diagnostics in details without changing the engine decision', async () => {
  const entry = { ...simulation.entries[0], artworkStatus: 'ambiguous_match' };
  render(<SimulationReport value={{ ...simulation, entries: [entry] }} />);
  await userEvent.click(screen.getByRole('button', { name: `Details for ${entry.title}` }));
  expect(screen.getByText(/Artwork: Multiple matching identities/)).toBeTruthy();
  expect(entry.decision).toBe(simulation.entries[0].decision);
});
