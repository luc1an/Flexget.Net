import {
  Alert,
  Box,
  Button,
  Checkbox,
  FormControlLabel,
  Stack,
  TextField,
  Typography,
} from '@mui/material';
import { useEffect, useRef, useState } from 'react';
import { get } from './api';
import { LoadingState } from './Presentation';

type Installation = {
  authority: 'legacy' | 'native' | 'suspended';
  recorded: string;
  reason: string | null;
};
async function readInstallation(signal?: AbortSignal): Promise<Installation> {
  const value = await get<Installation>('/api/management/installation', signal);
  if (
    !value ||
    !['legacy', 'native', 'suspended'].includes(value.authority) ||
    typeof value.recorded !== 'string' ||
    !(value.reason === null || typeof value.reason === 'string')
  )
    throw new Error('Invalid installation status.');
  return value;
}

/** Uses the existing installation operator policy, execution gate and CSRF protocol. */
export function InstallationSettings() {
  const [status, setStatus] = useState<Installation | null>(null);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const active = useRef(false);
  const [uncertain, setUncertain] = useState(false);
  const [stopped, setStopped] = useState(false);
  const [backups, setBackups] = useState(false);
  const [acknowledgement, setAcknowledgement] = useState('');
  const [confirmation, setConfirmation] = useState('');
  const [receipt, setReceipt] = useState(false);
  async function refresh(signal?: AbortSignal) {
    setLoading(true);
    setError('');
    setStatus(null);
    try {
      const value = await readInstallation(signal);
      if (!signal?.aborted) {
        setStatus(value);
        setUncertain(false);
      }
    } catch {
      if (!signal?.aborted)
        setError(
          'Installation status is unavailable. Access requires an installation operator account.',
        );
    } finally {
      if (!signal?.aborted) setLoading(false);
    }
  }
  useEffect(() => {
    const controller = new AbortController();
    void refresh(controller.signal);
    return () => controller.abort();
  }, []);
  const action = status?.recorded === 'native' ? 'rollback' : 'activate';
  const phrase = action === 'activate' ? 'ACTIVATE' : 'ROLL BACK';
  async function transition() {
    if (
      active.current ||
      uncertain ||
      !status ||
      confirmation !== phrase ||
      (action === 'activate' && (!stopped || !backups))
    )
      return;
    active.current = true;
    setBusy(true);
    setError('');
    setReceipt(false);
    try {
      const csrf = await get<{ token: string }>('/api/auth/csrf');
      // Once dispatched, an interrupted request has an unknown outcome. Never retry automatically.
      setUncertain(true);
      const response = await fetch('/api/management/installation/transition', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf.token },
        body: JSON.stringify({
          action,
          pythonStopped: stopped,
          backupsTaken: backups,
          confirm: true,
          acknowledgeSeenRemoval: acknowledgement || null,
        }),
      });
      if (!response.ok) {
        let code = '';
        try {
          code = String(((await response.json()) as { error?: string }).error ?? '');
        } catch {
          /* Safe fallback below. */
        }
        throw new Error(
          response.status === 403
            ? 'Only an installation operator may change execution mode.'
            : `The server refused or could not complete the transition${/^[a-z0-9,:-]{1,250}$/.test(code) ? ': ' + code.replaceAll('-', ' ') : '.'} Read the current status before trying again.`,
        );
      }
      setConfirmation('');
      setStopped(false);
      setBackups(false);
      setAcknowledgement('');
      setReceipt(true);
      await refresh();
    } catch (e) {
      setError(
        e instanceof Error
          ? e.message
          : 'The outcome is unknown. Read the current status before taking further action.',
      );
    } finally {
      active.current = false;
      setBusy(false);
    }
  }
  return (
    <Stack spacing={2}>
      <Box>
        <Typography variant="h6">Installation migration</Typography>
        <Typography variant="body2" color="text.secondary">
          Advanced installation operation. Daily automation does not require these controls.
        </Typography>
      </Box>
      <Alert severity="warning">
        Activation imports the final Python library and changes the history used for execution. Stop
        Python execution and back up the application stores and library first. These statements are
        recorded; the application cannot verify them.
      </Alert>
      {loading && <LoadingState label="Reading installation status" />}
      {error && <Alert severity="error">{error}</Alert>}
      {receipt && (
        <Alert severity="success">
          The server completed the transition. Current installation status is shown below; this does
          not authorize task execution.
        </Alert>
      )}
      {status && (
        <>
          <Typography>
            Execution history:{' '}
            {status.authority === 'native'
              ? 'FlexGet.NET'
              : status.authority === 'legacy'
                ? 'Python library copy'
                : 'Execution suspended'}
          </Typography>
          {status.reason && <Alert severity="warning">{status.reason.replaceAll('-', ' ')}</Alert>}
          {action === 'rollback' ? (
            <Alert severity="warning">
              Rollback is refused after any native acquisition. It does not erase acquired history
              or automatically restart Python. Never run both applications against the same
              automation.
            </Alert>
          ) : (
            <>
              <FormControlLabel
                control={
                  <Checkbox
                    checked={stopped}
                    disabled={busy}
                    onChange={(_, checked) => setStopped(checked)}
                  />
                }
                label="I have stopped Python FlexGet execution"
              />
              <FormControlLabel
                control={
                  <Checkbox
                    checked={backups}
                    disabled={busy}
                    onChange={(_, checked) => setBackups(checked)}
                  />
                }
                label="I have backed up both application stores and the library"
              />
              <TextField
                label="Seen-removal acknowledgement (only if requested by the server)"
                value={acknowledgement}
                disabled={busy}
                onChange={(e) => setAcknowledgement(e.target.value)}
                helperText="Use only the exact acknowledgement from a reviewed import conflict; never guess it."
              />
            </>
          )}
          <TextField
            label={`Type ${phrase} to confirm`}
            value={confirmation}
            disabled={busy}
            onChange={(e) => setConfirmation(e.target.value)}
            autoComplete="off"
          />
          <Button
            color="warning"
            variant="contained"
            onClick={() => void transition()}
            disabled={
              busy ||
              loading ||
              uncertain ||
              confirmation !== phrase ||
              (action === 'activate' && (!stopped || !backups))
            }
            sx={{ alignSelf: 'flex-start' }}
          >
            {action === 'activate'
              ? 'Activate FlexGet.NET execution'
              : 'Roll back to Python history'}
          </Button>
        </>
      )}
      {uncertain && (
        <Alert severity="warning">
          A transition was requested. Read the current status before another attempt; an interrupted
          response does not prove that nothing changed.
        </Alert>
      )}
      <Button
        onClick={() => void refresh()}
        disabled={busy || loading}
        sx={{ alignSelf: 'flex-start' }}
      >
        Read installation status
      </Button>
    </Stack>
  );
}
