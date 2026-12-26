import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, it } from 'vitest';
import { SimulationReport } from '../src/SimulationReport';
import { SubmissionRows } from '../src/SubmissionRows';
import { imdbDiagnostic, imdbDiagnostics } from '../src/imdbDiagnostics';
import { reasonLabel } from '../src/submissionPresentation';
import type { Submission } from '../src/executionApi';
import { simulation } from './simulation-fixture';

afterEach(cleanup);

const codes = [
  'imdb-watchlist-access-challenge',
  'imdb-watchlist-captcha',
  'imdb-watchlist-forbidden',
  'imdb-watchlist-not-found',
  'imdb-watchlist-rate-limited',
  'imdb-watchlist-unexpected-page',
  'imdb-watchlist-unavailable',
];

it('explains every IMDb outcome and nothing else', () => {
  for (const code of codes) expect(imdbDiagnostic(code)).toBeTruthy();
  expect(new Set(codes.map((c) => imdbDiagnostics[c])).size).toBe(codes.length);
  expect(imdbDiagnostic('constructor')).toBeNull();
  expect(imdbDiagnostic('no-accepting-rule')).toBeNull();
  expect(imdbDiagnostic('imdb-watchlist-captcha')).toMatch(/not solved automatically/);
  expect(imdbDiagnostic('imdb-watchlist-rate-limited')).toMatch(/as long as IMDb asks/);
  expect(imdbDiagnostic('imdb-watchlist-access-challenge')).toMatch(/at most 24 hours/);
});

it('says plainly in a simulation that the IMDb list could not be used, and why', () => {
  const entry = {
    ...simulation.entries[0],
    decision: 'undecided' as const,
    reason: 'imdb-watchlist-rate-limited',
  };
  render(
    <SimulationReport
      value={{
        ...simulation,
        status: 'partial',
        unsupportedRules: ['imdb-watchlist-rate-limited'],
        entries: [entry],
      }}
    />,
  );
  const alert = screen.getByRole('alert', { name: 'IMDb list' });
  expect(within(alert).getByText(/IMDb asked to slow down/)).toBeTruthy();
  expect(screen.getAllByText(/IMDb asked to slow down/).length).toBeGreaterThan(1);
});

it('shows no IMDb alert when the list was read', () => {
  render(
    <SimulationReport
      value={{ ...simulation, unsupportedRules: ['rss-configuration-unsupported'] }}
    />,
  );
  expect(screen.queryByRole('alert', { name: 'IMDb list' })).toBeNull();
});

it('gives an execution entry withheld by an IMDb outcome its explanation', () => {
  expect(reasonLabel('imdb-watchlist-access-challenge')).toMatch(/does not solve challenges/);
  expect(reasonLabel('series-not-subscribed')).toBe('series not subscribed');
  const value: Submission = {
    id: 'exec-' + 'a'.repeat(32),
    task: 'movies',
    sourceGeneration: 'src-' + 'a'.repeat(16),
    mode: 'dry-run',
    status: 'planned',
    startedAt: '2026-11-30T12:00:00Z',
    finishedAt: null,
    learning: 'not-implemented-legacy-read-only',
    orderingMode: 'python-compatible',
    entries: [
      {
        id: 'E1',
        title: 'Some.Movie.2020.1080p',
        decision: 'undecided',
        status: 'blocked',
        reason: 'imdb-watchlist-captcha',
        attempts: 0,
        infoHash: null,
        torrentId: null,
        provenance: [],
      },
    ],
  };
  render(
    <MemoryRouter>
      <SubmissionRows value={value} />
    </MemoryRouter>,
  );
  expect(screen.getByText(/IMDb asked for a CAPTCHA instead of the list/)).toBeTruthy();
});
