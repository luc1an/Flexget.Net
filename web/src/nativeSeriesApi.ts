// Typed contracts of the Native Series Management workspace (S9.1 Stage 8). The server stays
// authoritative: values are passed through as the server states them, unknown status values
// are kept (and shown as unrecognized, never as success), and nothing here interprets evidence.

/** Why a request did not produce an answer. Each kind is presented differently. */
export type FailureKind =
  | 'authentication'
  | 'authorization'
  | 'contract'
  | 'unavailable'
  | 'network'
  | 'refused'
  | 'stale'
  | 'concurrent'
  | 'limit'
  | 'cancelled'
  | 'not-found'
  | 'invalid-input'
  | 'outcome-unknown';

export class NativeApiError extends Error {
  constructor(
    public kind: FailureKind,
    public code: string,
    public status: number | null,
    /** The inputs that moved while a reading was assembled, by name only (never a value). */
    public changed: string[] = [],
  ) {
    super(failureMessage(kind, code));
  }
}

const codeMessages: Record<string, string> = {
  'native-registration-configuration-stale':
    'The configuration changed after the registration preview. Review the current preview again.',
  'native-registration-identity-ambiguous':
    'Several native identities or configured spellings could claim this name. Review the configuration; nothing was registered.',
  'native-registration-authority-protected':
    'A name of this series is protected by an authority operation or a freeze. Nothing was registered.',
  'native-registration-database-unpaired': 'The state and ledger databases are not paired.',
  'native-registration-series-not-configured': 'No configured task names this series.',
  'native-registration-configuration-contradictory':
    'The configured tasks contradict each other about this series (identification or begin).',
  'native-registration-configuration-unavailable': 'The configuration cannot be read.',
  'baseline-evidence-stale':
    'The evidence changed after the preview. Nothing was established; review a new preview.',
  'baseline-evidence-refused': 'The server refused this baseline. Nothing was established.',
  'baseline-already-established':
    'A baseline is already established for this series by another request.',
  'baseline-database-unpaired': 'The state and ledger databases are not paired.',
  'supersession-evidence-stale':
    'The evidence or the baseline chain changed after the preview. Nothing was recorded.',
  'supersession-evidence-refused': 'The server refused this supersession. Nothing was recorded.',
  'supersession-request-reused': 'That request identity was already used for something else.',
  'reconciliation-evidence-stale':
    'The evidence changed after the preview. Nothing was recorded; review a new preview.',
  'reconciliation-evidence-refused':
    'The server refused this reconciliation. Nothing was recorded.',
  'reconciliation-request-reused': 'That request identity was already used for something else.',
  'external-evidence-stale': 'The evidence changed after the preview. Nothing was recorded.',
  'external-request-reused': 'That request identity was already used for something else.',
  'external-acquisition-time-unverified':
    'An acquisition time cannot be recorded: no independently verified chronology exists.',
  'external-no-unambiguous-episodes':
    'The inspection found no unambiguous episode presence to record.',
  'external-identification-mismatch':
    'That identifier is not in the numbering of this series. Nothing was recorded.',
  'external-supersession-invalid':
    'Evidence can only be superseded by other evidence of the same episode.',
  'external-authority-protected': 'This series is protected by an authority operation.',
  'external-identity-ambiguous': 'The series identity is ambiguous in the configured scope.',
  'external-filesystem-scope-invalid':
    'That task has no configured filesystem scope for this series.',
  'series-import-busy': 'An import of this owner is running. Try again when it has finished.',
  'execution-busy': 'An execution is running. Try again when it has finished.',
  'overview-evidence-changed':
    'An input of the overview changed while it was assembled. Nothing of that reading is shown and nothing was changed by it; read it again once the change has finished.',
  'overview-stores-inconsistent':
    'The state store and the ledger do not belong together, so no overview is assembled from them. See Native history, readiness, for the pairing.',
  'history-evidence-changed':
    'The evidence changed while it was read. Nothing is shown from that reading; read it again.',
  'history-evidence-limit':
    'This owner retains more application records than a historical assessment can read (TD1). The evidence is unavailable, not empty.',
  'overview-limit': 'There are more series than the overview reads at once.',
  'validation-approval-not-verified':
    'The approval was recorded as pending: its final verification was not positive. It is not an approval. Refresh before deciding anything.',
  'validation-historical-context-changed':
    'The historical context changed around the approval. Nothing was approved.',
  'validation-historical-context-changing':
    'The evidence was changing while it was read. Try again shortly.',
  'validation-session-invalidated': 'The session is invalidated. Start a new session.',
  'validation-not-eligible': 'The session is not eligible for review. Nothing was approved.',
};

export function failureMessage(kind: FailureKind, code: string): string {
  if (Object.hasOwn(codeMessages, code)) return codeMessages[code];
  switch (kind) {
    case 'authentication':
      return 'You are not signed in, or your session has ended. Sign in again.';
    case 'authorization':
      return 'Your account is not authorized for this. Other operators may be.';
    case 'contract':
      return 'The server answered, but not in the form this page expects. The web application and the server may be of different versions. This is not a sign-in problem.';
    case 'unavailable':
      return 'The evidence could not be read now. It is unavailable, not empty.';
    case 'network':
      return 'The server could not be reached.';
    case 'stale':
      return 'The evidence changed after the preview. Nothing was recorded.';
    case 'concurrent':
      return 'Another operation was running or the evidence changed meanwhile. Nothing was recorded; refresh and review again.';
    case 'limit':
      return 'A resource limit was reached. The result is unavailable, not empty.';
    case 'cancelled':
      return 'The request was cancelled.';
    case 'not-found':
      return 'Not found for your account.';
    case 'invalid-input':
      return 'The server did not accept the input as given.';
    case 'outcome-unknown':
      return 'The outcome is unknown: the request may or may not have been recorded. The current state is read again before anything else is offered. Nothing is retried automatically.';
    default:
      return 'The server refused this' + (code ? ': ' + code.replaceAll('-', ' ') : '') + '.';
  }
}

function classify(status: number, code: string): FailureKind {
  if (status === 401) return 'authentication';
  if (status === 403) return 'authorization';
  if (status === 404) return 'not-found';
  if (status === 408 || code.endsWith('-cancelled')) return 'cancelled';
  if (code.endsWith('-stale') || code === 'native-registration-configuration-stale') return 'stale';
  if (
    code === 'series-import-busy' ||
    code === 'execution-busy' ||
    code.endsWith('-evidence-changed') ||
    code.endsWith('-context-changing') ||
    code.endsWith('-changed-during-assessment')
  )
    return 'concurrent';
  if (code.endsWith('-limit')) return 'limit';
  if (status >= 500 || code.endsWith('-unavailable')) return 'unavailable';
  if (status === 400) return 'invalid-input';
  return 'refused';
}

async function errorBody(response: Response): Promise<{ code: string; changed: string[] }> {
  try {
    const body = (await response.json()) as { error?: unknown; changed?: unknown };
    const code =
      typeof body.error === 'string' && /^[a-z0-9:-]{1,128}$/.test(body.error) ? body.error : '';
    // Names of moved inputs only; anything else is not repeated.
    const changed = Array.isArray(body.changed)
      ? body.changed.filter(
          (c): c is string => typeof c === 'string' && /^[a-z][a-z-]{0,63}$/.test(c),
        )
      : [];
    return { code, changed: changed.slice(0, 16) };
  } catch {
    return { code: '', changed: [] };
  }
}

async function request(path: string, init: RequestInit, signal?: AbortSignal) {
  try {
    return await fetch(path, { ...init, signal, credentials: 'same-origin' });
  } catch (e) {
    if (signal?.aborted || (e instanceof DOMException && e.name === 'AbortError'))
      throw new NativeApiError('cancelled', '', null);
    throw new NativeApiError('network', '', null);
  }
}

/** A read. A failed read changes nothing, so it is never an unknown outcome. */
export async function read<T>(
  path: string,
  validate: (value: unknown) => value is T,
  signal?: AbortSignal,
): Promise<T> {
  const response = await request(path, { headers: { Accept: 'application/json' } }, signal);
  if (!response.ok) {
    const { code, changed } = await errorBody(response);
    throw new NativeApiError(classify(response.status, code), code, response.status, changed);
  }
  let value: unknown;
  try {
    value = await response.json();
  } catch {
    throw new NativeApiError('contract', '', response.status);
  }
  if (!validate(value)) throw new NativeApiError('contract', '', response.status);
  return value;
}

/**
 * A mutation with the existing antiforgery protection. A preview mutates nothing; a
 * confirmation may have been recorded even when no answer arrives, so an interrupted, failed
 * or unreadable answer to a confirmation is an unknown outcome, never "nothing happened".
 */
async function send<T>(
  path: string,
  body: object,
  validate: (value: unknown) => value is T,
  confirmation: boolean,
): Promise<T> {
  const token = await read(
    '/api/auth/csrf',
    (v): v is { token: string } => isObject(v) && typeof v.token === 'string',
  );
  let response: Response;
  try {
    response = await fetch(path, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token.token },
      body: JSON.stringify(body),
    });
  } catch {
    throw new NativeApiError(confirmation ? 'outcome-unknown' : 'network', '', null);
  }
  if (!response.ok) {
    const { code } = await errorBody(response);
    const kind = classify(response.status, code);
    // A refusal with a stated reason recorded nothing. A server error, a cancellation or an
    // unexplained answer to a confirmation leaves its outcome unknown.
    if (
      confirmation &&
      (kind === 'unavailable' || kind === 'cancelled' || (response.status >= 500 && !code))
    )
      throw new NativeApiError('outcome-unknown', code, response.status);
    throw new NativeApiError(kind, code, response.status);
  }
  let value: unknown;
  try {
    value = await response.json();
  } catch {
    throw new NativeApiError(confirmation ? 'outcome-unknown' : 'contract', '', response.status);
  }
  if (!validate(value))
    throw new NativeApiError(confirmation ? 'outcome-unknown' : 'contract', '', response.status);
  return value;
}

type Json = Record<string, unknown>;
export const isObject = (v: unknown): v is Json =>
  typeof v === 'object' && v !== null && !Array.isArray(v);
const isString = (v: unknown): v is string => typeof v === 'string';
const isStrings = (v: unknown): v is string[] => Array.isArray(v) && v.every(isString);
const isOptionalString = (v: unknown): v is string | null => v === null || isString(v);
const isCount = (v: unknown): v is number => Number.isSafeInteger(v) && (v as number) >= 0;

// ---------------------------------------------------------------- capabilities

export type Capabilities = {
  recoveryOperator: boolean;
  seriesImportOperator: boolean;
  installationOperator: boolean;
};
const isCapabilities = (v: unknown): v is Capabilities =>
  isObject(v) &&
  ['recoveryOperator', 'seriesImportOperator', 'installationOperator'].every(
    (k) => typeof v[k] === 'boolean',
  );

// ---------------------------------------------------------------- overview

export type OverviewReference = {
  kind: string;
  applicability: string;
  referenceId: string | null;
  revision: number;
  provenance: string;
  scope: string;
  refusal: string | null;
  limitations: string[];
};
export type OverviewRow = {
  name: string;
  normalized: string;
  configured: boolean | null;
  tasks: string[];
  identity: string;
  seriesId: string | null;
  canonicalName: string | null;
  lifecycle: string | null;
  historyState: string | null;
  identification: string | null;
  origin: string | null;
  reference: OverviewReference | null;
  referenceProblem: string | null;
  gaps: string[];
  nextAction: string;
  categories: string[];
  filesystemScopes: { task: string; taskId: string }[];
};
export const overviewSummaryKeys = [
  'configured',
  'registered',
  'missingIdentity',
  'ambiguousIdentity',
  'historicalOnly',
  'nativeSeries',
  'importedReferences',
  'applicableImported',
  'inapplicableImported',
  'verifiedImported',
  'applicableBaselines',
  'applicableReferences',
  'unsupported',
  'registeredWithoutReference',
  'historyNotEstablished',
  'reconciled',
  'inapplicableReferences',
  'evidenceUnavailable',
  'outstandingActions',
] as const;
export type OverviewSummary = Record<(typeof overviewSummaryKeys)[number], number | null>;
export type Overview = {
  state: string;
  reason: string | null;
  configuration: string;
  assessedAt: string;
  summary: OverviewSummary;
  /** The pairing state of the stores the overview was read from. */
  stores?: string;
  total: number;
  filtered: number;
  filter: string;
  page: number;
  perPage: number;
  items: OverviewRow[];
};
export const overviewFilters = [
  'configured',
  'all',
  'missing-identity',
  'ambiguous-identity',
  'registered-without-reference',
  'applicable-baseline',
  'imported-reference',
  'applicable-imported-reference',
  'inapplicable-imported-reference',
  'unsupported',
  'reconciled',
  'inapplicable-reference',
  'evidence-unavailable',
  'historical-only',
] as const;
export type OverviewFilter = (typeof overviewFilters)[number];

const isReference = (v: unknown): v is OverviewReference =>
  isObject(v) &&
  isString(v.kind) &&
  isString(v.applicability) &&
  isOptionalString(v.referenceId) &&
  Number.isSafeInteger(v.revision) &&
  isString(v.provenance) &&
  isString(v.scope) &&
  isOptionalString(v.refusal) &&
  isStrings(v.limitations);
const isRow = (v: unknown): v is OverviewRow =>
  isObject(v) &&
  isString(v.name) &&
  isString(v.normalized) &&
  (v.configured === null || typeof v.configured === 'boolean') &&
  isStrings(v.tasks) &&
  isString(v.identity) &&
  isOptionalString(v.seriesId) &&
  isOptionalString(v.canonicalName) &&
  isOptionalString(v.historyState) &&
  (v.reference === null || isReference(v.reference)) &&
  isOptionalString(v.referenceProblem) &&
  isStrings(v.gaps) &&
  isString(v.nextAction) &&
  isStrings(v.categories) &&
  Array.isArray(v.filesystemScopes) &&
  v.filesystemScopes.every((s) => isObject(s) && isString(s.task) && isString(s.taskId)) &&
  // A registered identity always names its series; a missing one never invents one.
  (v.identity !== 'registered' || isString(v.seriesId)) &&
  (v.identity !== 'missing-identity' || v.seriesId === null);
const isOverview = (v: unknown): v is Overview =>
  isObject(v) &&
  isString(v.state) &&
  isString(v.configuration) &&
  isObject(v.summary) &&
  overviewSummaryKeys.every((k) => {
    const value = (v.summary as Json)[k];
    return value === null || isCount(value);
  }) &&
  isCount(v.total) &&
  isCount(v.filtered) &&
  isCount(v.page) &&
  isCount(v.perPage) &&
  Array.isArray(v.items) &&
  v.items.length <= 100 &&
  v.items.every(isRow);

// ---------------------------------------------------------------- series evidence

export type Coverage = {
  id: string;
  disposition: string;
  availability: string;
  through: string;
  limitations: number;
  contradictions: number;
};
export type ChainMember = {
  id: string;
  original: boolean;
  supersedes: string | null;
  confirmed: string;
  invalidations: string[];
  current: boolean;
  auditReadable: boolean;
  cutoff: string | null;
  cutoffSemantics: string | null;
  dependsOnAttestation: boolean | null;
  reason: string | null;
  channels: { channel: string; basis: string }[] | null;
  coverage: Coverage[] | null;
  exclusions: number | null;
  supersededInvalidations: string[] | null;
  supersessionReason: string | null;
  resolution: string[] | null;
};
export type Evidence = {
  seriesId: string;
  historyState: string;
  identification: string;
  origin: string;
  canonicalName: string;
  lifecycle: string;
  beginIdentifier: string | null;
  aliases: string[];
  /** Null when the configuration cannot be read: unknown, never "none". */
  configuredTasks: string[] | null;
  filesystemScopes: { task: string; taskId: string }[] | null;
  baseline: {
    id: string;
    original: boolean;
    supersedes: string | null;
    confirmed: string;
    cutoff: string;
    cutoffSemantics: string;
    meaning: string;
    dependsOnAttestation: boolean;
    technicalFindings: string[] | null;
    applicability: string;
    coverage: Coverage[];
  } | null;
  importedReleases: {
    identifier: string;
    quality: string | null;
    properCount: number | null;
    downloaded: boolean;
    importRun: string | null;
    origin: string;
  }[];
  originalObservations: {
    executionId: string;
    entryId: string;
    sequence: number;
    episode: string | null;
    quality: string | null;
    properCount: number | null;
    titleDigest: string | null;
    unverified: string | null;
    baselineRun: string | null;
    association: string;
  }[];
  applicationOutcomes: {
    executionId: string;
    entryId: string;
    kind: string;
    state: string;
    provenance: string | null;
    created: string;
    resolved: string | null;
    episode: string | null;
    quality: string | null;
    properCount: number | null;
    titleDigest: string | null;
    association: string;
    originalDiscoverySequence: number | null;
    reservations: number;
    confirmedHandoff: boolean;
    completedDownloadEstablished: false;
  }[];
  historicalReceipts: {
    executionId: string;
    entryId: string;
    kind: string;
    origin: string;
    status: string;
    receiptStarted: string;
    candidateAssociation: string;
    association: string;
    classifiedSeason: number | null;
    classifiedEpisode: number | null;
    classifiedNumber?: string | null;
    releaseIdentity: string;
    discoverySequence: null;
    properCount: null;
    quality: null;
    titleDigest: null;
    predatesObservations: boolean;
    reservations: number;
  }[];
  baselineChain: ChainMember[];
  reconciliations: {
    id: string;
    outcome: string;
    confirmed: string;
    historyEffect: string;
    applicability: string;
  }[];
  referenceRevisions: { sequence: number; kind: string; recorded: string }[];
  externalEpisodeEvidence: {
    id: string;
    episode: string;
    kind: string;
    recorded: string;
    acquired: string | null;
    quality: string | null;
    properCount: number | null;
    fingerprint: string | null;
    attributeBasis: string;
    statusRevision: string;
    statuses: { id: string; status: string; supersededBy: string | null; recorded: string }[];
    orderedRelease: false;
    completedDownloadEstablished: false;
  }[];
  confirmedApplicationHandoffs: number;
  /** Why ordered history cannot be read, with the episode when one is named. */
  orderedHistoryRefusals: { code: string; episode: string | null }[];
};
const isEvidence = (v: unknown): v is Evidence =>
  isObject(v) &&
  isString(v.seriesId) &&
  isString(v.historyState) &&
  isString(v.canonicalName) &&
  isStrings(v.aliases) &&
  (v.configuredTasks === null || isStrings(v.configuredTasks)) &&
  (v.filesystemScopes === null ||
    (Array.isArray(v.filesystemScopes) &&
      v.filesystemScopes.every((s) => isObject(s) && isString(s.task) && isString(s.taskId)))) &&
  (v.baseline === null ||
    (isObject(v.baseline) &&
      isString(v.baseline.id) &&
      isString(v.baseline.applicability) &&
      isString(v.baseline.cutoff) &&
      Array.isArray(v.baseline.coverage))) &&
  [
    'importedReleases',
    'originalObservations',
    'applicationOutcomes',
    'historicalReceipts',
    'baselineChain',
    'reconciliations',
    'referenceRevisions',
    'externalEpisodeEvidence',
  ].every((k) => Array.isArray(v[k])) &&
  // A handoff is never a completed download and external evidence is never an ordered release.
  (v.applicationOutcomes as Json[]).every(
    (o) => isObject(o) && o.completedDownloadEstablished === false && isString(o.state),
  ) &&
  (v.externalEpisodeEvidence as Json[]).every(
    (e) =>
      isObject(e) &&
      e.orderedRelease === false &&
      e.completedDownloadEstablished === false &&
      isString(e.kind) &&
      Array.isArray(e.statuses),
  ) &&
  (v.baselineChain as Json[]).every(
    (m) =>
      isObject(m) &&
      isString(m.id) &&
      isStrings(m.invalidations) &&
      typeof m.current === 'boolean' &&
      typeof m.auditReadable === 'boolean',
  ) &&
  // At most one member is current.
  (v.baselineChain as Json[]).filter((m) => m.current === true).length <= 1 &&
  (v.reconciliations as Json[]).every((r) => isObject(r) && isString(r.applicability)) &&
  isCount(v.confirmedApplicationHandoffs) &&
  Array.isArray(v.orderedHistoryRefusals) &&
  v.orderedHistoryRefusals.every(
    (r) => isObject(r) && isString(r.code) && isOptionalString(r.episode),
  );

export type ReferenceDescriptor = {
  owner: string;
  seriesId: string;
  kind: string;
  scope: string;
  referenceId: string | null;
  revision: number;
  revisionToken: string;
  evidenceDigest: string | null;
  provenance: string;
  generation: string | null;
  auditId: string | null;
  applicability: string;
  requiredAttributes: string[];
  limitations: string[];
  refusal: string | null;
};
const isDescriptor = (v: unknown): v is ReferenceDescriptor =>
  isObject(v) &&
  isString(v.seriesId) &&
  isString(v.kind) &&
  isString(v.scope) &&
  isOptionalString(v.referenceId) &&
  Number.isSafeInteger(v.revision) &&
  isString(v.revisionToken) &&
  isOptionalString(v.evidenceDigest) &&
  isString(v.provenance) &&
  isString(v.applicability) &&
  isStrings(v.requiredAttributes) &&
  isStrings(v.limitations) &&
  isOptionalString(v.refusal);

// ---------------------------------------------------------------- registration

export type RegistrationPreview = {
  configurationDigest: string;
  names: string[];
  series: { name: string; tasks: string[]; alternateNames: string[] }[];
};
export type RegistrationResult = {
  seriesId: string;
  reused: boolean;
  lifecycle: string;
  historyState: string;
  historicalCompletenessChanged: false;
};

// ---------------------------------------------------------------- baselines

export type CoverageChannel = {
  id: string;
  disposition: string;
  availability: string;
  scope: string;
  through: string;
  references: string[];
  knowledgeBasis: string;
  statement: string;
  sufficientKnowledge: boolean;
  technicalLimitation: string;
  limitations: string[];
  contradictions: string[];
};
export type HistoricalExclusion = {
  executionId: string;
  entryId: string;
  statement: string;
  knowledgeBasis: string;
  references: string[];
  sufficientKnowledge: boolean;
};
export type BaselineProposal = {
  seriesId: string;
  cutoff: string;
  coverage: CoverageChannel[];
  exclusions: HistoricalExclusion[];
  reason: string;
};
export type ChannelBasis = {
  channel: string;
  basis: string;
  inspections: string[];
  providers: string[];
};
export type BaselinePreview = {
  revision: string;
  refusals: string[];
  eligible: boolean;
  dependsOnAttestation: boolean;
  channels: ChannelBasis[];
  technicalFindings: string[];
  requiredChannels: string[];
  technicalSources: { channel: string; disposition: string; availability: string }[];
  cutoffSemantics: string;
  names?: string[];
  tasks?: string[];
  supersedes?: string;
  supersededInvalidations?: string[];
};
const isPreview = (v: unknown): v is BaselinePreview =>
  isObject(v) &&
  isString(v.revision) &&
  isStrings(v.refusals) &&
  typeof v.eligible === 'boolean' &&
  // Eligibility is the absence of refusals: an answer that says otherwise is not this contract.
  v.eligible === (v.refusals as string[]).length < 1 &&
  typeof v.dependsOnAttestation === 'boolean' &&
  Array.isArray(v.channels) &&
  v.channels.every(
    (c) => isObject(c) && isString(c.channel) && isString(c.basis) && isStrings(c.inspections),
  ) &&
  isStrings(v.technicalFindings) &&
  isStrings(v.requiredChannels) &&
  Array.isArray(v.technicalSources) &&
  v.cutoffSemantics === 'acquisitions-strictly-before-cutoff';
export type SupersessionProposal = {
  seriesId: string;
  supersedes: string;
  replacement: BaselineProposal;
  reason: string;
  resolution: string[];
};

// ---------------------------------------------------------------- external evidence

export type ExternalProposal = {
  seriesId: string;
  episode: string;
  kind: 'operator-acquisition' | 'operator-presence';
  source: string;
  statement: string;
  reason: string;
  quality?: string | null;
  properCount?: number | null;
};
export type FilesystemPreview = {
  revision: string;
  episodes: string[];
  gaps: string[];
  provenance: string;
  canRecord: boolean;
  historicalAbsenceEstablished: false;
};
const isFilesystemPreview = (v: unknown): v is FilesystemPreview =>
  isObject(v) &&
  isString(v.revision) &&
  isStrings(v.episodes) &&
  isStrings(v.gaps) &&
  isString(v.provenance) &&
  typeof v.canRecord === 'boolean' &&
  v.historicalAbsenceEstablished === false;

// ---------------------------------------------------------------- reconciliation

export type SourceRelease = {
  id: number;
  quality: string | null;
  properCount: number | null;
  downloaded: boolean | null;
  titleDigest: string | null;
};
export type SourceRow = {
  id: number;
  identifier: string | null;
  season: number | null;
  number: number | null;
  type: string | null;
  begin: boolean;
  releases: SourceRelease[];
};
export type Representation = {
  seriesId: string;
  historyState: string;
  pythonSeriesId: number;
  storedIdentification: string | null;
  identification: string;
  beginRow: number | null;
  diagnostics: { code: string; kind: string; firstRowId: number | null; occurrences: number }[];
  originalRun: string | null;
  originalFingerprint: string | null;
  currentFingerprint: string;
  originalSourceVerified: boolean;
  generation: string | null;
  representationDigest: string;
  totalRows: number;
  releaseRows: number;
  page: number;
  perPage: number;
  rows: SourceRow[];
};
const isRepresentation = (v: unknown): v is Representation =>
  isObject(v) &&
  v.historyEffect === 'history-state-unchanged' &&
  isString(v.seriesId) &&
  isOptionalString(v.storedIdentification) &&
  isString(v.identification) &&
  typeof v.originalSourceVerified === 'boolean' &&
  isCount(v.totalRows) &&
  isCount(v.releaseRows) &&
  Array.isArray(v.diagnostics) &&
  Array.isArray(v.rows) &&
  v.rows.length <= 100 &&
  v.rows.every(
    (r) =>
      isObject(r) &&
      Number.isSafeInteger(r.id) &&
      typeof r.begin === 'boolean' &&
      Array.isArray(r.releases) &&
      r.releases.every((x) => isObject(x) && isOptionalString(x.titleDigest)),
  );
export type ReconciliationMapping = {
  sourceRowId: number;
  interpretation: 'episode' | 'not-an-acquisition' | 'unresolved';
  episode: string | null;
  basis: string;
  references: string[];
};
export type ReconciliationProposal = {
  seriesId: string;
  mappings: ReconciliationMapping[];
  reason: string;
  /**
   * The optional bounded coverage assessment (S9.1 Stage 8 final R3): all three together or
   * none. The server assesses it under the audited baseline policy; it never establishes a
   * baseline and never changes the history state.
   */
  cutoff?: string;
  coverage?: CoverageChannel[];
  exclusions?: HistoricalExclusion[];
};
/** The coverage assessment of a reconciliation preview, as the server reports it. */
export type ReconciliationCoverage = {
  refusals: string[];
  channels: ChannelBasis[];
  requiredChannels: string[];
  technicalFindings: string[];
  technicalSources: { channel: string; disposition: string; availability: string }[];
  dependsOnAttestation: boolean;
  cutoffSemantics: 'acquisitions-strictly-before-cutoff';
};
const isReconciliationCoverage = (v: unknown): v is ReconciliationCoverage =>
  isObject(v) &&
  isStrings(v.refusals) &&
  Array.isArray(v.channels) &&
  v.channels.every(
    (c) => isObject(c) && isString(c.channel) && isString(c.basis) && isStrings(c.inspections),
  ) &&
  isStrings(v.requiredChannels) &&
  isStrings(v.technicalFindings) &&
  Array.isArray(v.technicalSources) &&
  v.technicalSources.every((t) => isObject(t) && isString(t.channel)) &&
  typeof v.dependsOnAttestation === 'boolean' &&
  v.cutoffSemantics === 'acquisitions-strictly-before-cutoff';
export type ReconciledRow = {
  sourceRowId: number;
  interpretation: string;
  episode: string | null;
  outcome: string;
  unknown: string[];
  reasons: string[];
};
export type ReconciliationPreview = {
  revision: string;
  outcome: string;
  outcomes: string[];
  eligible: boolean;
  refusals: string[];
  rows: ReconciledRow[];
  originalSourceVerified: boolean;
  presenceEpisodes: string[];
  receiptLimitations: string[];
  limitations: string[];
  contradictions: string[];
  /** Null unless a coverage assessment was proposed. */
  coverage: ReconciliationCoverage | null;
  historyEffect: 'history-state-unchanged';
  orderedAcceptance: 'unavailable';
};
const isReconciliationPreview = (v: unknown): v is ReconciliationPreview =>
  isObject(v) &&
  v.historyEffect === 'history-state-unchanged' &&
  v.orderedAcceptance === 'unavailable' &&
  isString(v.revision) &&
  isString(v.outcome) &&
  isStrings(v.outcomes) &&
  typeof v.eligible === 'boolean' &&
  isStrings(v.refusals) &&
  Array.isArray(v.rows) &&
  v.rows.every((r) => isObject(r) && isString(r.outcome) && isStrings(r.reasons)) &&
  isStrings(v.presenceEpisodes) &&
  isStrings(v.receiptLimitations) &&
  isStrings(v.limitations) &&
  isStrings(v.contradictions) &&
  (v.coverage === null || v.coverage === undefined || isReconciliationCoverage(v.coverage));

// ---------------------------------------------------------------- operational context

// ---------------------------------------------------------------- client

const enc = encodeURIComponent;

export const nativeSeriesApi = {
  capabilities: (signal?: AbortSignal) =>
    read('/api/management/native-series/capabilities', isCapabilities, signal),
  overview: (
    options: {
      page: number;
      perPage: number;
      filter: OverviewFilter;
      query: string;
    },
    signal?: AbortSignal,
  ) => {
    const params = new URLSearchParams({
      page: String(options.page),
      perPage: String(options.perPage),
      filter: options.filter,
    });
    if (options.query.trim()) params.set('query', options.query.trim());
    return read('/api/management/native-series/references?' + params, isOverview, signal);
  },
  evidence: (id: string, signal?: AbortSignal) =>
    read(`/api/management/native-series/${enc(id)}/evidence`, isEvidence, signal),
  reference: (id: string, signal?: AbortSignal) =>
    read(`/api/management/native-series/${enc(id)}/reference`, isDescriptor, signal),
  representation: (id: string, page: number, signal?: AbortSignal) =>
    read(
      `/api/management/historical-reconciliation/${enc(id)}/representation?page=${page}&perPage=25`,
      isRepresentation,
      signal,
    ),
  registrationPreview: (signal?: AbortSignal) =>
    read(
      '/api/management/native-series/registration',
      (v): v is RegistrationPreview =>
        isObject(v) &&
        v.establishesHistoricalCompleteness === false &&
        isString(v.configurationDigest) &&
        /^[0-9a-f]{64}$/.test(v.configurationDigest) &&
        isStrings(v.names) &&
        Array.isArray(v.series) &&
        v.series.every(
          (s) =>
            isObject(s) && isString(s.name) && isStrings(s.tasks) && isStrings(s.alternateNames),
        ),
      signal,
    ),
  register: (name: string, configurationDigest: string) =>
    send(
      '/api/management/native-series/registration',
      { name, configurationDigest, confirm: true },
      (v): v is RegistrationResult =>
        isObject(v) &&
        isString(v.seriesId) &&
        typeof v.reused === 'boolean' &&
        isString(v.historyState) &&
        v.historicalCompletenessChanged === false,
      true,
    ),
  previewBaseline: (proposal: BaselineProposal) =>
    send('/api/management/native-baselines/preview', proposal, isPreview, false),
  confirmBaseline: (proposal: BaselineProposal, revision: string, requestId: string) =>
    send(
      '/api/management/native-baselines/confirm',
      { proposal, revision, requestId, confirm: true },
      (v): v is { baselineId: string; repeated: boolean } =>
        isObject(v) && isString(v.baselineId) && typeof v.repeated === 'boolean',
      true,
    ),
  previewSupersession: (proposal: SupersessionProposal) =>
    send('/api/management/native-baselines/supersession/preview', proposal, isPreview, false),
  confirmSupersession: (proposal: SupersessionProposal, revision: string, requestId: string) =>
    send(
      '/api/management/native-baselines/supersession/confirm',
      { proposal, revision, requestId, confirm: true },
      (v): v is { baselineId: string; repeated: boolean; supersedes: string } =>
        isObject(v) && isString(v.baselineId) && isString(v.supersedes),
      true,
    ),
  /** Not a read: it may record a durable invalidation. */
  reassess: (seriesId: string) =>
    send(
      `/api/management/native-baselines/${enc(seriesId)}/reassess`,
      {},
      (v): v is { applicable: boolean } => isObject(v) && typeof v.applicable === 'boolean',
      true,
    ),
  previewExternal: (proposal: ExternalProposal) =>
    send(
      '/api/management/external-episode-evidence/preview',
      proposal,
      (v): v is { revision: string; basis: string; acquisitionTime: string } =>
        isObject(v) &&
        isString(v.revision) &&
        v.basis === 'operator-attested' &&
        v.acquisitionTime === 'unknown' &&
        v.historicalCompletenessChanged === false,
      false,
    ),
  confirmExternal: (proposal: ExternalProposal, revision: string, requestId: string) =>
    send(
      '/api/management/external-episode-evidence/confirm',
      { proposal, revision, requestId, confirm: true },
      (v): v is { evidenceIds: string[] } => isObject(v) && isStrings(v.evidenceIds),
      true,
    ),
  previewFilesystem: (seriesId: string, taskId: string) =>
    send(
      '/api/management/external-episode-evidence/filesystem/preview',
      { seriesId, taskId },
      isFilesystemPreview,
      false,
    ),
  confirmFilesystem: (seriesId: string, taskId: string, revision: string, requestId: string) =>
    send(
      '/api/management/external-episode-evidence/filesystem/confirm',
      { proposal: { seriesId, taskId }, revision, requestId, confirm: true },
      (v): v is { evidenceIds: string[] } => isObject(v) && isStrings(v.evidenceIds),
      true,
    ),
  changeExternalStatus: (body: {
    seriesId: string;
    evidenceId: string;
    status: 'disputed' | 'withdrawn' | 'superseded';
    supersededBy: string | null;
    reason: string;
    revision: string;
    requestId: string;
  }) =>
    send(
      '/api/management/external-episode-evidence/status',
      { ...body, confirm: true },
      (v): v is { statusId: string } => isObject(v) && isString(v.statusId),
      true,
    ),
  previewReconciliation: (proposal: ReconciliationProposal) =>
    send(
      '/api/management/historical-reconciliation/preview',
      proposal,
      isReconciliationPreview,
      false,
    ),
  confirmReconciliation: (proposal: ReconciliationProposal, revision: string, requestId: string) =>
    send(
      '/api/management/historical-reconciliation/confirm',
      { proposal, revision, requestId, confirm: true },
      (v): v is { reconciliationId: string; outcome: string } =>
        isObject(v) &&
        isString(v.reconciliationId) &&
        v.historyEffect === 'history-state-unchanged',
      true,
    ),
};

/** A request identity for idempotent confirmation; kept until the outcome is known. */
export function newRequestId(prefix: string): string {
  return `${prefix}-${crypto.randomUUID()}`;
}
