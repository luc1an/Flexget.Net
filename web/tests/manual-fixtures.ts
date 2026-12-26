import type { ManualPlan } from '../src/manualTorrentApi';
import type { Submission } from '../src/executionApi';
export const plan: ManualPlan = {
  id: 'exec-' + 'a'.repeat(32),
  expiresAt: '2026-10-28T12:10:00Z',
  classification: {
    kind: 'SeriesEpisode',
    title: 'Wardens',
    series: 'Wardens',
    season: 2,
    episode: 4,
    year: null,
    quality: '1080p webdl',
    confidence: 'high',
    explanation: 'native-series-parser-match',
    source: 'torrent-metadata',
  },
  selectedKind: 'SeriesEpisode',
  destinationCategory: 'Series',
  destination: '/video/Series',
  destinations: [
    { category: 'Series', path: '/video/Series' },
    { category: 'Movies', path: '/video/Movies' },
    { category: 'Other', path: '/video/Other' },
  ],
  requiresCategoryChoice: false,
  enabled: true,
  payloadKind: 'metainfo',
};
export const result: Submission = {
  id: plan.id,
  task: 'Manual add',
  sourceGeneration: 'src-' + 'a'.repeat(16),
  mode: 'execute',
  status: 'completed',
  startedAt: '2026-10-28T12:00:00Z',
  finishedAt: '2026-10-28T12:01:00Z',
  learning: 'not-implemented-legacy-read-only',
  origin: 'manual',
  orderingMode: 'python-compatible',
  entries: [
    {
      id: 'E1',
      title: 'Wardens',
      decision: 'accepted',
      status: 'submitted',
      reason: 'transmission-confirmed',
      infoHash: 'a'.repeat(40),
      torrentId: 7,
      attempts: 1,
      provenance: [],
    },
  ],
};
