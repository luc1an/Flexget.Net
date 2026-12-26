import { get } from './api';

// Parse only known fields from unknown JSON; no raw server errors enter the UI.
type Parser<T> = (value: unknown) => T;
function check(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid scheduling response.');
}
const text =
  (max = 256): Parser<string> =>
  (v) => {
    check(typeof v === 'string' && v.length > 0 && v.length <= max && !/[\u0000-\u001f]/.test(v));
    return v;
  };
const id = text(256);
const integer =
  (min = 0, max = Number.MAX_SAFE_INTEGER): Parser<number> =>
  (v) => {
    check(typeof v === 'number' && Number.isSafeInteger(v) && v >= min && v <= max);
    return v;
  };
const bool: Parser<boolean> = (v) => {
  check(typeof v === 'boolean');
  return v;
};
const date: Parser<string> = (v) => {
  const s = text(64)(v);
  check(/^\d{4}-\d\d-\d\dT.*(?:Z|[+-]\d\d:\d\d)$/.test(s) && Number.isFinite(Date.parse(s)));
  return s;
};
const nullable =
  <T>(p: Parser<T>): Parser<T | null> =>
  (v) =>
    v === null ? null : p(v);
const enumeration =
  <T extends string>(values: readonly T[]): Parser<T> =>
  (v) => {
    check(typeof v === 'string' && values.includes(v as T));
    return v as T;
  };
const shape =
  <S extends Record<string, Parser<unknown>>>(
    fields: S,
  ): Parser<{ [K in keyof S]: ReturnType<S[K]> }> =>
  (v) => {
    check(v && typeof v === 'object' && !Array.isArray(v));
    const source = v as Record<string, unknown>;
    return Object.fromEntries(
      Object.entries(fields).map(([key, parser]) => [key, parser(source[key])]),
    ) as { [K in keyof S]: ReturnType<S[K]> };
  };
const array =
  <T>(p: Parser<T>, limit = 20): Parser<T[]> =>
  (v) => {
    check(Array.isArray(v) && v.length <= limit);
    return v.map(p);
  };
const digest: Parser<string> = (v) => {
  const s = text(64)(v);
  check(/^[a-fA-F0-9]{64}$/.test(s));
  return s;
};
const uuid: Parser<string> = (v) => {
  const s = text(32)(v);
  check(/^[a-f0-9]{32}$/.test(s));
  return s;
};
const execId: Parser<string> = (v) => {
  const s = text(37)(v);
  check(/^exec-[a-f0-9]{32}$/.test(s));
  return s;
};
const states = [
  'Claimed',
  'Running',
  'Finished',
  'Skipped',
  'Blocked',
  'Interrupted',
  'ReconciliationRequired',
] as const;
const reason = nullable(
  enumeration([
    'Disabled',
    'ConfigurationChanged',
    'TaskMissing',
    'Busy',
    'Cancelled',
    'ProcessInterrupted',
    'ExecutionUncertain',
    'OperatorResolved',
    'Unauthorized',
    'RequestExpired',
    'TaskInvalid',
    'OperatorAcknowledged',
  ] as const),
);
const grantState = enumeration(['Active', 'Revoked', 'Invalidated'] as const);
const triggerBase = shape({
  kind: enumeration(['interval', 'cron'] as const),
  intervalSeconds: nullable(integer(60, 315537897599)),
  anchorUtc: nullable(date),
  expression: nullable(text()),
  timeZoneId: nullable(text(64)),
});
export type Trigger =
  | { kind: 'interval'; intervalSeconds: number; anchorUtc: string }
  | { kind: 'cron'; expression: string; timeZoneId: string };
const trigger: Parser<Trigger> = (v) => {
  const t = triggerBase(v);
  if (t.kind === 'interval') {
    check(
      t.intervalSeconds !== null &&
        t.anchorUtc !== null &&
        t.expression === null &&
        t.timeZoneId === null,
    );
    return { kind: 'interval', intervalSeconds: t.intervalSeconds, anchorUtc: t.anchorUtc };
  }
  check(
    t.expression !== null &&
      t.timeZoneId !== null &&
      t.intervalSeconds === null &&
      t.anchorUtc === null,
  );
  return { kind: 'cron', expression: t.expression, timeZoneId: t.timeZoneId };
};
const scheduleBase = shape({
  id: text(64),
  task: text(),
  enabled: bool,
  revision: integer(1),
  trigger,
  configurationFingerprint: digest,
  createdAt: date,
  modifiedAt: date,
  deletedAt: nullable(date),
});
const schedule: Parser<ReturnType<typeof scheduleBase>> = (v) => {
  const s = scheduleBase(v);
  check(Date.parse(s.modifiedAt) >= Date.parse(s.createdAt) && (!s.deletedAt || !s.enabled));
  return s;
};
export type Schedule = ReturnType<typeof schedule>;
const grantBase = shape({
  id,
  scheduleId: text(64),
  task: text(),
  revision: integer(1),
  configurationFingerprint: digest,
  state: grantState,
  createdAt: date,
  updatedAt: date,
  endedAt: nullable(date),
});
const grant: Parser<ReturnType<typeof grantBase>> = (v) => {
  const g = grantBase(v);
  check(
    (g.state === 'Active') === (g.endedAt === null) &&
      Date.parse(g.updatedAt) >= Date.parse(g.createdAt),
  );
  return g;
};
const authorityBase = shape({
  version: integer(),
  activeGrant: nullable(grant),
  effective: bool,
  state: enumeration(['Absent', 'Active', 'Stale', 'Revoked', 'Invalidated'] as const),
});
const authority: Parser<ReturnType<typeof authorityBase>> = (v) => {
  const a = authorityBase(v);
  check(
    a.activeGrant
      ? a.version > 0 &&
          a.activeGrant.state === 'Active' &&
          a.state === (a.effective ? 'Active' : 'Stale')
      : !a.effective && a.state !== 'Active' && a.state !== 'Stale',
  );
  check(a.state !== 'Absent' || a.version === 0);
  return a;
};
export type Authority = ReturnType<typeof authority>;
const occurrenceBase = shape({
  id,
  scheduleId: text(64),
  task: text(),
  revision: integer(1),
  configurationFingerprint: digest,
  state: enumeration(states),
  scheduledAt: date,
  claimedAt: date,
  updatedAt: date,
  executionId: nullable(execId),
  reason,
});
const occurrence: Parser<ReturnType<typeof occurrenceBase>> = (v) => {
  const o = occurrenceBase(v);
  check(Date.parse(o.updatedAt) >= Date.parse(o.claimedAt));
  check(
    ['Running', 'Finished', 'ReconciliationRequired'].includes(o.state)
      ? o.executionId !== null
      : o.executionId === null,
  );
  return o;
};
export type Occurrence = ReturnType<typeof occurrence>;
const transition = shape({
  sequence: integer(1),
  from: nullable(enumeration(states)),
  to: enumeration(states),
  at: date,
  reason,
  executionId: nullable(execId),
});
const grantTransition = shape({
  sequence: integer(1),
  grantId: id,
  from: nullable(grantState),
  to: grantState,
  reason: enumeration([
    'ExplicitGrant',
    'ExplicitRevocation',
    'ScheduleChanged',
    'ScheduleDeleted',
  ] as const),
  actor: id,
  at: date,
});
const acknowledgementBase = shape({
  occurrenceId: id,
  actor: nullable(id),
  requestId: nullable(uuid),
  expectedVersion: integer(1),
  auditVersion: integer(2),
  reason: enumeration([
    'OperatorReview',
    'InvestigatingExternally',
    'NoReplayRequested',
    'LegacyOperatorAcknowledgement',
  ] as const),
  at: date,
});
const acknowledgement: Parser<ReturnType<typeof acknowledgementBase>> = (v) => {
  const a = acknowledgementBase(v);
  check(
    a.auditVersion === a.expectedVersion + 1 &&
      (a.reason === 'LegacyOperatorAcknowledgement'
        ? a.actor === null && a.requestId === null
        : a.actor !== null && a.requestId !== null),
  );
  return a;
};
export type Acknowledgement = ReturnType<typeof acknowledgement>;
const notificationState = enumeration([
  'pending',
  'in-progress',
  'delivered',
  'failed',
  'timed-out',
  'skipped',
  'unsupported',
  'interrupted',
  'unknown',
] as const);
const recoveryBase = shape({
  occurrence,
  version: integer(1),
  acknowledgement: nullable(acknowledgement),
  receipt: nullable(
    shape({
      id: execId,
      task: text(),
      status: enumeration([
        'planned',
        'running',
        'completed',
        'partial',
        'failed',
        'reconciliation-required',
        'unknown',
      ] as const),
      startedAt: date,
      finishedAt: nullable(date),
      entryCount: integer(0, 10000),
    }),
  ),
  notificationRegistrationState: nullable(
    enumeration(['pending', 'registered', 'interrupted', 'unknown'] as const),
  ),
  notificationStatuses: array(shape({ status: notificationState, count: integer(1) }), 9),
  reservationCount: integer(),
  recoveryAt: date,
  reconciliationReason: reason,
  active: bool,
  canAcknowledge: bool,
});
const recovery: Parser<ReturnType<typeof recoveryBase>> = (v) => {
  const r = recoveryBase(v);
  const unresolved = ['Claimed', 'Running', 'Interrupted', 'ReconciliationRequired'].includes(
    r.occurrence.state,
  );
  check(
    r.active === (r.acknowledgement === null && unresolved) &&
      r.canAcknowledge === (r.active && r.occurrence.state !== 'Running'),
  );
  check(
    !r.receipt ||
      (r.receipt.id === r.occurrence.executionId && r.receipt.task === r.occurrence.task),
  );
  check(
    !r.acknowledgement ||
      (r.acknowledgement.occurrenceId === r.occurrence.id &&
        r.acknowledgement.auditVersion <= r.version),
  );
  check(
    new Set(r.notificationStatuses.map((n) => n.status)).size === r.notificationStatuses.length,
  );
  return r;
};
export type Recovery = ReturnType<typeof recovery>;
const reservation = shape({
  entryId: id,
  infoHash: nullable((v) => {
    const s = text(40)(v);
    check(/^[a-fA-F0-9]{40}$/.test(s));
    return s;
  }),
  endpointIdentity: nullable(digest),
  identityCount: integer(1),
});
export type Reservation = ReturnType<typeof reservation>;
export type Audit = ReturnType<typeof transition>;
export type GrantAudit = ReturnType<typeof grantTransition>;
export type AckReason = 'operator-review' | 'investigating-externally' | 'no-replay-requested';
export type ScheduleInput = { task: string; enabled: boolean; trigger: Trigger };
export type GrantInput = {
  expectedRevision: number;
  expectedAuthorizationVersion: number;
  requestId: string;
  authorize: true;
};
export type AckInput = {
  expectedVersion: number;
  requestId: string;
  reason: AckReason;
  acknowledge: true;
};
export const newRequestId = () => crypto.randomUUID().replaceAll('-', '');
export class SchedulingError extends Error {
  constructor(public status: number) {
    super(
      status === 401 || status === 403
        ? 'Session unavailable. Sign in again before continuing.'
        : status === 409
          ? 'State changed. Review the refreshed server state before another action.'
          : status === 404
            ? 'This schedule or occurrence is unavailable to your account. Refresh and check the selected task.'
            : status === 400
              ? 'Request rejected. Check the task, interval, cron expression, timezone and required confirmations.'
              : 'The outcome is uncertain. Refresh server state before another action.',
    );
  }
}
async function read<T>(path: string, parser: Parser<T>, signal?: AbortSignal): Promise<T> {
  const response = await fetch('/api/schedules' + path, {
    signal,
    headers: { Accept: 'application/json' },
  });
  if (!response.ok) throw new SchedulingError(response.status);
  return parser(await response.json());
}
async function mutate<T>(
  path: string,
  method: string,
  body: object,
  parser: Parser<T>,
): Promise<T> {
  const token = shape({ token: text(4096) })(await get<unknown>('/api/auth/csrf'));
  const response = await fetch('/api/schedules' + path, {
    method,
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json',
      'X-CSRF-TOKEN': token.token,
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) throw new SchedulingError(response.status);
  return parser(await response.json());
}
const segment = (s: string) => encodeURIComponent(id(s));
function query(after: string | number | undefined, name = 'afterId') {
  if (after !== undefined) typeof after === 'number' ? integer()(after) : id(after);
  return (
    '?' +
    new URLSearchParams({ limit: '20', ...(after === undefined ? {} : { [name]: String(after) }) })
  );
}
async function page<T>(
  path: string,
  parser: Parser<T>,
  key: (v: T) => string | number,
  after: string | number | undefined,
  name = 'afterId',
  signal?: AbortSignal,
) {
  const rows = await read(path + query(after, name), array(parser), signal);
  let previous = after;
  for (const row of rows) {
    const next = key(row);
    check(previous === undefined || (typeof next === typeof previous && next > previous));
    previous = next;
  }
  return rows;
}
export const schedulingApi = {
  list: (after?: string, signal?: AbortSignal) =>
    page('', schedule, (s) => s.id, after, 'afterId', signal),
  detail: async (scheduleId: string, signal?: AbortSignal) => {
    const s = await read('/' + segment(scheduleId), schedule, signal);
    check(s.id === scheduleId);
    return s;
  },
  create: (input: ScheduleInput) =>
    mutate(
      '',
      'POST',
      { task: input.task, enabled: input.enabled, trigger: input.trigger },
      schedule,
    ),
  update: (scheduleId: string, revision: number, input: Omit<ScheduleInput, 'task'>) =>
    mutate(
      '/' + segment(scheduleId),
      'PUT',
      { expectedRevision: integer(1)(revision), enabled: input.enabled, trigger: input.trigger },
      (v) => {
        const s = schedule(v);
        const requested = input.trigger;
        const returned = s.trigger;
        const sameTrigger =
          requested.kind === 'interval'
            ? returned.kind === 'interval' &&
              returned.intervalSeconds === requested.intervalSeconds &&
              Date.parse(returned.anchorUtc) === Date.parse(requested.anchorUtc)
            : returned.kind === 'cron' &&
              returned.expression === requested.expression &&
              returned.timeZoneId === requested.timeZoneId;
        // A byte-identical definition/fingerprint is a backend no-op; a change
        // (including a fresh YAML fingerprint) advances exactly one revision.
        check(
          s.id === scheduleId &&
            (s.revision === revision || s.revision === revision + 1) &&
            s.deletedAt === null &&
            s.enabled === input.enabled &&
            sameTrigger,
        );
        return s;
      },
    ),
  delete: (scheduleId: string, revision: number) =>
    mutate('/' + segment(scheduleId), 'DELETE', { expectedRevision: integer(1)(revision) }, (v) => {
      const s = schedule(v);
      check(
        s.id === scheduleId && s.revision === revision + 1 && s.deletedAt !== null && !s.enabled,
      );
      return s;
    }),
  authority: async (scheduleId: string, signal?: AbortSignal, snapshot?: Schedule) => {
    const a = await read('/' + segment(scheduleId) + '/authorization', authority, signal);
    check(!a.activeGrant || a.activeGrant.scheduleId === scheduleId);
    if (snapshot && a.effective)
      check(
        snapshot.id === scheduleId &&
          snapshot.enabled &&
          !snapshot.deletedAt &&
          a.activeGrant &&
          a.activeGrant.revision === snapshot.revision &&
          a.activeGrant.task === snapshot.task &&
          a.activeGrant.configurationFingerprint === snapshot.configurationFingerprint,
      );
    return a;
  },
  grant: (scheduleId: string, input: GrantInput) =>
    mutate(
      '/' + segment(scheduleId) + '/grants',
      'POST',
      {
        expectedRevision: integer(1)(input.expectedRevision),
        expectedAuthorizationVersion: integer()(input.expectedAuthorizationVersion),
        requestId: uuid(input.requestId),
        authorize:
          input.authorize === true ||
          (() => {
            throw new Error('Explicit authorization required.');
          })(),
      },
      (v) => {
        const g = grant(v);
        check(g.scheduleId === scheduleId);
        return g;
      },
    ),
  revoke: (scheduleId: string, grantId: string, version: number) =>
    mutate(
      '/' + segment(scheduleId) + '/grants/' + segment(grantId) + '/revoke',
      'POST',
      { expectedAuthorizationVersion: integer()(version) },
      (v) => {
        const g = grant(v);
        check(g.scheduleId === scheduleId && g.id === grantId && g.state !== 'Active');
        return g;
      },
    ),
  grants: (scheduleId: string, after?: string, signal?: AbortSignal) =>
    page('/' + segment(scheduleId) + '/grants', grant, (g) => g.id, after, 'afterId', signal),
  grantAudit: (scheduleId: string, after?: number, signal?: AbortSignal) =>
    page(
      '/' + segment(scheduleId) + '/grant-transitions',
      grantTransition,
      (a) => a.sequence,
      after,
      'afterSequence',
      signal,
    ),
  revisions: (scheduleId: string, after?: number, signal?: AbortSignal) =>
    page(
      '/' + segment(scheduleId) + '/revisions',
      schedule,
      (s) => s.revision,
      after,
      'afterRevision',
      signal,
    ),
  occurrences: (scheduleId: string, after?: string, signal?: AbortSignal) =>
    page(
      '/' + segment(scheduleId) + '/occurrences',
      occurrence,
      (o) => o.id,
      after,
      'afterId',
      signal,
    ),
  admission: async (scheduleId: string, occurrenceId: string, signal?: AbortSignal) => {
    const r = await read(
      '/' + segment(scheduleId) + '/occurrences/' + segment(occurrenceId),
      shape({ occurrence, authorizationGrantId: nullable(id) }),
      signal,
    );
    check(
      r.occurrence.id === occurrenceId &&
        r.occurrence.scheduleId === scheduleId &&
        (r.authorizationGrantId === null || r.occurrence.executionId !== null),
    );
    return r;
  },
  recoveryQueue: (after?: string, signal?: AbortSignal) =>
    page('/recovery', recovery, (r) => r.occurrence.id, after, 'afterId', signal),
  recovery: async (occurrenceId: string, signal?: AbortSignal) => {
    const r = await read('/recovery/' + segment(occurrenceId), recovery, signal);
    check(r.occurrence.id === occurrenceId);
    return r;
  },
  audit: (occurrenceId: string, after?: number, signal?: AbortSignal) =>
    page(
      '/recovery/' + segment(occurrenceId) + '/audit',
      transition,
      (a) => a.sequence,
      after,
      'afterSequence',
      signal,
    ),
  reservations: (occurrenceId: string, after?: string, signal?: AbortSignal) =>
    page(
      '/recovery/' + segment(occurrenceId) + '/reservations',
      reservation,
      (r) => r.entryId,
      after,
      'afterEntryId',
      signal,
    ),
  acknowledge: (occurrenceId: string, input: AckInput) =>
    mutate(
      '/recovery/' + segment(occurrenceId) + '/acknowledge',
      'POST',
      {
        expectedVersion: integer(1)(input.expectedVersion),
        requestId: uuid(input.requestId),
        reason: enumeration([
          'operator-review',
          'investigating-externally',
          'no-replay-requested',
        ] as const)(input.reason),
        acknowledge:
          input.acknowledge === true ||
          (() => {
            throw new Error('Explicit acknowledgement required.');
          })(),
      },
      (v) => {
        const a = acknowledgement(v);
        check(
          a.occurrenceId === occurrenceId &&
            a.requestId === input.requestId &&
            a.expectedVersion === input.expectedVersion &&
            a.reason ===
              (
                {
                  'operator-review': 'OperatorReview',
                  'investigating-externally': 'InvestigatingExternally',
                  'no-replay-requested': 'NoReplayRequested',
                } as const
              )[input.reason],
        );
        return a;
      },
    ),
};
