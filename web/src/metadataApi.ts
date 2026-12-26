import { get } from './api';
import { isArtworkUrl, isBackdropUrl } from './artworkPresentation';

export type TmdbMedia = {
  id: number;
  kind: 'tv' | 'movie';
  title: string;
  originalTitle: string | null;
  year: number | null;
  posterUrl: string | null;
  backdropUrl?: string | null;
  overview: string;
  date: string | null;
  language: string | null;
};
export type MetadataAssociation = {
  key: string;
  kind: 'tv' | 'movie';
  name: string;
  year: number | null;
  tmdbId: number | null;
  selection: 'none' | 'automatic' | 'manual' | 'cleared';
  information: TmdbMedia | null;
  version: number;
  updatedAt: string | null;
  checkedAt: string | null;
  status: string;
};
export type MetadataReference = {
  key: string;
  tmdbId: number | null;
  selection: string;
  title: string | null;
  year: number | null;
  posterUrl: string | null;
};
export function metadataReference(value: unknown): MetadataReference {
  const v = value as MetadataReference;
  if (
    !v ||
    !/^[a-f0-9]{64}$/.test(v.key) ||
    !['none', 'automatic', 'manual', 'cleared'].includes(v.selection) ||
    !(v.tmdbId === null || (Number.isSafeInteger(v.tmdbId) && v.tmdbId > 0)) ||
    !(v.title === null || (typeof v.title === 'string' && v.title.length <= 512)) ||
    !(v.year === null || (Number.isSafeInteger(v.year) && v.year >= 1870 && v.year <= 2100)) ||
    !(v.posterUrl === null || isArtworkUrl(v.posterUrl)) ||
    (['none', 'cleared'].includes(v.selection) && (v.tmdbId !== null || v.posterUrl !== null))
  )
    throw new Error('Invalid submission artwork response.');
  return {
    key: v.key,
    tmdbId: v.tmdbId,
    selection: v.selection,
    title: v.title,
    year: v.year,
    posterUrl: v.posterUrl,
  };
}
export type Candidates = {
  status: string;
  page: number;
  totalPages: number;
  hasMore: boolean;
  items: TmdbMedia[];
};
export type BulkMetadataResult = {
  total: number;
  updated: number;
  skipped: number;
  failed: number;
  results: { key: string; status: string; metadata?: MetadataAssociation }[];
};
const path = (key: string) => '/api/metadata/' + encodeURIComponent(key);
async function change<T>(
  url: string,
  method: string,
  body: object,
  signal?: AbortSignal,
): Promise<T> {
  const csrf = await get<{ token: string }>('/api/auth/csrf', signal);
  const response = await fetch(url, {
    method,
    signal,
    headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf.token },
    body: JSON.stringify(body),
  });
  if (!response.ok)
    throw new Error(
      response.status === 409
        ? 'This metadata changed in another session. Close and reopen the dialog before trying again.'
        : response.status === 401 || response.status === 403
          ? 'Sign in again to manage metadata.'
          : 'Metadata could not be updated. The existing match and information were kept.',
    );
  return response.json() as Promise<T>;
}
export const metadataApi = {
  backdrop: async (key: string, signal?: AbortSignal): Promise<string | null> => {
    const result = await get<{ url: unknown }>(path(key) + '/backdrop', signal);
    return isBackdropUrl(result?.url) ? result.url : null;
  },
  prepareSubmission: (id: string, entryId: string, kind: 'tv' | 'movie') =>
    change<MetadataAssociation>(
      `/api/execution/history/${encodeURIComponent(id)}/entries/${encodeURIComponent(entryId)}/artwork`,
      'POST',
      { kind },
    ),
  get: (key: string, signal?: AbortSignal) => get<MetadataAssociation>(path(key), signal),
  search: (key: string, query: string, page = 1, signal?: AbortSignal) =>
    get<Candidates>(
      path(key) + '/candidates?' + new URLSearchParams({ query, page: String(page) }),
      signal,
    ),
  select: (key: string, tmdbId: number, version: number) =>
    change<MetadataAssociation>(path(key), 'PUT', { tmdbId, version }),
  refresh: (key: string, version: number) =>
    change<MetadataAssociation>(path(key) + '/refresh', 'POST', { version }),
  clear: (key: string, version: number) =>
    change<MetadataAssociation>(path(key), 'DELETE', { version }),
  refreshMissing: (keys: string[], signal?: AbortSignal) =>
    change<BulkMetadataResult>('/api/metadata/refresh-missing', 'POST', { keys }, signal),
};
