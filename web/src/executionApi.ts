import { metadataReference, type MetadataReference } from './metadataApi';
import { get } from './api';
import { manualMetadata, type ManualMetadata } from './torrentTypes';
import { defaultOrderingMode, isOrderingMode, type OrderingMode } from './ordering';

export type SubmissionEntry = {
  id: string;
  title: string;
  decision: string;
  status: string;
  reason: string;
  infoHash: string | null;
  torrentId: number | null;
  attempts: number;
  provenance: string[] | null;
  manual?: ManualMetadata | null;
  metadata?: MetadataReference;
  metadataKind?: 'tv' | 'movie';
  // Content fallback: whether confirming also authorizes this release, or whether the execution
  // turned to it, and the initially selected entry it stands in for.
  fallback?: 'candidate' | 'attempted';
  fallbackFor?: string;
};
export type Submission = {
  id: string;
  task: string;
  sourceGeneration: string;
  mode: 'dry-run' | 'execute';
  status: string;
  startedAt: string;
  finishedAt: string | null;
  entries: SubmissionEntry[];
  canRemove?: boolean;
  removalProtection?: string | null;
  learning: 'not-implemented-legacy-read-only';
  origin?: 'task' | 'manual';
  executionBlocker?: string | null;
  // The order of the entries. It never changes a candidate identity or a decision.
  orderingMode: OrderingMode;
  // The outcome of the notification deliveries of the execution. A notification is a secondary
  // effect of the execution: its status is independent of the Transmission submission status.
  notifications?: NotificationDelivery[];
  // Present when the task filters torrent content, so another release may be taken.
  contentFallback?: { maxRounds: number };
};
/**
 * The durable outcome of one notification delivery. The identity names the notifier of the
 * configuration and never contains a destination, a credential or a token.
 */
export type NotificationDelivery = {
  identity: string;
  mechanism: string;
  status: string;
  code: string | null;
  detail: string | null;
  entryId: string | null;
};
/**
 * The maximum number of notification outcomes one execution can carry. It is the bound the
 * server enforces before it plans the notifications of an execution: the entry section produces
 * one outcome per selected entry and per notifier, and the task section and the abort section
 * produce one outcome per notifier. The same number is used on both sides of the contract, so a
 * receipt that the server produces is always a receipt that this client accepts.
 */
const maximumNotificationOutcomes = 4016;
// The entries of one task feed.
const maximumEntries = 500;
const states = [
  'eligible',
  'skipped',
  'filtered-out',
  'blocked',
  'native-receipt-present',
  'acquiring',
  'submitting',
  'submitted',
  'already-present',
  'failed',
  'reconciliation-required',
];
// The durable words of the notification outcomes. An interrupted attempt is one whose outcome is
// unknown: it is never reported as delivered and never as definitely failed.
const notificationStates = [
  'delivered',
  'failed',
  'timed-out',
  'skipped',
  'unsupported',
  'interrupted',
];
const errors: Record<string, string> = {
  'simulation-entry-unavailable':
    'This simulation entry is no longer available. Run the simulation again and retry.',
  'manual-file-size-limit': 'The torrent file must be at most 1 MiB.',
  'manual-file-empty': 'The torrent file is empty. Choose a valid .torrent file.',
  'manual-file-content-type': 'Upload a .torrent file for inspection.',
  'tracker-input-invalid': 'Check the tracker settings and passkey length.',
  'tracker-host-invalid': 'Enter an exact hostname without a scheme, port or path.',
  'tracker-not-found': 'This tracker configuration no longer exists. Refresh Settings.',
  'tracker-host-already-configured': 'This hostname already has a tracker configuration.',
  'tracker-capacity': 'At most 32 private trackers can be configured.',
  'tracker-secret-unavailable':
    'The stored tracker key could not be decrypted. Replace it in Settings.',
  'tracker-passkey-conflict':
    'The URL contains a conflicting or repeated tracker key. Remove it from the URL and inspect again.',
  'tracker-cross-host-redirect-denied':
    'The tracker redirected to another hostname. Credentials were not forwarded.',
  'tracker-url-too-long': 'The authenticated tracker URL exceeds the supported length.',

  'sequence-identity-unverified':
    'The names of this torrent do not agree on one number of one verified series. Nothing was added.',
  'sequence-manual-requires-native-history':
    'A release of a numbered series can be added by hand only after native history is activated.',
  'sequence-number-already-acquired': 'This number of the series was already acquired.',
  'manual-sequence-release-kind-fixed':
    'This is a verified number of a series and can only be added as one.',
  'series-import-busy':
    'The history of the series is being imported. Try again when it has finished.',
  'manual-category-required': 'Choose a submission category first.',
  'manual-configuration-changed':
    'Connection or destination settings changed. Inspect the torrent again.',
  'manual-plan-unavailable': 'This inspection expired or was replaced. Inspect again.',
  'manual-destination-not-configured': 'Configure a destination for this category on the server.',
  'manual-destination-invalid':
    'A manual destination is invalid. Use a literal absolute path on the Transmission server.',
  'manual-url-invalid': 'Enter an HTTP(S) torrent URL or a magnet URI.',
  'manual-plan-capacity': 'Too many inspections are pending. Wait for them to expire.',
  'torrent-address-not-allowed': 'Torrent acquisition only permits public internet addresses.',
  'torrent-metainfo-invalid': 'The response is not valid supported torrent metainfo.',
  'execution-disabled': 'Execution is disabled on this server. You can still preview.',
  'transmission-not-configured': 'Configure the Transmission connection on the server first.',
  'transmission-authentication-failed':
    'Transmission rejected the configured username or password.',
  'transmission-access-denied':
    'Transmission denied access. Check its RPC access and host allowlists.',
  'transmission-version-unsupported':
    'This server supports Transmission 3.0 and 4.0 RPC protocols.',
  'transmission-origin-not-approved':
    'The task connection does not match the server-approved Transmission origin.',
  'transmission-options-unsupported':
    'This task uses Transmission options that are not supported yet.',
  'transmission-directory-unsupported':
    'Execution preview requires a fixed absolute Transmission destination (for example /downloads/series). Templated paths such as {{ series_name }}, relative paths and ~ are not supported yet. Use Simulate RSS to inspect task decisions without submitting torrents.',
  'transmission-labels-unsupported': 'The task labels contain unsupported values or templates.',
  'execution-configuration-unavailable':
    'The task configuration on the server changed or cannot be read. Preview again once the configuration is available.',
  'execution-plan-expired-or-unavailable':
    'The preview expired or the server restarted. Preview again.',
  'execution-busy': 'An execution is in progress. Wait for its result before trying again.',
  'simulation-or-execution-busy': 'A simulation or execution is running. Try again shortly.',
  'transmission-timeout': 'Transmission did not respond before the connection timeout.',
  'transmission-response-or-connection-invalid':
    'Cannot reach a compatible Transmission RPC endpoint. Check connectivity and TLS.',
};
function valid(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid execution response.');
}

/**
 * The source generation of a receipt. Two producers are legitimate: an interactive task plan and
 * a manual submission record a prefixed source identifier ("src-" and 16 hexadecimal digits); a
 * scheduled execution records the SHA-256 digest of the exact configuration bytes it was
 * authorized for (64 hexadecimal digits). Both are kept exactly as stored.
 */
const sourceGenerationPattern = /^(?:src-[a-f0-9]{16}|[a-f0-9]{64})$/;
const executionIdPattern = /^exec-[a-f0-9]{32}$/;
const entryIdPattern = /^E[1-9][0-9]*$/;

/** Why a value of a receipt was not accepted. It never carries the value itself. */
export type ContractCategory =
  | 'missing-or-wrong-type'
  | 'unsupported-format'
  | 'unsupported-value'
  | 'limit-exceeded';
/**
 * A safe description of a rejected receipt: the execution and entry identifiers only when they
 * are themselves valid, and the name of the rejected field. Never a value, a title, a URL, a
 * credential or a hash.
 */
export type ContractDiagnostic = {
  execution: string | null;
  entry: string | null;
  field: string;
  category: ContractCategory;
};
/** Why a read of execution receipts produced no answer. Each kind is presented differently. */
export type ExecutionFailureKind =
  | 'authentication'
  | 'authorization'
  | 'not-found'
  | 'network'
  | 'server'
  | 'invalid-json'
  | 'contract'
  | 'cancelled'
  | 'refused';

const categoryText: Record<ContractCategory, string> = {
  'missing-or-wrong-type': 'is missing or of the wrong type',
  'unsupported-format': 'has an unsupported format',
  'unsupported-value': 'has an unsupported value',
  'limit-exceeded': 'exceeds a supported limit',
};

/** The safe text of one contract diagnostic. */
export function describeDiagnostic(d: ContractDiagnostic): string {
  return (
    (d.execution ? `Receipt ${d.execution}` : 'A receipt without a valid identifier') +
    (d.entry ? `, entry ${d.entry}` : '') +
    `: field ${d.field} ${categoryText[d.category]}.`
  );
}

function failureText(
  kind: ExecutionFailureKind,
  status: number | null,
  diagnostic: ContractDiagnostic | null,
): string {
  switch (kind) {
    case 'authentication':
      return 'You are not signed in, or your session has ended. Sign in again.';
    case 'authorization':
      return 'Your account is not authorized to read execution receipts.';
    case 'not-found':
      return 'This receipt does not exist for your account.';
    case 'network':
      return 'The server could not be reached.';
    case 'server':
      return `The server failed while answering${status ? ` (HTTP ${status})` : ''}. Try again later.`;
    case 'invalid-json':
      return 'The server answered, but the answer is not valid JSON. This is not a sign-in problem.';
    case 'contract':
      return (
        'Invalid execution response. The server answered, but not in the form this page expects' +
        (diagnostic ? ': ' + describeDiagnostic(diagnostic) : '.') +
        ' This is not a sign-in problem.'
      );
    case 'cancelled':
      return 'The request was cancelled.';
    default:
      return `The server refused the request${status ? ` (HTTP ${status})` : ''}.`;
  }
}

export class ExecutionResponseError extends Error {
  constructor(
    public kind: ExecutionFailureKind,
    public status: number | null,
    public diagnostic: ContractDiagnostic | null = null,
  ) {
    super(failureText(kind, status, diagnostic));
  }
}

/** One rejected field of a receipt, before the receipt identifier is attached. */
class ReceiptViolation extends Error {
  constructor(
    public field: string,
    public category: ContractCategory,
    public entry: string | null,
  ) {
    super('Invalid execution response.');
  }
}
function check(
  ok: unknown,
  field: string,
  category: ContractCategory,
  entry: string | null = null,
): asserts ok {
  if (!ok) throw new ReceiptViolation(field, category, entry);
}

function aborted(signal: AbortSignal | undefined, e: unknown) {
  return signal?.aborted === true || (e instanceof DOMException && e.name === 'AbortError');
}

/** A read of execution receipts whose failures are classified, never all called a session problem. */
async function readJson(path: string, signal?: AbortSignal): Promise<unknown> {
  let response: Response;
  try {
    response = await fetch(path, { signal, headers: { Accept: 'application/json' } });
  } catch (e) {
    throw new ExecutionResponseError(aborted(signal, e) ? 'cancelled' : 'network', null);
  }
  if (!response.ok) {
    const s = response.status;
    throw new ExecutionResponseError(
      s === 401
        ? 'authentication'
        : s === 403
          ? 'authorization'
          : s === 404
            ? 'not-found'
            : s >= 500
              ? 'server'
              : 'refused',
      s,
    );
  }
  try {
    return await response.json();
  } catch (e) {
    throw new ExecutionResponseError(
      aborted(signal, e) ? 'cancelled' : 'invalid-json',
      response.status,
    );
  }
}
/**
 * The stable reason codes that block a confirmed execution. Every code names the condition
 * without naming a file, a task, a host, a value or a credential.
 */
export const executionBlockerMessages: Record<string, string> = {
  'transmission-origin-not-approved':
    'This task connects to a different Transmission origin than the server approves. The releases and their decisions can be inspected but cannot be submitted until the task uses the approved origin.',
};
/**
 * The operator message of one execution blocker. An unknown code still explains that the
 * execution is blocked; it never repeats the code or any server-side value.
 */
export function executionBlockerMessage(code: string): string {
  // An own property only. An inherited Object member, such as "constructor", is never a
  // blocker message and must never be shown to the operator.
  return Object.hasOwn(executionBlockerMessages, code)
    ? executionBlockerMessages[code]
    : 'This execution is blocked by a server-side configuration check. The releases and their decisions can be inspected but cannot be submitted.';
}
const reasonPattern = /^[a-zA-Z0-9_.:+ =-]{1,256}$/;
/** A nested validator of an entry; its own failure becomes a field of the receipt. */
function nested<T>(read: () => T, field: string, entry: string): T {
  try {
    return read();
  } catch {
    throw new ReceiptViolation(field, 'unsupported-value', entry);
  }
}
function validateRecord(value: Submission): Submission {
  check(
    value !== null && typeof value === 'object' && !Array.isArray(value),
    '(receipt)',
    'missing-or-wrong-type',
  );
  check(
    typeof value.id === 'string' && executionIdPattern.test(value.id),
    'id',
    'unsupported-format',
  );
  check(typeof value.task === 'string', 'task', 'missing-or-wrong-type');
  check(value.task.length <= 256, 'task', 'limit-exceeded');
  check(typeof value.sourceGeneration === 'string', 'sourceGeneration', 'missing-or-wrong-type');
  check(
    sourceGenerationPattern.test(value.sourceGeneration),
    'sourceGeneration',
    'unsupported-format',
  );
  check(['dry-run', 'execute'].includes(value.mode), 'mode', 'unsupported-value');
  check(
    ['planned', 'running', 'completed', 'partial', 'reconciliation-required'].includes(
      value.status,
    ),
    'status',
    'unsupported-value',
  );
  check(
    typeof value.startedAt === 'string' && Number.isFinite(Date.parse(value.startedAt)),
    'startedAt',
    'unsupported-format',
  );
  check(
    value.finishedAt === null ||
      (typeof value.finishedAt === 'string' && Number.isFinite(Date.parse(value.finishedAt))),
    'finishedAt',
    'unsupported-format',
  );
  check(value.learning === 'not-implemented-legacy-read-only', 'learning', 'unsupported-value');
  check(Array.isArray(value.entries), 'entries', 'missing-or-wrong-type');
  check(value.entries.length <= maximumEntries, 'entries', 'limit-exceeded');
  const entries = value.entries.map((e) => {
    check(e !== null && typeof e === 'object', 'entries[]', 'missing-or-wrong-type');
    check(
      typeof e.id === 'string' && entryIdPattern.test(e.id),
      'entries[].id',
      'unsupported-format',
    );
    const id = e.id;
    check(typeof e.title === 'string', 'entries[].title', 'missing-or-wrong-type', id);
    check(e.title.length <= 16384, 'entries[].title', 'limit-exceeded', id);
    check(
      ['accepted', 'rejected', 'undecided'].includes(e.decision),
      'entries[].decision',
      'unsupported-value',
      id,
    );
    check(states.includes(e.status), 'entries[].status', 'unsupported-value', id);
    check(
      typeof e.reason === 'string' && reasonPattern.test(e.reason),
      'entries[].reason',
      'unsupported-format',
      id,
    );
    check(
      e.infoHash === null || (typeof e.infoHash === 'string' && /^[a-f0-9]{40}$/.test(e.infoHash)),
      'entries[].infoHash',
      'unsupported-format',
      id,
    );
    check(
      e.torrentId === null || (Number.isSafeInteger(e.torrentId) && e.torrentId >= 0),
      'entries[].torrentId',
      'unsupported-value',
      id,
    );
    check(
      Number.isSafeInteger(e.attempts) && e.attempts >= 0,
      'entries[].attempts',
      'unsupported-value',
      id,
    );
    check(
      e.provenance === null || Array.isArray(e.provenance),
      'entries[].provenance',
      'missing-or-wrong-type',
      id,
    );
    check(
      e.provenance === null || e.provenance.length <= 128,
      'entries[].provenance',
      'limit-exceeded',
      id,
    );
    check(
      e.provenance === null ||
        e.provenance.every((v) => typeof v === 'string' && reasonPattern.test(v)),
      'entries[].provenance',
      'unsupported-format',
      id,
    );
    const manual =
      e.manual == null
        ? undefined
        : nested(() => manualMetadata(e.manual as ManualMetadata), 'entries[].manual', id);
    const metadata =
      e.metadata == null
        ? undefined
        : nested(
            () => metadataReference(e.metadata as MetadataReference),
            'entries[].metadata',
            id,
          );
    if (metadata)
      check(
        e.metadataKind === 'tv' || e.metadataKind === 'movie',
        'entries[].metadataKind',
        'unsupported-value',
        id,
      );
    if (e.fallback != null) {
      check(
        e.fallback === 'candidate' || e.fallback === 'attempted',
        'entries[].fallback',
        'unsupported-value',
        id,
      );
      check(
        typeof e.fallbackFor === 'string' && entryIdPattern.test(e.fallbackFor),
        'entries[].fallbackFor',
        'unsupported-format',
        id,
      );
    }
    return {
      ...(e.fallback ? { fallback: e.fallback, fallbackFor: e.fallbackFor } : {}),
      ...(manual ? { manual } : {}),
      ...(metadata ? { metadata, metadataKind: e.metadataKind } : {}),
      id: e.id,
      title: e.title,
      decision: e.decision,
      status: e.status,
      reason: e.reason,
      infoHash: e.infoHash,
      torrentId: e.torrentId,
      attempts: e.attempts,
      provenance: e.provenance,
    };
  });
  check(
    value.origin === undefined || value.origin === 'task' || value.origin === 'manual',
    'origin',
    'unsupported-value',
  );
  check(
    value.executionBlocker === undefined ||
      value.executionBlocker === null ||
      (typeof value.executionBlocker === 'string' &&
        /^[a-z][a-z0-9-]{0,63}$/.test(value.executionBlocker)),
    'executionBlocker',
    'unsupported-format',
  );
  // The notification outcomes are retained. They are the outcome of a secondary effect of the
  // execution and they never change the status of the execution itself.
  check(
    value.notifications === undefined ||
      value.notifications === null ||
      Array.isArray(value.notifications),
    'notifications',
    'missing-or-wrong-type',
  );
  check(
    (value.notifications?.length ?? 0) <= maximumNotificationOutcomes,
    'notifications',
    'limit-exceeded',
  );
  const notifications = (value.notifications ?? []).map((n) => {
    check(n !== null && typeof n === 'object', 'notifications[]', 'missing-or-wrong-type');
    const entry =
      typeof n.entryId === 'string' && entryIdPattern.test(n.entryId) ? n.entryId : null;
    check(
      typeof n.identity === 'string' && /^[a-z][a-z0-9-]{0,31}(\.[0-9]{1,4})?$/.test(n.identity),
      'notifications[].identity',
      'unsupported-format',
      entry,
    );
    check(
      typeof n.mechanism === 'string' && /^[a-z][a-z0-9_-]{0,63}$/.test(n.mechanism),
      'notifications[].mechanism',
      'unsupported-format',
      entry,
    );
    check(
      typeof n.status === 'string' && notificationStates.includes(n.status),
      'notifications[].status',
      'unsupported-value',
      entry,
    );
    check(
      n.code == null || (typeof n.code === 'string' && /^[a-z][a-z0-9-]{0,63}$/.test(n.code)),
      'notifications[].code',
      'unsupported-format',
      entry,
    );
    check(
      n.detail == null || (typeof n.detail === 'string' && n.detail.length <= 512),
      'notifications[].detail',
      'limit-exceeded',
      entry,
    );
    check(n.entryId == null || entry !== null, 'notifications[].entryId', 'unsupported-format');
    return {
      identity: n.identity,
      mechanism: n.mechanism,
      status: n.status,
      code: n.code ?? null,
      detail: n.detail ?? null,
      entryId: n.entryId ?? null,
    };
  });
  const rounds = value.contentFallback?.maxRounds;
  check(
    value.contentFallback == null ||
      (Number.isSafeInteger(rounds) && (rounds as number) >= 0 && (rounds as number) <= 100),
    'contentFallback.maxRounds',
    'unsupported-value',
  );
  // The ordering mode is one of the two supported identifiers.
  check(isOrderingMode(value.orderingMode), 'orderingMode', 'unsupported-value');
  return {
    ...(value.origin ? { origin: value.origin } : {}),
    ...(value.executionBlocker ? { executionBlocker: value.executionBlocker } : {}),
    ...(notifications.length ? { notifications } : {}),
    ...(value.contentFallback
      ? { contentFallback: { maxRounds: value.contentFallback.maxRounds } }
      : {}),
    canRemove: value.canRemove === true,
    removalProtection:
      value.canRemove === true
        ? null
        : typeof value.removalProtection === 'string'
          ? value.removalProtection
          : 'This record contains protected execution evidence.',
    id: value.id,
    task: value.task,
    sourceGeneration: value.sourceGeneration,
    mode: value.mode,
    status: value.status,
    startedAt: value.startedAt,
    finishedAt: value.finishedAt,
    entries,
    learning: value.learning,
    orderingMode: value.orderingMode,
  };
}
/**
 * One receipt, validated strictly. A rejected receipt is reported with a safe diagnostic: the
 * execution identifier only when it is valid, the entry, the field and the category, never the
 * rejected value.
 */
function record(value: Submission): Submission {
  try {
    return validateRecord(value);
  } catch (e) {
    if (!(e instanceof ReceiptViolation)) throw e;
    const execution =
      value !== null &&
      typeof value === 'object' &&
      typeof value.id === 'string' &&
      executionIdPattern.test(value.id)
        ? value.id
        : null;
    throw new ExecutionResponseError('contract', null, {
      execution,
      entry: e.entry,
      field: e.field,
      category: e.category,
    });
  }
}
/**
 * A reading of the submission history. Every receipt the server returned is counted: a receipt
 * that cannot be read is reported, never silently omitted, and is not evidence that no
 * submission occurred.
 */
export type HistoryReading = {
  received: number;
  items: Submission[];
  rejected: ContractDiagnostic[];
};
async function post(path: string, body: object | Blob = {}, signal?: AbortSignal) {
  const csrf = await get<{ token: string }>('/api/auth/csrf', signal);
  valid(typeof csrf.token === 'string');
  const response = await fetch(path, {
    method: 'POST',
    signal,
    headers: {
      'Content-Type': body instanceof Blob ? 'application/x-bittorrent' : 'application/json',
      'X-CSRF-TOKEN': csrf.token,
    },
    body: body instanceof Blob ? body : JSON.stringify(body),
  });
  if (!response.ok) {
    let code: unknown;
    try {
      const text = await response.text();
      if (text.length <= 4096) code = (JSON.parse(text) as { error?: unknown }).error;
    } catch {
      /* Fixed fallback only. */
    }
    throw new Error(
      typeof code === 'string' && Object.hasOwn(errors, code)
        ? errors[code]
        : response.status === 401 || response.status === 403
          ? 'Sign in again or check whether execution is enabled.'
          : 'The request could not be completed. Check server configuration, task compatibility and connection settings.',
    );
  }
  return response.json();
}
export const executionApi = {
  remove: async (id: string) => {
    const csrf = await get<{ token: string }>('/api/auth/csrf');
    const response = await fetch('/api/execution/history/' + encodeURIComponent(id), {
      method: 'DELETE',
      headers: { 'X-CSRF-TOKEN': csrf.token },
    });
    if (response.status === 404) return;
    if (!response.ok)
      throw new Error(
        response.status === 409
          ? 'This record is protected or an execution is active. Refresh history and retry when resolved.'
          : 'History removal failed. Check your session and try again.',
      );
  },
  status: async (signal?: AbortSignal) => {
    const v = await get<{ enabled: boolean; schedulerEnabled: boolean; learning: string }>(
      '/api/execution/status',
      signal,
    );
    valid(
      typeof v.enabled === 'boolean' &&
        typeof v.schedulerEnabled === 'boolean' &&
        v.learning === 'not-implemented-legacy-read-only',
    );
    return { enabled: v.enabled };
  },
  connection: async () => {
    const v = (await post('/api/execution/connection-test')) as {
      status: string;
      rpcVersion: number;
    };
    valid(v.status === 'connected' && [16, 17].includes(v.rpcVersion));
    return { status: v.status, rpcVersion: v.rpcVersion };
  },
  plan: async (
    task: string,
    orderingMode: OrderingMode = defaultOrderingMode,
    signal?: AbortSignal,
  ) => record((await post('/api/execution/plan', { task, orderingMode }, signal)) as Submission),
  confirm: async (planId: string) =>
    record((await post('/api/execution/confirm', { planId, confirm: true })) as Submission),
  /**
   * The latest receipts. Each receipt is validated strictly and on its own: the readable ones are
   * returned, and every rejected one is reported with a safe diagnostic. A response that is not
   * a bounded list of receipts is rejected as a whole.
   */
  history: async (signal?: AbortSignal): Promise<HistoryReading> => {
    const v = await readJson('/api/execution/history', signal);
    const whole = (category: ContractCategory) =>
      new ExecutionResponseError('contract', 200, {
        execution: null,
        entry: null,
        field: '(response)',
        category,
      });
    if (!Array.isArray(v)) throw whole('missing-or-wrong-type');
    if (v.length > 50) throw whole('limit-exceeded');
    const items: Submission[] = [];
    const rejected: ContractDiagnostic[] = [];
    for (const value of v as Submission[]) {
      try {
        items.push(record(value));
      } catch (e) {
        if (!(e instanceof ExecutionResponseError) || !e.diagnostic) throw e;
        rejected.push(e.diagnostic);
      }
    }
    return { received: v.length, items, rejected };
  },
  detail: async (id: string, signal?: AbortSignal) =>
    record(
      (await readJson('/api/execution/history/' + encodeURIComponent(id), signal)) as Submission,
    ),
  reconcile: async (id: string) =>
    record(
      (await post('/api/execution/history/' + encodeURIComponent(id) + '/reconcile')) as Submission,
    ),
};

export { post as executionPost, record as submissionRecord };
