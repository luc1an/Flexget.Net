import { get } from './api';

export type Option = { disposition: string; consequences: string[] };
export type Conflict = {
  key: string;
  type: string;
  series: string | null;
  seriesName: string | null;
  episode: string | null;
  revision: string;
  evidence: unknown;
  options: Option[];
  procedure: string;
  resolved: boolean;
  stale: boolean;
  disposition: { id: string; disposition: string; created: string } | null;
};
export type Conflicts = { total: number; unresolved: number; items: Conflict[] };
export type Disposition = {
  id: string;
  type: string;
  key: string;
  disposition: string;
  reason: string;
  created: string;
  superseded: boolean;
  state: 'complete' | 'pending-projection' | 'replaced' | 'lapsed';
};
export type DecisionRequest = {
  key: string;
  revision: string;
  disposition: string;
  reason: string;
  requestId: string;
  confirm: boolean;
  series?: string;
  supersedes?: string;
};

export type Condition = {
  code: string;
  verdict: 'satisfied' | 'failed' | 'unknown' | 'pending' | 'not-applicable';
  explanation: string | null;
};
export type RetiredGeneration = {
  generationId: string;
  retiredAt: string;
  affectedSeries: number | null;
  integrity: 'verified' | 'mismatch' | 'no-manifest';
  matchesReview: boolean | null;
  digest: string | null;
  tables: { name: string; rows: number }[];
};

const messages: Record<string, string> = {
  'recovery-evidence-stale':
    'The evidence changed since you reviewed it. Refresh and review again.',
  'recovery-torrent-present':
    'Transmission has this torrent, so it was sent. Reconcile the submission instead.',
  'recovery-transmission-unavailable':
    'Transmission could not be asked, so nothing was released. Try again when it is reachable.',
  'transmission-target-changed':
    'The configured Transmission server is not the one this submission was sent to.',
  'recovery-already-resolved': 'A decision already holds. Withdraw or replace it explicitly.',
  'recovery-disposition-not-allowed': 'That decision is not allowed for this conflict.',
  'recovery-scope-changed':
    'The library changed since it was reviewed, so nothing was archived. Review it again.',
  'recovery-disposition-replaced': 'A later decision replaced this one.',
  'execution-busy': 'An execution is running. Try again when it has finished.',
  'series-import-busy': 'An import is running. Try again when it has finished.',
  'recovery-series-unknown': 'No series of yours has that id.',
};

function check(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid recovery response.');
}
const word = (v: unknown): v is string => typeof v === 'string' && v.length > 0 && v.length <= 512;

function conflict(c: Conflict): Conflict {
  check(
    c &&
      word(c.key) &&
      word(c.type) &&
      word(c.procedure) &&
      /^[0-9a-f]{64}$/.test(c.revision) &&
      Array.isArray(c.options) &&
      c.options.every((o) => word(o.disposition) && Array.isArray(o.consequences)) &&
      typeof c.resolved === 'boolean' &&
      typeof c.stale === 'boolean',
  );
  return c;
}

async function post(path: string, body: object) {
  const csrf = await get<{ token: string }>('/api/auth/csrf');
  const response = await fetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf.token },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    let code = '';
    try {
      code = String(((await response.json()) as { error?: unknown }).error ?? '');
    } catch {
      /* Fixed fallback only. */
    }
    throw new Error(
      Object.hasOwn(messages, code)
        ? messages[code]
        : response.status === 401 || response.status === 403
          ? 'Your account is not a recovery operator.'
          : 'The decision was not recorded. Refresh and try again.',
    );
  }
  return response.json();
}

export const nativeHistoryApi = {
  conflicts: async (signal?: AbortSignal): Promise<Conflicts> => {
    const v = await get<Conflicts>('/api/management/recovery/conflicts?perPage=100', signal);
    check(v && Array.isArray(v.items) && v.items.length <= 100 && Number.isInteger(v.total));
    return { total: v.total, unresolved: v.unresolved, items: v.items.map(conflict) };
  },
  dispositions: async (signal?: AbortSignal): Promise<Disposition[]> => {
    const v = await get<{ items: Disposition[] }>(
      '/api/management/recovery/dispositions?perPage=100',
      signal,
    );
    check(v && Array.isArray(v.items) && v.items.length <= 100);
    return v.items;
  },
  generations: async (signal?: AbortSignal): Promise<RetiredGeneration[]> => {
    const v = await get<{ items: RetiredGeneration[] }>(
      '/api/management/recovery/generations',
      signal,
    );
    check(v && Array.isArray(v.items) && v.items.length <= 10);
    return v.items;
  },
  decide: (request: DecisionRequest) =>
    post('/api/management/recovery/dispositions', request) as Promise<Disposition>,
  apply: (id: string) =>
    post(
      `/api/management/recovery/dispositions/${encodeURIComponent(id)}/apply`,
      {},
    ) as Promise<Disposition>,
};
