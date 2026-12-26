import { isSequenceIdentifier } from './releaseIdentifiers';

export type MediaKind = 'SeriesEpisode' | 'SeriesSeasonPack' | 'Movie' | 'Unknown';
export type DestinationCategory = 'Series' | 'Movies' | 'Other';
export type Classification = {
  kind: MediaKind;
  title: string;
  series: string | null;
  season: number | null;
  episode: number | null;
  /** The number of a release of a verified series that is numbered; it has no season or episode. */
  sequenceNumber?: string;
  year: number | null;
  quality: string | null;
  confidence: string;
  explanation: string;
  source: string;
};
export type ManualMetadata = Omit<Classification, 'kind'> & {
  detectedKind: MediaKind;
  selectedKind: MediaKind;
  destinationCategory: DestinationCategory;
  userSelected: boolean;
};
export const kinds: MediaKind[] = ['SeriesEpisode', 'SeriesSeasonPack', 'Movie', 'Unknown'];
export const categories: DestinationCategory[] = ['Series', 'Movies', 'Other'];
export function validManual(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid manual torrent response.');
}
const explanations = [
  'no-display-name-or-metadata',
  'unrecognized-or-ambiguous-name',
  'conflicting-or-multiple-media-identities',
  'magnet-display-name-unverified',
  'movie-title-and-year-pattern',
  'season-pack-with-compatible-filenames',
  'native-series-parser-match',
  'verified-sequence-number',
];
function fields(v: Omit<Classification, 'kind'>) {
  const number = (n: number | null) =>
    n === null || (Number.isSafeInteger(n) && n >= 0 && n <= 1_000_000);
  validManual(
    v &&
      typeof v.title === 'string' &&
      v.title.length > 0 &&
      v.title.length <= 512 &&
      (v.series === null || (typeof v.series === 'string' && v.series.length <= 256)) &&
      number(v.season) &&
      number(v.episode) &&
      (v.sequenceNumber == null ||
        (isSequenceIdentifier(v.sequenceNumber) && v.season === null && v.episode === null)) &&
      number(v.year) &&
      (v.quality === null ||
        (typeof v.quality === 'string' && /^[a-zA-Z0-9_.:+ =-]{1,256}$/.test(v.quality))) &&
      ['high', 'medium', 'low', 'none'].includes(v.confidence) &&
      explanations.includes(v.explanation) &&
      ['none', 'torrent-metadata', 'magnet-display-name'].includes(v.source),
  );
  return {
    title: v.title,
    series: v.series,
    season: v.season,
    episode: v.episode,
    ...(v.sequenceNumber == null ? {} : { sequenceNumber: v.sequenceNumber }),
    year: v.year,
    quality: v.quality,
    confidence: v.confidence,
    explanation: v.explanation,
    source: v.source,
  };
}
export function classification(v: Classification): Classification {
  validManual(v && kinds.includes(v.kind));
  return { kind: v.kind, ...fields(v) };
}
export function manualMetadata(v: ManualMetadata): ManualMetadata {
  validManual(
    v &&
      kinds.includes(v.detectedKind) &&
      kinds.includes(v.selectedKind) &&
      categories.includes(v.destinationCategory) &&
      typeof v.userSelected === 'boolean',
  );
  return {
    ...fields(v),
    detectedKind: v.detectedKind,
    selectedKind: v.selectedKind,
    destinationCategory: v.destinationCategory,
    userSelected: v.userSelected,
  };
}
export const kindLabel: Record<MediaKind, string> = {
  SeriesEpisode: 'Series episode',
  SeriesSeasonPack: 'Season pack',
  Movie: 'Movie',
  Unknown: 'Other / unknown',
};
export const explanationLabel: Record<string, string> = {
  'native-series-parser-match': 'An explicit season/episode or season-pack pattern was recognized.',
  'verified-sequence-number':
    'Every name of the torrent is this one number of a numbered series of the native history.',
  'movie-title-and-year-pattern':
    'The name contains a possible movie title and release year. This is a filename estimate.',
  'season-pack-with-compatible-filenames':
    'A season-pack name is consistent with the recognized filenames.',
  'magnet-display-name-unverified':
    'Estimated from the magnet display name. Torrent filenames are unavailable.',
  'conflicting-or-multiple-media-identities':
    'The names describe conflicting titles or multiple distinct releases. Choose the intended category.',
  'no-display-name-or-metadata':
    'No display name or torrent filenames are available. Choose a category.',
  'unrecognized-or-ambiguous-name':
    'The available names do not identify one supported release. Choose a category.',
};
