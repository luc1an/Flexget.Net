import { LoadingState, EmptyState } from './Presentation';
import { useEffect, useState } from 'react';
import {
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
  Stack,
  Typography,
} from '@mui/material';
import { api, type TaskDetail } from './api';
import { managementApi, type ReadinessDiagnostic, type ReadinessReport } from './managementApi';
import { SimulationDialog } from './Simulation';
import { ExecutionDialog } from './Execution';
import { ManualTorrentButton } from './ManualTorrentDialog';
import { TaskSummaryCard, readinessColor } from './TaskSummaryCard';
import type { ManagedTask, SchedulePage } from './managementApi';

function ReadinessDiagnostics({ diagnostics }: { diagnostics?: ReadinessDiagnostic[] }) {
  if (!diagnostics)
    return (
      <Typography color="text.secondary">
        Readiness diagnostics unavailable. Refresh tasks to try again.
      </Typography>
    );
  if (diagnostics.length === 0)
    return <Typography color="text.secondary">No diagnostics were reported.</Typography>;
  return (
    <Stack spacing={1.5}>
      {diagnostics.map((diagnostic, index) => (
        <Box key={diagnostic.code + index}>
          <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap">
            <Chip
              size="small"
              variant="outlined"
              label={diagnostic.code}
              color={
                diagnostic.severity === 'error'
                  ? 'error'
                  : diagnostic.severity === 'warning'
                    ? 'warning'
                    : 'default'
              }
            />
            {diagnostic.requiresConnectivity && (
              <Chip size="small" variant="outlined" label="Verified only during a run" />
            )}
          </Stack>
          <Typography variant="body2">{diagnostic.explanation}</Typography>
          {diagnostic.context && (
            <Typography variant="caption" color="text.secondary">
              Context: {diagnostic.context}
            </Typography>
          )}
          {diagnostic.action && (
            <Typography variant="caption" color="text.secondary">
              Next step: {diagnostic.action}
            </Typography>
          )}
        </Box>
      ))}
    </Stack>
  );
}

export default function Tasks() {
  const [summaries, setSummaries] = useState<ManagedTask[]>([]);
  const [scheduleSummary, setScheduleSummary] = useState<SchedulePage | null>(null);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    setSummaries([]);
    setScheduleSummary(null);
    const c = new AbortController();
    Promise.resolve(managementApi.status(c.signal))
      .then((v) => {
        if (!c.signal.aborted) setSummaries(v?.tasks ?? []);
      })
      .catch(() => {});
    Promise.resolve(managementApi.schedule(c.signal))
      .then((v) => {
        if (!c.signal.aborted) setScheduleSummary(v ?? null);
      })
      .catch(() => {});
    return () => c.abort();
  }, [revision]);
  const [execution, setExecution] = useState<string | null>(null);
  const [simulation, setSimulation] = useState<string | null>(null);
  const [names, setNames] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [detail, setDetail] = useState<TaskDetail | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);
  const [detailRevision, setDetailRevision] = useState(0);
  const [readiness, setReadiness] = useState<ReadinessReport | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    api
      .tasks(controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setNames(value);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [revision]);

  useEffect(() => {
    const controller = new AbortController();
    Promise.resolve(managementApi.readiness(controller.signal))
      .then((value) => {
        if (!controller.signal.aborted) setReadiness(value ?? null);
      })
      .catch(() => {
        if (!controller.signal.aborted) setReadiness(null);
      });
    return () => controller.abort();
  }, [revision]);

  useEffect(() => {
    if (selected === null) return;
    const controller = new AbortController();
    setDetail(null);
    setDetailError(null);
    api
      .taskDetail(selected, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setDetail(value);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted)
          setDetailError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setDetailRevision((v) => v);
      });
    return () => controller.abort();
  }, [selected, detailRevision]);

  const readinessOf = (name: string) => readiness?.tasks.find((task) => task.name === name);
  const selectedReadiness = selected === null ? undefined : readinessOf(selected);

  return (
    <Stack spacing={3}>
      <Stack direction="row" alignItems="center" justifyContent="space-between" spacing={2}>
        <Box>
          <Typography variant="h5">Task workspace</Typography>
          <Typography variant="body2" color="text.secondary">
            Inspect readiness, simulate decisions and preview controlled execution.
          </Typography>
        </Box>
        <ManualTorrentButton />
      </Stack>
      {readiness && readiness.server.diagnostics.length > 0 && (
        <Alert severity="warning">
          {readiness.server.diagnostics.map((diagnostic) => diagnostic.explanation).join(' ')}
        </Alert>
      )}
      <Card>
        <CardContent>
          <Stack direction="row" justifyContent="space-between" alignItems="center" sx={{ mb: 2 }}>
            <Typography variant="h6">Configured tasks</Typography>
            <Button disabled={loading} onClick={() => setRevision((value) => value + 1)}>
              Refresh tasks
            </Button>
          </Stack>
          {loading ? (
            <LoadingState label="Loading tasks" />
          ) : error ? (
            <Alert severity="warning">
              Task discovery unavailable: {error}
              <Button onClick={() => setRevision((value) => value + 1)}>Retry</Button>
            </Alert>
          ) : names.length === 0 ? (
            <EmptyState
              title="No tasks configured."
              description="Add tasks in your YAML configuration, then refresh task discovery."
            />
          ) : (
            <Box
              sx={{
                display: 'grid',
                gridTemplateColumns: { xs: '1fr', lg: 'repeat(2, minmax(0, 1fr))' },
                gap: 2,
              }}
            >
              {names.map((name) => (
                <TaskSummaryCard
                  key={name}
                  name={name}
                  readiness={readinessOf(name)}
                  plugins={summaries.find((task) => task.name === name)?.plugins}
                  schedule={scheduleSummary?.items.find((task) => task.task === name)}
                  onDetails={() => {
                    setDetail(null);
                    setDetailError(null);
                    setSelected(name);
                  }}
                  onSimulate={() => setSimulation(name)}
                  onExecute={() => setExecution(name)}
                />
              ))}
            </Box>
          )}
          {execution !== null && (
            <ExecutionDialog task={execution} onClose={() => setExecution(null)} />
          )}
          {simulation !== null && (
            <SimulationDialog task={simulation} onClose={() => setSimulation(null)} />
          )}
          <Dialog
            open={selected !== null}
            onClose={() => setSelected(null)}
            fullWidth
            maxWidth="sm"
            aria-labelledby="task-detail-title"
          >
            <DialogTitle id="task-detail-title">{selected ?? 'Task details'}</DialogTitle>
            <DialogContent>
              {detailError ? (
                <Alert severity="warning">
                  Task details unavailable: {detailError}
                  <Button onClick={() => setDetailRevision((value) => value + 1)}>Retry</Button>
                </Alert>
              ) : !detail ? (
                <LoadingState label="Loading task details" />
              ) : (
                <Stack spacing={2}>
                  <Chip
                    label="Submission requires a separate preview"
                    variant="outlined"
                    sx={{ alignSelf: 'flex-start' }}
                  />
                  <Typography variant="subtitle1">Declared plugins</Typography>
                  {detail.plugins.length === 0 ? (
                    <Typography color="text.secondary">No plugins configured.</Typography>
                  ) : (
                    <Stack direction="row" spacing={1} useFlexGap flexWrap="wrap">
                      {detail.plugins.map((plugin) => (
                        <Chip key={plugin} label={plugin} />
                      ))}
                    </Stack>
                  )}
                  <Typography color="text.secondary">
                    Plugin settings and credentials are hidden.
                  </Typography>
                  {detail.plugins.includes('template') && (
                    <Typography color="text.secondary">
                      Plugins inherited from FlexGet templates are not expanded in this view.
                    </Typography>
                  )}
                  <Typography variant="subtitle1">Simulation readiness</Typography>
                  <Stack direction="row" spacing={1}>
                    <Chip
                      size="small"
                      variant="outlined"
                      label={selectedReadiness?.simulation.state ?? 'unknown'}
                      color={readinessColor(selectedReadiness?.simulation.state ?? 'unknown')}
                    />
                  </Stack>
                  <ReadinessDiagnostics diagnostics={selectedReadiness?.simulation.diagnostics} />
                  <Typography variant="subtitle1">Submission readiness</Typography>
                  <Stack direction="row" spacing={1}>
                    <Chip
                      size="small"
                      variant="outlined"
                      label={selectedReadiness?.execution.state ?? 'unknown'}
                      color={readinessColor(selectedReadiness?.execution.state ?? 'unknown')}
                    />
                  </Stack>
                  <ReadinessDiagnostics diagnostics={selectedReadiness?.execution.diagnostics} />
                </Stack>
              )}
            </DialogContent>
            <DialogActions>
              <Button onClick={() => setSelected(null)}>Close</Button>
            </DialogActions>
          </Dialog>
        </CardContent>
      </Card>
    </Stack>
  );
}
