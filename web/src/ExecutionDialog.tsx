import {
  Alert,
  Box,
  Button,
  Checkbox,
  Chip,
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
import { useEffect, useState } from 'react';
import { executionApi, executionBlockerMessage, type Submission } from './executionApi';
import {
  defaultOrderingMode,
  orderingModeDescription,
  orderingModeLabel,
  orderingModes,
  type OrderingMode,
} from './ordering';

import { defaultReleaseFilter, releaseFilterOptions, type ReleaseFilter } from './releaseFilter';
import { SubmissionRows } from './SubmissionRows';
import { SimulationDialog } from './Simulation';

export function ExecutionDialog({ task, onClose }: { task: string; onClose: () => void }) {
  const [simulate, setSimulate] = useState(false);
  const [ordering, setOrdering] = useState<OrderingMode>(defaultOrderingMode);
  const [value, setValue] = useState<Submission | null>(null),
    [enabled, setEnabled] = useState(false),
    [busy, setBusy] = useState(false),
    [error, setError] = useState(''),
    [confirmed, setConfirmed] = useState(false),
    [filter, setFilter] = useState<ReleaseFilter>(defaultReleaseFilter);
  useEffect(() => {
    const c = new AbortController();
    executionApi
      .status(c.signal)
      .then((s) => {
        if (!c.signal.aborted) setEnabled(s.enabled);
      })
      .catch(() => {
        if (!c.signal.aborted) setError('Execution status is unavailable.');
      });
    return () => c.abort();
  }, []);
  async function plan() {
    setBusy(true);
    setError('');
    setValue(null);
    setConfirmed(false);
    try {
      setValue(await executionApi.plan(task, ordering));
      setFilter(defaultReleaseFilter);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  async function submit() {
    if (!value || !confirmed || value.executionBlocker) return;
    setBusy(true);
    setError('');
    try {
      setValue(await executionApi.confirm(value.id));
      setConfirmed(false);
      // The outcome no longer has eligible entries: show every release and what happened to it.
      setFilter('all');
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }
  const eligible = value?.entries.filter((e) => e.status === 'eligible').length ?? 0;
  if (simulate) return <SimulationDialog task={task} onClose={onClose} />;
  return (
    <Dialog
      open
      fullWidth
      maxWidth="lg"
      onClose={busy ? undefined : onClose}
      aria-labelledby="execution-title"
    >
      <DialogTitle id="execution-title">Preview and submit · {task}</DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          {!enabled && (
            <Alert severity="info">
              Execution is disabled on this server. Planning is available.
            </Alert>
          )}
          {error && (
            <Alert
              severity="error"
              action={<Button onClick={() => setSimulate(true)}>Simulate RSS</Button>}
            >
              {error}
            </Alert>
          )}
          {busy && <CircularProgress size={24} aria-label="Processing execution" />}
          <Stack direction={{ xs: 'column', md: 'row' }} spacing={2} alignItems="flex-start">
            <TextField
              select
              size="small"
              label="Ordering"
              value={ordering}
              disabled={busy}
              helperText={orderingModeDescription(ordering)}
              sx={{ flex: 1, width: '100%' }}
              onChange={(e) => {
                setOrdering(e.target.value as OrderingMode);
                setValue(null);
                setConfirmed(false);
              }}
            >
              {orderingModes.map((mode) => (
                <MenuItem key={mode} value={mode}>
                  {orderingModeLabel(mode)}
                </MenuItem>
              ))}
            </TextField>
            {value && (
              // Presentation only: it never changes the plan, its order or the confirmation.
              <TextField
                select
                size="small"
                label="Release status"
                value={filter}
                helperText="Shows part of the list. Submission always covers the whole preview."
                sx={{ flex: 1, width: '100%' }}
                onChange={(e) => setFilter(e.target.value)}
              >
                {releaseFilterOptions(value.entries).map((o) => (
                  <MenuItem key={o.value} value={o.value}>
                    {o.label} ({o.count})
                  </MenuItem>
                ))}
              </TextField>
            )}
          </Stack>
          {value?.executionBlocker && (
            <Alert severity="warning">{executionBlockerMessage(value.executionBlocker)}</Alert>
          )}
          {value?.mode === 'dry-run' && value.contentFallback && (
            <Alert severity="info">
              This task checks the files inside each torrent. If a selected release is rejected for
              its content, confirming also authorizes the releases marked as its fallback
              candidates: the next eligible one is downloaded and submitted instead, in at most{' '}
              {value.contentFallback.maxRounds} further rounds. Only releases of this preview are
              considered; no new feed is read.
            </Alert>
          )}
          {value?.mode === 'dry-run' && (
            // Above the list and kept in view while it scrolls, so a long feed never hides it.
            <Box
              role="group"
              aria-label="Submission confirmation"
              sx={{
                position: 'sticky',
                top: 0,
                zIndex: 1,
                bgcolor: 'background.paper',
                py: 1,
                borderBottom: 1,
                borderColor: 'divider',
              }}
            >
              <Stack
                direction={{ xs: 'column', sm: 'row' }}
                spacing={1}
                alignItems={{ xs: 'flex-start', sm: 'center' }}
              >
                <FormControlLabel
                  control={
                    <Checkbox
                      checked={confirmed}
                      onChange={(e) => setConfirmed(e.target.checked)}
                      disabled={busy || !enabled || !!value.executionBlocker}
                    />
                  }
                  label={
                    value.entries.some((e) => e.fallback === 'candidate')
                      ? 'I confirm submission of the eligible releases, or of their marked fallback candidates, to Transmission.'
                      : 'I confirm submission of the eligible releases to Transmission.'
                  }
                />
                <Chip
                  size="small"
                  color={eligible > 0 ? 'primary' : 'default'}
                  label={eligible === 1 ? '1 eligible release' : `${eligible} eligible releases`}
                />
              </Stack>
              {eligible === 0 && (
                <Typography variant="caption" display="block">
                  No release of this preview is eligible, so nothing can be submitted.
                </Typography>
              )}
            </Box>
          )}
          {value && <SubmissionRows value={value} filter={filter} />}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button disabled={busy} onClick={plan}>
          Preview eligible releases
        </Button>
        {value?.mode === 'dry-run' && (
          <Button
            variant="contained"
            disabled={busy || !enabled || !confirmed || !!value.executionBlocker || eligible === 0}
            onClick={submit}
          >
            Submit eligible releases
          </Button>
        )}
        <Button disabled={busy} onClick={onClose}>
          Close
        </Button>
      </DialogActions>
    </Dialog>
  );
}
