import { LoadingState, EmptyState } from './Presentation';
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import {
  Alert,
  Button,
  Card,
  CardContent,
  Checkbox,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { Link, useParams } from 'react-router-dom';
import { api } from './api';
import { managementApi, type ReadinessReport, type SchedulePage } from './managementApi';
import {
  schedulingApi as schedules,
  newRequestId,
  SchedulingError,
  type Schedule,
  type Trigger,
  type Authority,
  type Occurrence,
  type Recovery,
  type AckReason,
} from './schedulingApi';

const date = (value: string | null) => (value ? new Date(value).toLocaleString() : 'Not recorded');
const errorText = (error: unknown) =>
  error instanceof SchedulingError
    ? error.message
    : 'Request or response unavailable. The outcome may be uncertain; refresh authoritative state.';
function useRead<T>(load: () => Promise<T>) {
  // A result belongs to its loader. A new selection cannot render the old result,
  // even in the render before effect cleanup starts the next request.
  const [state, setState] = useState<{ load: typeof load; data?: T; error: string; busy: boolean }>(
    { load, error: '', busy: true },
  );
  const mounted = useRef(true);
  const generation = useRef(0);
  const refresh = useCallback(async () => {
    if (!mounted.current) return false;
    const ticket = ++generation.current;
    setState({ load, error: '', busy: true });
    try {
      const value = await load();
      if (!mounted.current || ticket !== generation.current) return false;
      setState({ load, data: value, error: '', busy: false });
      return true;
    } catch (e) {
      if (mounted.current && ticket === generation.current)
        setState({ load, error: errorText(e), busy: false });
      return false;
    }
  }, [load]);
  useEffect(() => {
    mounted.current = true;
    void refresh();
    return () => {
      mounted.current = false;
      generation.current++;
    };
  }, [refresh]);
  const current = state.load === load;
  return {
    data: current && !state.busy ? state.data : undefined,
    error: current ? state.error : '',
    busy: !current || state.busy,
    refresh,
  };
}
function ReadState({ busy, error }: { busy: boolean; error: string }) {
  return busy ? (
    <LoadingState label="Loading scheduling data" />
  ) : error ? (
    <Alert severity="error">{error}</Alert>
  ) : null;
}
function Paged<T>({
  title,
  load,
  cursor,
  children,
}: {
  title: string;
  load: (after?: string | number) => Promise<T[]>;
  cursor: (item: T) => string | number;
  children: (item: T) => ReactNode;
}) {
  const [after, setAfter] = useState<string | number>();
  const state = useRead(useCallback(() => load(after), [load, after]));
  return (
    <Card>
      <CardContent>
        <Stack spacing={2}>
          <Typography variant="h6">{title}</Typography>
          <ReadState {...state} />
          {!state.busy &&
            state.data &&
            (state.data.length ? (
              state.data.map((item) => (
                <Stack
                  key={cursor(item)}
                  spacing={1}
                  sx={{ borderBottom: 1, borderColor: 'divider', pb: 2 }}
                >
                  {children(item)}
                </Stack>
              ))
            ) : (
              <EmptyState title={`No ${title.toLowerCase()}.`} />
            ))}
          <Stack direction="row" useFlexGap flexWrap="wrap">
            <Button
              disabled={state.busy}
              onClick={() => {
                setAfter(undefined);
                void state.refresh();
              }}
            >
              Refresh {title}
            </Button>
            <Button
              disabled={state.busy || after === undefined}
              onClick={() => setAfter(undefined)}
            >
              First {title}
            </Button>
            <Button
              disabled={state.busy || state.data?.length !== 20}
              onClick={() => setAfter(cursor(state.data![19]))}
            >
              Next {title}
            </Button>
          </Stack>
        </Stack>
      </CardContent>
    </Card>
  );
}
type Action = {
  title: string;
  explanation: string;
  run: () => Promise<unknown>;
  refresh: () => Promise<boolean>;
  retryable?: boolean;
};
function Confirmation({ action, close }: { action: Action; close: () => void }) {
  const [busy, setBusy] = useState(false);
  const [attempted, setAttempted] = useState(false);
  const [refreshed, setRefreshed] = useState(false);
  const [message, setMessage] = useState('');
  const [retry, setRetry] = useState(false);
  const inFlight = useRef(false);
  const review = async () => {
    setBusy(true);
    const ok = await action.refresh();
    setRefreshed(ok);
    if (!ok)
      setMessage(
        'Authoritative refresh failed. Sign in again if your session expired; refresh before another action.',
      );
    setBusy(false);
  };
  const run = async () => {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    setAttempted(true);
    setRefreshed(false);
    try {
      await action.run();
      setMessage('Action recorded. Review the refreshed server state.');
      setRetry(false);
    } catch (e) {
      setMessage(errorText(e));
      setRetry(!(e instanceof SchedulingError) || ![400, 401, 403, 404, 409].includes(e.status));
    } finally {
      const ok = await action.refresh();
      setRefreshed(ok);
      if (!ok)
        setMessage(
          'Authoritative refresh failed. Sign in again if needed; refresh before another action.',
        );
      setBusy(false);
      inFlight.current = false;
    }
  };
  return (
    <Dialog
      open
      onClose={() => {
        if (!busy && (!attempted || refreshed)) close();
      }}
      fullWidth
      maxWidth="sm"
    >
      <DialogTitle>{action.title}</DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          <Typography>{action.explanation}</Typography>
          {message && <Alert severity="info">{message}</Alert>}
          {attempted && refreshed && (
            <Typography>
              Authoritative server state refreshed. Review it before starting another action.
            </Typography>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={busy || (attempted && !refreshed)} onClick={close}>
          {attempted ? 'Close and review state' : 'Cancel'}
        </Button>
        {!attempted && (
          <Button disabled={busy} onClick={() => void run()}>
            Confirm {action.title}
          </Button>
        )}
        {attempted && !refreshed && (
          <Button disabled={busy} onClick={() => void review()}>
            Refresh authoritative state
          </Button>
        )}
        {attempted && !refreshed && !busy && <Button href="/schedule">Reload session</Button>}
        {attempted && refreshed && retry && action.retryable && (
          <Button disabled={busy} onClick={() => void run()}>
            Retry same request
          </Button>
        )}
        {busy && <CircularProgress size={20} aria-label="Saving and refreshing" />}
      </DialogActions>
    </Dialog>
  );
}
const zones = [
  'UTC',
  'Europe/Bucharest',
  'Europe/London',
  'America/New_York',
  'Asia/Tokyo',
  'Australia/Sydney',
];
function ScheduleEditor({
  current,
  tasks,
  close,
  save,
}: {
  current?: Schedule;
  tasks: string[];
  close: () => void;
  save: (input: { task: string; enabled: boolean; trigger: Trigger }) => void;
}) {
  const [task, setTask] = useState(current?.task ?? tasks[0] ?? '');
  const [kind, setKind] = useState<'interval' | 'cron'>(current?.trigger.kind ?? 'interval');
  const [interval, setInterval] = useState(
    String(current?.trigger.kind === 'interval' ? current.trigger.intervalSeconds : 3600),
  );
  const [expression, setExpression] = useState(
    current?.trigger.kind === 'cron' ? current.trigger.expression : '0 * * * *',
  );
  const [zone, setZone] = useState(
    current?.trigger.kind === 'cron' ? current.trigger.timeZoneId : 'UTC',
  );
  const [anchor, setAnchor] = useState(
    current?.trigger.kind === 'interval' ? current.trigger.anchorUtc : new Date().toISOString(),
  );
  const [enabled, setEnabled] = useState(current?.enabled ?? false);
  let validZone = false;
  try {
    new Intl.DateTimeFormat('en', { timeZone: zone });
    validZone = zone === 'UTC' || /^[A-Za-z_]+(?:\/[A-Za-z0-9_+.-]+)+$/.test(zone);
  } catch {
    /* Server is authoritative. */
  }
  const valid =
    !!task &&
    (kind === 'interval'
      ? /^\d+$/.test(interval) &&
        Number.isSafeInteger(Number(interval)) &&
        Number(interval) >= 60 &&
        Number(interval) <= 315537897599 &&
        Number.isFinite(Date.parse(anchor))
      : expression.trim().length > 0 && expression.length <= 256 && validZone);
  return (
    <Dialog open onClose={close} fullWidth maxWidth="sm">
      <DialogTitle>{current ? 'Edit schedule' : 'Create schedule'}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <Alert severity="info">
            Creating or enabling a schedule does not grant execution consent. Editing invalidates
            existing consent.
          </Alert>
          {current ? (
            <Typography>
              Task: {task}; expected revision {current.revision}
            </Typography>
          ) : (
            <TextField
              select
              label="YAML task"
              value={task}
              onChange={(e) => setTask(e.target.value)}
            >
              {tasks.map((t) => (
                <MenuItem key={t} value={t}>
                  {t}
                </MenuItem>
              ))}
            </TextField>
          )}
          <TextField
            select
            label="Schedule type"
            value={kind}
            onChange={(e) => setKind(e.target.value as 'interval' | 'cron')}
          >
            <MenuItem value="interval">Interval</MenuItem>
            <MenuItem value="cron">Cron</MenuItem>
          </TextField>
          {kind === 'interval' ? (
            <>
              <TextField
                label="Interval seconds"
                value={interval}
                onChange={(e) => setInterval(e.target.value)}
                helperText="At least 60 seconds."
              />
              <TextField
                label="Anchor UTC"
                value={anchor}
                onChange={(e) => setAnchor(e.target.value)}
                helperText="ISO timestamp with Z or a UTC offset."
              />
            </>
          ) : (
            <>
              <TextField
                label="Cron expression"
                value={expression}
                onChange={(e) => setExpression(e.target.value)}
                helperText="Server validation determines supported cron syntax."
              />
              <TextField
                label="IANA timezone"
                value={zone}
                onChange={(e) => setZone(e.target.value)}
                slotProps={{ htmlInput: { list: 'schedule-timezones' } }}
              />
              <datalist id="schedule-timezones">
                {zones.map((z) => (
                  <option key={z} value={z} />
                ))}
              </datalist>
            </>
          )}
          <FormControlLabel
            control={<Checkbox checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />}
            label="Schedule enabled"
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={close}>Cancel</Button>
        <Button
          disabled={!valid}
          onClick={() =>
            save({
              task,
              enabled,
              trigger:
                kind === 'interval'
                  ? {
                      kind,
                      intervalSeconds: Number(interval),
                      anchorUtc: new Date(anchor).toISOString(),
                    }
                  : { kind, expression: expression.trim(), timeZoneId: zone },
            })
          }
        >
          Review schedule changes
        </Button>
      </DialogActions>
    </Dialog>
  );
}
export function SchedulingPage() {
  const [epoch, setEpoch] = useState(0);
  const [editing, setEditing] = useState(false);
  const [action, setAction] = useState<Action>();
  const tasks = useRead(useCallback(() => api.tasks(), []));
  const [after, setAfter] = useState<string>();
  const rows = useRead(useCallback(() => schedules.list(after), [after, epoch]));
  const projection = useRead(
    useCallback(() => managementApi.schedule(undefined, after), [after, epoch]),
  );
  const status = useRead(useCallback(() => managementApi.status(), [epoch]));
  const readiness = useRead(useCallback(() => managementApi.readiness(), [epoch]));
  const refresh = async () => {
    const result = await rows.refresh();
    await Promise.all([
      projection.refresh(),
      status.refresh(),
      readiness.refresh(),
      tasks.refresh(),
    ]);
    setEpoch((e) => e + 1);
    return result;
  };
  const items = rows.data;
  const next = () => {
    if (items?.length) setAfter(items.at(-1)!.id);
  };
  return (
    <Stack spacing={3}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
        <Button component={Link} to="/schedule/recovery">
          Operator recovery
        </Button>
        <Button
          disabled={!!action || !tasks.data?.length || rows.busy}
          onClick={() => setEditing(true)}
        >
          Create schedule
        </Button>
        <Button disabled={!!action} onClick={() => void refresh()}>
          Refresh schedules
        </Button>
      </Stack>
      <Alert severity="info">
        Enabled is configuration, not permission to execute. Automatic execution requires standing
        consent and fresh readiness. Calculated times are estimates, never guarantees.
      </Alert>
      <ReadState {...rows} />
      <ReadState {...status} />
      <ReadState {...projection} />
      <ReadState {...readiness} />
      <ReadState {...tasks} />
      {items &&
        (items.length ? (
          items.map((s) => (
            <ScheduleSummary
              key={s.id + epoch}
              schedule={s}
              projection={projection.data?.items.find((t) => t.task === s.task)}
              readiness={readiness.data}
              executionEnabled={status.data?.executionEnabled}
            />
          ))
        ) : (
          <EmptyState title="No schedules." description="Create one from an existing YAML task." />
        ))}
      <Stack direction="row" useFlexGap flexWrap="wrap">
        <Button disabled={!after} onClick={() => setAfter(undefined)}>
          First schedules
        </Button>
        <Button
          disabled={items?.length !== 20 || rows.busy || !!action}
          onClick={() => void next()}
        >
          Next schedules
        </Button>
      </Stack>
      {editing && (
        <ScheduleEditor
          tasks={tasks.data ?? []}
          close={() => setEditing(false)}
          save={(input) => {
            setEditing(false);
            setAction({
              title: 'Create schedule',
              explanation: 'Save this definition only. No standing authorization will be created.',
              run: () => schedules.create(input),
              refresh,
            });
          }}
        />
      )}
      {action && <Confirmation action={action} close={() => setAction(undefined)} />}
    </Stack>
  );
}
function ScheduleSummary({
  schedule: s,
  projection: p,
  executionEnabled,
  readiness,
}: {
  schedule: Schedule;
  projection?: SchedulePage['items'][number];
  executionEnabled?: boolean;
  readiness?: ReadinessReport;
}) {
  const auth = useRead(
    useCallback(
      () => schedules.authority(s.id, undefined, s),
      [s.id, s.revision, s.configurationFingerprint],
    ),
  );
  const task = readiness?.tasks.find((t) => t.name === s.task);
  const blocked = !s.enabled
    ? 'Schedule disabled.'
    : executionEnabled !== true
      ? 'Server execution disabled or unavailable.'
      : !auth.data?.effective
        ? 'Effective standing consent is missing; configuration changes may require renewed consent.'
        : !task || task.execution.state !== 'ready' || readiness?.server.state !== 'ready'
          ? 'Task or server readiness is blocked or unavailable.'
          : !p?.nextExecution
            ? 'No calculated next time is available in the server projection.'
            : null;
  return (
    <Card>
      <CardContent>
        <Stack spacing={1}>
          <Typography variant="h6">{s.task}</Typography>
          <Typography>
            Type: {s.trigger.kind};{' '}
            {s.trigger.kind === 'cron'
              ? `${s.trigger.expression}; timezone: ${s.trigger.timeZoneId}`
              : `every ${s.trigger.intervalSeconds} seconds; timezone: UTC; anchor: ${date(s.trigger.anchorUtc)}`}
          </Typography>
          <Typography>
            {s.enabled ? 'Enabled' : 'Disabled'}; revision {s.revision}
          </Typography>
          <ReadState {...auth} />
          <Typography>
            Standing authorization: {auth.data?.state ?? 'Unknown'}; effective:{' '}
            {auth.data ? String(auth.data.effective) : 'Unknown'}
          </Typography>
          <Typography>
            Last execution: {date(p?.lastExecution ?? null)}
            {p?.lastExecutionHistoryTruncated ? ' (history scan truncated)' : ''}
          </Typography>
          <Typography>
            Next eligible execution estimate:{' '}
            {!blocked && p?.nextExecution ? date(p.nextExecution) : 'Unavailable'}
          </Typography>
          {blocked && <Alert severity="warning">{blocked}</Alert>}
          {task?.execution.diagnostics.map((d) => (
            <Typography key={d.code}>{d.explanation}</Typography>
          ))}
          <Button component={Link} to={'/schedule/' + encodeURIComponent(s.id)}>
            Manage {s.task}
          </Button>
        </Stack>
      </CardContent>
    </Card>
  );
}
export function ScheduleDetails() {
  const { id = '' } = useParams();
  return <ScheduleResource key={id} id={id} />;
}
// The key resets dialogs, retry keys, editor state and every child cursor together.
function ScheduleResource({ id }: { id: string }) {
  const [epoch, setEpoch] = useState(0);
  const [editing, setEditing] = useState(false);
  const [action, setAction] = useState<Action>();
  const data = useRead(
    useCallback(async () => {
      const schedule = await schedules.detail(id);
      return { schedule, authority: await schedules.authority(id, undefined, schedule) };
    }, [id]),
  );
  const refresh = async () => {
    const ok = await data.refresh();
    if (ok) setEpoch((e) => e + 1);
    return ok;
  };
  const s = data.data?.schedule.id === id ? data.data.schedule : undefined;
  const a = data.data?.authority;
  const occurrences = useCallback(
    (after?: string | number) =>
      schedules.occurrences(id, after === undefined ? undefined : String(after)),
    [id],
  );
  const audits = useCallback(
    (after?: string | number) =>
      schedules.grantAudit(id, after === undefined ? undefined : Number(after)),
    [id],
  );
  const grants = useCallback(
    (after?: string | number) =>
      schedules.grants(id, after === undefined ? undefined : String(after)),
    [id],
  );
  const revisions = useCallback(
    (after?: string | number) =>
      schedules.revisions(id, after === undefined ? undefined : Number(after)),
    [id],
  );
  return (
    <Stack spacing={3}>
      <Button component={Link} to="/schedule">
        Back to schedules
      </Button>
      <Button disabled={!!action || data.busy} onClick={() => void refresh()}>
        Refresh schedule details
      </Button>
      <ReadState {...data} />
      {s && a && (
        <>
          <Typography variant="h5">Manage {s.task}</Typography>
          <Typography>
            {s.enabled ? 'Enabled' : 'Disabled'}; revision {s.revision}
            {s.deletedAt ? '; deleted' : ''}
          </Typography>
          <Typography>
            {s.trigger.kind === 'cron'
              ? `${s.trigger.expression} (${s.trigger.timeZoneId})`
              : `Interval ${s.trigger.intervalSeconds} seconds; UTC anchor ${date(s.trigger.anchorUtc)}`}
          </Typography>
          <AuthoritySummary authority={a} schedule={s} />
          <Stack direction="row" flexWrap="wrap">
            <Button disabled={!!action || !!s.deletedAt} onClick={() => setEditing(true)}>
              Edit schedule
            </Button>
            <Button
              disabled={!!action || !!s.deletedAt}
              onClick={() =>
                setAction({
                  title: s.enabled ? 'Disable schedule' : 'Enable schedule',
                  explanation:
                    'This changes the definition and invalidates existing consent. Enabling does not authorize execution.',
                  run: () =>
                    schedules.update(s.id, s.revision, { enabled: !s.enabled, trigger: s.trigger }),
                  refresh,
                })
              }
            >
              {s.enabled ? 'Disable schedule' : 'Enable schedule'}
            </Button>
            <Button
              disabled={!!action || !!s.deletedAt}
              onClick={() =>
                setAction({
                  title: 'Delete schedule',
                  explanation:
                    'Delete this definition using the displayed revision. Historical occurrences and evidence remain available.',
                  run: () => schedules.delete(s.id, s.revision),
                  refresh,
                })
              }
            >
              Delete schedule
            </Button>
            <Button
              disabled={!!action || !!s.deletedAt || !s.enabled}
              onClick={() => {
                const input = {
                  expectedRevision: s.revision,
                  expectedAuthorizationVersion: a.version,
                  requestId: newRequestId(),
                  authorize: true as const,
                };
                setAction({
                  title: 'Grant automatic execution',
                  explanation: `Granting standing consent allows automatic execution of ${s.task}, bound to revision ${s.revision} and the current configuration. Readiness is checked by the server.`,
                  run: () => schedules.grant(s.id, input),
                  retryable: true,
                  refresh,
                });
              }}
            >
              Grant automatic execution
            </Button>
            <Button
              disabled={!!action || !a.activeGrant}
              onClick={() => {
                const g = a.activeGrant!;
                setAction({
                  title: 'Revoke standing consent',
                  explanation:
                    'Block future admissions. Revocation does not cancel already admitted work or undo remote effects.',
                  run: () => schedules.revoke(s.id, g.id, a.version),
                  retryable: true,
                  refresh,
                });
              }}
            >
              Revoke standing consent
            </Button>
          </Stack>
          {editing && (
            <ScheduleEditor
              current={s}
              tasks={[s.task]}
              close={() => setEditing(false)}
              save={(input) => {
                setEditing(false);
                setAction({
                  title: 'Save schedule changes',
                  explanation: `Save against revision ${s.revision}. A conflict refreshes current state; changes will never silently overwrite a newer revision. Consent must be renewed after edits.`,
                  run: () => schedules.update(s.id, s.revision, input),
                  refresh,
                });
              }}
            />
          )}
          <Alert severity="info">
            Finished is a local lifecycle state, not proof that every remote effect succeeded.
            Inspect the receipt and notification evidence.
          </Alert>
          <Paged
            key={'occ' + epoch}
            title="Occurrence history"
            load={occurrences}
            cursor={(o) => o.id}
          >
            {(o) => <OccurrenceRow occurrence={o} />}
          </Paged>
          <Paged
            key={'grant' + epoch}
            title="Consent audit"
            load={audits}
            cursor={(a) => a.sequence}
          >
            {(a) => (
              <Typography>
                #{a.sequence}: {a.from ?? 'None'} ? {a.to}; {a.reason}; grant {a.grantId}; actor{' '}
                {a.actor}; {date(a.at)}
              </Typography>
            )}
          </Paged>
          <Paged
            key={'grants' + epoch}
            title="Standing grant history"
            load={grants}
            cursor={(g) => g.id}
          >
            {(g) => (
              <Typography>
                Grant {g.id}; {g.state}; bound revision {g.revision}; configuration fingerprint{' '}
                {g.configurationFingerprint}; created {date(g.createdAt)}; ended {date(g.endedAt)}
              </Typography>
            )}
          </Paged>
          <Paged
            key={'rev' + epoch}
            title="Revision history"
            load={revisions}
            cursor={(r) => r.revision}
          >
            {(r) => (
              <Typography>
                Revision {r.revision}: {r.enabled ? 'Enabled' : 'Disabled'}; {r.trigger.kind};{' '}
                {date(r.modifiedAt)}
              </Typography>
            )}
          </Paged>
        </>
      )}
      {action && <Confirmation action={action} close={() => setAction(undefined)} />}
    </Stack>
  );
}
function AuthoritySummary({
  authority: a,
  schedule: s,
}: {
  authority: Authority;
  schedule: Schedule;
}) {
  return (
    <Stack spacing={1}>
      <Typography>
        Grant status: {a.state}; effective authorization: {String(a.effective)}; authorization
        version: {a.version}
      </Typography>
      <Typography>
        Bound revision: {a.activeGrant?.revision ?? 'No active grant'}; current revision:{' '}
        {s.revision}
      </Typography>
      {!a.effective && (
        <Alert severity="warning">
          Consent is absent, stale or terminal. Configuration or schedule changes require deliberate
          renewed consent; no automatic renewal occurs.
        </Alert>
      )}
    </Stack>
  );
}
function OccurrenceRow({ occurrence: o }: { occurrence: Occurrence }) {
  const receipt = useRead(useCallback(() => schedules.recovery(o.id), [o.id]));
  return (
    <Stack>
      <Typography>
        {date(o.scheduledAt)}; {o.state}; {o.reason ?? 'No reason'}; revision {o.revision}
      </Typography>
      <Typography>Occurrence: {o.id}</Typography>
      <Typography>
        Receipt status:{' '}
        {receipt.data?.receipt?.status ?? (receipt.busy ? 'Loading' : 'Unavailable or no receipt')}
      </Typography>
      {o.executionId && (
        <Button component={Link} to={'/history/' + encodeURIComponent(o.executionId)}>
          Execution receipt {o.executionId}
        </Button>
      )}
      <Button component={Link} to={'/schedule/recovery/' + encodeURIComponent(o.id)}>
        Evidence and audit {o.id}
      </Button>
    </Stack>
  );
}
export function RecoveryQueue() {
  const load = useCallback(
    (after?: string | number) =>
      schedules.recoveryQueue(after === undefined ? undefined : String(after)),
    [],
  );
  return (
    <Stack spacing={3}>
      <Button component={Link} to="/schedule">
        Back to schedules
      </Button>
      <Typography variant="h5">Operator recovery</Typography>
      <Alert severity="warning">
        Unresolved effects are not replayed automatically. Acknowledgement records review only,
        never a remote outcome.
      </Alert>
      <Paged title="Active recovery queue" load={load} cursor={(r) => r.occurrence.id}>
        {(r) => (
          <>
            <Typography>
              {r.occurrence.task}; schedule {r.occurrence.scheduleId}
            </Typography>
            <OccurrenceRow occurrence={r.occurrence} />
          </>
        )}
      </Paged>
    </Stack>
  );
}
export function RecoveryDetails() {
  const { occurrenceId = '' } = useParams();
  return <RecoveryResource key={occurrenceId} occurrenceId={occurrenceId} />;
}
function RecoveryResource({ occurrenceId }: { occurrenceId: string }) {
  const data = useRead(useCallback(() => schedules.recovery(occurrenceId), [occurrenceId]));
  const [reason, setReason] = useState<AckReason>('operator-review');
  const [action, setAction] = useState<Action>();
  const [epoch, setEpoch] = useState(0);
  const refresh = async () => {
    const ok = await data.refresh();
    if (ok) setEpoch((e) => e + 1);
    return ok;
  };
  const audits = useCallback(
    (after?: string | number) =>
      schedules.audit(occurrenceId, after === undefined ? undefined : Number(after)),
    [occurrenceId],
  );
  const reservations = useCallback(
    (after?: string | number) =>
      schedules.reservations(occurrenceId, after === undefined ? undefined : String(after)),
    [occurrenceId],
  );
  const r = data.data?.occurrence.id === occurrenceId ? data.data : undefined;
  const admission = useRead(
    useCallback(async () => {
      const r = await schedules.recovery(occurrenceId);
      return schedules.admission(r.occurrence.scheduleId, occurrenceId);
    }, [occurrenceId, epoch]),
  );
  return (
    <Stack spacing={3}>
      <Button component={Link} to="/schedule/recovery">
        Back to recovery queue
      </Button>
      <Button disabled={!!action || data.busy} onClick={() => void refresh()}>
        Refresh recovery detail
      </Button>
      <ReadState {...data} />
      {r && (
        <>
          <Typography variant="h5">Recovery: {r.occurrence.task}</Typography>
          <Button component={Link} to={'/schedule/' + encodeURIComponent(r.occurrence.scheduleId)}>
            Schedule {r.occurrence.scheduleId}
          </Button>
          <OccurrenceRow occurrence={r.occurrence} />
          <RecoveryEvidence recovery={r} />
          <ReadState {...admission} />
          <Typography>
            Admitted grant: {admission.data?.authorizationGrantId ?? 'None or unavailable'}
          </Typography>
          <Typography>
            Audit version: {r.version}; active queue: {String(r.active)}
          </Typography>
          {r.acknowledgement ? (
            <Alert severity="info">
              Acknowledged: {r.acknowledgement.reason}; actor{' '}
              {r.acknowledgement.actor ?? 'Unknown legacy actor'}; {date(r.acknowledgement.at)}.
              Historical uncertainty remains unchanged.
            </Alert>
          ) : (
            <>
              <TextField
                select
                label="Review reason"
                value={reason}
                onChange={(e) => setReason(e.target.value as AckReason)}
              >
                <MenuItem value="operator-review">Operator review</MenuItem>
                <MenuItem value="investigating-externally">Investigating externally</MenuItem>
                <MenuItem value="no-replay-requested">No replay requested</MenuItem>
              </TextField>
              <Button
                disabled={!r.canAcknowledge || !!action}
                onClick={() => {
                  const input = {
                    expectedVersion: r.version,
                    requestId: newRequestId(),
                    reason,
                    acknowledge: true as const,
                  };
                  setAction({
                    title: 'Acknowledge operator review',
                    explanation:
                      'Acknowledgement records operator review only. It does not assert that external effects succeeded or failed. It retires this item from the active queue while retaining historical evidence. It never replays execution, releases reservations or resends notifications.',
                    run: () => schedules.acknowledge(r.occurrence.id, input),
                    refresh,
                    retryable: true,
                  });
                }}
              >
                Acknowledge operator review
              </Button>
              {!r.canAcknowledge && (
                <Typography>
                  This lifecycle state cannot be acknowledged. Running work must first become
                  quiescent.
                </Typography>
              )}
            </>
          )}
          <Paged
            key={'audit' + epoch}
            title="Occurrence audit"
            load={audits}
            cursor={(a) => a.sequence}
          >
            {(a) => (
              <Typography>
                #{a.sequence}: {a.from ?? 'None'} ? {a.to}; {a.reason ?? 'No reason'}; {date(a.at)};
                execution {a.executionId ?? 'None'}
              </Typography>
            )}
          </Paged>
          <Paged
            key={'reservations' + epoch}
            title="Transmission reservations"
            load={reservations}
            cursor={(e) => e.entryId}
          >
            {(e) => (
              <Typography>
                Entry {e.entryId}; {e.identityCount} reserved identities; info hash{' '}
                {e.infoHash ?? 'Unavailable'}; endpoint digest {e.endpointIdentity ?? 'Unavailable'}
              </Typography>
            )}
          </Paged>
        </>
      )}
      {action && <Confirmation action={action} close={() => setAction(undefined)} />}
    </Stack>
  );
}
function RecoveryEvidence({ recovery: r }: { recovery: Recovery }) {
  return (
    <Stack spacing={1}>
      <Typography>
        Reconciliation reason: {r.reconciliationReason ?? 'None'}; recovery time:{' '}
        {date(r.recoveryAt)}
      </Typography>
      {r.receipt ? (
        <Typography>
          Receipt: {r.receipt.status}; started {date(r.receipt.startedAt)}; finished{' '}
          {date(r.receipt.finishedAt)}; {r.receipt.entryCount} entries
        </Typography>
      ) : (
        <Typography>No durable execution receipt.</Typography>
      )}
      <Typography>
        Notification registration: {r.notificationRegistrationState ?? 'None'}
      </Typography>
      {r.notificationStatuses.map((n) => (
        <Typography key={n.status}>
          Notifications {n.status}: {n.count}
        </Typography>
      ))}
      <Typography>
        Reserved identities: {r.reservationCount}. Evidence does not prove a remote outcome.
      </Typography>
    </Stack>
  );
}
