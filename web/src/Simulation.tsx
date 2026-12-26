import { LoadingState, EmptyState } from './Presentation';
import { useEffect, useRef, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  CardContent,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { Link } from 'react-router-dom';
import { simulationApi, type SimulationResult, type SimulationSummary } from './simulationApi';
import {
  defaultOrderingMode,
  orderingModeDescription,
  orderingModeLabel,
  orderingModes,
  type OrderingMode,
} from './ordering';

import { SimulationReport } from './SimulationReport';
export { SimulationReport } from './SimulationReport';

export function SimulationDialog({ task, onClose }: { task: string; onClose: () => void }) {
  const [source, setSource] = useState('configured');
  const [ordering, setOrdering] = useState<OrderingMode>(defaultOrderingMode);
  const [xml, setXml] = useState(''),
    [time, setTime] = useState(''),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [value, setValue] = useState<SimulationResult | null>(null);
  const request = useRef<AbortController | null>(null);
  useEffect(() => () => request.current?.abort(), []);
  const run = async () => {
    if (new TextEncoder().encode(xml).length > 1048576) {
      setError('Captured RSS must be at most 1 MiB.');
      return;
    }
    if (
      time &&
      (!/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/.test(time) || !Number.isFinite(Date.parse(time)))
    ) {
      setError('Use a UTC timestamp such as 2026-10-26T12:00:00Z.');
      return;
    }
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setError('');
    setValue(null);
    try {
      const v = await simulationApi.run(
        task,
        source === 'configured' ? '' : xml,
        time || undefined,
        controller.signal,
        true,
        source === 'configured',
        ordering,
      );
      if (!controller.signal.aborted) setValue(v);
    } catch (e) {
      if (!controller.signal.aborted)
        setError(e instanceof Error ? e.message : 'Simulation unavailable.');
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  };
  return (
    <Dialog
      open
      fullWidth
      maxWidth="lg"
      onClose={() => {
        request.current?.abort();
        onClose();
      }}
      aria-labelledby="simulate-title"
    >
      <DialogTitle id="simulate-title">Simulate RSS: {task}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <Alert severity="info">
            Uses the active task and copied SQLite history. Fetches only the configured feed when
            you request it. Movie tasks use feed IDs and may query TMDb when the server has a read
            token configured. Configured IMDb watchlists are read to match wanted movies. No media
            downloads, submissions, scheduling or database writes.
          </Alert>
          <TextField
            select
            label="RSS source"
            value={source}
            disabled={busy}
            onChange={(e) => {
              setSource(e.target.value);
              setError('');
              setValue(null);
            }}
          >
            <MenuItem value="configured">Configured RSS feed</MenuItem>
            <MenuItem value="captured">Captured RSS XML</MenuItem>
          </TextField>
          <TextField
            select
            label="Ordering"
            value={ordering}
            disabled={busy}
            helperText={orderingModeDescription(ordering)}
            onChange={(e) => {
              setOrdering(e.target.value as OrderingMode);
              setValue(null);
            }}
          >
            {orderingModes.map((mode) => (
              <MenuItem key={mode} value={mode}>
                {orderingModeLabel(mode)}
              </MenuItem>
            ))}
          </TextField>
          {source === 'configured' ? (
            <Typography variant="body2">
              Fetch the HTTP or HTTPS feed configured for this task. HTTP transport is unencrypted.
              The URL and credentials stay on the server. Redirects and private network destinations
              are not supported.
            </Typography>
          ) : (
            <>
              <Button component="label" disabled={busy}>
                Load RSS XML file
                <input
                  hidden
                  type="file"
                  accept=".xml,.rss,.atom,text/xml,application/xml"
                  aria-label="Captured RSS file"
                  onChange={async (e) => {
                    const file = e.target.files?.[0];
                    if (!file) return;
                    if (file.size > 1048576) {
                      setError('Captured RSS must be at most 1 MiB.');
                      return;
                    }
                    try {
                      setXml(await file.text());
                      setError('');
                    } catch {
                      setError('Unable to read captured RSS file.');
                    }
                  }}
                />
              </Button>
              <TextField
                label="Captured RSS XML"
                helperText="Paste the feed's XML contents, not its URL. Feed items need usable titles and links under the selected task's RSS settings."
                multiline
                minRows={5}
                maxRows={12}
                value={xml}
                onChange={(e) => setXml(e.target.value)}
                disabled={busy}
              />
            </>
          )}
          <Typography variant="body2" color="text.secondary">
            Actual RSS titles are shown in your session's simulation reports. Feed URLs,
            configuration values and legacy database identifiers remain withheld.
          </Typography>
          <TextField
            label="Simulation time (UTC, optional)"
            value={time}
            onChange={(e) => setTime(e.target.value)}
            helperText="Leave empty for current server time. Supply a fixed time for reproducible comparisons."
            disabled={busy}
          />
          {busy && <CircularProgress size={24} aria-label="Running offline simulation" />}
          {error && <Alert severity="error">{error}</Alert>}
          {value && <SimulationReport value={value} />}
        </Stack>
      </DialogContent>
      <DialogActions>
        {busy ? (
          <Button
            onClick={() => {
              request.current?.abort();
              setBusy(false);
              setError('Simulation cancelled.');
            }}
          >
            Cancel simulation
          </Button>
        ) : (
          <Button onClick={run} disabled={source === 'captured' && !xml.trim()}>
            {source === 'configured' ? 'Fetch configured RSS and simulate' : 'Run simulation'}
          </Button>
        )}
        <Button
          onClick={() => {
            request.current?.abort();
            onClose();
          }}
        >
          Close
        </Button>
      </DialogActions>
    </Dialog>
  );
}
export function SimulationHistory({ latest = false }: { latest?: boolean }) {
  const [items, setItems] = useState<SimulationSummary[]>([]),
    [value, setValue] = useState<SimulationResult | null>(null),
    [loading, setLoading] = useState(true),
    [error, setError] = useState(false),
    [revision, setRevision] = useState(0),
    [selected, setSelected] = useState<string | null>(null);
  useEffect(() => {
    const c = new AbortController();
    setLoading(true);
    setError(false);
    simulationApi
      .list(c.signal)
      .then((v) => {
        if (!c.signal.aborted) setItems(v);
      })
      .catch(() => {
        if (!c.signal.aborted) setError(true);
      })
      .finally(() => {
        if (!c.signal.aborted) setLoading(false);
      });
    return () => c.abort();
  }, [revision]);
  useEffect(() => {
    if (!selected) return;
    const c = new AbortController();
    setValue(null);
    simulationApi
      .detail(selected, c.signal)
      .then((v) => {
        if (!c.signal.aborted) setValue(v);
      })
      .catch(() => {
        if (!c.signal.aborted) {
          setSelected(null);
          setError(true);
        }
      });
    return () => c.abort();
  }, [selected]);
  return (
    <Card>
      <CardContent>
        <Stack spacing={2}>
          <Stack direction="row" justifyContent="space-between">
            <Typography variant="h6">{latest ? 'Latest simulation' : 'RSS simulations'}</Typography>
            <Button disabled={loading} onClick={() => setRevision((v) => v + 1)}>
              Refresh simulations
            </Button>
          </Stack>
          <Typography variant="body2" color="text.secondary">
            Private, temporary previews for your session. Separate from actual executions and legacy
            downloads.
          </Typography>
          {loading ? (
            <LoadingState label="Loading simulations" />
          ) : error ? (
            <Alert severity="error">
              Simulation history unavailable. Your session may have expired, or the record was
              evicted.
            </Alert>
          ) : items.length === 0 ? (
            <EmptyState
              title="No RSS simulations recorded. Start from Tasks."
              description="Simulate a configured task to inspect decisions before execution."
            />
          ) : (
            (latest ? items.slice(0, 1) : items).map((i) => (
              <Button
                key={i.simulationId}
                onClick={() => setSelected(i.simulationId)}
                sx={{ justifyContent: 'flex-start', textTransform: 'none' }}
              >
                {i.task} · {new Date(i.simulationTime).toLocaleString()} · {i.status} ·{' '}
                {i.summary.accepted} accepted / {i.summary.rejected} rejected /{' '}
                {i.summary.undecided} undecided or skipped
              </Button>
            ))
          )}
          <Button component={Link} to="/tasks" sx={{ alignSelf: 'flex-start' }}>
            Choose task to simulate
          </Button>
        </Stack>
      </CardContent>
      <Dialog
        open={selected !== null}
        onClose={() => setSelected(null)}
        fullWidth
        maxWidth="lg"
        aria-labelledby="simulation-report-title"
      >
        <DialogTitle id="simulation-report-title">RSS simulation report</DialogTitle>
        <DialogContent>
          {value ? (
            <SimulationReport value={value} />
          ) : (
            <LoadingState label="Loading simulation report" />
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setSelected(null)}>Close</Button>
        </DialogActions>
      </Dialog>
    </Card>
  );
}
