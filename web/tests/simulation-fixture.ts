import type { SimulationResult } from '../src/simulationApi';
export const simulation: SimulationResult = {
  simulationId: 'sim-' + 'a'.repeat(32), task: 'T1', simulationTime: '2026-10-26T12:00:00Z', sourceGeneration: 'src-' + 'b'.repeat(16),
  status: 'partial', summary: { accepted: 1, rejected: 0, undecided: 1 }, mode: 'simulation', effectsEnabled: false, nonDurable: true,
  privacy: 'titles-urls-config-values-and-legacy-identifiers-withheld', unsupportedRules: [],
  orderingMode: 'python-compatible',
  entries: [
    { id: 'E1', sourceIndex: 1, title: 'Entry 1', series: null, episode: 'S01E01', quality: '720p', downloadedReleases: 0, decision: 'accepted', reason: 'episode-accepted', trace: ['rss:captured-bytes-only'], unsupportedRules: [], sourceVerified: true, provisional: false },
    { id: 'E2', sourceIndex: 2, title: 'Entry 2', series: null, episode: null, quality: null, downloadedReleases: null, decision: 'undecided', reason: 'series-unsupported', trace: ['history:incomplete'], unsupportedRules: ['series-unsupported'], sourceVerified: false, provisional: true },
  ],
};
