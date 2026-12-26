import type { MetadataReference } from './metadataApi';
import { get } from './api';
import { isArtworkStatus } from './artworkPresentation';
import { isArtworkUrl } from './MediaThumbnail';
import { defaultOrderingMode, isOrderingMode, type OrderingMode } from './ordering';
import { isSequenceIdentifier } from './releaseIdentifiers';

export type Counts = { accepted: number; rejected: number; undecided: number };
export type SimulationSummary = {
  simulationId: string;
  task: string;
  simulationTime: string;
  status: 'partial' | 'completed';
  summary: Counts;
  sourceGeneration: string;
};
export type SimulationEntry = {
  downloadAvailable?: boolean;
  artworkUrl?: string | null;
  artworkStatus?: string | null;
  metadata?: MetadataReference | null;
  movie?: {
    title: string | null;
    year: number | null;
    metadata: string;
    history: string;
    watchlist?: string;
  };
  id: string;
  title: string;
  series: string | null;
  episode: string | null;
  quality: string | null;
  downloadedReleases: number | null;
  decision: 'accepted' | 'rejected' | 'undecided';
  reason: string;
  trace: string[];
  unsupportedRules: string[];
  sourceVerified: boolean;
  provisional: boolean;
  subscription?: string;
  eligibility?: string;
  ranking?: string;
  history?: string;
  sqliteHistoryStatus?: string;
  downloadedQuality?: string;
  upgradeEligibility?: string;
  filesystem?: string;
  seriesIdentification?: string;
  // The 1-based position of the candidate in the captured RSS source order. The
  // identifier of a candidate is always "E" plus this number.
  sourceIndex: number;
};
export type SimulationResult = SimulationSummary & {
  mode: 'simulation';
  effectsEnabled: false;
  nonDurable: true;
  privacy: string;
  entries: SimulationEntry[];
  unsupportedRules: string[];
  inputSource?: 'captured' | 'configured';
  // The order of the entries. It never changes a candidate identity or a decision.
  orderingMode: OrderingMode;
};
const code = (v: unknown): v is string =>
  typeof v === 'string' && /^[a-zA-Z0-9_.:+ =-]{1,256}$/.test(v);
const codes = (v: unknown): v is string[] => Array.isArray(v) && v.length <= 64 && v.every(code);
// Display only our closed diagnostic vocabulary, never arbitrary response bodies.
const failures: Record<string, string> = {
  'choose-one-rss-input': 'Choose either the configured feed or captured RSS XML.',
  'configured-rss-unavailable':
    'This task has no supported configured RSS feed. Check the active configuration.',
  'configured-rss-url-not-supported':
    'Configured RSS fetching supports HTTP on port 80 or HTTPS on port 443, without URL user information or fragments.',
  'configured-rss-address-not-allowed':
    'The configured feed must resolve only to public internet addresses. Private and reserved destinations are blocked.',
  'configured-rss-redirect-not-supported':
    'The configured feed returned an unsupported redirect, exceeded five redirects, or redirected from HTTPS to HTTP. Use its final HTTPS feed URL or supply captured XML.',
  'configured-rss-request-failed':
    'The configured feed could not be fetched. Check connectivity and feed authentication in the server configuration.',
  'configured-rss-size-limit': 'The configured RSS response exceeds the 1 MiB limit.',
  'simulation-cancelled-or-time-limit':
    'The simulation was cancelled or exceeded its time limit. You can retry or supply captured XML.',
  'task-and-captured-rss-required': 'Select a task and supply captured RSS XML.',
  'captured-rss-url-not-xml':
    'Supply the captured RSS XML contents, not a feed URL. This simulation does not fetch feeds.',
  'captured-rss-malformed':
    'The captured input is not valid supported RSS/Atom XML. Supply the feed contents, not a URL or an HTML page.',
  'captured-rss-unsupported':
    'The captured feed uses a feature not supported by the offline RSS parser.',
  'captured-rss-resource-limit': 'The captured feed exceeds a parsing resource limit.',
  'captured-rss-missing-entry-metadata':
    "One or more feed items lack a usable title or download link under this task's RSS settings. No items were silently discarded.",
  'captured-rss-malformed-or-missing-entry-metadata':
    "The captured RSS is malformed or an item lacks a usable title or link under this task's RSS settings.",
  'simulation-time-requires-explicit-offset':
    'Simulation time must include a timezone, for example 2026-10-26T12:00:00Z.',
  'simulation-time-out-of-range': 'Simulation time must be between 2000 and 2100.',
  'configured-task-not-found':
    'The selected task is no longer configured. Refresh Tasks and select it again.',
  'source-pair-not-configured':
    'Configure both copied source files in Settings before running a simulation.',
  'simulation-input-or-sources-unavailable':
    'The request or active configuration could not be validated. Check Settings and the captured input.',
};
const parserFailures: Record<string, string> = {
  MissingTitle: 'Missing usable title',
  MissingUrl: 'Missing usable link',
  NonTextField: 'Non-text field',
  MalformedXml: 'Malformed XML or prohibited XML construct',
  UnsupportedFeed: 'Unsupported feed format',
  UnsupportedStructure: 'Unsupported XML structure',
  UnsupportedHtml: 'Unsupported HTML markup',
  UnsupportedDate: 'Unsupported date format',
  UnsupportedEncoding: 'Unsupported encoding',
  UnsupportedConfiguration: 'Unsupported RSS settings',
  UnsupportedMetadata: 'Unsupported metadata',
  InputLimit: 'Input size limit',
  NodeLimit: 'XML node limit',
  DepthLimit: 'XML depth limit',
  TextLimit: 'Field text length limit',
  EntryLimit: 'Feed item limit',
  WorkLimit: 'Parsing work limit',
  OutputLimit: 'Parsed output limit',
};
async function failure(response: Response): Promise<Error> {
  // Check the bounded body as text before parsing; no response text is echoed.
  let diagnostic: unknown;
  let details = '';
  if (response.headers.get('Content-Type')?.includes('application/json')) {
    const reader = response.body?.getReader();
    if (reader) {
      let size = 0;
      const chunks: Uint8Array[] = [];
      try {
        for (;;) {
          const next = await reader.read();
          if (next.done) break;
          size += next.value.length;
          if (size > 4096) {
            await reader.cancel();
            break;
          }
          chunks.push(next.value);
        }
        if (size <= 4096) {
          const bytes = new Uint8Array(size);
          let offset = 0;
          for (const chunk of chunks) {
            bytes.set(chunk, offset);
            offset += chunk.length;
          }
          const body = JSON.parse(new TextDecoder().decode(bytes)) as {
            error?: unknown;
            diagnostics?: unknown;
          } | null;
          diagnostic = body?.error;
          if (Array.isArray(body?.diagnostics))
            details = body.diagnostics
              .slice(0, 16)
              .flatMap((d: unknown) => {
                if (!d || typeof d !== 'object') return [];
                const { code, item } = d as { code?: unknown; item?: unknown };
                if (typeof code !== 'string' || !Object.hasOwn(parserFailures, code)) return [];
                return [
                  parserFailures[code] +
                    (typeof item === 'number' && Number.isInteger(item) && item > 0 && item <= 1000
                      ? ` (item ${item})`
                      : ''),
                ];
              })
              .join('; ');
        }
      } catch {
        /* Fall back to a fixed status message. */
      } finally {
        reader.releaseLock();
      }
    }
  }
  if (typeof diagnostic === 'string' && Object.hasOwn(failures, diagnostic))
    return new Error(failures[diagnostic] + (details ? ` ${details}.` : ''));
  return new Error(
    response.status === 400
      ? 'Request rejected (400). Refresh the page to renew session security, then retry with captured RSS XML. If it persists, sign out and sign in again.'
      : response.status === 401 || response.status === 403
        ? 'Your session is unavailable. Sign in again before simulating.'
        : response.status === 409
          ? 'Another simulation is running. Try again shortly.'
          : response.status === 413
            ? 'Captured RSS exceeds the resource limit.'
            : response.status === 408
              ? 'Simulation cancelled or time limit reached.'
              : `Simulation unavailable (${response.status}). Check your session, captured XML and active source pair.`,
  );
}
function check(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid simulation response.');
}
function summary(v: SimulationSummary): SimulationSummary {
  check(
    v &&
      /^sim-[a-f0-9]{32}$/.test(v.simulationId) &&
      /^T[0-9]+$/.test(v.task) &&
      /^src-[a-f0-9]{16}$/.test(v.sourceGeneration) &&
      Number.isFinite(Date.parse(v.simulationTime)) &&
      ['partial', 'completed'].includes(v.status) &&
      v.summary &&
      Object.values(v.summary).length === 3 &&
      Object.values(v.summary).every((n) => Number.isInteger(n) && n >= 0 && n <= 500),
  );
  return {
    simulationId: v.simulationId,
    task: v.task,
    simulationTime: v.simulationTime,
    sourceGeneration: v.sourceGeneration,
    status: v.status,
    summary: {
      accepted: v.summary.accepted,
      rejected: v.summary.rejected,
      undecided: v.summary.undecided,
    },
  };
}
function result(v: SimulationResult): SimulationResult {
  const s = summary(v);
  check(
    v.mode === 'simulation' &&
      v.effectsEnabled === false &&
      v.nonDurable === true &&
      [
        'titles-urls-config-values-and-legacy-identifiers-withheld',
        'explicit-opt-in-titles-visible-urls-config-values-and-legacy-identifiers-withheld',
      ].includes(v.privacy) &&
      Array.isArray(v.entries) &&
      v.entries.length <= 500 &&
      codes(v.unsupportedRules),
  );
  const entries = v.entries.map((e) => {
    check(
      Number.isInteger(e.sourceIndex) &&
        e.sourceIndex >= 1 &&
        e.sourceIndex <= v.entries.length &&
        e.id === `E${e.sourceIndex}` &&
        (v.privacy === 'titles-urls-config-values-and-legacy-identifiers-withheld'
          ? e.title === `Entry ${e.sourceIndex}`
          : typeof e.title === 'string' && e.title.length > 0 && e.title.length <= 16384) &&
        (e.series === null ||
          (v.privacy.startsWith('explicit-opt-in-') &&
            typeof e.series === 'string' &&
            e.series.length > 0 &&
            e.series.length <= 256)) &&
        (e.episode === null ||
          /^S[0-9]+(?:E[0-9]+)?$/.test(e.episode) ||
          isSequenceIdentifier(e.episode)) &&
        (e.quality === null || code(e.quality)) &&
        (e.downloadedReleases === null ||
          (Number.isInteger(e.downloadedReleases) &&
            e.downloadedReleases >= 0 &&
            e.downloadedReleases <= 4096)) &&
        ['accepted', 'rejected', 'undecided'].includes(e.decision) &&
        code(e.reason) &&
        codes(e.trace) &&
        codes(e.unsupportedRules) &&
        typeof e.sourceVerified === 'boolean' &&
        (e.downloadAvailable === undefined || typeof e.downloadAvailable === 'boolean') &&
        typeof e.provisional === 'boolean',
    );
    const assessment = {
      subscription: e.subscription,
      eligibility: e.eligibility,
      ranking: e.ranking,
      history: e.history,
      sqliteHistoryStatus: e.sqliteHistoryStatus,
      downloadedQuality: e.downloadedQuality,
      upgradeEligibility: e.upgradeEligibility,
      filesystem: e.filesystem,
    };
    const allowed = {
      sqliteHistoryStatus: [
        'not-evaluated',
        'not-required',
        'complete',
        'incomplete',
        'unavailable',
        'ambiguous',
        'unsupported',
      ],
      downloadedQuality: ['unknown', 'not-required', 'none', 'equivalent-or-better', 'lower-only'],
      upgradeEligibility: [
        'unknown',
        'not-required',
        'proper-replacement',
        'allowed',
        'duplicate',
        'not-improvement',
        'disabled',
        'before-begin',
        'not-needed',
      ],
      filesystem: [
        'checked',
        'not-configured',
        'unsupported-configuration',
        'not-required-rejected',
        'not-required-unsubscribed',
        'unavailable',
      ],
      subscription: ['not-evaluated', 'matched', 'unmatched'],
      eligibility: [
        'not-evaluated',
        'pending',
        'eligible',
        'ineligible',
        'quality-prohibited',
        'season-pack-disabled',
        'not-subscribed',
        'parse-only',
        // A rule, a name or a history nothing can be decided from.
        'unsupported',
        'unknown',
      ],
      ranking: ['not-ranked', 'best-eligible', 'inferior-eligible'],
      history: [
        'not-evaluated',
        'not-required',
        'unknown',
        'downloaded',
        'no-downloaded-match',
        'proper-replacement',
        'upgrade-allowed',
        'before-begin',
      ],
    };
    for (const key of Object.keys(assessment) as (keyof typeof assessment)[])
      check(assessment[key] === undefined || allowed[key].includes(assessment[key]!));
    let movie: SimulationEntry['movie'];
    if (e.movie != null) {
      const m = e.movie;
      check(
        (m.title === null ||
          (v.privacy.startsWith('explicit-opt-in-') &&
            typeof m.title === 'string' &&
            m.title.length > 0 &&
            m.title.length <= 512)) &&
          (m.year === null || (Number.isInteger(m.year) && m.year >= 1870 && m.year <= 2100)) &&
          [
            'feed-id',
            'tmdb-match',
            'id-missing',
            'id-conflict',
            'title-year-unrecognized',
            'lookup-not-configured',
            'lookup-disabled',
            'lookup-configuration-invalid',
            'lookup-limit',
            'lookup-timeout',
            'lookup-unavailable',
            'lookup-invalid-response',
            'lookup-no-match',
            'lookup-ambiguous',
          ].includes(m.metadata) &&
          [
            'unavailable',
            'not-evaluated',
            'missing-id',
            'previously-seen',
            'duplicate-in-feed',
            'checked-no-match',
          ].includes(m.history),
      );
      check(
        m.watchlist === undefined ||
          ['not-configured', 'unavailable', 'missing-id', 'matched', 'not-matched'].includes(
            m.watchlist,
          ),
      );
      movie = {
        title: m.title,
        year: m.year,
        metadata: m.metadata,
        history: m.history,
        ...(m.watchlist !== undefined ? { watchlist: m.watchlist } : {}),
      };
    }
    return {
      id: e.id,
      sourceIndex: e.sourceIndex,
      title: e.title,
      ...(isArtworkUrl(e.artworkUrl) ? { artworkUrl: e.artworkUrl } : {}),
      ...(isArtworkStatus(e.artworkStatus) ? { artworkStatus: e.artworkStatus } : {}),
      ...(v.privacy.startsWith('explicit-opt-in-') &&
      e.metadata &&
      /^[a-f0-9]{64}$/.test(e.metadata.key)
        ? {
            metadata: {
              key: e.metadata.key,
              tmdbId: e.metadata.tmdbId,
              selection: e.metadata.selection,
              title: typeof e.metadata.title === 'string' ? e.metadata.title.slice(0, 512) : null,
              year: e.metadata.year,
              posterUrl: isArtworkUrl(e.metadata.posterUrl) ? e.metadata.posterUrl : null,
            },
          }
        : {}),
      series: e.series,
      episode: e.episode,
      quality: e.quality,
      downloadedReleases: e.downloadedReleases,
      decision: e.decision,
      reason: e.reason,
      trace: e.trace,
      unsupportedRules: e.unsupportedRules,
      sourceVerified: e.sourceVerified,
      provisional: e.provisional,
      ...(e.downloadAvailable !== undefined ? { downloadAvailable: e.downloadAvailable } : {}),
      ...(movie ? { movie } : {}),
      ...Object.fromEntries(Object.entries(assessment).filter(([, v]) => v !== undefined)),
    };
  });
  check(
    s.summary.accepted === entries.filter((e) => e.decision === 'accepted').length &&
      s.summary.rejected === entries.filter((e) => e.decision === 'rejected').length &&
      s.summary.undecided === entries.filter((e) => e.decision === 'undecided').length,
  );
  check(
    v.inputSource === undefined || v.inputSource === 'captured' || v.inputSource === 'configured',
  );
  // The ordering mode is one of the two supported identifiers.
  check(isOrderingMode(v.orderingMode));
  // Every source position is present exactly once, whatever order the entries are in.
  const positions = entries.map((e) => e.sourceIndex).sort((a, b) => a - b);
  check(positions.every((value, index) => value === index + 1));
  return {
    ...s,
    mode: 'simulation',
    effectsEnabled: false,
    nonDurable: true,
    privacy: v.privacy,
    entries,
    unsupportedRules: v.unsupportedRules,
    ...(v.inputSource ? { inputSource: v.inputSource } : {}),
    orderingMode: v.orderingMode,
  };
}
export const simulationApi = {
  list: async (signal?: AbortSignal) => {
    const v = await get<{
      mode: string;
      nonDurable: boolean;
      effectsEnabled: boolean;
      capacity: number;
      items: SimulationSummary[];
    }>('/api/simulation/runs', signal);
    check(
      v &&
        v.mode === 'simulation' &&
        v.nonDurable === true &&
        v.effectsEnabled === false &&
        v.capacity === 10 &&
        Array.isArray(v.items) &&
        v.items.length <= 10,
    );
    return v.items.map(summary);
  },
  detail: async (id: string, signal?: AbortSignal) =>
    result(await get<SimulationResult>('/api/simulation/runs/' + encodeURIComponent(id), signal)),
  run: async (
    task: string,
    rssXml: string,
    simulationTime: string | undefined,
    signal?: AbortSignal,
    showTitles = true,
    fetchConfiguredRss = false,
    orderingMode: OrderingMode = defaultOrderingMode,
  ) => {
    const csrf = await get<{ token: string }>('/api/auth/csrf', signal);
    check(typeof csrf.token === 'string');
    const response = await fetch('/api/simulation/run', {
      method: 'POST',
      signal,
      headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf.token },
      body: JSON.stringify({
        task,
        rssXml,
        ...(simulationTime ? { simulationTime } : {}),
        showTitles,
        ...(fetchConfiguredRss ? { fetchConfiguredRss: true } : {}),
        orderingMode,
      }),
    });
    if (!response.ok) throw await failure(response);
    return result((await response.json()) as SimulationResult);
  },
};
