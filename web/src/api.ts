import type { MetadataAssociation } from './metadataApi';

export type Health = { status: string; version?: string };
import type { BuildInformation } from './version';
export type TaskDetail = {
  name: string;
  plugins: string[];
  configAvailable: false;
  executionEnabled: false;
};
export type SeriesPage = { items: SeriesSummary[]; total: number; page: number; perPage: number };
export type SeriesSummary = {
  id: number | string;
  history_state?: string | null;
  history_source?: string | null;
  episodes?:
    | {
        identifier: string;
        quality: string;
        properCount: number;
        downloaded: boolean | null;
        state: string;
        origin: string;
      }[]
    | null;
  seasons?: { season: number; packDownloaded: boolean; origin: string }[] | null;
  refusals?: string[] | null;
  name: string;
  artwork_url?: string | null;
  artwork_status?: string | null;
  metadata?: MetadataAssociation | null;
  alternate_names: string[];
  in_tasks: string[];
};

export class SeriesPageOutOfRangeError extends Error {
  constructor(
    public total: number,
    public perPage: number,
  ) {
    super('Series page no longer exists.');
  }
}

function paginationHeader(response: Response, name: string, minimum: number): number {
  const value = response.headers.get(name);
  if (
    value === null ||
    !/^\d+$/.test(value) ||
    !Number.isSafeInteger(Number(value)) ||
    Number(value) < minimum
  )
    throw new Error('Invalid series pagination metadata.');
  return Number(value);
}

export async function get<T>(path: string, signal?: AbortSignal): Promise<T> {
  const response = await fetch(path, { signal, headers: { Accept: 'application/json' } });
  if (!response.ok) throw new Error(`API request failed: ${response.status}`);
  return response.json() as Promise<T>;
}

export const api = {
  version: async (signal?: AbortSignal): Promise<BuildInformation> => {
    const value = await get<BuildInformation>('/api/version', signal);
    if (
      !value ||
      ![
        value.applicationVersion,
        value.commit,
        value.shortCommit,
        value.branch,
        value.upstreamReferenceVersion,
      ].every((v) => typeof v === 'string') ||
      !/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(value.applicationVersion) ||
      !/^(unknown|[0-9a-f]{40}([0-9a-f]{24})?)$/.test(value.commit) ||
      value.shortCommit !== (value.commit === 'unknown' ? 'unknown' : value.commit.slice(0, 7)) ||
      !/^[A-Za-z0-9._/-]{1,128}$/.test(value.branch) ||
      !/^\d+\.\d+\.\d+$/.test(value.upstreamReferenceVersion) ||
      (value.buildDate !== null &&
        (typeof value.buildDate !== 'string' ||
          !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(value.buildDate) ||
          !Number.isFinite(Date.parse(value.buildDate))))
    )
      throw new Error('Invalid build metadata.');
    return {
      applicationVersion: value.applicationVersion,
      commit: value.commit,
      shortCommit: value.shortCommit,
      branch: value.branch,
      buildDate: value.buildDate,
      upstreamReferenceVersion: value.upstreamReferenceVersion,
    };
  },
  health: (signal?: AbortSignal) => get<Health>('/api/health', signal),
  tasks: async (signal?: AbortSignal): Promise<string[]> => {
    const names = await get<unknown>('/api/tasks?include_config=false', signal);
    if (!Array.isArray(names) || !names.every((name) => typeof name === 'string'))
      throw new Error('Invalid task metadata.');
    return names;
  },
  taskDetail: async (name: string, signal?: AbortSignal): Promise<TaskDetail> => {
    const detail = await get<TaskDetail>(`/api/tasks/${encodeURIComponent(name)}`, signal);
    if (
      !detail ||
      typeof detail.name !== 'string' ||
      !Array.isArray(detail.plugins) ||
      !detail.plugins.every(
        (plugin) => typeof plugin === 'string' && /^[a-z][a-z0-9_]{0,127}$/.test(plugin),
      ) ||
      detail.configAvailable !== false ||
      detail.executionEnabled !== false
    )
      throw new Error('Invalid task metadata.');
    // Allowlist metadata even if a future server adds other properties.
    return {
      name: detail.name,
      plugins: detail.plugins,
      configAvailable: false,
      executionEnabled: false,
    };
  },
  invalidateSeriesArtwork: async (id: number | string) => {
    const csrf = await get<{ token: string }>('/api/auth/csrf');
    const response = await fetch(`/api/series/${encodeURIComponent(id)}/artwork/invalidate`, {
      method: 'POST',
      headers: { 'X-CSRF-TOKEN': csrf.token },
    });
    if (!response.ok) throw new Error('Artwork refresh failed. Check your session and try again.');
  },
  seriesDetail: (id: number | string, signal?: AbortSignal) =>
    get<SeriesSummary>(`/api/series/${encodeURIComponent(id)}`, signal),
  series: async (
    options: {
      page: number;
      perPage: number;
      query: string;
      inConfig: 'all' | 'configured' | 'unconfigured';
      order?: 'asc' | 'desc';
    },
    signal?: AbortSignal,
  ): Promise<SeriesPage> => {
    const params = new URLSearchParams({
      page: String(options.page),
      per_page: String(options.perPage),
      in_config: options.inConfig,
    });
    if (options.query.trim()) params.set('query', options.query.trim());
    if (options.order) params.set('order', options.order);
    const response = await fetch('/api/series?' + params, {
      signal,
      headers: { Accept: 'application/json' },
    });
    if (response.status === 404 && response.headers.has('X-Total-Count'))
      throw new SeriesPageOutOfRangeError(
        paginationHeader(response, 'X-Total-Count', 0),
        paginationHeader(response, 'X-Pagination-Per-Page', 1),
      );
    if (!response.ok) throw new Error('Series request failed: ' + response.status);
    const items = (await response.json()) as SeriesSummary[];
    if (!Array.isArray(items)) throw new Error('Invalid series response.');
    return {
      items,
      total: paginationHeader(response, 'X-Total-Count', 0),
      page: paginationHeader(response, 'X-Pagination-Page', 1),
      perPage: paginationHeader(response, 'X-Pagination-Per-Page', 1),
    };
  },
};
