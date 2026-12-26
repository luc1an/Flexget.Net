// Deterministic synthetic fixtures of the Native Series Management workspace (S9.1 Stage 8).
// Names, identities and digests are invented; nothing comes from a production installation.
import { vi } from 'vitest';

// The recorded body is whatever the page sent; each test states the shape it expects.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type Call = { method: string; path: string; body: any; headers: Record<string, string> };
type Reply = { status: number; body?: unknown };
type Handler = (call: Call) => Reply;
export type Route = Handler | Reply;

/** A fake API: exact method and path (with query) to a reply; every call is recorded. */
export function fakeServer(routes: Record<string, Route>) {
  const calls: Call[] = [];
  const fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://localhost');
    const method = (init?.method ?? 'GET').toUpperCase();
    const headers: Record<string, string> = {};
    new Headers(init?.headers).forEach((v, k) => (headers[k] = v));
    const call: Call = {
      method,
      path: url.pathname + url.search,
      body: typeof init?.body === 'string' ? JSON.parse(init.body) : undefined,
      headers,
    };
    calls.push(call);
    if (method === 'GET' && url.pathname === '/api/auth/csrf')
      return new Response(JSON.stringify({ token: 'csrf-fixture-token' }), { status: 200 });
    const route =
      routes[`${method} ${url.pathname}${url.search}`] ?? routes[`${method} ${url.pathname}`];
    if (!route) return new Response(JSON.stringify({ error: 'fixture-route-missing' }), { status: 404 });
    const reply = typeof route === 'function' ? (route as Handler)(call) : route;
    return new Response(reply.body === undefined ? '' : JSON.stringify(reply.body), {
      status: reply.status,
    });
  });
  vi.stubGlobal('fetch', fetch);
  return { calls, fetch, posts: (path: string) => calls.filter((c) => c.method === 'POST' && c.path === path) };
}

export const ok = (body: unknown) => ({ status: 200, body });
export const fail = (status: number, error?: string) => ({ status, body: error ? { error } : {} });

export const allCapabilities = {
  recoveryOperator: true,
  seriesImportOperator: true,
  installationOperator: false,
};

export const reference = (kind: string, applicability: string, extra: object = {}) => ({
  kind,
  applicability,
  referenceId: kind === 'incomplete' ? null : 'REF1',
  revision: 1,
  provenance: 'python-source-import',
  scope: 'imported-python-history',
  refusal: null,
  limitations: [],
  ...extra,
});

export const row = (name: string, extra: object = {}) => ({
  name,
  normalized: name.toLowerCase(),
  configured: true,
  tasks: ['tv'],
  identity: 'registered',
  seriesId: 'NS-' + name.toLowerCase().replaceAll(' ', '-'),
  canonicalName: name,
  lifecycle: 'discovered',
  historyState: 'complete',
  identification: 'ep',
  origin: 'import',
  reference: reference('verified-python-import', 'applicable'),
  referenceProblem: null,
  gaps: [],
  nextAction: 'none-history-established',
  categories: ['configured', 'verified-import'],
  filesystemScopes: [],
  ...extra,
});

export const summary = {
  configured: 5,
  registered: 4,
  missingIdentity: 1,
  ambiguousIdentity: 0,
  historicalOnly: 1,
  nativeSeries: 5,
  importedReferences: 1,
  applicableImported: 1,
  inapplicableImported: 0,
  verifiedImported: 1,
  applicableBaselines: 1,
  applicableReferences: 2,
  unsupported: 1,
  registeredWithoutReference: 0,
  historyNotEstablished: 1,
  reconciled: 1,
  inapplicableReferences: 0,
  evidenceUnavailable: 0,
  outstandingActions: 3,
};

export const overviewRows = [
  row('Example Fresh', {
    historyState: 'initializedempty',
    origin: 'configuration',
    reference: reference('audited-native-baseline', 'applicable', { provenance: 'audited-attested-baseline' }),
    categories: ['configured', 'applicable-baseline'],
  }),
  row('Example Imported'),
  row('Example Missing', {
    identity: 'missing-identity',
    seriesId: null,
    canonicalName: null,
    lifecycle: null,
    historyState: null,
    identification: null,
    origin: null,
    reference: null,
    gaps: ['native-identity-missing'],
    nextAction: 'register-identity',
    categories: ['configured', 'missing-identity'],
  }),
  row('Example Sequence', {
    historyState: 'incomplete',
    reference: reference('unsupported', 'unsupported', { refusal: 'history-unsupported' }),
    gaps: ['history-unsupported'],
    nextAction: 'review-unsupported-history',
    categories: ['configured', 'unsupported'],
    filesystemScopes: [{ task: 'tv', taskId: 'T1' }],
  }),
  row('Example Retired', {
    configured: false,
    tasks: [],
    identity: 'historical-only',
    nextAction: 'none-not-configured',
    categories: ['historical-only', 'verified-import'],
  }),
];

export const overview = (items = overviewRows, extra: object = {}) => ({
  state: 'assessed',
  reason: null,
  configuration: 'readable',
  assessedAt: '2026-02-01T10:00:00Z',
  summary,
  total: 5,
  filtered: items.length,
  filter: 'configured',
  page: 1,
  perPage: 25,
  items,
  ...extra,
});

export const registrationPreview = {
  configurationDigest: 'c'.repeat(64),
  names: ['Example Missing', 'Example Fresh'],
  series: [
    { name: 'Example Missing', tasks: ['tv', 'tv-hd'], alternateNames: ['Example Missing US'] },
    { name: 'Example Fresh', tasks: ['tv'], alternateNames: [] },
  ],
  establishesHistoricalCompleteness: false,
};

const baseEvidence = {
  identification: 'ep',
  origin: 'import',
  lifecycle: 'discovered',
  beginIdentifier: null,
  aliases: [],
  configuredTasks: ['tv'],
  filesystemScopes: [{ task: 'tv', taskId: 'T1' }],
  baseline: null,
  importedReleases: [],
  originalObservations: [],
  applicationOutcomes: [],
  historicalReceipts: [],
  baselineChain: [],
  reconciliations: [],
  referenceRevisions: [],
  externalEpisodeEvidence: [],
  confirmedApplicationHandoffs: 0,
  orderedHistoryRefusals: [],
};

/** Scenario C: the production-shaped unsupported sequence history, synthetic. */
export const sequenceEvidence = {
  ...baseEvidence,
  seriesId: 'NS-example-sequence',
  canonicalName: 'Example Sequence',
  historyState: 'Incomplete',
  identification: 'auto',
  historicalReceipts: [
    {
      executionId: 'exec-fixture-manual',
      entryId: 'E1',
      kind: 'historical-receipt',
      origin: 'manual',
      status: 'submitted',
      receiptStarted: '2025-10-25T19:49:09Z',
      candidateAssociation: 'unique',
      association: 'insufficient-historical-context',
      candidateSeriesId: 'NS-example-sequence',
      classifiedSeason: 1,
      classifiedEpisode: 7,
      releaseIdentity: 'unverified',
      discoverySequence: null,
      properCount: null,
      quality: null,
      titleDigest: null,
      predatesObservations: true,
      reservations: 1,
    },
  ],
  orderedHistoryRefusals: [{ code: 'imported-history-unavailable', episode: null }],
};

export const sequenceRepresentation = {
  seriesId: 'NS-example-sequence',
  historyState: 'incomplete',
  pythonSeriesId: 2,
  storedIdentification: 'sequence',
  identification: 'sequence',
  beginRow: 900,
  diagnostics: [{ code: 'unsupported-identification', kind: 'unsupported', firstRowId: 900, occurrences: 1 }],
  originalRun: 'run-fixture',
  originalFingerprint: 'sha256:' + 'a'.repeat(64),
  currentFingerprint: 'sha256:' + 'a'.repeat(64),
  originalSourceVerified: true,
  generation: 'gen-fixture',
  representationDigest: 'r'.repeat(64),
  totalRows: 1,
  releaseRows: 0,
  page: 1,
  perPage: 25,
  rows: [{ id: 900, identifier: '1', season: 0, number: 1, type: 'sequence', begin: true, releases: [] }],
  historyEffect: 'history-state-unchanged',
};

export const reconciliationView = (outcome: string, eligible: boolean, rows: object[], extra: object = {}) => ({
  revision: 'v'.repeat(64),
  outcome,
  outcomes: eligible ? [outcome] : [outcome],
  eligible,
  refusals: eligible ? [] : ['reconciliation-' + outcome],
  rows,
  originalSourceVerified: true,
  originalRun: 'run-fixture',
  generation: 'gen-fixture',
  diagnostics: [],
  presenceEpisodes: [],
  receiptLimitations: ['manual-receipt:exec-fixture-manual/E1:classified-S01E07:not-history'],
  limitations: ['historical-manual-receipts-not-attributed'],
  contradictions: [],
  coverage: null,
  historyEffect: 'history-state-unchanged',
  orderedAcceptance: 'unavailable',
  ...extra,
});

/** Scenario B: registered, no history, retained activity including a confirmed handoff. */
export const freshEvidence = {
  ...baseEvidence,
  seriesId: 'NS-example-fresh',
  canonicalName: 'Example Fresh',
  historyState: 'None',
  origin: 'configuration',
  filesystemScopes: [],
  originalObservations: [
    { executionId: 'exec-fixture-task', entryId: 'E1', sequence: 3, episode: 'S01E07', quality: '1080p webdl h264', properCount: 0, titleDigest: 'd'.repeat(64), unverified: null, baselineRun: null, association: 'unique' },
  ],
  applicationOutcomes: [
    {
      executionId: 'exec-fixture-task', entryId: 'E1', kind: 'series', state: 'handed-off', provenance: 'added',
      created: '2026-01-10T10:00:00Z', resolved: '2026-01-10T10:00:02Z', episode: 'S01E07', quality: '1080p webdl h264',
      properCount: 0, titleDigest: 'd'.repeat(64), association: 'unique', originalDiscoverySequence: 3, eventReferences: [],
      reservations: 1, confirmedHandoff: true, completedDownloadEstablished: false,
    },
  ],
  confirmedApplicationHandoffs: 1,
};

export const chainMember = (id: string, extra: object = {}) => ({
  id,
  original: true,
  supersedes: null,
  confirmed: '2026-01-15T12:00:00Z',
  invalidations: [],
  current: false,
  auditReadable: true,
  cutoff: '2026-01-01T00:00:00+00:00',
  cutoffSemantics: 'acquisitions-strictly-before-cutoff',
  dependsOnAttestation: true,
  reason: 'Synthetic baseline',
  channels: [
    { channel: 'python', basis: 'operator-attested' },
    { channel: 'ledger', basis: 'operator-attested' },
  ],
  coverage: [],
  exclusions: 0,
  supersededInvalidations: null,
  supersessionReason: null,
  resolution: null,
  ...extra,
});

/** Scenario D: an applicable baseline that was challenged and superseded, then challenged again. */
export const baselineEvidence = {
  ...freshEvidence,
  seriesId: 'NS-example-baseline',
  canonicalName: 'Example Baseline',
  historyState: 'InitializedEmpty',
  baseline: {
    id: 'HS2', original: false, supersedes: 'HB1', confirmed: '2026-01-20T12:00:00Z', cutoff: '2026-01-01T00:00:00+00:00',
    cutoffSemantics: 'acquisitions-strictly-before-cutoff', meaning: 'bounded-admissible-knowledge-not-universal-absence',
    dependsOnAttestation: true, technicalFindings: [], applicability: 'baseline-inapplicable', coverage: [],
  },
  baselineChain: [
    chainMember('HB1', { invalidations: ['baseline-context-changed'] }),
    chainMember('HS2', {
      original: false, supersedes: 'HB1', current: true, confirmed: '2026-01-20T12:00:00Z',
      invalidations: ['sources-activation-review-required'], supersededInvalidations: ['baseline-context-changed'],
      supersessionReason: 'Synthetic replacement', resolution: ['Reviewed the changed configuration'],
    }),
  ],
  referenceRevisions: [
    { sequence: 1, kind: 'baseline-established', recorded: '2026-01-15T12:00:00Z' },
    { sequence: 2, kind: 'baseline-invalidated', recorded: '2026-01-18T12:00:00Z' },
  ],
};

export const preview = (eligible: boolean, extra: object = {}) => ({
  revision: (eligible ? 'e' : 'f').repeat(64),
  refusals: eligible ? [] : ['operator-knowledge-insufficient'],
  names: ['example fresh'],
  tasks: ['tv'],
  dependsOnAttestation: true,
  eligible,
  channels: ['python', 'ledger', 'activity', 'manual', 'external', 'other'].map((channel) => ({
    channel,
    basis: eligible ? 'operator-attested' : 'unknown',
    inspections: channel === 'ledger' ? ['retained-intents:1'] : ['no-server-inspection-available'],
    providers: [],
  })),
  technicalFindings: ['native-state:integrity-ok'],
  requiredChannels: ['python', 'ledger', 'activity', 'manual', 'external', 'other'],
  technicalSources: [],
  cutoffSemantics: 'acquisitions-strictly-before-cutoff',
  ...extra,
});
