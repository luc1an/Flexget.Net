const labels: Record<string, string> = {
  missing_credentials: 'TMDb credentials not configured',
  no_match: 'No verified metadata match',
  ambiguous_match: 'Multiple matching identities; select a TMDb match',
  missing_poster: 'Verified identity has no poster',
  provider_error: 'Metadata provider unavailable or result incomplete',
  timeout: 'Artwork lookup timed out or reached its page budget',
  cached_identity: 'Using verified saved metadata',
  identity_resolved: 'Media identity verified',
};

export const isArtworkStatus = (value: unknown): value is string =>
  typeof value === 'string' && Object.hasOwn(labels, value);
export const artworkStatusLabel = (value?: string | null) =>
  isArtworkStatus(value) ? labels[value] : 'Artwork not evaluated';

export const isArtworkUrl = (value: unknown): value is string =>
  typeof value === 'string' &&
  !/[\r\n]/.test(value) &&
  /^https:\/\/image\.tmdb\.org\/t\/p\/w(?:92|185)\/[A-Za-z0-9]{1,128}\.(jpg|png)$/.test(value);

export const isBackdropUrl = (value: unknown): value is string =>
  typeof value === 'string' &&
  /^https:\/\/image\.tmdb\.org\/t\/p\/w1280\/[A-Za-z0-9]{1,128}\.(jpg|png)$/.test(value) &&
  !/[\r\n]/.test(value);
