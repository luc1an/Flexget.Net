import { LoadingState, EmptyState } from './Presentation';
import { useCallback, useEffect, useState, type ReactNode } from 'react';
import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  MenuItem,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TablePagination,
  TableRow,
  TextField,
  Tabs,
  Tab,
  Typography,
} from '@mui/material';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { api } from './api';
import { ContractError, managementApi, type LogEntry, type SchedulePage } from './managementApi';
import { frontendBuild } from './version';
import ExpandMoreIcon from '@mui/icons-material/ExpandMore';
import SourceFiles from './SourceFiles';
import { SimulationHistory } from './Simulation';
import { SubmissionHistory, TransmissionSettingsPanel } from './Execution';
import type { HistoryReadingState } from './SubmissionHistory';
import { reasonLabel } from './submissionPresentation';
import PrivateTrackers from './PrivateTrackers';
import { ManualTorrentButton } from './ManualTorrentDialog';
import { ManualDestinationSettings } from './ManualDestinationSettings';
import { AppearanceSettings } from './Appearance';
import { InstallationSettings } from './InstallationSettings';
import { LibraryPreview } from './LibraryPreview';

function useRemote<T>(load: (signal: AbortSignal) => Promise<T>) {
  const [data, setData] = useState<T | null>(null),
    [loading, setLoading] = useState(true),
    [error, setError] = useState<false | 'contract' | 'request'>(false),
    [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(false);
    setData(null);
    load(controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setData(value);
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted)
          setError(e instanceof ContractError ? 'contract' : 'request');
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [load, revision]);
  return { data, loading, error, refresh: () => setRevision((v) => v + 1) };
}
function Panel<T>({
  title,
  state,
  children,
}: {
  title: string;
  state: ReturnType<typeof useRemote<T>>;
  children: (data: T) => ReactNode;
}) {
  return (
    <Card>
      <CardContent>
        <Stack
          direction="row"
          justifyContent="space-between"
          alignItems="center"
          spacing={2}
          sx={{ mb: 2 }}
        >
          <Typography variant="h6">{title}</Typography>
          <Button onClick={state.refresh} disabled={state.loading} aria-label={`Refresh ${title}`}>
            Refresh
          </Button>
        </Stack>
        {state.loading ? (
          <LoadingState label={`Loading ${title}`} />
        ) : state.error === 'contract' ? (
          <Alert severity="error">
            The server answered, but not in the form this page expects. The web application and the
            server may be of different versions. This is not a connection or sign-in problem.
          </Alert>
        ) : state.error ? (
          <Alert severity="error">
            Unable to load this data. Check your API connection and sign-in session.
          </Alert>
        ) : state.data !== null ? (
          children(state.data)
        ) : (
          <Alert severity="info">No data available.</Alert>
        )}
      </CardContent>
    </Card>
  );
}
const formatDate = (value: string | null) =>
  value ? new Date(value).toLocaleString() : 'Not recorded';
function TaskTable({ tasks }: { tasks: SchedulePage['items'] }) {
  return tasks.length === 0 ? (
    <EmptyState
      title="No tasks configured."
      description="Configure YAML tasks to see their schedules here."
    />
  ) : (
    <TableContainer>
      <Table size="small" aria-label="Task schedules">
        <TableHead>
          <TableRow>
            {['Task', 'Status', 'Expression / interval', 'Last execution', 'Next execution'].map(
              (h) => (
                <TableCell key={h}>{h}</TableCell>
              ),
            )}
          </TableRow>
        </TableHead>
        <TableBody>
          {tasks.map((t) => (
            <TableRow key={t.task}>
              <TableCell>
                <Button component={Link} to="/tasks" sx={{ textTransform: 'none' }}>
                  {t.task}
                </Button>
              </TableCell>
              <TableCell>
                <Chip size="small" label={t.enabled ? 'Enabled' : 'Disabled'} variant="outlined" />
              </TableCell>
              <TableCell>{t.expression ?? 'Not configured'}</TableCell>
              <TableCell>{formatDate(t.lastExecution)}</TableCell>
              <TableCell>
                {t.nextExecution ? formatDate(t.nextExecution) : 'Not scheduled'}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </TableContainer>
  );
}
function DiscoveryNotice({ status }: { status: string }) {
  return status === 'available' ? null : (
    <Alert severity="warning">
      Configuration discovery: {status}. Check the configured YAML file on the server.
    </Alert>
  );
}
export function OperationalStatusSummary({
  title,
  value,
  description,
}: {
  title: string;
  value: string;
  description: string;
}) {
  return (
    <Card>
      <CardContent
        sx={{
          display: { xs: 'flex', sm: 'block' },
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: 1,
          p: { xs: 1.5, sm: 2 },
          '&:last-child': { pb: { xs: 1.5, sm: 2 } },
        }}
      >
        <Typography variant="overline" color="text.secondary">
          {title}
        </Typography>
        <Typography
          variant="h6"
          sx={{
            my: 0.5,
            fontSize: { xs: '0.875rem', sm: '1.05rem' },
            whiteSpace: { xs: 'nowrap', sm: 'normal' },
          }}
        >
          {value}
        </Typography>
        <Typography
          variant="caption"
          color="text.secondary"
          sx={{ display: { xs: 'none', sm: 'block' } }}
        >
          {description}
        </Typography>
      </CardContent>
    </Card>
  );
}
export function Dashboard({ refreshKey = 0 }: { refreshKey?: number }) {
  const [submissionRevision, setSubmissionRevision] = useState(0);
  // The state of the submission history reading (S9.1 Stage 8 final R4). A running count is
  // shown only from a current, complete reading: never from an incomplete one, a reading in
  // progress, or receipts kept from before a failed refresh.
  const [receipts, setReceipts] = useState<HistoryReadingState | null>(null);
  const receiptsRead = useCallback((state: HistoryReadingState) => setReceipts(state), []);
  const receiptsCurrent = receipts?.status === 'complete' || receipts?.status === 'incomplete';
  const status = useRemote(managementApi.status);
  const health = useRemote(api.health);
  const readiness = useRemote(managementApi.readiness);
  const schedules = useRemote(managementApi.schedule);
  return (
    <Stack spacing={3}>
      <Stack
        direction={{ xs: 'column', sm: 'row' }}
        justifyContent="space-between"
        alignItems={{ sm: 'center' }}
        spacing={2}
      >
        <Box>
          <Typography variant="overline" color="primary.main">
            Your media workspace
          </Typography>
          <Typography variant="h4" fontWeight={700} sx={{ mt: 0.5 }}>
            Your automation at a glance
          </Typography>
          <Typography color="text.secondary" sx={{ mt: 1 }}>
            Review system health, recent submissions and tasks that need attention.
          </Typography>
        </Box>
        <ManualTorrentButton onSubmitted={() => setSubmissionRevision((value) => value + 1)} />
      </Stack>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
        <Chip
          size="small"
          variant="outlined"
          label={
            health.loading
              ? 'API: connecting'
              : health.error
                ? 'API: unavailable'
                : `API: ${health.data?.status ?? 'unknown'}`
          }
          color={health.data?.status === 'healthy' ? 'success' : 'default'}
        />
        <Chip
          size="small"
          variant="outlined"
          label={
            status.data
              ? status.data.schedulerEnabled
                ? 'Automation: scheduler on'
                : 'Automation: scheduler off'
              : 'Automation: unknown'
          }
        />
      </Stack>
      <Box
        role="region"
        aria-label="Operational status"
        sx={{
          display: 'grid',
          gridTemplateColumns: { xs: '1fr', sm: 'repeat(3, minmax(0, 1fr))' },
          gap: { xs: 1, sm: 2 },
        }}
      >
        <OperationalStatusSummary
          title="Task readiness"
          value={
            readiness.loading
              ? 'Checking...'
              : readiness.error || !readiness.data
                ? 'Unavailable'
                : `${readiness.data?.tasks.filter((task) => task.execution.state === 'blocked').length ?? 0} blocked`
          }
          description="Execution readiness; not authorization"
        />
        <OperationalStatusSummary
          title="Schedules"
          value={
            schedules.loading
              ? 'Checking...'
              : schedules.error || !schedules.data || !schedules.data.available
                ? 'Unavailable'
                : `${schedules.data?.items.filter((task) => task.enabled).length ?? 0} enabled`
          }
          description="Current schedule projection; calculated times and consent in Schedule"
        />
        <OperationalStatusSummary
          title="Recorded executions"
          value={
            receipts?.status === 'complete'
              ? `${receipts.items.filter((receipt) => receipt.status === 'running').length} recorded running`
              : receipts?.status === 'loading' || receipts?.status === 'refreshing'
                ? 'Reading receipts…'
                : receipts?.status === 'previous' || receipts?.status === 'unavailable'
                  ? 'Unavailable: the latest reading failed'
                  : 'See recorded activity'
          }
          description="Latest 50 persisted receipts; live download progress is unavailable"
        />
      </Box>
      <SubmissionHistory
        recent
        refreshKey={submissionRevision + refreshKey}
        onReading={receiptsRead}
      />
      <Box
        sx={{
          display: 'grid',
          gridTemplateColumns: { xs: '1fr', lg: 'minmax(0, 1.3fr) minmax(0, 1fr)' },
          gap: 3,
          alignItems: 'start',
          '& > :only-child': { gridColumn: '1 / -1' },
        }}
      >
        <LibraryPreview />
        <Stack spacing={3}>
          {readiness.data && readiness.data.server.diagnostics.length > 0 && (
            <Alert severity="warning">
              {readiness.data.server.diagnostics.map((d) => d.explanation).join(' ')}
            </Alert>
          )}
          {readiness.data?.tasks
            .filter((task) => task.execution.state !== 'ready')
            .slice(0, 3)
            .map((task) => (
              <Alert
                key={task.name}
                severity={task.execution.state === 'blocked' ? 'warning' : 'info'}
                action={
                  <Button component={Link} to="/tasks">
                    Inspect readiness
                  </Button>
                }
              >
                <strong>{task.name}</strong>:{' '}
                {task.execution.diagnostics[0]?.explanation ?? `Execution ${task.execution.state}`}
              </Alert>
            ))}
          {receipts?.items.some((receipt) => receipt.status === 'reconciliation-required') && (
            <Alert
              severity="warning"
              action={
                <Button component={Link} to="/history">
                  Review activity
                </Button>
              }
            >
              Recent submissions require reconciliation. A request to Transmission has an uncertain
              outcome.
              {!receiptsCurrent && receipts?.readAt && (
                <>
                  {' '}
                  This is from the reading at {new Date(receipts.readAt).toLocaleString()}; it has
                  not been verified since.
                </>
              )}
            </Alert>
          )}
          {schedules.data && (
            <Card>
              <CardContent>
                <Typography variant="h6">Task schedule snapshot</Typography>
                <Typography variant="body2" color="text.secondary">
                  Calculated times are estimates; standing authorization and fresh readiness are
                  required.
                </Typography>
                {schedules.data.available ? (
                  <TaskTable tasks={schedules.data.items.slice(0, 5)} />
                ) : (
                  <Alert severity="info">
                    Schedule projection unavailable. Open Schedule to inspect current definitions
                    and consent.
                  </Alert>
                )}
                <Button component={Link} to="/schedule" sx={{ mt: 1 }}>
                  View schedules and authorization
                </Button>
              </CardContent>
            </Card>
          )}
          <Card>
            <CardContent>
              <Stack direction="row" alignItems="center" justifyContent="space-between" spacing={2}>
                <Box>
                  <Typography variant="overline" color="text.secondary">
                    Automation
                  </Typography>
                  <Typography variant="h6">
                    {status.loading
                      ? 'Discovering tasks�'
                      : status.error
                        ? 'Task discovery unavailable'
                        : status.data?.configurationStatus === 'available'
                          ? `${status.data.tasks.length} configured tasks`
                          : 'Task configuration unavailable'}
                  </Typography>
                  <Typography variant="body2" color="text.secondary" sx={{ mt: 0.5 }}>
                    Review task configuration and compatibility before controlled execution.
                    Scheduled execution requires standing authorization.
                  </Typography>
                </Box>
                <Button component={Link} to="/tasks" sx={{ flexShrink: 0 }}>
                  View tasks
                </Button>
              </Stack>
              {status.data && <DiscoveryNotice status={status.data.configurationStatus} />}
              {status.error && <Button onClick={status.refresh}>Retry task discovery</Button>}
            </CardContent>
          </Card>
        </Stack>
      </Box>
    </Stack>
  );
}
export function History({ refreshKey = 0 }: { refreshKey?: number }) {
  const [params] = useSearchParams();
  const [task, setTask] = useState(params.get('task') ?? ''),
    [from, setFrom] = useState(''),
    [to, setTo] = useState(''),
    [decision, setDecision] = useState(''),
    [status, setStatus] = useState(''),
    [origin, setOrigin] = useState(''),
    [page, setPage] = useState(0),
    [perPage, setPerPage] = useState(20);
  const tasks = useRemote(managementApi.status);
  const invalidDates = Boolean(from && to && from > to);
  const load = useCallback(
    (signal: AbortSignal) =>
      from && to && from > to
        ? Promise.reject(new Error('Invalid date order.'))
        : managementApi.history(
            { task, from, to, decision, status, origin, page: page + 1, perPage },
            signal,
          ),
    [task, from, to, decision, status, origin, page, perPage],
  );
  const history = useRemote(load);
  return (
    <Stack spacing={3}>
      <SubmissionHistory refreshKey={refreshKey} onRemoved={history.refresh} />
      <Typography variant="body2" color="text.secondary">
        A successful client handoff does not prove a completed download.{' '}
        <Link to="/settings/recovery">Review uncertain acquisitions</Link>
      </Typography>
      <SimulationHistory />
      <Accordion disableGutters variant="outlined" defaultExpanded={Boolean(params.get('task'))}>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography>Execution history</Typography>
        </AccordionSummary>
        <AccordionDetails>
          <Stack spacing={3}>
            <Alert severity="info">
              Task execution outcomes are separate from imported download history in Series. A
              successful handoff does not establish a completed download. Dates are UTC days.
            </Alert>
            <Stack
              direction="row"
              useFlexGap
              flexWrap="wrap"
              spacing={2}
              sx={{ '& > .MuiTextField-root': { flex: '1 1 160px', minWidth: 0 } }}
            >
              <TextField
                select
                label="Task"
                value={task}
                onChange={(e) => {
                  setTask(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 180 }}
              >
                <MenuItem value="">All tasks</MenuItem>
                {tasks.data?.tasks.map((t) => (
                  <MenuItem key={t.name} value={t.name}>
                    {t.name}
                  </MenuItem>
                ))}
                <MenuItem value="Manual add">Manual add</MenuItem>
              </TextField>
              <TextField
                type="date"
                label="From date"
                slotProps={{ inputLabel: { shrink: true } }}
                value={from}
                onChange={(e) => {
                  setFrom(e.target.value);
                  setPage(0);
                }}
              />
              <TextField
                type="date"
                label="To date"
                slotProps={{ inputLabel: { shrink: true } }}
                value={to}
                onChange={(e) => {
                  setTo(e.target.value);
                  setPage(0);
                }}
              />
              <TextField
                select
                label="Entry decision"
                value={decision}
                onChange={(e) => {
                  setDecision(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 180 }}
              >
                {['', 'accepted', 'rejected', 'undecided'].map((v) => (
                  <MenuItem key={v} value={v}>
                    {v || 'All decisions'}
                  </MenuItem>
                ))}
              </TextField>
              <TextField
                select
                label="Execution status"
                value={status}
                onChange={(e) => {
                  setStatus(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 180 }}
              >
                {['', 'completed', 'partial', 'reconciliation-required', 'running'].map((v) => (
                  <MenuItem key={v} value={v}>
                    {v || 'All statuses'}
                  </MenuItem>
                ))}
              </TextField>
              <TextField
                select
                label="Submission source"
                value={origin}
                onChange={(e) => {
                  setOrigin(e.target.value);
                  setPage(0);
                }}
                sx={{ minWidth: 180 }}
              >
                {['', 'task', 'manual'].map((v) => (
                  <MenuItem key={v} value={v}>
                    {v === 'task' ? 'RSS task' : v === 'manual' ? 'Manual add' : 'All sources'}
                  </MenuItem>
                ))}
              </TextField>
              <Button
                onClick={() => {
                  setTask('');
                  setFrom('');
                  setTo('');
                  setDecision('');
                  setStatus('');
                  setOrigin('');
                  setPage(0);
                }}
              >
                Clear filters
              </Button>
            </Stack>
            {tasks.error && (
              <Alert severity="warning">
                Task filter options unavailable. You can still filter by date, decision and status.
              </Alert>
            )}
            {invalidDates ? (
              <Alert severity="warning">From date must be on or before To date.</Alert>
            ) : (
              <Panel title="Native execution records" state={history}>
                {(v) => (
                  <>
                    <TableContainer>
                      <Table aria-label="Execution history">
                        <TableHead>
                          <TableRow>
                            {[
                              'Started',
                              'Release',
                              'Source',
                              'Status',
                              'Destination',
                              'Accepted / rejected / undecided / failed',
                              'Details',
                            ].map((h) => (
                              <TableCell key={h}>{h}</TableCell>
                            ))}
                          </TableRow>
                        </TableHead>
                        <TableBody>
                          {v.items.length === 0 ? (
                            <TableRow>
                              <TableCell colSpan={7}>
                                No FlexGet.NET execution records match these filters.
                              </TableCell>
                            </TableRow>
                          ) : (
                            v.items.map((item) => (
                              <TableRow key={item.id} hover>
                                <TableCell sx={{ whiteSpace: 'nowrap' }}>
                                  {formatDate(item.startedAt)}
                                </TableCell>
                                <TableCell sx={{ maxWidth: 320, overflowWrap: 'anywhere' }}>
                                  <Typography variant="body2" fontWeight={600}>
                                    {item.title ?? item.task}
                                  </Typography>
                                  <Typography variant="caption" color="text.secondary">
                                    {item.entries} entries
                                  </Typography>
                                </TableCell>
                                <TableCell>
                                  {item.origin === 'manual' ? 'Manual add' : item.task}
                                </TableCell>
                                <TableCell>
                                  <Chip
                                    size="small"
                                    variant="outlined"
                                    label={item.result}
                                    color={
                                      item.result === 'reconciliation-required' ||
                                      item.result === 'partial'
                                        ? 'warning'
                                        : 'default'
                                    }
                                  />
                                </TableCell>
                                <TableCell>
                                  {item.destinationCategory ?? 'Not applicable'}
                                </TableCell>
                                <TableCell>
                                  {item.accepted} / {item.rejected} / {item.undecided} /{' '}
                                  {item.failed}
                                </TableCell>
                                <TableCell>
                                  <Button
                                    component={Link}
                                    to={'/history/' + item.id}
                                    aria-label={`View execution ${item.id}`}
                                  >
                                    View
                                  </Button>
                                </TableCell>
                              </TableRow>
                            ))
                          )}
                        </TableBody>
                      </Table>
                    </TableContainer>
                    <TablePagination
                      component="div"
                      count={v.total}
                      page={page}
                      rowsPerPage={perPage}
                      onPageChange={(_, p) => setPage(p)}
                      onRowsPerPageChange={(e) => {
                        setPerPage(Number(e.target.value));
                        setPage(0);
                      }}
                      rowsPerPageOptions={[20, 50, 100]}
                    />
                  </>
                )}
              </Panel>
            )}
          </Stack>
        </AccordionDetails>
      </Accordion>
    </Stack>
  );
}

/**
 * What an execution decided, in words: how many entries were accepted, rejected or left
 * undecided, and the most common reasons (production maintenance M5). The codes and plugin
 * traces stay available as diagnostic details.
 */
function decisionSummary(entries: { decision: string; reasons: string[] }[]) {
  const by = (decision: string) => entries.filter((e) => e.decision === decision).length;
  const reasons = new Map<string, number>();
  for (const e of entries)
    for (const r of new Set(e.reasons.map(reasonLabel))) reasons.set(r, (reasons.get(r) ?? 0) + 1);
  const common = [...reasons.entries()].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
  return {
    counts: `${entries.length} entries: ${by('accepted')} accepted, ${by('rejected')} rejected, ${by('undecided')} undecided.`,
    reasons: common.slice(0, 3).map(([r, n]) => `${r} (${n})`),
    more: Math.max(0, common.length - 3),
  };
}

export function ExecutionDetails() {
  const { id = '' } = useParams();
  const load = useCallback((signal: AbortSignal) => managementApi.execution(id, signal), [id]);
  const detail = useRemote(load);
  const [diagnostics, setDiagnostics] = useState(false);
  return (
    <Stack spacing={2}>
      <Button component={Link} to="/history" sx={{ alignSelf: 'flex-start' }}>
        Back to history
      </Button>
      <Panel title="Execution details" state={detail}>
        {(v) => (
          <Stack spacing={2}>
            <Typography variant="subtitle1">{v.execution.title ?? v.execution.task}</Typography>
            <Typography variant="body2">
              Started {formatDate(v.execution.startedAt)} · Result {v.execution.result}
            </Typography>
            <Typography variant="body2">
              Source {v.execution.origin === 'manual' ? 'Manual add' : v.execution.task} ·{' '}
              {v.execution.entries} entries
              {v.execution.destinationCategory
                ? ' · Destination category ' + v.execution.destinationCategory
                : ''}
            </Typography>
            {v.entries.length === 0 ? (
              <Typography color="text.secondary">No entry details are recorded.</Typography>
            ) : (
              <>
                {(() => {
                  const summary = decisionSummary(v.entries);
                  return (
                    <Box aria-label="Decision summary">
                      <Typography variant="body2">{summary.counts}</Typography>
                      {summary.reasons.length > 0 && (
                        <Typography variant="body2" color="text.secondary">
                          Most common reasons: {summary.reasons.join('; ')}
                          {summary.more ? `; and ${summary.more} more` : ''}.
                        </Typography>
                      )}
                    </Box>
                  );
                })()}
                <Button
                  size="small"
                  sx={{ alignSelf: 'flex-start' }}
                  aria-expanded={diagnostics}
                  onClick={() => setDiagnostics((d) => !d)}
                >
                  {diagnostics ? 'Hide diagnostic details' : 'Show diagnostic details'}
                </Button>
                <TableContainer>
                  <Table size="small" aria-label="Execution entries">
                    <TableHead>
                      <TableRow>
                        {[
                          'Entry',
                          'Decision',
                          'Reason',
                          ...(diagnostics ? ['Reason codes', 'Plugin trace'] : []),
                        ].map((h) => (
                          <TableCell key={h}>{h}</TableCell>
                        ))}
                      </TableRow>
                    </TableHead>
                    <TableBody>
                      {v.entries.map((entry) => (
                        <TableRow key={entry.id}>
                          <TableCell>{entry.id}</TableCell>
                          <TableCell>{entry.decision}</TableCell>
                          <TableCell sx={{ maxWidth: 320, overflowWrap: 'anywhere' }}>
                            {[...new Set(entry.reasons.map(reasonLabel))].join('; ') || '—'}
                          </TableCell>
                          {diagnostics && (
                            <>
                              <TableCell sx={{ maxWidth: 260, overflowWrap: 'anywhere' }}>
                                {entry.reasons.join(', ')}
                              </TableCell>
                              <TableCell sx={{ maxWidth: 320, overflowWrap: 'anywhere' }}>
                                {entry.trace.join(', ')}
                              </TableCell>
                            </>
                          )}
                        </TableRow>
                      ))}
                    </TableBody>
                  </Table>
                </TableContainer>
              </>
            )}
          </Stack>
        )}
      </Panel>
      <Typography color="text.secondary">
        An unknown or unpersisted execution cannot be reconstructed from legacy downloads.
      </Typography>
    </Stack>
  );
}
export function Schedule() {
  const state = useRemote(managementApi.schedule);
  return (
    <Stack spacing={3}>
      <Panel title="Task schedules" state={state}>
        {(v) => (
          <>
            <DiscoveryNotice status={v.configurationStatus} />
            <Alert severity="info">
              {v.schedulerEnabled
                ? 'Hosted scheduler enabled. Scheduled execution requires standing authorization and task readiness.'
                : 'Hosted scheduler disabled.'}{' '}
              Schedule controls are not available in this panel.
            </Alert>
            <TaskTable tasks={v.items} />
            <Typography variant="body2" color="text.secondary" sx={{ mt: 2 }}>
              {v.diagnostic}
            </Typography>
          </>
        )}
      </Panel>
    </Stack>
  );
}

export function Logs() {
  const [search, setSearch] = useState(''),
    [severity, setSeverity] = useState(''),
    [component, setComponent] = useState(''),
    [page, setPage] = useState(0),
    [perPage, setPerPage] = useState(20),
    [selected, setSelected] = useState<LogEntry | null>(null);
  const load = useCallback(
    (signal: AbortSignal) =>
      managementApi.logs({ search, severity, component, page: page + 1, perPage }, signal),
    [search, severity, component, page, perPage],
  );
  const state = useRemote(load);
  useEffect(() => {
    if (state.data && page > 0 && page * perPage >= state.data.total) setPage(0);
  }, [state.data, page, perPage]);
  return (
    <Stack spacing={3}>
      <Alert severity="info">
        Sanitized events of the API and of the operational event catalogue, retained for this
        process (maximum 500). Each is projected from a fixed template and redacted: raw messages,
        exceptions, private URLs and credentials are never included. Events of executions show their
        task and execution; events of another account's executions are not shown.
      </Alert>
      <Accordion disableGutters variant="outlined">
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography>Export diagnostics</Typography>
        </AccordionSummary>
        <AccordionDetails>
          <CardContent>
            <Typography variant="subtitle2">Telemetry export</Typography>
            <Typography variant="body2" color="text.secondary">
              OpenTelemetry export can be enabled by the server operator. Its configuration, traces
              and metrics are not exposed by this API. Export status is unknown; these events are
              the independent safe Serilog buffer.
            </Typography>
          </CardContent>
        </AccordionDetails>
      </Accordion>
      <Stack
        direction="row"
        useFlexGap
        flexWrap="wrap"
        spacing={2}
        sx={{ '& > .MuiTextField-root': { flex: '1 1 160px', minWidth: 0 } }}
      >
        <TextField
          label="Search safe messages"
          value={search}
          slotProps={{ htmlInput: { maxLength: 128 } }}
          onChange={(e) => {
            setSearch(e.target.value);
            setPage(0);
          }}
        />
        <TextField
          select
          label="Severity"
          value={severity}
          onChange={(e) => {
            setSeverity(e.target.value);
            setPage(0);
          }}
          sx={{ minWidth: 160 }}
        >
          {['', 'Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'].map((v) => (
            <MenuItem key={v} value={v}>
              {v || 'All severities'}
            </MenuItem>
          ))}
        </TextField>
        <TextField
          select
          label="Component"
          value={component}
          onChange={(e) => {
            setComponent(e.target.value);
            setPage(0);
          }}
          sx={{ minWidth: 160 }}
        >
          {['', ...(state.data?.components ?? (component ? [component] : []))].map((v) => (
            <MenuItem key={v} value={v}>
              {v || 'All components'}
            </MenuItem>
          ))}
        </TextField>
        <Button
          onClick={() => {
            setSearch('');
            setSeverity('');
            setComponent('');
            setPage(0);
          }}
        >
          Clear filters
        </Button>
      </Stack>
      <Panel title="Structured logs" state={state}>
        {(v) => (
          <>
            <Typography variant="body2" color="text.secondary">
              {v.retained} retained · {v.dropped} older events discarded · refresh to update
            </Typography>
            <TableContainer>
              <Table size="small" aria-label="Structured logs">
                <TableHead>
                  <TableRow>
                    {[
                      'Timestamp',
                      'Severity',
                      'Component',
                      'Event',
                      'Message',
                      'Task',
                      'Execution',
                      'Details',
                    ].map((h) => (
                      <TableCell key={h}>{h}</TableCell>
                    ))}
                  </TableRow>
                </TableHead>
                <TableBody>
                  {v.items.length === 0 ? (
                    <TableRow>
                      <TableCell colSpan={8}>
                        <EmptyState
                          title="No safe events match these filters."
                          description="Change the filters or refresh to check for new events."
                        />
                      </TableCell>
                    </TableRow>
                  ) : (
                    v.items.map((e) => (
                      <TableRow key={e.id}>
                        <TableCell>{formatDate(e.timestamp)}</TableCell>
                        <TableCell>
                          <Chip
                            size="small"
                            label={e.severity}
                            color={
                              ['Error', 'Fatal'].includes(e.severity)
                                ? 'error'
                                : e.severity === 'Warning'
                                  ? 'warning'
                                  : 'default'
                            }
                          />
                        </TableCell>
                        <TableCell>{e.component}</TableCell>
                        <TableCell>{e.eventCode ?? '—'}</TableCell>
                        <TableCell sx={{ overflowWrap: 'anywhere' }}>{e.message}</TableCell>
                        <TableCell>{e.task ?? '—'}</TableCell>
                        <TableCell>
                          {e.executionId ? (
                            <Button component={Link} to={`/history/${e.executionId}`}>
                              {e.executionId.slice(0, 13)}…
                            </Button>
                          ) : (
                            '—'
                          )}
                        </TableCell>
                        <TableCell>
                          <Button aria-label={`View event ${e.id}`} onClick={() => setSelected(e)}>
                            View
                          </Button>
                        </TableCell>
                      </TableRow>
                    ))
                  )}
                </TableBody>
              </Table>
            </TableContainer>
            <TablePagination
              component="div"
              count={v.total}
              page={page}
              rowsPerPage={perPage}
              onPageChange={(_, p) => setPage(p)}
              onRowsPerPageChange={(e) => {
                setPerPage(Number(e.target.value));
                setPage(0);
              }}
              rowsPerPageOptions={[20, 50, 100]}
            />
          </>
        )}
      </Panel>
      <Dialog
        open={selected !== null}
        onClose={() => setSelected(null)}
        fullWidth
        aria-labelledby="event-title"
      >
        <DialogTitle id="event-title">Safe event details</DialogTitle>
        <DialogContent>
          {selected && (
            <Stack spacing={1}>
              <Typography>{formatDate(selected.timestamp)}</Typography>
              <Typography>
                {selected.severity} · {selected.component}
                {selected.eventCode ? ` · ${selected.eventCode}` : ''}
              </Typography>
              <Typography>{selected.message}</Typography>
              <Typography>Task: {selected.task ?? 'none attached to this event'}</Typography>
              <Typography>
                Execution:{' '}
                {selected.executionId ? (
                  <Link to={`/history/${selected.executionId}`}>{selected.executionId}</Link>
                ) : (
                  'none attached to this event'
                )}
              </Typography>
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setSelected(null)}>Close</Button>
        </DialogActions>
      </Dialog>
    </Stack>
  );
}

const settingsSections = [
  'General',
  'Account and Security',
  'Transmission',
  'Download Destinations',
  'Private Trackers',
  'Metadata Providers',
  'Storage and Imported Sources',
  'Notifications',
  'Advanced and Diagnostics',
  'Installation Migration',
  'Appearance',
];
function SettingsSection({
  index,
  selected,
  children,
}: {
  index: number;
  selected: number;
  children: ReactNode;
}) {
  return (
    <Box
      role="tabpanel"
      hidden={index !== selected}
      id={`settings-panel-${index}`}
      aria-labelledby={`settings-tab-${index}`}
    >
      <Stack spacing={3}>{children}</Stack>
    </Box>
  );
}
export function Settings() {
  const [params, setParams] = useSearchParams();
  const sections = [
    'general',
    'account',
    'transmission',
    'destinations',
    'trackers',
    'metadata',
    'sources',
    'notifications',
    'advanced',
    'migration',
    'appearance',
  ];
  const section = Math.max(0, sections.indexOf(params.get('section') ?? 'general'));
  const status = useRemote(managementApi.status),
    version = useRemote(api.version),
    health = useRemote(api.health);
  return (
    <Stack spacing={3}>
      <Tabs
        value={section}
        onChange={(_, value: number) =>
          setParams(value === 0 ? {} : { section: sections[value] }, { replace: true })
        }
        variant="scrollable"
        scrollButtons="auto"
        aria-label="Settings sections"
      >
        {[0, 10, 1, 2, 3, 4, 5, 6, 7, 8, 9].map((index) => (
          <Tab
            key={settingsSections[index]}
            label={settingsSections[index]}
            value={index}
            id={`settings-tab-${index}`}
            aria-controls={`settings-panel-${index}`}
          />
        ))}
      </Tabs>
      <SettingsSection index={10} selected={section}>
        {section === 10 && <AppearanceSettings />}
      </SettingsSection>
      <SettingsSection index={9} selected={section}>
        {section === 9 && <InstallationSettings />}
      </SettingsSection>

      <SettingsSection index={1} selected={section}>
        <Card>
          <CardContent>
            <Typography variant="h6">Account and Security</Typography>
            <Typography sx={{ mt: 1 }}>Authenticated session; read-only information</Typography>
            <Typography variant="body2" color="text.secondary">
              Sign-in and sign-out use the existing session controls. Mutating requests require CSRF
              validation. Account and password management are not available in this application.
            </Typography>
          </CardContent>
        </Card>
      </SettingsSection>
      <SettingsSection index={2} selected={section}>
        <Typography variant="body2" color="text.secondary">
          Environment-controlled connection and execution policy. Connection testing is read-only.
        </Typography>
        <TransmissionSettingsPanel />
      </SettingsSection>
      <SettingsSection index={3} selected={section}>
        <Typography variant="body2" color="text.secondary">
          Environment-controlled destination mappings. Values are read-only and refer to paths on
          the Transmission server.
        </Typography>
        <ManualDestinationSettings />
      </SettingsSection>
      <SettingsSection index={4} selected={section}>
        <Typography variant="body2" color="text.secondary">
          Editable private tracker configuration. Stored credentials remain hidden.
        </Typography>
        <PrivateTrackers />
      </SettingsSection>
      <SettingsSection index={5} selected={section}>
        <Card>
          <CardContent>
            <Stack spacing={2}>
              <Typography variant="h6">Metadata Providers</Typography>
              <Typography>TMDb authentication: status unavailable</Typography>
              <Typography variant="body2" color="text.secondary">
                Server-controlled credentials. No credential-status endpoint is exposed; artwork
                availability does not prove authentication is currently configured. Manage verified
                matches in Series or Simulation.
              </Typography>
              <Button component={Link} to="/series" sx={{ alignSelf: 'flex-start' }}>
                Manage series metadata
              </Button>
            </Stack>
          </CardContent>
        </Card>
      </SettingsSection>
      <SettingsSection index={6} selected={section}>
        <Typography variant="body2" color="text.secondary">
          Editable imported source copies when uploads are enabled; active paths and storage health
          are read-only diagnostics.
        </Typography>
        <SourceFiles onActivated={status.refresh} />
      </SettingsSection>
      <SettingsSection index={7} selected={section}>
        <Card>
          <CardContent>
            <Stack spacing={2}>
              <Typography variant="h6">Notifications</Typography>
              <Typography variant="body2" color="text.secondary">
                Notification configuration lives in task YAML. Use Configuration Editor to edit
                supported notifiers. Delivery outcomes are recorded separately from Transmission
                outcomes in submission details.
              </Typography>
              <Button component={Link} to="/configuration" sx={{ alignSelf: 'flex-start' }}>
                Open notification configuration
              </Button>
            </Stack>
          </CardContent>
        </Card>
      </SettingsSection>
      <SettingsSection index={0} selected={section}>
        <Alert severity="info">
          Runtime settings are read-only. Container uploads replace only private working copies; use
          Configuration Editor to edit the active YAML. Private tracker credentials are managed
          separately below.
        </Alert>
        <Button component={Link} to="/configuration" sx={{ alignSelf: 'flex-start' }}>
          Open Configuration Editor
        </Button>

        <Panel title="Application information" state={version}>
          {(v) => (
            <Stack spacing={1}>
              <Typography>Application version: {v.applicationVersion}</Typography>
              <Typography>
                Backend build: {v.shortCommit} · {v.branch} · {v.buildDate ?? 'Unknown date'}
              </Typography>
              <Typography>
                Frontend build: {frontendBuild.applicationVersion} · {frontendBuild.shortCommit}
              </Typography>
              <Typography color="text.secondary">
                Upstream reference: FlexGet {v.upstreamReferenceVersion}. This is not a claim of
                complete compatibility.
              </Typography>
            </Stack>
          )}
        </Panel>
        <Panel title="API connectivity" state={health}>
          {(v) => <Chip label={v.status} color={v.status === 'healthy' ? 'success' : 'warning'} />}
        </Panel>
      </SettingsSection>
      <SettingsSection index={8} selected={section}>
        <Card>
          <CardContent>
            <Stack spacing={1}>
              <Typography variant="h6">History and acquisition recovery</Typography>
              <Typography variant="body2" color="text.secondary">
                Use these tools when automation reports incomplete history, conflicting evidence or
                an uncertain handoff. Recovery decisions preserve provenance and may affect
                acquisition protection.
              </Typography>
              <Button component={Link} to="/settings/history" sx={{ alignSelf: 'flex-start' }}>
                History diagnostics and series registration
              </Button>
              <Button component={Link} to="/settings/recovery" sx={{ alignSelf: 'flex-start' }}>
                Acquisition recovery
              </Button>
            </Stack>
          </CardContent>
        </Card>
        <Typography variant="body2" color="text.secondary">
          Read-only runtime diagnostics. Environment-controlled capabilities are reported by the
          server.
        </Typography>
        <Panel title="Runtime capabilities and storage" state={status}>
          {(v) => (
            <Stack spacing={2}>
              <Typography>
                Runtime mode: {v.runtimeMode}; hosted scheduler{' '}
                {v.schedulerEnabled ? 'enabled' : 'disabled'}
              </Typography>
              <Typography>
                Simulation: manually fetch the configured RSS feed or supply captured XML; copied
                history stays read-only; execution requires readiness and authorization
              </Typography>
              <Typography>
                Simulation sources:{' '}
                {v.configurationStatus === 'available' &&
                (v.legacyDatabaseStatus === 'available-read-only' ||
                  v.nativeHistoryStatus === 'available')
                  ? 'Ready for RSS simulation; rule compatibility and history completeness are checked on every run.'
                  : 'Unavailable or incomplete. Check the active configuration and applicable history storage.'}
              </Typography>
              <Typography>
                Configuration directory: {v.configurationDirectory} · {v.configurationStatus}
              </Typography>
              <Typography>Application SQLite: {v.applicationDatabaseStatus}</Typography>
              <Typography>
                History authority: {v.installationAuthority ?? 'legacy'}. Native storage:{' '}
                {v.nativeHistoryStatus ?? 'not-active'}. Legacy SQLite copy:{' '}
                {v.legacyDatabaseStatus} (read-only simulation evidence; separate from native
                execution history)
              </Typography>
              <DiscoveryNotice status={v.configurationStatus} />
              <Typography variant="subtitle1">Available tasks and declared plugins</Typography>
              {v.tasks.length === 0 ? (
                <Typography>No tasks configured.</Typography>
              ) : (
                v.tasks.map((t) => (
                  <Box key={t.name}>
                    <Typography fontWeight={600}>{t.name}</Typography>
                    <Typography variant="body2" color="text.secondary">
                      {t.plugins.length ? t.plugins.join(', ') : 'No declared plugins'}
                    </Typography>
                  </Box>
                ))
              )}
              <Typography variant="body2" color="text.secondary">
                Declared plugin names only; template inheritance and the runtime registry are not
                resolved here.
              </Typography>
              <Typography variant="subtitle1">Unavailable capabilities</Typography>
              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                {v.unsupportedCapabilities.map((c) => (
                  <Chip key={c} label={c} variant="outlined" />
                ))}
              </Stack>
            </Stack>
          )}
        </Panel>
      </SettingsSection>
    </Stack>
  );
}
